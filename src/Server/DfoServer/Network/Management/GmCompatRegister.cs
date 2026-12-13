using System.Text;
using System.Text.Json;
using DfoServer.Game.Auth;
using DfoServer.Infrastructure;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

// 第三方登录器兼容注册（--gm-compat-register，默认 off）。
//
// 背景：老登录器的"注册账号"按钮只会 POST {"account":"…","password":"…"}，既带不了 GM 令牌，
// 也带不了 X-GM-Request，走不了 /api/accounts/register。这条路只有"新建账号"一件事，代价是
// 它必须能在未认证状态下被调用，所以用三道边界把暴露面压住：
//   ① 仅 HTTPS + 仅管理端口（端口与 Host 校验在 boundary 里已通过），关闭时回 404 而不是 403；
//   ② 同 IP 24h 最多成功新建 3 个账号（滑动窗口，落盘 compat-register-throttle.json，重启不丢）；
//   ③ 账号名/口令规则和写库路径与注册令牌同源（同一个 ManageAccount("register")），
//      不覆盖已存在账号、不改任何口令或存档，超限与重复都只回错误码。
// 每次尝试（含失败）都写 gm-audit.jsonl，操作者固定 compat-register，便于"失败计数进审计"。
internal static class GmCompatRegister
{
    internal const string Route = "/api/register";
    internal const string Channel = "compat-register";
    // 老登录器按"同一出口 IP 建 3 个号"的运营口径；这是防滥用配额，不是安全边界。
    internal const int DailyLimit = 3;
    internal static readonly TimeSpan Window = TimeSpan.FromHours(24);
    const int MaxBodyBytes = 8 * 1024;

    // 处理一次兼容注册。返回 (HTTP 状态码, JSON 文本)，与 Minimal API 的路由层解耦，便于自测直接调用。
    // enabled 由 --gm-compat-register 决定；关闭或非 TLS 一律 404，让这条路在关闭时"不存在"。
    // createdStatus 来自 --compat-register-status（默认 201，登录器只认 201）；statusOverrideFile 是
    // {data-dir}/compat-status.txt 的热覆盖（纯数字行，取 200/201/202），换码不必重发布。
    internal static async Task<(int Status, string Json)> HandleAsync(HttpContext http, IGmWebData data,
        GmRegisterThrottle? throttle, bool enabled, CancellationToken stop,
        int createdStatus = 201, bool logBody = false, string? statusOverrideFile = null,
        RegisterPolicyStore? policy = null)
    {
        string requestId = Guid.NewGuid().ToString("N");
        if (!enabled || !http.Request.IsHttps)
            return (StatusCodes.Status404NotFound, Fail(requestId, "", "not_found", "未找到"));

        string? body;
        try { body = await ReadBodyAsync(http, stop); }
        catch (BadHttpRequestException error)
        {
            return (StatusCodes.Status413PayloadTooLarge, Fail(requestId, "", "invalid_request", error.Message));
        }
        catch (Exception error) when (error is IOException or OperationCanceledException)
        {
            return (StatusCodes.Status400BadRequest, Fail(requestId, "", "invalid_request", "请求读取失败"));
        }
        if (body is null) return (StatusCodes.Status400BadRequest, Fail(requestId, "", "invalid_request", "请求体必须为 JSON 对象"));
        // 默认不落请求体；只有 --compat-register-log-body on 时打一行（口令已打码），用于排查客户端键名不一致。
        if (logBody)
            Console.WriteLine("[INFO] [compat_register] ip=" + GmAdminGate.Mask(PeerText(http)) + " body=" + MaskedBody(body));

        string account = "";
        string? password = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return (StatusCodes.Status400BadRequest, Fail(requestId, "", "invalid_request", "请求体必须为 JSON 对象"));
            // 第三方登录器要求 requestId 原样回显（它对不上就把结果整个丢掉），没带才由我们生成。
            if (document.RootElement.TryGetProperty("requestId", out var requestIdElement) &&
                requestIdElement.ValueKind == JsonValueKind.String)
            {
                string? echoed = requestIdElement.GetString()?.Trim();
                if (!string.IsNullOrEmpty(echoed))
                    requestId = echoed.Length > 200 ? echoed[..200] : echoed;
            }
            if (document.RootElement.TryGetProperty("account", out var accountElement) && accountElement.ValueKind == JsonValueKind.String)
                account = accountElement.GetString() ?? "";
            if (document.RootElement.TryGetProperty("password", out var passwordElement) && passwordElement.ValueKind == JsonValueKind.String)
                password = passwordElement.GetString();
        }
        catch (JsonException)
        {
            return (StatusCodes.Status400BadRequest, Fail(requestId, "", "invalid_request", "请求体必须为 JSON 对象"));
        }

