using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    // 与真实路由共用此委托；网卡快照只在装配时读取，不在请求中枚举或解析域名。
    // 管理面（/gm 页面 + /api 接口）的访问规则：
    //   · 本机来源（loopback / 本机网卡）免认证，保持运维直连的原有行为；
    //   · 公网页面访问必须先过口令登录（挑战-响应），登录成功发 gm_session Cookie；
    //   · 公网接口访问只认 X-GM-Token 头（登录器用）或 gm_session（工作台页面用）；
    //   · 注册令牌仍只放行 /api/accounts 读列表、register、password 三条，其余一律 403；
    //   · 公网不再接受 ?k= 查询串与 gm_token Cookie（URL 会进历史/代理日志/截图，属于可被解出的泄露面）。
    internal static Func<HttpContext, RequestDelegate, Task> CreateRequestBoundary(int managementPort, bool clientPages,
        Func<IEnumerable<IPAddress>>? localAddresses = null, Action<string>? reportSnapshotFailure = null,
        string? gmToken = null, string? registerToken = null, GmAdminGate? adminGate = null, GmTlsInfo? tls = null,
        bool compatRegister = false)
    {
        var local = new HashSet<IPAddress>();
        if (managementPort != 0)
        {
            try
            {
                local = (localAddresses?.Invoke() ?? NetworkInterface.GetAllNetworkInterfaces()
                    .SelectMany(network => network.GetIPProperties().UnicastAddresses).Select(item => item.Address))
                    .Select(NormalizeAddress).Where(address => (address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                        && !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any)).ToHashSet();
            }
            catch (Exception error) when (error is NetworkInformationException or SocketException or PlatformNotSupportedException or UnauthorizedAccessException)
            {
                (reportSnapshotFailure ?? Console.Error.WriteLine)("[WARN] [gm_local_addresses_failed] Local interface snapshot unavailable; "
                    + "only loopback and the actual local endpoint remain allowed. " + error.GetType().Name + ": " + error.Message);
            }
        }
        bool tokenGate = !string.IsNullOrEmpty(gmToken);
        bool registerGate = !string.IsNullOrEmpty(registerToken);
        bool managementGate = tokenGate || registerGate || adminGate is not null;
        return async (context, next) =>
        {
            string host = context.Request.Host.Host;
            var peer = context.Connection.RemoteIpAddress is { } remote ? NormalizeAddress(remote) : null;
            var listener = context.Connection.LocalIpAddress is { } endpoint ? NormalizeAddress(endpoint) : null;
            bool loopback = peer is not null && IPAddress.IsLoopback(peer);
            bool localhost = loopback && string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);
            bool listenerHost = IPAddress.TryParse(host, out var address) && NormalizeAddress(address).Equals(listener);
            // 公网客户端的 Host 是公网 IP 或域名（NAT 部署时与网卡地址不同），管理面只要求 Host 端口等于真实监听端口。
            bool tokenHost = managementGate && (context.Request.Host.Port ?? 80) == context.Connection.LocalPort;
            if (!localhost && !listenerHost && !tokenHost)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            bool recharge = context.Request.Path.StartsWithSegments(RechargeRoot.TrimEnd('/'), StringComparison.Ordinal);
            bool clientPath = clientPages && (context.Request.Path.StartsWithSegments("/client", StringComparison.Ordinal) ||
                recharge || context.Request.Path == "/favicon.ico");
            bool loginPath = IsLoginPath(context.Request.Path);
            // 通用安全头：管理面禁止被嵌入、禁止带 Referer 外泄、禁止内容嗅探。
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["Content-Security-Policy"] = clientPath
                ? "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'"
                : loginPath || IsLoginAsset(context.Request.Path)
                    ? LoginPagePolicy
                    : "default-src 'self'; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            // 管理面走 TLS 时只允许 HTTPS 访问：HSTS 让浏览器把后续请求钉在 HTTPS 上（明文端口根本不监听）。
            if (context.Request.IsHttps)
                context.Response.Headers["Strict-Transport-Security"] = "max-age=31536000";
            if (clientPath)
            {
                // 公开客户端页面/充值仍执行原写头与同源约束（几何批量只读 POST 例外）。
                if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
                {
                    string? clientOrigin = context.Request.Headers.Origin;
                    bool geometryQuery = HttpMethods.IsPost(context.Request.Method) && context.Request.Path == GeometryBatchRoute;
                    if ((!geometryQuery && context.Request.Headers[recharge ? "X-Recharge-Request" : "X-GM-Request"] != "1") ||
                        clientOrigin is not null && clientOrigin != ExpectedOrigin(context))
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                }
                await next(context);
                return;
            }
            if (managementPort == 0)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (context.Connection.LocalPort != managementPort ||
                (context.Request.Host.Port ?? 80) != context.Connection.LocalPort)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            string path = context.Request.Path.Value ?? "/";
            bool gmPath = context.Request.Path.StartsWithSegments("/gm", StringComparison.Ordinal);
            bool apiPath = context.Request.Path.StartsWithSegments("/api", StringComparison.Ordinal);
            bool sameMachine = peer is not null && listener is not null && (loopback || peer.Equals(listener) || local.Contains(peer));
            // 登录器公开接口（公告/清单/更新文件）：不需要令牌、不限于本机；只允许读，白名单与限流在端点内做。
            if (context.Request.Path.StartsWithSegments("/launcher", StringComparison.Ordinal))
            {
                if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
                {
                    context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                    return;
                }
                await next(context);
                return;
            }
            // 证书固定信息的公开读取点：登录器必须在登录前就能拿到 certSha256（/api/status 需要会话），
            // 所以这条只回证书身份（scheme/sha256/到期/签发者），不含任何账号或服务端状态，不需要令牌。
            if (string.Equals(path, "/api/tls", StringComparison.Ordinal))
            {
                if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
                {
                    context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                    return;
                }
                await WriteJson(context, StatusCodes.Status200OK, TlsJson(tls, compatRegister));
                return;
            }
            // 第三方登录器兼容注册：老登录器带不了任何令牌与 X-GM-Request，所以在令牌闸门之前放行
            // POST /api/register。关闭时回 404（这条路不存在），开启后仍只认 HTTPS；配额与审计在端点里。
            if (string.Equals(path, GmCompatRegister.Route, StringComparison.Ordinal))
            {
                if (!compatRegister || !context.Request.IsHttps)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                if (!HttpMethods.IsPost(context.Request.Method))
                {
                    context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                    return;
                }
                await next(context);
                return;
            }
            if (!sameMachine && !managementGate)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (!sameMachine && !(gmPath || apiPath))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var now = DateTimeOffset.UtcNow;
            string device = DeviceId(context);
            string clientIp = peer?.ToString() ?? "unknown";
            // 登录端点：GET 发挑战（nonce/salt/迭代数），POST 用挑战响应证明口令（口令明文不进网络、不落日志）。
            if (loginPath)
            {
                if (adminGate is null)
                {
                    await WriteJson(context, StatusCodes.Status503ServiceUnavailable, "{\"error\":\"管理员口令未配置\"}");
                    return;
                }
                if (HttpMethods.IsGet(context.Request.Method))
                {
                    // 已登录用户访问 /gm/login（书签、浏览器恢复标签）：直接送回工作台，避免"以为又掉线了"。
                    if (adminGate.TrySession(context.Request.Cookies[SessionCookie], now, out _))
                    {
                        context.Response.StatusCode = StatusCodes.Status302Found;
                        context.Response.Headers.Location = LoginRedirectTarget(context.Request);
                        context.Response.Headers["Cache-Control"] = "no-store";
                        return;
                    }
                    var (nonce, salt, iterations) = adminGate.Issue(now);
                    // tls 与 nonce/salt 平级：登录前、未认证即可读到，供登录器做证书固定。
                    await WriteJson(context, StatusCodes.Status200OK,
                        "{\"nonce\":\"" + nonce + "\",\"salt\":\"" + salt + "\",\"iterations\":" + iterations
                        + ",\"tls\":" + TlsJson(tls, compatRegister) + "}");
                    return;
                }
                if (!HttpMethods.IsPost(context.Request.Method))
                {
                    context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                    return;
                }
                // 挑战响应由同源脚本 fetch 发起：要求 X-GM-Request 头，普通表单跨站提交无法伪造。
                if (context.Request.Headers["X-GM-Request"] != "1")
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                if (context.Request.ContentLength is > 4096)
                {
                    context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    return;
                }
                string body;
                using (var reader = new StreamReader(context.Request.Body, Encoding.UTF8))
                    body = await reader.ReadToEndAsync(context.RequestAborted);
                string user = "";
                string nonceValue = "";
                string proof = "";
                bool remember = true;
                try
                {
                    using var document = JsonDocument.Parse(body);
                    var root = document.RootElement;
                    if (root.TryGetProperty("user", out var userElement)) user = userElement.GetString() ?? "";
                    if (root.TryGetProperty("nonce", out var nonceElement)) nonceValue = nonceElement.GetString() ?? "";
                    if (root.TryGetProperty("proof", out var proofElement)) proof = proofElement.GetString() ?? "";
                    // 登录页「记住我」：勾选（缺省）= 空闲 12h/绝对 7d；不勾 = 空闲 2h/绝对 24h。
                    if (root.TryGetProperty("remember", out var rememberElement))
                        remember = rememberElement.ValueKind switch
                        {
                            JsonValueKind.True => true,
                            JsonValueKind.False => false,
                            JsonValueKind.String => rememberElement.GetString() is not ("0" or "false" or "no" or "off"),
                            JsonValueKind.Number => rememberElement.TryGetInt32(out int numeric) && numeric != 0,
                            _ => true
                        };
                }
                catch (JsonException)
                {
                    await WriteJson(context, StatusCodes.Status400BadRequest, "{\"error\":\"请求格式错误\"}");
                    return;
                }
                var result = adminGate.Authenticate(user, nonceValue, proof, clientIp, device, now, remember);
                if (result.Locked)
                {
                    int retry = (int)Math.Ceiling(result.RetryAfter.TotalSeconds);
                    context.Response.Headers["Retry-After"] = retry.ToString(CultureInfo.InvariantCulture);
                    Console.Error.WriteLine("[WARN] [gm_login_locked] ip=" + GmAdminGate.Mask(clientIp) + " device=" + device);
                    await WriteJson(context, StatusCodes.Status429TooManyRequests,
                        "{\"ok\":false,\"error\":\"" + result.Error + "\",\"retry_after\":" + retry.ToString(CultureInfo.InvariantCulture) + "}");
                    return;
                }
                if (result.Stale)
                {
                    Console.Error.WriteLine("[INFO] [gm_login_stale_nonce] ip=" + GmAdminGate.Mask(clientIp) + " device=" + device);
                    await WriteJson(context, StatusCodes.Status409Conflict,
                        "{\"ok\":false,\"error\":\"" + result.Error + "\",\"data\":{\"reason\":\"nonce\"}}");
                    return;
                }
                if (!result.Ok)
                {
                    // 固定文案 + 随机延迟：不区分“账号不存在/口令错误”，也拖慢离线爆破节奏。
                    await Task.Delay(Random.Shared.Next(300, 801), context.RequestAborted);
                    Console.Error.WriteLine("[INFO] [gm_login_failed] ip=" + GmAdminGate.Mask(clientIp) + " device=" + device);
                    await WriteJson(context, StatusCodes.Status401Unauthorized, "{\"ok\":false,\"error\":\"用户名或密码错误\"}");
                    return;
                }
                context.Response.Headers.SetCookie = SessionCookie + "=" + result.Token +
                    "; HttpOnly; SameSite=Strict; Path=/; Max-Age=" + result.MaxAgeSeconds.ToString(CultureInfo.InvariantCulture) + SecureFlag(context);
                Console.Error.WriteLine("[INFO] [gm_login_ok] user=" + adminGate.User + " remember=" + remember
                    + " max_age=" + result.MaxAgeSeconds + " ip=" + GmAdminGate.Mask(clientIp));
                await WriteJson(context, StatusCodes.Status200OK, "{\"ok\":true,\"user\":\"" + adminGate.User + "\"}");
                return;
            }
            // 登出：只作用于会话，令牌方式无需登出。
            if (IsLogoutPath(context.Request.Path))
            {
                if (!sameMachine && context.Request.Headers["X-GM-Request"] != "1")
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                adminGate?.Drop(context.Request.Cookies[SessionCookie]);
                context.Response.Headers.SetCookie = SessionCookie + "=; HttpOnly; SameSite=Strict; Path=/; Max-Age=0" + SecureFlag(context);
                await WriteJson(context, StatusCodes.Status200OK, "{\"ok\":true}");
                return;
            }
            string scope = "";
            string sessionUser = "";
            GmAdminGate.GmSessionDiagnostics sessionDiag = GmAdminGate.GmSessionDiagnostics.None;
            if (sameMachine)
            {
                scope = GmScopeFull;
            }
            else
            {
                if (tokenGate && TokenMatches(gmToken!, context.Request.Headers["X-GM-Token"].ToString()))
                {
                    scope = GmScopeFull;
                }
                else if (adminGate is not null && adminGate.TrySession(context.Request.Cookies[SessionCookie], now, out sessionUser))
                {
                    scope = GmScopeFull;
                }
                else if (registerGate && RegisterApiAllowed(context) &&
                         TokenMatches(registerToken!, PresentedToken(context)))
                {
                    scope = GmScopeRegister;
                }
                if (scope.Length == 0 && adminGate is not null)
                {
                    // 只写服务端日志、不回给客户端：区分「浏览器没带 Cookie」与「会话过期」，便于用户报"又掉了"时定位。
                    sessionDiag = adminGate.Diagnose(context.Request.Cookies[SessionCookie], now);
                    Console.Error.WriteLine("[INFO] [gm_session_missing] path=" + context.Request.Path
                        + " hasCookie=" + sessionDiag.HasCookie.ToString().ToLowerInvariant()
                        + " cookieLen=" + sessionDiag.CookieLength.ToString(CultureInfo.InvariantCulture)
                        + " knownSession=" + sessionDiag.Known.ToString().ToLowerInvariant()
                        + " idleExpired=" + sessionDiag.IdleExpired.ToString().ToLowerInvariant()
                        + " ttlExpired=" + sessionDiag.TtlExpired.ToString().ToLowerInvariant());
                }
            }
            if (scope.Length == 0)
            {
                // 登录页自身依赖的同源静态资源（login.css / login.js）必须放行，否则页面无法渲染。
                if (IsLoginAsset(context.Request.Path) && HttpMethods.IsGet(context.Request.Method))
                {
                    await next(context);
                    return;
                }
                if (gmPath && HttpMethods.IsGet(context.Request.Method) && IsGmEntryPath(context.Request.Path))
                {
                    await WriteLoginPage(context);
                    return;
                }
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            // 页面（/gm 下的文档）只认会话：令牌（X-GM-Token 或残留的 ?k=）只能驱动 /api，
            // 否则拿到令牌的人会看到"已登录"的工作台，与"对外网必须登录验证"的口径冲突。
            bool pagePath = gmPath && !apiPath;
            if (pagePath && HttpMethods.IsGet(context.Request.Method) && !sameMachine && sessionUser.Length == 0)
            {
                if (IsGmEntryPath(context.Request.Path))
                {
                    await WriteLoginPage(context);
                    return;
                }
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            context.Items[GmScopeItem] = scope;
            if (sessionUser.Length > 0) context.Items[GmUserItem] = sessionUser;
            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            {
                // 保留充值票据和几何只读POST的原合同；管理来源不能由这些请求头替代证明。
                string? origin = context.Request.Headers.Origin;
                bool geometryQuery = clientPages && HttpMethods.IsPost(context.Request.Method) && context.Request.Path == GeometryBatchRoute;
                if ((!geometryQuery && context.Request.Headers[recharge ? "X-Recharge-Request" : "X-GM-Request"] != "1") ||
                    origin is not null && origin != ExpectedOrigin(context))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
            await next(context);
        };
    }

    const string SessionCookie = "gm_session";

    // 已登录时访问 /gm/login 回哪：有 ?next=（同源 GM 路径）就回那，否则回工作台根。
    static string LoginRedirectTarget(HttpRequest request)
    {
        string? next = request.Query["next"].ToString();
        if (!string.IsNullOrEmpty(next) && next.StartsWith("/gm", StringComparison.Ordinal) &&
            !next.StartsWith("//", StringComparison.Ordinal) && next.IndexOf('\\') < 0)
            return next;
        return "/gm/";
    }

    static async Task WriteLoginPage(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(GmLoginPage(), context.RequestAborted);
    }

    static Task WriteJson(HttpContext context, int status, string json)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        return context.Response.WriteAsync(json, context.RequestAborted);
    }

    // tls 块与 /api/status 的 4 个字段同源；交给 JsonSerializer 拼，避免手工转义出错。
    // leafSha256 是 certSha256 的别名：登录器侧两种写法都有人用，值相同，避免为名字对不上再改一次契约。
    // compatRegister 是公开开关状态（老登录器据此决定是否显示"注册"按钮），不含任何账号或服务端状态。
    static string TlsJson(GmTlsInfo? info, bool compatRegister)
    {
        var value = info ?? new GmTlsInfo(false, "http", null, null, null);
        return JsonSerializer.Serialize(new
        {
            scheme = value.Scheme,
            certSha256 = value.CertSha256,
            leafSha256 = value.CertSha256,
            certNotAfter = value.CertNotAfter,
            issuer = value.Issuer,
            compatRegister
        });
    }

    // 期望的同源 Origin：跟随实际监听方案（HTTP 或 HTTPS），不再写死 http://。
    // 非 Kestrel 上下文（单元测试的 DefaultHttpContext）没有 Scheme，按 http 归一。
    static string ExpectedOrigin(HttpContext context) =>
        (context.Request.Scheme.Length > 0 ? context.Request.Scheme : "http") + "://" + context.Request.Host.Value;

    // 会话 Cookie 只在 TLS 通道带 Secure（明文端口不存在，本机回环运维仍可能用 http 自查）。
    static string SecureFlag(HttpContext context) => context.Request.IsHttps ? "; Secure" : "";

    // 常量时间比较：先各自 SHA-256 成定长摘要，避免按字节时序泄露令牌。
    static bool TokenMatches(string expected, string? presented) =>
        !string.IsNullOrEmpty(presented) && CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)), SHA256.HashData(Encoding.UTF8.GetBytes(presented)));

    // 远端身份标记：路由层据此显示“当前身份：管理员/仅注册”，也便于排查是谁在访问。
    internal const string GmScopeItem = "s5a9.gm.scope";
    internal const string GmUserItem = "s5a9.gm.user";
    internal const string GmScopeFull = "full";
    internal const string GmScopeRegister = "register";
    internal const string GmLoginPath = "/gm/login";
    internal const string GmLogoutPath = "/gm/logout";
    // 登录页策略：脚本/样式只允许同源文件（不内联、不 eval），页面自身不允许被嵌入或做表单外发。
    const string LoginPagePolicy = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

    // 挑战接口有两个入口：/gm/login（既有）与 /gm/login/challenge（前端约定的显式名字）。
    static bool IsLoginPath(PathString path) => path == GmLoginPath || path == GmLoginPath + "/" ||
        path == GmLoginPath + "/challenge";

    static bool IsLogoutPath(PathString path) => path == GmLogoutPath || path == GmLogoutPath + "/";

    // 登录页所需的两份同源静态资源（未认证也必须可取，否则登录页空白）。
    static bool IsLoginAsset(PathString path) =>
        path == "/gm/login.css" || path == "/gm/login.js" || path == "/gm/login.html";

    // 请求携带的令牌（只认 X-GM-Token 头）；查询串 k 与 gm_token Cookie 已停用。
    static string? PresentedToken(HttpContext context)
    {
        string header = context.Request.Headers["X-GM-Token"].ToString();
        return header.Length > 0 ? header : null;
    }

    // 设备标识：登录器自报 X-Device-Mac（16 hex）。取值不保密，只是分配注册额度的键；
    // 缺失或格式非法时归一到空串，注册限速退回纯 IP 桶（等价老行为）。
    internal static string DeviceId(HttpContext context)
    {
        string value = context.Request.Headers["X-Device-Mac"].ToString().Trim().ToLowerInvariant();
        if (value.Length != 16) return "";
        foreach (char character in value)
        {
            if (character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) return "";
        }
        return value;
    }

    // 注册令牌只允许这三条：读账号列表（取 revision）、注册、改密。按精确路径匹配，
    // 避免 /api/accounts/{acc}/support 这类带账号的子路径搭车。
    static bool RegisterApiAllowed(HttpContext context)
    {
        string path = (context.Request.Path.Value ?? "").TrimEnd('/');
        if (path.Length == 0) path = "/";
        if (HttpMethods.IsGet(context.Request.Method))
            return string.Equals(path, "/api/accounts", StringComparison.Ordinal);
        if (HttpMethods.IsPost(context.Request.Method))
            return string.Equals(path, "/api/accounts/register", StringComparison.Ordinal) ||
                string.Equals(path, "/api/accounts/password", StringComparison.Ordinal);
        return false;
    }

    static bool IsGmEntryPath(PathString path) =>
        path == "/gm" || path == "/gm/" || path == "/gm/index.html";

    // 本次请求是否用注册令牌通过闸门（全权令牌 / 会话 / 本机免令牌都不是），供接口做收敛与限速判定。
    internal static bool IsRegisterScope(HttpContext context) =>
        context.Items[GmScopeItem] as string == GmScopeRegister;

    // 管理员范围：全权令牌或管理员会话。注册令牌（每份登录器都带）不得读写注册策略。
    internal static bool IsFullScope(HttpContext context) =>
        context.Items[GmScopeItem] as string == GmScopeFull;

    private static IPAddress NormalizeAddress(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
