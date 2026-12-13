using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DfoServer.Network.Management;
using Microsoft.AspNetCore.Http;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class GmWebServerTests
{
    static async Task RunManagementBoundaryAsync()
    {
        const int gmPort = 24103, clientPort = 24104;
        const string server = "192.0.2.10", otherLocal = "198.51.100.10", remote = "192.0.2.55";
        int snapshotReads = 0;
        var addresses = new List<IPAddress> { IPAddress.Parse(otherLocal) };
        var boundary = GmWebServer.CreateRequestBoundary(gmPort, true, () => { snapshotReads++; return addresses; });
        addresses.Add(IPAddress.Parse(remote));
        foreach (var (path, method) in new[] { ("/api/accounts", "GET"), ("/api/debug", "POST"), ("/api/packets", "GET") })
        {
            foreach (string? peer in new[] { remote, (string?)null })
            {
                var request = ManagementRequest(path, method, peer, server, gmPort);
                request.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
                request.Request.Headers["Forwarded"] = "for=127.0.0.1;host=localhost";
                await BoundaryResult(boundary, request, 403, false, "真实远端或缺来源不能伪造本机管理来源：" + path);
            }
            foreach (string peer in new[] { "127.0.0.1", server, otherLocal, "::ffff:198.51.100.10" })
                await BoundaryResult(boundary, ManagementRequest(path, method, peer, server, gmPort), 200, true,
                    "回环、本机LAN、多网卡及映射来源仍可管理：" + peer + path);
            await BoundaryResult(boundary, ManagementRequest(path, method, server, server, clientPort), 403, false,
                "同机也不能借客户端网页端口访问管理：" + path);
            var wrongHostPort = ManagementRequest(path, method, server, server, gmPort);
            wrongHostPort.Request.Host = new HostString(server, clientPort);
            await BoundaryResult(boundary, wrongHostPort, 403, false, "管理Host必须匹配实际端口：" + path);
            var missingHostPort = ManagementRequest(path, method, server, server, gmPort);
            missingHostPort.Request.Host = new HostString(server);
            await BoundaryResult(boundary, missingHostPort, 403, false, "非80管理端口不能省略Host端口：" + path);
        }
        That(snapshotReads == 1, "共同中间件只装配一次网卡快照，后续列表变化不增加远端许可");
        var localhost = ManagementRequest("/api/accounts", "GET", "127.0.0.1", "127.0.0.1", gmPort);
        localhost.Request.Host = new HostString("localhost", gmPort);
        await BoundaryResult(boundary, localhost, 200, true, "真实回环来源保留localhost别名");
        localhost.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        await BoundaryResult(boundary, localhost, 403, false, "远端不能以localhost Host冒充本机");
        var wrongOrigin = ManagementRequest("/api/debug", "POST", server, server, gmPort);
        wrongOrigin.Request.Headers.Origin = "http://evil.invalid";
        await BoundaryResult(boundary, wrongOrigin, 403, false, "本机管理写入仍执行原同源约束");

        // GM 令牌门：未配置令牌时保持仅本机；配置后远端凭令牌访问 /gm 与 /api，无令牌 403。
        const string token = "test-token-0123456789";
        const string publicAddress = "203.0.113.7";
        var guarded = GmWebServer.CreateRequestBoundary(gmPort, true, gmToken: token);
        await BoundaryResult(guarded, ManagementRequest("/api/accounts", "GET", remote, publicAddress, gmPort), 403, false,
            "令牌模式下远端无令牌不能访问管理接口");
        var headerToken = ManagementRequest("/api/accounts", "GET", remote, publicAddress, gmPort);
        headerToken.Request.Headers["X-GM-Token"] = token;
        await BoundaryResult(guarded, headerToken, 200, true, "令牌模式下请求头令牌放行管理接口");
        var cookieToken = ManagementRequest("/api/accounts", "GET", remote, publicAddress, gmPort);
        cookieToken.Request.Headers.Cookie = "gm_token=" + token;
        await BoundaryResult(guarded, cookieToken, 403, false, "公网Cookie令牌通道已关闭，URL里的令牌不能落成Cookie继续用");
        var wrongToken = ManagementRequest("/api/accounts", "GET", remote, publicAddress, gmPort);
        wrongToken.Request.Headers["X-GM-Token"] = "wrong-token-0123456789";
        await BoundaryResult(guarded, wrongToken, 403, false, "令牌模式下错误令牌被拒绝");
        var wrongPort = ManagementRequest("/api/accounts", "GET", remote, publicAddress, gmPort);
        wrongPort.Request.Host = new HostString(publicAddress, clientPort);
        wrongPort.Request.Headers["X-GM-Token"] = token;
        await BoundaryResult(guarded, wrongPort, 403, false, "令牌模式下Host端口必须匹配真实端口");
        // 公网 ?k= 快速通道已关闭：只回登录页，不种 Cookie、不执行页面 handler。
        var queryToken = ManagementRequest("/gm/", "GET", remote, publicAddress, gmPort);
        queryToken.Request.QueryString = new QueryString("?k=" + token);
        queryToken.Response.StatusCode = 200;
        int queryCalls = 0;
        await guarded(queryToken, _ => { queryCalls++; return Task.CompletedTask; });
        That(queryToken.Response.StatusCode == StatusCodes.Status200OK && queryCalls == 0 &&
            !queryToken.Response.Headers.ContainsKey("Set-Cookie") &&
            queryToken.Response.ContentType!.StartsWith("text/html", StringComparison.Ordinal),
            "公网查询串令牌不再换Cookie，改为返回口令登录页");
        var badQuery = ManagementRequest("/gm/", "GET", remote, publicAddress, gmPort);
        badQuery.Request.QueryString = new QueryString("?k=wrong-token-0123456789");
        int badQueryCalls = 0;
        await guarded(badQuery, _ => { badQueryCalls++; return Task.CompletedTask; });
        That(badQuery.Response.StatusCode == StatusCodes.Status200OK && badQueryCalls == 0 &&
            !badQuery.Response.Headers.ContainsKey("Set-Cookie"), "错误查询串令牌同样只给登录页");
        var loginPageAsset = ManagementRequest("/gm/login.js", "GET", remote, publicAddress, gmPort);
        loginPageAsset.Request.Headers.Remove("X-GM-Request");
        loginPageAsset.Request.Headers.Remove("Origin");
        await BoundaryResult(guarded, loginPageAsset, 200, true, "登录页同源脚本在未登录时放行");

        // 管理员口令门：挑战-响应、一次性 nonce、失败计数锁定、会话 Cookie。
        string adminRoot = Path.Combine(Path.GetTempPath(), "gm-admin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(adminRoot);
        try
        {
            const string adminPassword = "Selftest-Admin-Pass-0123456789";
            var adminGate = GmAdminGate.Create(new ServerOptions { DataDirectory = adminRoot, GmAdminPassword = adminPassword }, _ => { });
            That(adminGate is not null, "管理员口令首次启动写入gm-admin.json");
            var withAdmin = GmWebServer.CreateRequestBoundary(gmPort, true, gmToken: token, adminGate: adminGate);
            var gateNow = DateTimeOffset.UtcNow;
            var challenge = adminGate!.Issue(gateNow);
            string proof = Convert.ToBase64String(HMACSHA256.HashData(
                Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(adminPassword), Convert.FromBase64String(challenge.Salt),
                    challenge.Iterations, HashAlgorithmName.SHA256, 32),
                Encoding.UTF8.GetBytes(challenge.Nonce)));
            var loginRequest = ManagementRequest("/gm/login", "POST", remote, publicAddress, gmPort);
            loginRequest.Request.Headers["X-GM-Request"] = "1";
            loginRequest.Request.Headers.ContentType = "application/json";
            loginRequest.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(new { user = "admin", nonce = challenge.Nonce, proof })));
            await BoundaryResult(withAdmin, loginRequest, 200, false, "正确口令的挑战-响应登录被接受");
            string sessionCookie = loginRequest.Response.Headers.SetCookie.ToString();
            That(sessionCookie.StartsWith("gm_session=", StringComparison.Ordinal) && sessionCookie.Contains("HttpOnly", StringComparison.Ordinal) &&
                sessionCookie.Contains("SameSite=Strict", StringComparison.Ordinal), "登录成功种随机会话Cookie（HttpOnly/SameSite）");
            var sessionGet = ManagementRequest("/gm/", "GET", remote, publicAddress, gmPort);
            sessionGet.Request.Headers.Cookie = sessionCookie.Split(';')[0];
            await BoundaryResult(withAdmin, sessionGet, 200, true, "会话Cookie可直接打开工作台，不再需要令牌");
            // 会话持久化：Cookie 落盘（只存 SHA256、0600）、重启后同 Cookie 继续可用、/gm/login 已登录直接 302、诊断位可区分掉线原因。
            string sessionPair = sessionCookie.Split(';')[0];
            string sessionToken = sessionPair.Substring("gm_session=".Length);
            string sessionsFile = Path.Combine(adminRoot, GmAdminGate.SessionsFileName);
            That(File.Exists(sessionsFile), "会话表落到 {data-dir}/gm-sessions.json");
            string sessionsText = File.ReadAllText(sessionsFile);
            That(!sessionsText.Contains(sessionToken, StringComparison.Ordinal) &&
                sessionsText.Contains(GmAdminGate.HashToken(sessionToken), StringComparison.Ordinal),
                "会话文件只存 SHA256(token)，没有 Cookie 明文");
            if (!OperatingSystem.IsWindows())
                That(File.GetUnixFileMode(sessionsFile) == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
                    "会话文件权限为 0600（仅属主可读写）");
            var restoredGate = GmAdminGate.Create(new ServerOptions { DataDirectory = adminRoot, GmAdminPassword = adminPassword }, _ => { });
            That(restoredGate is not null && restoredGate.TrySession(sessionToken, DateTimeOffset.UtcNow, out _),
                "服务端重启后同一 Cookie 仍然有效（会话从磁盘恢复）");
            var missingDiag = restoredGate!.Diagnose("", DateTimeOffset.UtcNow);
            var unknownDiag = restoredGate.Diagnose("not-a-real-token", DateTimeOffset.UtcNow);
            That(!missingDiag.HasCookie && unknownDiag is { HasCookie: true, Known: false } && !unknownDiag.IdleExpired,
                "诊断位可区分「没带 Cookie」与「带了不认识的 Cookie」，且都不是空闲过期");
            var sessionView = restoredGate.Describe(sessionToken, DateTimeOffset.UtcNow);
            That(sessionView is not null && sessionView.IdleLeftSeconds > 0 &&
                sessionView.TtlHours == GmAdminGate.DefaultSessionTtlHours &&
                sessionView.User == "admin",
                "会话自检返回剩余空闲秒数、168 小时绝对有效期与用户名");
            var loginWithSession = ManagementRequest("/gm/login", "GET", remote, publicAddress, gmPort);
            loginWithSession.Request.Headers.Cookie = sessionPair;
            loginWithSession.Request.QueryString = new QueryString("?next=%2Fgm%2F%23wardrobe");
            await BoundaryResult(withAdmin, loginWithSession, 302, false, "已登录访问 /gm/login 直接 302 回工作台");
            That(loginWithSession.Response.Headers.Location.ToString() == "/gm/#wardrobe",
                "302 的 Location 保留 ?next= 指向的页面");
            var replay = ManagementRequest("/gm/login", "POST", remote, publicAddress, gmPort);
            replay.Request.Headers["X-GM-Request"] = "1";
            replay.Request.Headers.ContentType = "application/json";
            replay.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(new { user = "admin", nonce = challenge.Nonce, proof })));
            await BoundaryResult(withAdmin, replay, 409, false, "nonce一次性，重放proof被拒绝（409 挑战失效）");
            for (int attempt = 0; attempt < 4; attempt++)
            {
                var failing = adminGate.Issue(gateNow.AddSeconds(attempt));
                var badProof = ManagementRequest("/gm/login", "POST", remote, publicAddress, gmPort);
                badProof.Request.Headers["X-GM-Request"] = "1";
                badProof.Request.Headers.ContentType = "application/json";
                badProof.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
                    JsonSerializer.Serialize(new { user = "admin", nonce = failing.Nonce, proof = "AAAA" })));
                await BoundaryResult(withAdmin, badProof, 401, false, "错误口令失败计数：" + attempt);
            }
            var lockedNonce = adminGate.Issue(gateNow.AddSeconds(10));
            string lockedProof = Convert.ToBase64String(HMACSHA256.HashData(
                Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(adminPassword), Convert.FromBase64String(lockedNonce.Salt),
                    lockedNonce.Iterations, HashAlgorithmName.SHA256, 32),
                Encoding.UTF8.GetBytes(lockedNonce.Nonce)));
            var lockedRequest = ManagementRequest("/gm/login", "POST", remote, publicAddress, gmPort);
            lockedRequest.Request.Headers["X-GM-Request"] = "1";
            lockedRequest.Request.Headers.ContentType = "application/json";
            lockedRequest.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(new { user = "admin", nonce = lockedNonce.Nonce, proof = lockedProof })));
            await BoundaryResult(withAdmin, lockedRequest, 429, false, "连续5次失败后锁定期内正确口令也进不去");
            var noRequestHeader = ManagementRequest("/gm/login", "POST", remote, publicAddress, gmPort);
            noRequestHeader.Request.Headers.Remove("X-GM-Request");
            await BoundaryResult(withAdmin, noRequestHeader, 403, false, "登录接口仍要求X-GM-Request写头");
        }
        finally { Directory.Delete(adminRoot, recursive: true); }
        var writeWithoutHeader = ManagementRequest("/api/debug", "POST", remote, publicAddress, gmPort);
        writeWithoutHeader.Request.Headers["X-GM-Token"] = token;
        writeWithoutHeader.Request.Headers.Remove("X-GM-Request");
        await BoundaryResult(guarded, writeWithoutHeader, 403, false, "令牌模式仍需X-GM-Request写头");
        var writeBadOrigin = ManagementRequest("/api/debug", "POST", remote, publicAddress, gmPort);
        writeBadOrigin.Request.Headers["X-GM-Token"] = token;
        writeBadOrigin.Request.Headers.Origin = "http://evil.invalid";
        await BoundaryResult(guarded, writeBadOrigin, 403, false, "令牌模式仍执行同源Origin");
        var tokenClientPage = ManagementRequest("/client/includeImg.htm", "GET", remote, publicAddress, clientPort);
        tokenClientPage.Request.Headers.Remove("X-GM-Request");
        await BoundaryResult(guarded, tokenClientPage, 200, true, "令牌模式不拦截公开客户端页面");
        await BoundaryResult(guarded, ManagementRequest("/api/accounts", "GET", "127.0.0.1", "127.0.0.1", gmPort), 200, true,
            "令牌模式下本机来源仍免令牌");

        foreach (var (path, method) in new[] {
            ("/client/includeImg.htm", "GET"), (GmWebServer.GeometryVersionRoute, "GET"),
            (GmWebServer.GeometryBatchRoute, "POST"), (GmWebServer.RechargeRoot, "GET"),
            (GmWebServer.RechargeRoot + "api/recharge", "POST"), ("/favicon.ico", "GET") })
        {
            var request = ManagementRequest(path, method, remote, server, clientPort);
            request.Request.Headers.Remove("X-GM-Request");
            if (path.StartsWith(GmWebServer.RechargeRoot, StringComparison.Ordinal)) request.Request.Headers["X-Recharge-Request"] = "1";
            await BoundaryResult(boundary, request, 200, true, "远端公开路由继续到达原handler：" + path);
        }
        var missingRechargeHeader = ManagementRequest(GmWebServer.RechargeRoot + "api/recharge", "POST", remote, server, clientPort);
        await BoundaryResult(boundary, missingRechargeHeader, 403, false, "公开充值仍需原充值请求头");

        var failures = new List<string>();
        int failedReads = 0;
        var restricted = GmWebServer.CreateRequestBoundary(gmPort, true,
            () => { failedReads++; throw new NetworkInformationException(); }, failures.Add);
        await BoundaryResult(restricted, ManagementRequest("/api/accounts", "GET", otherLocal, server, gmPort), 403, false,
            "快照失败不能放宽到未确认的多网卡或私网来源");
        await BoundaryResult(restricted, ManagementRequest("/api/accounts", "GET", server, server, gmPort), 200, true,
            "快照失败仍支持同机直接通过实际LAN端点访问");
        await BoundaryResult(restricted, ManagementRequest("/api/accounts", "GET", "127.0.0.1", server, gmPort), 200, true,
            "快照失败仍支持回环管理");
        That(failedReads == 1 && failures.Count == 1 && failures[0].Contains("gm_local_addresses_failed", StringComparison.Ordinal),
            "网卡快照失败只尝试一次并给出可定位诊断");

        var disabled = GmWebServer.CreateRequestBoundary(0, true,
            () => throw new InvalidOperationException("GM关闭不能读取管理网卡快照"));
        foreach (string path in new[] { "/api/status", "/api/packets", "/api/packets/sessions", "/api/packets/status" })
            await BoundaryResult(disabled, ManagementRequest(path, "GET", server, server, clientPort), 404, false,
                "关闭管理后共同边界也不执行管理或包handler：" + path);
        await ManagementBoundaryHostsAsync();
    }

    static DefaultHttpContext ManagementRequest(string path, string method, string? peer, string server, int port)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = peer is null ? null : IPAddress.Parse(peer);
        context.Connection.LocalIpAddress = IPAddress.Parse(server);
        context.Connection.LocalPort = port;
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Host = new HostString(server, port);
        context.Request.Headers["X-GM-Request"] = "1";
        context.Request.Headers.Origin = "http://" + context.Request.Host.Value;
        return context;
    }

    static async Task BoundaryResult(Func<HttpContext, RequestDelegate, Task> boundary, DefaultHttpContext context,
        int expectedStatus, bool expectedHandler, string description)
    {
        int handlerCalls = 0;
        context.Response.StatusCode = 200;
        // 直接执行产品Map注册的同一中间件委托；拒绝必须发生在任何读、写或包查询handler之前。
        await boundary(context, _ => { handlerCalls++; return Task.CompletedTask; });
        That(context.Response.StatusCode == expectedStatus && handlerCalls == (expectedHandler ? 1 : 0), description);
    }

    static async Task ManagementBoundaryHostsAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "gm-boundary-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var hosts = new List<Task>();
        var signatures = new Dictionary<string, byte[]> { ["map/boundary.map"] = new byte[32] };
        var snapshot = new MapGeometryHttpSnapshot(signatures);
        try
        {
            // 分端口、共端口和GM关闭均使用真实隔离Kestrel，capture始终非空。
            foreach (int mode in new[] { 1, 2, 0 })
            {
                int clientPort = FreeWebPort();
                int gmPort = mode == 0 ? 0 : mode == 2 ? clientPort : FreeWebPort();
                for (int attempt = 0; mode == 1 && gmPort == clientPort && attempt < 10; attempt++) gmPort = FreeWebPort();
                That(mode != 1 || gmPort != clientPort, "隔离分端口夹具取得不同端口");
                var data = new FakeData(Path.Combine(root, "audit-" + mode + ".jsonl"));
                using var capture = new Network.PacketCapture(null, retainRecent: true);
                using var stop = new CancellationTokenSource();
                var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var host = GmWebServer.RunWithRechargeAsync(gmPort, clientPort, data, stop.Token, capture,
                    new ServerOptions { ListenAddress = "127.0.0.2", GmWebPort = 1 }, started: ready.SetResult,
                    geometry: path => signatures.GetValueOrDefault(path), geometrySnapshot: snapshot);
                hosts.Add(host);
                try
                {
                    await AwaitWebStart(host, ready.Task);
                    That(await ready.Task, "管理边界夹具公开HTTP绑定成功");
                    using var client = WebClient("127.0.0.2", clientPort);
                    foreach (string path in new[] { "/client/includeImg.htm", GmWebServer.RechargeRoot,
                        "/client/displaycompat-world?map=map/boundary.map", GmWebServer.GeometryVersionRoute })
                    {
                        using var response = await client.GetAsync(path);
                        That(response.StatusCode == HttpStatusCode.OK, "管理开关和端口拆分不破坏公开页面或几何：" + mode + path);
                    }
                    using (var body = new ByteArrayContent(GeometryBoundaryRequest(snapshot)))
                    {
                        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                        using var response = await client.PostAsync(GmWebServer.GeometryBatchRoute, body);
                        That(response.StatusCode == HttpStatusCode.OK && (await response.Content.ReadAsByteArrayAsync()).AsSpan(0, 4).SequenceEqual("DGS1"u8),
                            "公开几何批量POST保留原只读例外，无须GM请求头");
                    }
                    int blockedStatus = mode == 0 ? 404 : mode == 1 ? 403 : 200;
                    foreach (string path in new[] { "/api/accounts", "/api/packets", "/api/packets/sessions", "/api/packets/status" })
                    {
                        using var response = await client.GetAsync(path);
                        That((int)response.StatusCode == blockedStatus, "真实客户端端口管理/抓包边界：" + mode + path);
                    }
                    if (mode != 2)
                    {
                        int before = data.Commands.Count;
                        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/debug")
                        { Content = JsonContent.Create(new { key = "pc-room", value = "on", confirm = true }) };
                        request.Headers.Add("X-GM-Request", "1");
                        using var response = await client.SendAsync(request);
                        That((int)response.StatusCode == blockedStatus && data.Commands.Count == before &&
                            !File.Exists(Path.Combine(root, "audit-" + mode + ".jsonl")),
                            "真实公开端口拒绝管理写入，命令和审计均无变化");
                    }
                    if (gmPort != 0)
                    {
                        using var gm = WebClient("127.0.0.2", gmPort);
                        using var read = await gm.GetAsync("/api/accounts");
                        That(read.StatusCode == HttpStatusCode.OK, "真实GM端口按RunCore实际参数开放，不使用options或状态返回猜端口");
                        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/debug")
                        { Content = JsonContent.Create(new { key = "pc-room", value = "on", confirm = true }) };
                        request.Headers.Add("X-GM-Request", "1");
                        using var written = await gm.SendAsync(request);
                        That(written.StatusCode == HttpStatusCode.OK && data.Commands.Contains("pc-room on"), "合法本机管理写入仍到达原命令与审计链");
                    }
                }
                finally { stop.Cancel(); await host.WaitAsync(TimeSpan.FromSeconds(10)); }
            }
        }
        finally
        {
            // 停机未结束时保留本轮资料，不能删除仍可能被在途handler使用的目录。
            if (hosts.All(host => host.IsCompleted)) Directory.Delete(root, recursive: true);
        }
    }

    static byte[] GeometryBoundaryRequest(MapGeometryHttpSnapshot snapshot)
    {
        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body, Encoding.UTF8, leaveOpen: true);
        writer.Write("DGB1"u8);
        writer.Write(snapshot.Version);
        writer.Write((ushort)1);
        byte[] path = Encoding.UTF8.GetBytes("map/boundary.map");
        writer.Write((ushort)path.Length);
        writer.Write(path);
        return body.ToArray();
    }
}