        account = account.Trim();
        string ip = PeerText(http);
        // 账号名/口令规则先本地挡一遍：不碰数据库、不占账号租约，错误码也和注册令牌保持一致。
        if (!LoginCredentials.IsAccount(account))
            return Reject(data, requestId, account, ip, "invalid_account", "账号应为1至30位字母、数字、下划线或短横线");
        // 口径三方统一（GM 注册/改密 + 兼容口）：6–64 位，共用 AccountPasswordPolicy，文案也同一句。
        if (!AccountPasswordPolicy.IsValid(password))
            return Reject(data, requestId, account, ip, "invalid_password", AccountPasswordPolicy.Message);

        string key = GmRegisterThrottle.ClientKey(http.Connection.RemoteIpAddress);
        var now = DateTimeOffset.UtcNow;
        // 注册策略：与注册令牌口同一套判定（关闭 / 黑名单 / 要求设备标识），只是响应形状沿用兼容口契约。
        // 关闭注册回 403 register_disabled —— 这是明确的"服务端不让注册"，不是业务参数错误，登录器能看懂。
        var current = policy?.Current();
        bool policyApplies = current is not null && current.AppliesTo("compat");
        bool exempt = false;
        string device = GmWebServer.DeviceId(http);
        if (policyApplies)
        {
            var decision = policy!.Evaluate("compat", current!, http.Connection.RemoteIpAddress, device);
            if (decision.Verdict == RegisterVerdict.Disabled)
                return Blocked(http, data, requestId, account, ip, policy!, device, current!.MaxAccounts, decision.Code, decision.Message);
            if (decision.Verdict == RegisterVerdict.IpBlocked)
                return Blocked(http, data, requestId, account, ip, policy!, device, current!.MaxAccounts, decision.Code, decision.Message);
            if (decision.Verdict == RegisterVerdict.DeviceRequired)
                return Blocked(http, data, requestId, account, ip, policy!, device, current!.MaxAccounts, decision.Code, decision.Message);
            exempt = decision.Exempt;
            // 桶键按策略的桶模式算：device 模式下同 IP 的不同设备各算一个桶，白名单命中不占额度。
            key = RegisterPolicyStore.BucketKey(current!, http.Connection.RemoteIpAddress, device);
        }
        // 已存在的账号先判重、再判配额：重复注册既不建号也不占 IP 配额，回 account_exists 让人能看懂。
        // （否则配额用满后连"这个号已存在"都查不出来，只剩 429，登录器只能瞎猜。）
        if (data.Accounts().Any(existing => string.Equals(existing.Account, account, StringComparison.OrdinalIgnoreCase)))
            return Reject(data, requestId, account, ip, "account_exists", "账号已存在");
        if (!exempt && throttle is { Enabled: true } && throttle.Check(key, now) is { } exceeded)
        {
            data.Audit.Append(new(DateTimeOffset.Now, Channel, Channel, account, "channel=" + Channel, false, "", "",
                "code=rate_limited used=" + exceeded.Used));
            policy?.CountDenied();
            Console.Error.WriteLine("[WARN] [compat_register] ip=" + GmAdminGate.Mask(ip) + " code=rate_limited used="
                + exceeded.Used + " reset=" + exceeded.ResetAt.ToString("yyyy-MM-ddTHH:mm:ssZ"));
            GmWebServer.LogRegisterDenied("compat", http, device, exceeded.Used, throttle.Limit, "rate_limited");
            return (StatusCodes.Status429TooManyRequests, Limited(requestId, account, exceeded.Used, exceeded.ResetAt,
                throttle.Limit, throttle.Window.TotalHours));
        }
        try
        {
            // revision 对 register 无意义（TryCreate 不看版本），传 0；这里不碰任何已有账号。
            data.ManageAccount("register", account, password, null, 0, null, requireOldPassword: false);
        }
        catch (InvalidOperationException error) when (error.Message.StartsWith("账号已存在", StringComparison.Ordinal))
        {
            return Reject(data, requestId, account, ip, "account_exists", "账号已存在");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return Reject(data, requestId, account, ip, "error", error.Message);
        }
        if (!exempt) throttle?.Record(key, now);
        if (policyApplies) policy!.CountAllowed();
        // 成功码是第三方登录器的契约值 created（不是 ok）：它对不上就报 invalid_response。
        // 状态码默认 201 —— 登录器的成功判据是「201 + ok:true + account 非空」，回 200 会被判成 invalid_response。
        int created = ResolveCreatedStatus(createdStatus, statusOverrideFile);
        data.Audit.Append(new(DateTimeOffset.Now, Channel, Channel, account, "channel=" + Channel, true, "", "",
            "code=created status=" + created));
        Console.WriteLine("[INFO] [compat_register] ip=" + GmAdminGate.Mask(ip) + " account=" + account
            + " code=created status=" + created);
        return (created, Done(requestId, account, "created", "注册成功"));
    }

    // 成功响应码：文件热覆盖优先（运维改码不重启），非法/不存在回落到启动参数；参数越界也回落 201。
    internal static int ResolveCreatedStatus(int configured, string? overrideFile)
    {
        try
        {
            if (!string.IsNullOrEmpty(overrideFile) && File.Exists(overrideFile))
            {
                string text = File.ReadAllText(overrideFile).Trim();
                if (int.TryParse(text, out int value) && value is 200 or 201 or 202) return value;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return configured is 200 or 201 or 202 ? configured : StatusCodes.Status201Created;
    }

    // 请求体写日志前脱敏：把任何 "password": "…" 的值替换成 ***（大小写不敏感），再截到 512 字符。
    internal static string MaskedBody(string body)
    {
        string masked = System.Text.RegularExpressions.Regex.Replace(body,
            "(\"(?:password|passwd|pwd|oldPassword|newPassword)\"\\s*:\\s*)\"(?:[^\"\\\\]|\\\\.)*\"",
            "$1\"***\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return masked.Length > 512 ? masked[..512] : masked;
    }

    // 失败统一走这里：写审计（channel=compat-register）+ journal 行，再回业务错误体。
    // 业务错误用 200 + ok:false 回，是老登录器只认 HTTP 2xx 的兼容做法；只有限流用 429。
    static (int Status, string Json) Reject(IGmWebData data, string requestId, string account, string ip, string code, string message)
    {
        data.Audit.Append(new(DateTimeOffset.Now, Channel, Channel, account, "channel=" + Channel, false, "", "", "code=" + code));
        Console.Error.WriteLine("[WARN] [compat_register] ip=" + GmAdminGate.Mask(ip) + " account=" + account
            + " code=" + code + " message=" + message);
        return (StatusCodes.Status200OK, Fail(requestId, account, code, message));
    }

    static async Task<string?> ReadBodyAsync(HttpContext http, CancellationToken stop)
    {
        if (http.Request.ContentLength is > MaxBodyBytes) throw new BadHttpRequestException("请求体过大");
        using var reader = new StreamReader(http.Request.Body, Encoding.UTF8, true, 1024, leaveOpen: true);
        var buffer = new char[MaxBodyBytes + 1];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(total), stop);
            if (read == 0) break;
            total += read;
        }
        if (total == 0) return null;
        if (total > MaxBodyBytes) throw new BadHttpRequestException("请求体过大");
        return new string(buffer, 0, total);
    }

    static string PeerText(HttpContext http) =>
        http.Connection.RemoteIpAddress is { } address ? GmRegisterThrottle.ClientKey(address) : "unknown";

    // 成功体形状（第三方登录器只取 ok/account/message，code/requestId 是附加字段，它的反序列化会忽略）。
    static string Done(string requestId, string account, string code, string message) =>
        JsonSerializer.Serialize(new { requestId, ok = true, account, code, message });

    static string Fail(string requestId, string account, string code, string message) =>
        JsonSerializer.Serialize(new { requestId, ok = false, account, code, message });

    // 策略拒绝（403）：关闭注册 / 黑名单 / 缺设备标识。响应体沿用 Fail 形状，登录器按 code 判定。
    static (int Status, string Json) Blocked(HttpContext http, IGmWebData data, string requestId, string account, string ip,
        RegisterPolicyStore policy, string device, int max, string code, string message)
    {
        data.Audit.Append(new(DateTimeOffset.Now, Channel, Channel, account, "channel=" + Channel, false, "", "", "code=" + code));
        policy.CountDenied();
        Console.Error.WriteLine("[WARN] [compat_register] ip=" + GmAdminGate.Mask(ip) + " account=" + account
            + " code=" + code + " message=" + message);
        GmWebServer.LogRegisterDenied("compat", http, device, 0, max, code);
        return (StatusCodes.Status403Forbidden, Fail(requestId, account, code, message));
    }

    static string Limited(string requestId, string account, int used, DateTimeOffset resetAt) =>
        Limited(requestId, account, used, resetAt, DailyLimit, Window.TotalHours);

    static string Limited(string requestId, string account, int used, DateTimeOffset resetAt, int limit, double windowHours) =>
        JsonSerializer.Serialize(new
        {
            requestId, ok = false, account, code = "rate_limited",
            message = "同一 IP " + windowHours.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
                + " 小时内最多注册 " + limit.ToString(System.Globalization.CultureInfo.InvariantCulture) + " 个账号，请稍后再试",
            data = new
            {
                limit, used,
                resetAt = resetAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")
            }
        });
}
