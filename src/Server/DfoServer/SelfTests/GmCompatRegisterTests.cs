using System.Net;
using System.Text;
using System.Text.Json;
using DfoServer.Application;
using DfoServer.Game.Accounts;
using DfoServer.Infrastructure;
using DfoServer.Network.Management;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.AspNetCore.Http;

namespace DfoServer;

// 兼容注册口（--gm-compat-register）的自测：关闭/非TLS 时 404、令牌闸门对它放行、成功建号、
// 重复/非法输入不覆盖、同 IP 第 4 次 429、每次尝试都进审计并标 channel=compat-register。
internal static class GmCompatRegisterTests
{
    internal static async Task RunCoreAsync()
    {
        int checks = TestCheck.Count;
        string folder = Path.Combine(Path.GetTempPath(), "ServerS5A9-compat-register-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var repository = new AuthenticationRepository(Path.Combine(folder, "game.db"));
            var management = new GmAccountManagement(repository, new AccountOwners());
            var throttleFile = Path.Combine(folder, "compat-register-throttle.json");
            var data = new StubData(management, new GmAudit(Path.Combine(folder, "gm-audit.jsonl")));

            // 1) 关闭时这条路不存在：端点与闸门都回 404（不是 403），不泄露它的存在。
            var off = Post("203.0.113.7", "new_user", "ComatPass1");
            var offResult = await GmCompatRegister.HandleAsync(off, data, null, enabled: false, CancellationToken.None);
            TestCheck.That(offResult.Status == StatusCodes.Status404NotFound, "compat register is 404 while disabled");

            var boundaryOff = await BoundaryAsync(Post("203.0.113.7", "new_user", "ComatPass1"), compatRegister: false);
            TestCheck.That(boundaryOff == StatusCodes.Status404NotFound, "boundary hides compat register while disabled");

            // 2) 打开但走明文（非 TLS）：同样 404，避免口令在明文通道上落地。
            var plain = Post("203.0.113.7", "new_user", "ComatPass1");
            plain.Request.Scheme = "http";
            var plainResult = await GmCompatRegister.HandleAsync(plain, data, null, enabled: true, CancellationToken.None);
            TestCheck.That(plainResult.Status == StatusCodes.Status404NotFound, "compat register refuses non-TLS");

            // 3) 打开后，未带任何令牌也能过闸门（这正是老登录器唯一能走的路）。
            var boundaryOn = await BoundaryAsync(Post("203.0.113.7", "new_user", "ComatPass1"), compatRegister: true);
            TestCheck.That(boundaryOn == StatusCodes.Status200OK, "boundary lets tokenless POST /api/register through when enabled");

            // 4) 正常建号：201 + ok:true + code=created（第三方登录器契约值）+ 账号真的落库（revision 1，口令可登录校验）。
            //    登录器的成功判据是「201 + ok:true + account 非空」，回 200 会被判成 invalid_response。
            var throttle = new GmRegisterThrottle(GmCompatRegister.DailyLimit, GmCompatRegister.Window, throttleFile);
            var created = await GmCompatRegister.HandleAsync(Post("203.0.113.7", "new_user", "ComatPass1", "register-7"), data, throttle, true, CancellationToken.None);
            using var createdJson = JsonDocument.Parse(created.Json);
            TestCheck.That(created.Status == StatusCodes.Status201Created && createdJson.RootElement.GetProperty("ok").GetBoolean() &&
                createdJson.RootElement.GetProperty("code").GetString() == "created" &&
                createdJson.RootElement.GetProperty("account").GetString() == "new_user" &&
                createdJson.RootElement.GetProperty("message").GetString() == "注册成功",
                "compat register creates the account and returns 201 ok/code=created/account");
            // 第三方登录器要求 requestId 原样回显，对不上就把结果丢掉。
            TestCheck.That(createdJson.RootElement.GetProperty("requestId").GetString() == "register-7",
                "compat register echoes the caller requestId verbatim");
            // 状态码可调：参数 202 生效；热覆盖文件优先于参数；文件内容非法时回落参数值。
            var statusFile = Path.Combine(folder, "compat-status.txt");
            File.WriteAllText(statusFile, "200");
            var overridden = await GmCompatRegister.HandleAsync(Post("203.0.113.30", "override_user", "ComatPass1"),
                data, throttle, true, CancellationToken.None, 201, false, statusFile);
            TestCheck.That(overridden.Status == StatusCodes.Status200OK,
                "compat register honours data/compat-status.txt as a live status override");
            File.WriteAllText(statusFile, "999");
            var bogus = await GmCompatRegister.HandleAsync(Post("203.0.113.31", "bogus_status_user", "ComatPass1"),
                data, throttle, true, CancellationToken.None, 202, false, statusFile);
            TestCheck.That(bogus.Status == StatusCodes.Status202Accepted,
                "compat register falls back to the configured status when the override file is invalid");
            var withoutFile = await GmCompatRegister.HandleAsync(Post("203.0.113.32", "no_override_user", "ComatPass1"),
                data, throttle, true, CancellationToken.None, 201, false, Path.Combine(folder, "missing-status.txt"));
            TestCheck.That(withoutFile.Status == StatusCodes.Status201Created,
                "compat register keeps 201 when the override file is missing");
            // 请求体日志默认不落；打开时口令必须打码、长度截到 512。
            string sampleBody = "{\"requestId\":\"r1\",\"account\":\"mask_user\",\"password\":\"SuperSecret1\"}";
            string masked = GmCompatRegister.MaskedBody(sampleBody);
            TestCheck.That(!masked.Contains("SuperSecret1") && masked.Contains("\"password\":\"***\"") &&
                GmCompatRegister.MaskedBody(new string('x', 4000)).Length == 512,
                "compat register body log masks passwords and truncates to 512 chars");
            var noId = await GmCompatRegister.HandleAsync(Post("203.0.113.20", "no_id_user", "ComatPass1"), data, throttle, true, CancellationToken.None);
            using var noIdJson = JsonDocument.Parse(noId.Json);
            TestCheck.That(!string.IsNullOrEmpty(noIdJson.RootElement.GetProperty("requestId").GetString()),
                "compat register generates a requestId when the caller omits it");
            var stored = repository.Find("new_user");
            TestCheck.That(stored is { Revision: 1 } && management.VerifyPassword("new_user", "ComatPass1"),
                "compat registered account persists with revision 1 and its password");

            // 5) 重复注册：account_exists，且不动已有口令/版本（防止借这条路改别人的号）。
            var duplicate = await GmCompatRegister.HandleAsync(Post("203.0.113.7", "NEW_USER", "OtherPass9"), data, throttle, true, CancellationToken.None);
            using var duplicateJson = JsonDocument.Parse(duplicate.Json);
            var afterDuplicate = repository.Find("new_user")!;
            TestCheck.That(duplicateJson.RootElement.GetProperty("code").GetString() == "account_exists" &&
                afterDuplicate.Revision == 1 && management.VerifyPassword("new_user", "ComatPass1"),
                "compat register cannot overwrite an existing account or its password");

            // 6) 非法账号名与非法口令：只回错误码，不建号。
            var badAccount = await GmCompatRegister.HandleAsync(Post("203.0.113.7", "bad name", "ComatPass1"), data, throttle, true, CancellationToken.None);
            var badPassword = await GmCompatRegister.HandleAsync(Post("203.0.113.7", "empty_pass_user", ""), data, throttle, true, CancellationToken.None);
            var shortPassword = await GmCompatRegister.HandleAsync(Post("203.0.113.21", "short_pass_user", "Ab1"), data, throttle, true, CancellationToken.None);
            var longPassword = await GmCompatRegister.HandleAsync(Post("203.0.113.22", "long_pass_user", new string('a', 65)), data, throttle, true, CancellationToken.None);
            using var badAccountJson = JsonDocument.Parse(badAccount.Json);
            using var badPasswordJson = JsonDocument.Parse(badPassword.Json);
            using var shortPasswordJson = JsonDocument.Parse(shortPassword.Json);
            using var longPasswordJson = JsonDocument.Parse(longPassword.Json);
            TestCheck.That(badAccountJson.RootElement.GetProperty("code").GetString() == "invalid_account" &&
                repository.Find("bad name") is null && repository.Find("empty_pass_user") is null,
                "invalid compat account name is rejected without creating anything");
            TestCheck.That(badPasswordJson.RootElement.GetProperty("code").GetString() == "invalid_password",
                "invalid compat password is rejected");
            // 第三方登录器的口令口径是 6–64 位，两端必须一致，否则客户端过了服务端还能被绕。
            TestCheck.That(shortPasswordJson.RootElement.GetProperty("code").GetString() == "invalid_password" &&
                repository.Find("short_pass_user") is null,
                "compat register rejects passwords shorter than 6 characters");
            // 用户口径"至少 6 位"的边界用例：5 位必须被拒（与 GM 注册/改密同一份 AccountPasswordPolicy）。
            var fivePassword = await GmCompatRegister.HandleAsync(Post("203.0.113.24", "five_pass_user", "Ab1cd"), data, throttle, true, CancellationToken.None);
            using var fivePasswordJson = JsonDocument.Parse(fivePassword.Json);
            TestCheck.That(fivePasswordJson.RootElement.GetProperty("code").GetString() == "invalid_password" &&
                fivePasswordJson.RootElement.GetProperty("message").GetString() == "密码须为6至64个字符" &&
                repository.Find("five_pass_user") is null,
                "compat register rejects a 5-character password with the shared policy message");
            TestCheck.That(longPasswordJson.RootElement.GetProperty("code").GetString() == "invalid_password" &&
                repository.Find("long_pass_user") is null,
                "compat register rejects passwords longer than 64 characters");
            var sixChar = await GmCompatRegister.HandleAsync(Post("203.0.113.23", "six_pass_user", "Ab1234"), data, throttle, true, CancellationToken.None);
            using var sixCharJson = JsonDocument.Parse(sixChar.Json);
            TestCheck.That(sixCharJson.RootElement.GetProperty("code").GetString() == "created" && repository.Find("six_pass_user") is not null,
                "compat register accepts a 6-character password at the boundary");

            // 7) 同 IP 配额：前 3 个成功，第 4 个 429 rate_limited（第三方登录器的契约码），且第 4 个账号没有被建出来。
            await GmCompatRegister.HandleAsync(Post("203.0.113.7", "quota_two", "QuotaPass1"), data, throttle, true, CancellationToken.None);
            await GmCompatRegister.HandleAsync(Post("203.0.113.7", "quota_three", "QuotaPass1"), data, throttle, true, CancellationToken.None);
            var limited = await GmCompatRegister.HandleAsync(Post("203.0.113.7", "quota_four", "QuotaPass1", "register-4"), data, throttle, true, CancellationToken.None);
            using var limitedJson = JsonDocument.Parse(limited.Json);
            TestCheck.That(limited.Status == StatusCodes.Status429TooManyRequests &&
                limitedJson.RootElement.GetProperty("code").GetString() == "rate_limited" &&
                limitedJson.RootElement.GetProperty("requestId").GetString() == "register-4" &&
                limitedJson.RootElement.GetProperty("data").GetProperty("limit").GetInt32() == GmCompatRegister.DailyLimit &&
                limitedJson.RootElement.GetProperty("data").GetProperty("used").GetInt32() == GmCompatRegister.DailyLimit &&
                repository.Find("quota_four") is null && repository.Find("quota_two") is not null,
                "compat register caps one IP at 3 accounts per window and returns 429 rate_limited");
            TestCheck.That(File.Exists(throttleFile) && File.ReadAllText(throttleFile).Contains("203.0.113.7"),
                "compat register quota persists per IP");

            // 7b) 配额用满后，已存在账号仍然回 account_exists（而不是一律 429），登录器能看懂"这个号有了"。
            var duplicateAfterQuota = await GmCompatRegister.HandleAsync(Post("203.0.113.7", "QUOTA_TWO", "QuotaPass1"), data, throttle, true, CancellationToken.None);
            using var duplicateAfterQuotaJson = JsonDocument.Parse(duplicateAfterQuota.Json);
            TestCheck.That(duplicateAfterQuota.Status == StatusCodes.Status200OK &&
                duplicateAfterQuotaJson.RootElement.GetProperty("code").GetString() == "account_exists",
                "existing account answers account_exists even after the IP quota is exhausted");

            // 8) 另一个 IP 不受影响（配额是按出口 IP 的，不是全局限流）。
            var otherIp = await GmCompatRegister.HandleAsync(Post("203.0.113.9", "other_ip_user", "ComatPass1"), data, throttle, true, CancellationToken.None);
            TestCheck.That(otherIp.Status == StatusCodes.Status201Created && repository.Find("other_ip_user") is not null,
                "compat register quota is per source IP");

            // 9) 成功与失败都进审计，并标明 channel=compat-register（报告与排障都靠这条）。
            var audit = new GmAudit(Path.Combine(folder, "gm-audit.jsonl"));
            var rows = audit.Query(50, null, GmCompatRegister.Channel, null, null, null);
            TestCheck.That(rows.Length >= 5 && rows.Any(row => row.Ok && row.Target == "new_user") &&
                rows.Any(row => !row.Ok && row.Result.Contains("account_exists")) &&
                rows.All(row => row.Operator == GmCompatRegister.Channel && row.Command == "channel=" + GmCompatRegister.Channel),
                "compat register writes channel=compat-register audit rows for success and failure");

            // 10) 开关解析：默认关闭；--gm-compat-register=on（等号写法）能被识别并生效。
            TestCheck.That(!new ServerOptions().GmCompatRegister, "compat register is off by default");
            var command = ServerCommand.Parse(["--gm-web-port=23103", "--gm-compat-register=on", "--selftest-auth"]);
            var options = ServerOptions.Load(command.Options);
            TestCheck.That(command.Kind == ServerCommandKind.SelfTestAuth && options.GmCompatRegister &&
                options.GmWebPort == 23103, "--gm-compat-register=on is parsed; equals form is accepted");
            TestCheck.That(!ServerOptions.Load(new Dictionary<string, string> { ["--gm-compat-register"] = "off" }).GmCompatRegister,
                "--gm-compat-register off disables it again");
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        Console.WriteLine($"PASS {TestCheck.Count - checks} compat register assertions: /api/register (TLS-only, 3/IP/24h, audit)");
    }

    // 走真实闸门：Host/端口/来源都按线上形态摆好，只拿返回状态码做断言。
    static async Task<int> BoundaryAsync(HttpContext context, bool compatRegister)
    {
        var boundary = GmWebServer.CreateRequestBoundary(23103, clientPages: false, gmToken: "gm-token-x",
            registerToken: "register-token-x", compatRegister: compatRegister);
        bool reached = false;
        await boundary(context, _ => { reached = true; return Task.CompletedTask; });
        return reached ? StatusCodes.Status200OK : context.Response.StatusCode;
    }

    static DefaultHttpContext Post(string ip, string account, string password, string? requestId = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = GmCompatRegister.Route;
        context.Request.Host = new HostString("<YOUR_HOST>", 23103);
        context.Connection.LocalPort = 23103;
        context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        object payload = requestId is null
            ? new { account, password }
            : (object)new { requestId, account, password };
        byte[] body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentLength = body.Length;
        context.Request.ContentType = "application/json";
        context.Response.Body = new MemoryStream();
        return context;
    }

    sealed class StubData(GmAccountManagement management, GmAudit audit) : IGmWebData
    {
        // 生产里 Accounts() 枚举 game.db 全量账号；这里用"建成过谁"等价替代，够判重口径的断言用。
        readonly List<string> created = [];
        public GmAudit Audit { get; } = audit;
        public object ManageAccount(string operation, string account, string? password, string? oldPassword, long revision, bool? disabled, bool requireOldPassword)
        {
            object result = management.Write(operation, account, password, oldPassword, revision, disabled, requireOldPassword);
            if (operation == "register" && !created.Contains(account.Trim().ToLowerInvariant()))
                created.Add(account.Trim().ToLowerInvariant());
            return result;
        }
        public bool VerifyAccountPassword(string account, string? password) => management.VerifyPassword(account, password);
        public GmWebStatus Status() => new(1, DateTimeOffset.UnixEpoch, 15100, 15101, 23102, 23103, "x.pvf", "data", 0);
        public OnlineCharacterView[] Online() => [];
        public GmWebAccount[] Accounts() => [.. created.Select(name => new GmWebAccount(name, false, 1, 0))];
        public GmWebCharacter[]? Characters(string account) => null;
        public string Command(string line) => "ERR 未装配";
        public Task<bool> ForceReturnAsync(string account, string? name) => Task.FromResult(false);
        public string DeliverGoldMail(string account, string name, uint gold, string text) => "ERR 未装配";
        public void NotifyMailArrived(string account, string name) { }
        public string ReadQuickItems() => "[]";
        public void WriteQuickItems(string json) { }
        public string ReadRaidWindows() => "[]";
        public void WriteRaidWindows(string json) { }
    }
}
