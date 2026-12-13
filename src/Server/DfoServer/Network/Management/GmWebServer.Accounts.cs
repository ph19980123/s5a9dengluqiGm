using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using DfoServer.Infrastructure;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    // OldPassword：注册令牌改密必须自带旧口令；Nonce：改密的一次性凭据（GET /api/accounts 下发）。
    internal sealed record AccountWriteBody(string Account, string? Password, string? OldPassword, long Revision, bool? Disabled, bool? Confirm, string? Nonce);
    internal sealed record AccountDeleteBody(string Account, bool? Confirm, bool? Force);
    internal sealed record AccountSupportBody(string Account, long? Revision, int[]? CharacterIds, bool? Confirm);
    // 进程内单例：改密的 nonce 表，全服一个即可（多实例部署时才需要换成共享存储）。
    static readonly GmPasswordNonce PasswordNonces = new();
    // 注册令牌只允许按账号精确查询（?account=），不再返回全站账号名；全权令牌保持原来的全量列表。
    static void MapAccountList(WebApplication app, IGmWebData data)
    {
        app.MapGet("/api/accounts", (HttpContext http, string? account) =>
        {
            if (!IsRegisterScope(http)) return Results.Json(data.Accounts());
            string name = (account ?? "").Trim();
            if (name.Length == 0) return Bad("需要 account 参数");
            var row = data.Accounts().FirstOrDefault(item => string.Equals(item.Account, name, StringComparison.OrdinalIgnoreCase));
            return row is null
                ? Results.NotFound(new { ok = false, error = "账号不存在" })
                // revision 只用于乐观锁，nonce 才是"只有服务端刚发给你的那一次"才有效的改密凭据。
                : Results.Json(new { ok = true, data = new { account = row.Account, revision = row.Revision, disabled = row.Disabled,
                    nonce = PasswordNonces.Issue(row.Account), nonceExpiresIn = GmPasswordNonce.LifeSeconds } });
        });
    }

    // 注册令牌限额：只统计成功新建的账号；被拒的 4xx 不占名额，全权令牌完全不经过这段。
    // 键是“出口 IP + 设备标识”：同一 IP 的不同设备各自 2 个额度，429 里回显 bucket 便于排障。
    static IResult RegisterThrottled(GmRegisterThrottle throttle, int used, DateTimeOffset resetAt, string bucket) => Results.Json(new
    {
        ok = false,
        error = "同一设备 " + throttle.Window.TotalHours.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) +
            " 小时内最多注册 " + throttle.Limit.ToString(System.Globalization.CultureInfo.InvariantCulture) + " 个账号，请 " +
            resetAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " 后再试",
        data = new
        {
            limit = throttle.Limit, used, bucket,
            resetAt = resetAt.ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture)
        }
    }, statusCode: StatusCodes.Status429TooManyRequests);

    // 策略拒绝（403）：enabled=false / 黑名单 / 缺设备标识。兼容口有自己的一套文案，见 GmCompatRegister。
    static IResult RegisterRefused(RegisterDecision decision) => Results.Json(new
    {
        ok = false,
        code = decision.Code,
        error = decision.Message,
        message = decision.Message
    }, statusCode: StatusCodes.Status403Forbidden);

    // 拒绝留痕：`[register_denied] ip= device= used= max= reason=`，device 只留前 8 位（够排查、不落全量指纹）。
    internal static void LogRegisterDenied(string port, HttpContext http, string device, int used, int max, string reason)
    {
        Console.Error.WriteLine("[register_denied] ip=" + (http.Connection.RemoteIpAddress?.ToString() ?? "unknown")
            + " device=" + (device.Length > 8 ? device[..8] : device)
            + " used=" + used.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + " max=" + max.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + " reason=" + reason + " port=" + port);
    }

    static void MapAccounts(WebApplication app, IGmWebData data, GmRegisterThrottle? throttle = null,
        RegisterPolicyStore? policy = null)
    {
        MapAccountList(app, data);
        app.MapGet("/api/accounts/{account}/support", (string account) =>
            !Token.IsMatch(account) ? Bad("账号无效") : Reply(data.Command($"account {account} account-support")));
        app.MapPost("/api/account-support", (HttpContext http, AccountSupportBody body) =>
        {
            if (body.Confirm != true || !Token.IsMatch(body.Account ?? "")) return Bad("需要有效账号与确认");
            if (body.Revision is not >= 0 || body.CharacterIds is not { Length: <= 3 } ids ||
                ids.Any(id => id is < 1 or > ushort.MaxValue) || ids.Distinct().Count() != ids.Length)
                return Bad("支援角色须为最多三个不同的有效角色编号，并附读取版本");
            string selected = ids.Length == 0 ? "off" : string.Join(',', ids);
            return Run(http, data, "account-support", body.Account!, "*",
                $"account {body.Account} account-support {body.Revision} {selected}", null);
        });
        // 删号是破坏性操作，只给全权令牌：注册令牌在 boundary 就被挡，这里再兜一层。
        app.MapPost("/api/accounts/delete", (HttpContext http, AccountDeleteBody body) =>
        {
            if (IsRegisterScope(http))
                return Results.Json(new { ok = false, error = "注册令牌不能删除账号，请使用全权令牌" }, statusCode: StatusCodes.Status403Forbidden);
            if (body.Confirm != true) return Bad("需要确认删除");
            try
            {
                var result = data.DeleteAccount(body.Account ?? "", body.Force == true);
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "account-delete", body.Account ?? "",
                    body.Force == true ? "force" : "normal", true, "", "", "OK"));
                return Results.Json(new { ok = true, data = result });
            }
            catch (AccountDeleteConflictException conflict)
            {
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "account-delete", body.Account ?? "", "conflict", false, "", "",
                    "有 " + conflict.Characters + " 个角色存档"));
                return Results.Json(new
                {
                    ok = false,
                    error = $"该账号有 {conflict.Characters} 个角色存档，确认删除请带 force=true",
                    data = new { characters = conflict.Characters }
                }, statusCode: StatusCodes.Status409Conflict);
            }
            catch (AccountDeleteNotFoundException)
            {
                return Results.NotFound(new { ok = false, error = "账号不存在" });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "account-delete", body.Account ?? "", "", false, "", "", error.Message));
                return Bad(error.Message);
            }
        });
        app.MapPost("/api/accounts/{operation}", (HttpContext http, string operation, AccountWriteBody body) =>
        {
            if (body.Confirm != true || operation is not ("register" or "password" or "status")) return Bad("需要明确账号操作并确认");
            string account = (body.Account ?? string.Empty).Trim();
            string? throttleKey = null;
            bool registerScope = IsRegisterScope(http);
            if (operation == "register" && registerScope)
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                var current = policy?.Current();
                if (current is not null)
                {
                    // 先按策略判（关闭 / 黑名单 / 要求设备标识），再按桶算限额；白名单命中直接豁免且不占额度。
                    string device = DeviceId(http);
                    var decision = policy!.Evaluate("token", current, http.Connection.RemoteIpAddress, device);
                    if (decision.Verdict != RegisterVerdict.Allow)
                    {
                        policy.CountDenied();
                        LogRegisterDenied("token", http, device, 0, current.MaxAccounts, decision.Code);
                        return RegisterRefused(decision);
                    }
                    if (current.AppliesTo("token") && current.Enabled && !decision.Exempt && throttle is not null)
                    {
                        throttleKey = RegisterPolicyStore.BucketKey(current, http.Connection.RemoteIpAddress, device);
                        if (throttle.Check(throttleKey, now) is { } exceeded)
                        {
                            policy.CountDenied();
                            LogRegisterDenied("token", http, device, exceeded.Used, throttle.Limit, "rate_limited");
                            return RegisterThrottled(throttle, exceeded.Used, exceeded.ResetAt, throttleKey);
                        }
                    }
                }
                else if (throttle is { Enabled: true })
                {
                    // 没有策略存储（管理端口未启用）时保持改造前的口径：出口 IP + 自报设备标识。
                    throttleKey = GmRegisterThrottle.Bucket(http.Connection.RemoteIpAddress, DeviceId(http));
                    if (throttle.Check(throttleKey, now) is { } exceeded)
                        return RegisterThrottled(throttle, exceeded.Used, exceeded.ResetAt, throttleKey);
                }
            }
            // 注册令牌 = 每份登录器里都有的公开令牌，它不能凭空重置别人的口令：
            //   ① 必须自带旧口令，且先用只读校验挡掉（不写库、不递增 revision）；
            //   ② 必须带上服务端刚刚下发的一次性 nonce，用掉即废（revision 可被同一令牌免费读取，当不了锁）；
            //   ③ 全权令牌 / 管理员会话走原路径（重置口令不需要旧口令），保持既有能力不变。
            // revision 是注册令牌的乐观锁：nonce 一旦通过，版本号由服务端现读现用，客户端不需要也不能自己填。
            long revision = body.Revision;
            if (operation == "password" && registerScope)
            {
                if (string.IsNullOrEmpty(body.OldPassword)) return Bad("旧密码不正确");
                if (!data.VerifyAccountPassword(account, body.OldPassword)) return Bad("旧密码不正确");
                if (!PasswordNonces.Consume(body.Nonce, account))
                    return Bad("改密凭据无效或已使用，请重新读取账号后再试");
                revision = Array.Find(data.Accounts(), row => string.Equals(row.Account, account, StringComparison.OrdinalIgnoreCase))?.Revision
                    ?? -1;
                if (revision < 0) return Bad("账号不存在");
            }
            try
            {
                var result = data.ManageAccount(operation, account, body.Password, body.OldPassword, revision, body.Disabled,
                    requireOldPassword: operation == "password" && registerScope);
                // 审计只记录目标与操作，禁止记录密码或派生凭据。
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "account-" + operation, account, operation, true, "", "", "OK"));
                if (throttleKey is not null) throttle!.Record(throttleKey, DateTimeOffset.UtcNow);
                if (operation == "register" && registerScope && policy?.Current() is { } applied && applied.AppliesTo("token"))
                    policy!.CountAllowed();
                return Results.Json(new { ok = true, data = result });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "account-" + operation, account, operation, false, "", "", error.Message));
                return Bad(error.Message);
            }
        });
    }
}
