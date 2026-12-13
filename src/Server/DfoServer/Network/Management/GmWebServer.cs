using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DfoServer.Network.Management;

internal sealed record GmWebStatus(int Pid, DateTimeOffset StartedAt, int ChannelPort, int GamePort, int GmPort, int GmWebPort,
    string PvfPath, string DataDirectory, int Online, int RegisterLimit = 0, int RegisterWindowHours = 24,
    string? LauncherVersion = null, string Scheme = "http", bool Tls = false, string? CertSha256 = null,
    string? CertNotAfter = null);
// 管理端口的 TLS 公开信息：只含证书身份，不含任何私钥/账号/会话内容，登录器在登录前就能取到并做证书固定。
internal sealed record GmTlsInfo(bool Tls, string Scheme, string? CertSha256, string? CertNotAfter, string? Issuer);
internal sealed record GmWebAccount(string Account, bool Disabled, long Revision, int Characters);
internal sealed record GmWebCharacter(int Id, int Slot, string Name, int Job, int GrowType, int Level, long Gold, long Revision);
// 时装条目：Slot 与前端 wardrobeSlotDefs 同口径（0 帽子 … 9 光环、10 武器装扮、12 武器、-1 未识别）；
// Name 为空表示 PVF 里只有占位符（如 name_42700），界面按「物品 #编号」显示。
internal sealed record GmAvatarItem(int Id, string Name, string Tag, int Slot, int Rarity);

// GM 站点读取服务进程内数据的窄接口；由 ServerRuntime 用同一份已加载资源与存档实现。
internal interface IGmWebData
{
    GmWebStatus Status();
    OnlineCharacterView[] Online();
    GmWebAccount[] Accounts();
    GmWebCharacter[]? Characters(string account);
    // 经服务进程内的开发 GM 执行器运行一行命令（与 --gm-port 同一入口，在线角色走原 owner 的在线提交路径）。
    string Command(string line);
    object ManageAccount(string operation, string account, string? password, string? oldPassword, long revision, bool? disabled, bool requireOldPassword) =>
        throw new InvalidOperationException("此服务未开放账号管理接口");
    // 只读的旧口令校验：供改密接口在写库前先挡掉错口令（不写库、不动 revision）。
    bool VerifyAccountPassword(string account, string? password) =>
        throw new InvalidOperationException("此服务未开放账号密码校验");
    object DeleteAccount(string account, bool force) => throw new InvalidOperationException("此服务未开放账号删除接口");
    object ReadCharacterProgress(string account, string name) => throw new InvalidOperationException("此服务未开放荣誉与决斗管理");
    object ManageCharacterProgress(string account, string name, string operation, int characterId, long revision,
        long? pvpRevision, int level, int? rating, int? powerTitle) => throw new InvalidOperationException("此服务未开放荣誉与决斗管理");
    object ReadCharacterAppearance(string account, string name) => throw new InvalidOperationException("此服务未开放外观管理");
    object ManageCharacterAppearance(Infrastructure.GmAppearanceChange change) => throw new InvalidOperationException("此服务未开放外观管理");
    object ReadCharacterSocial(string account, string name) => throw new InvalidOperationException("此服务未开放公会与婚姻管理");
    object ManageCharacterSocial(Infrastructure.GmSocialChange change) => throw new InvalidOperationException("此服务未开放公会与婚姻管理");
    object ReadRuntimeConfiguration(string name) => throw new InvalidOperationException("此服务未开放运行配置接口");
    object SaveRuntimeConfiguration(string name, long expectedRevision, JsonElement configuration) => throw new InvalidOperationException("此服务未开放运行配置接口");
    // 让在线角色回到选角界面（小退）；没有在线会话或角色不匹配返回 false。
    Task<bool> ForceReturnAsync(string account, string? name);
    // 断开该账号的在线连接（与重复登录顶号同一断线回调）；没有在线会话返回 false。
    bool Disconnect(string account) => false;
    // 金币邮件：走 MailboxService.Deliver，在线与离线都不需要小退。返回 "OK {json}" 或 "ERR 原因"。
    string DeliverGoldMail(string account, string name, uint gold, string text);
    // 邮件投递后提醒在线角色“新邮件”（只对正在游戏的该角色生效）。
    void NotifyMailArrived(string account, string name);
    // 物品图标（PNG，找不到客户端 ImagePacks2 或该物品无图标时为 null）与脚本预览（PVF 原始脚本字段）。
    byte[]? ItemIcon(int id) => null;
    object? ItemPreview(int id) => null;
    // 物品的装备部位 tag：[equipment type]/[stackable type] 的小写裸词（coat avatar / face avatar / aurora avatar …）。
    // 试穿前的槽位校验只用它，读不到或未装配时返回空串（空串不拦任何试穿）。
    string EquipmentTag(int itemId) => "";
    // 时装条目（编号 → 真名 / 部位 tag / 槽位 / 稀有度）：GM 试衣间「已拥有时装」区块用它，
    // 因为 management-appearance 只回编号，已拥有编号又大多落在各槽位候选的第一页之外。
    IReadOnlyList<GmAvatarItem> AvatarItems(IReadOnlyList<int> ids) => [];

    /// <summary>物品自身原始脚本文本（不合并父脚本）；排查用，管理端鉴权。</summary>
    string? ItemScriptRaw(int id) => null;

    /// <summary>ImagePacks2 排查信息（根目录、NPK 数、指定 IMG 能否读到）；只读。</summary>
    object? ImagePacksProbe(string? imgPath) => null;

    /// <summary>PVF 里的纯文本（.ani/.lst/.chr/.etc），排查光环动画坐标用；管理端鉴权。</summary>
    string? PvfText(string path) => null;

    // 纸娃娃：Account/Name 的外观数据由开发 GM 的 appearance 命令读取，合成在本进程内完成；Portrait 为 null 时 Error 是 "ERR 原因"。
    // scale 是像素放大倍数（1–4，默认 2）。job 为跨职业预览的覆盖值（0–15），只影响取材，不读/写角色存档。
    GmAvatarResult AvatarPortrait(string account, string name, IReadOnlyList<int> tryOn, int scale = 2, int? job = null) =>
        new(null, "ERR 纸娃娃合成未装配");
    // 职业名（character.lst 里的名字，如 swordman/mage）→ 职业编号；找不到返回 null。
    int? JobByName(string token) => null;
    // 快捷物品清单（存档目录 gm-quick-items.json，JSON 数组）。
    string ReadQuickItems();
    void WriteQuickItems(string json);
    // 三张团本卡的每周时段（数据目录 gm-raid-windows.json，不进角色库）。
    string ReadRaidWindows();
    void WriteRaidWindows(string json);
    object? EventResources(int offset, int limit, string? query, string kind) => null;
    object? EventBusinessStatus() => null;
    object? PromotionActivities() => null;
    object SetPromotionEnabled(GameWorld.Items.PromotionScope scope, long expectedRevision, bool enabled) =>
        throw new InvalidOperationException("礼包配置控制尚未装配");
    GmAudit Audit { get; }
}

// 内嵌Kestrel：所有网页端口复用服务端监听IP，Host只接受实际本地端点及回环localhost。
// 管理写接口须带X-GM-Request和confirm=true，Origin须同源，每次写操作写审计。
internal static partial class GmWebServer
{
    public static Task RunAsync(int port, IGmWebData data, CancellationToken stop,
        PacketCapture? capture = null, ServerOptions? options = null) => RunCoreAsync(port, null, data, stop, capture, options, null);

    public static async Task RunWithRechargeAsync(int port, int rechargePort, IGmWebData data, CancellationToken stop,
        PacketCapture? capture = null, ServerOptions? options = null, Action<bool>? started = null,
        Action<Exception>? unavailable = null, Func<string, byte[]?>? geometry = null,
        MapGeometryHttpSnapshot? geometrySnapshot = null)
    {
        bool bound = false;
        try
        {
            await RunCoreAsync(port, rechargePort, data, stop, capture, options,
                () => { bound = true; started?.Invoke(true); }, clientPages: true, geometry: geometry, geometrySnapshot: geometrySnapshot);
        }
        catch (Exception error) when (!bound && !stop.IsCancellationRequested && error is IOException or SocketException)
        {
            // Kestrel绑定失败会释放同一应用的全部端点；仅重新建立独立配置的GM入口，不探测后抢占端口。
            if (port != 0 && port != rechargePort)
                await RunCoreAsync(port, null, data, stop, capture, options,
                    () => { unavailable?.Invoke(error); started?.Invoke(false); }, clientPages: true, geometry: geometry, geometrySnapshot: geometrySnapshot);
            else
            {
                unavailable?.Invoke(error);
                started?.Invoke(false);
                try { await Task.Delay(Timeout.Infinite, stop); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
    }

    static async Task RunCoreAsync(int port, int? rechargePort, IGmWebData data, CancellationToken stop,
        PacketCapture? capture, ServerOptions? options, Action? started, bool clientPages = false, Func<string, byte[]?>? geometry = null,
        MapGeometryHttpSnapshot? geometrySnapshot = null)
    {
        if (port is < 0 or > 65535 || port == 0 && rechargePort is null || rechargePort is < 1 or > 65535)
            throw new InvalidDataException("Invalid GM web port");
        var effective = options ?? new ServerOptions();
        var listenAddress = IPAddress.Parse(effective.ListenAddress);
        bool tokenGate = !string.IsNullOrEmpty(effective.GmToken);
        // 证书只加载一次：Kestrel 用它握手，状态/挑战接口用它回吐固定信息（sha256 与到期时间）。
        var certificate = GmTlsCertificate(effective);
        var tls = DescribeTls(certificate);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            // 任务“全部完成”会一次提交当前筛选的编号列表，3000 个编号的 JSON 超过 16KB。
            kestrel.Limits.MaxRequestBodySize = 128 * 1024;
            // 管理端口可选 TLS（--gm-tls-cert/--gm-tls-key）：只影响管理端口，角色端口与充值端口保持原协议。
            foreach (int endpoint in new[] { port, rechargePort ?? 0 }.Where(value => value != 0).Distinct())
            {
                kestrel.Listen(listenAddress, endpoint, listen =>
                {
                    if (certificate is not null && endpoint == port) listen.UseHttps(certificate);
                    listen.Protocols = HttpProtocols.Http1;
                });
            }
        });
        await using var app = builder.Build();
        using var packetRequests = new SemaphoreSlim(8, 8);
        // 注册策略（GM 工作台可热改，保存即生效）：文件优先，缺失/解析失败回落启动参数。
        var registerPolicy = port == 0 ? null
            : new RegisterPolicyStore(effective.DataDirectory, effective.RegisterLimit, effective.RegisterWindowHours);
        // 注册令牌才限速；全权令牌与管理端不受限，未配置注册令牌时不创建计数文件。
        var registerThrottle = string.IsNullOrEmpty(effective.GmRegisterToken) ? null
            : new GmRegisterThrottle(effective.RegisterLimit, TimeSpan.FromHours(effective.RegisterWindowHours),
                Path.Combine(effective.DataDirectory, "register-throttle.json"),
                registerPolicy is null ? null : () => PolicyQuota(registerPolicy, "token"));
        // 兼容注册口有自己的配额（同 IP 24h 3 个），与注册令牌的 --register-limit 互不影响：
        // 后者默认 0=关闭，但兼容口一旦打开就必须有配额，所以这里固定 3/24h 并单独落盘。
        // 接入策略后，文件里的 maxAccounts/windowHours 对两个口都生效（applyTo 可以只限一个口）。
        var compatThrottle = effective.GmCompatRegister
            ? new GmRegisterThrottle(GmCompatRegister.DailyLimit, GmCompatRegister.Window,
                Path.Combine(effective.DataDirectory, "compat-register-throttle.json"),
                registerPolicy is null ? null : () => PolicyQuota(registerPolicy, "compat"))
            : null;
        // 管理员口令只属于管理面：没有管理端口（纯客户端页面实例）不创建；同一实例里客户端页面端口
        // 由 boundary 按 LocalPort 放行，因此这里按端口判断，而不是按 clientPages 判断。
        var adminGate = port == 0 ? null : GmAdminGate.Create(effective, message => Console.Error.WriteLine(message));
        // 端口分工：充值端口只服务充值页（`/` 折到充值路由，GM 接口在这里是明确的 404），
        // GM 工作台只留在管理端口。必须注册在管理面边界之前，否则边界会把 `/` 判 403、把 `/gm/` 判 403。
        if (rechargePort is { } rechargeOnlyPort && rechargeOnlyPort != port)
            app.Use(RechargePortOnly(rechargeOnlyPort));
        Map(app, data, port, clientPages, effective.GmToken, effective.GmRegisterToken, registerThrottle, adminGate, effective, tls,
            effective.GmCompatRegister, compatThrottle, effective.GmCompatRegisterStatus, effective.GmCompatRegisterLogBody,
            effective.EffectiveCompatStatusPath, registerPolicy);
        if (clientPages)
        {
            MapRecharge(app, data);
            MapClientPages(app);
            MapClientGeometry(app, geometry);
            MapClientGeometryBatch(app, () => geometrySnapshot);
        }
        if (port != 0 && capture is not null && options is not null)
            MapPacketQueries(app, capture, options, data.Status().StartedAt, packetRequests, stop, tokenGate);
        await app.StartAsync(stop);
        started?.Invoke();
        try { await Task.Delay(Timeout.Infinite, stop); }
        catch (OperationCanceledException) { }
        finally { await app.StopAsync(CancellationToken.None); }
    }

    static readonly Regex Token = new(@"^[^\s\p{C}]{1,32}$", RegexOptions.Compiled);
    static readonly Regex Amplify = new(@"^amp:[1-4]:[0-9]{1,10}$", RegexOptions.Compiled);
    static readonly Regex Tag = new(@"^[^\s\p{C}]{1,32}$", RegexOptions.Compiled);
    // PVF 文本排查只开放这几种纯文本后缀，避免把整份 PVF 当通用文件读。
    static readonly Regex PvfTextPath = new(@"^character/[\w/\.\-]{1,120}\.(ani|lst|chr|etc)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // 管理端口 TLS：PEM 证书 + 私钥。CreateFromPemFile 得到的是带临时密钥的对象，
    // 统一转成 PKCS#12 重新装载，避免 SslStream 在不同平台上拒绝临时私钥。
    // 配了路径却读不到就是启动失败（带清晰原因），不会静默退回明文 HTTP。
    static X509Certificate2? GmTlsCertificate(ServerOptions effective)
    {
        if (effective.GmTlsCertificate is not { } certificatePath || effective.GmTlsKey is not { } keyPath) return null;
        if (!File.Exists(certificatePath))
            throw new InvalidDataException("GM TLS 证书不存在：" + certificatePath
                + "（先运行 /opt/s5a9/tools/gen-selfsigned.sh 生成，或用 --gm-tls-cert/--gm-tls-key 指定）");
        if (!File.Exists(keyPath))
            throw new InvalidDataException("GM TLS 私钥不存在：" + keyPath
                + "（先运行 /opt/s5a9/tools/gen-selfsigned.sh 生成，或用 --gm-tls-cert/--gm-tls-key 指定）");
        try
        {
            using var pem = X509Certificate2.CreateFromPemFile(certificatePath, keyPath);
            return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
        }
        catch (Exception error) when (error is IOException or CryptographicException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("GM TLS 证书加载失败（--gm-tls-cert/--gm-tls-key）：" + error.Message, error);
        }
    }

    // 证书身份信息：certSha256 是叶子证书 DER 的 sha256（小写 hex），与 openssl x509 -fingerprint -sha256 同值。
    internal static GmTlsInfo DescribeTls(X509Certificate2? certificate)
    {
        if (certificate is null) return new GmTlsInfo(false, "http", null, null, null);
        return new GmTlsInfo(true, "https",
            Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256)).ToLowerInvariant(),
            certificate.NotAfter.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            CommonName(certificate.Issuer));
    }

    static string CommonName(string distinguishedName)
    {
        foreach (string part in distinguishedName.Split(','))
        {
            string trimmed = part.Trim();
            if (trimmed.StartsWith("CN=", StringComparison.OrdinalIgnoreCase)) return trimmed[3..].Trim('"');
        }
        return distinguishedName;
    }

    internal static void Map(WebApplication app, IGmWebData data, int managementPort, bool clientPages = false,
        string? gmToken = null, string? gmRegisterToken = null, GmRegisterThrottle? registerThrottle = null,
        GmAdminGate? adminGate = null, ServerOptions? options = null, GmTlsInfo? tls = null,
        bool compatRegister = false, GmRegisterThrottle? compatThrottle = null,
        int compatStatus = 201, bool compatLogBody = false, string? compatStatusPath = null,
        RegisterPolicyStore? registerPolicy = null)
    {
        app.Use(CreateRequestBoundary(managementPort, clientPages, gmToken: gmToken, registerToken: gmRegisterToken,
            adminGate: adminGate, tls: tls, compatRegister: compatRegister));
        if (managementPort == 0) return;
        app.MapGet("/api/status", () => Results.Json(data.Status() with
        {
            LauncherVersion = ManifestVersion(options),
            Scheme = tls?.Scheme ?? "http",
            Tls = tls?.Tls ?? false,
            CertSha256 = tls?.CertSha256,
            CertNotAfter = tls?.CertNotAfter
        }));
        // 登录前的证书固定入口：与 /gm/login 挑战里的 tls 块同一份数据，只含证书身份。
        app.MapGet("/api/tls", () => Results.Text(TlsJson(tls, compatRegister), "application/json; charset=utf-8"));
        // 第三方登录器兼容注册：不走 boundary 的令牌闸门，自己处理配额与审计；关闭时回 404。
        app.MapPost(GmCompatRegister.Route, async (HttpContext http, CancellationToken stop) =>
        {
            var (status, json) = await GmCompatRegister.HandleAsync(http, data, compatThrottle, compatRegister,
                stop, compatStatus, compatLogBody, compatStatusPath, registerPolicy);
            return Results.Text(json, "application/json; charset=utf-8", statusCode: status);
        });
        app.MapGet("/api/online", () => Results.Json(data.Online()));
        // 会话自检：前端据此显示「会话剩余 N 小时」，也用于 401 后区分「过期」与「需要登录」。
        app.MapGet("/api/session", (HttpContext http) =>
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            string? token = http.Request.Cookies["gm_session"];
            if (adminGate?.Describe(token, now) is { } view)
                return Results.Json(new
                {
                    ok = true,
                    user = view.User,
                    issuedAt = view.IssuedAt,
                    lastSeen = view.LastSeen,
                    expiresAt = view.ExpiresAt,
                    idleLeftSeconds = view.IdleLeftSeconds,
                    idleMinutes = view.IdleMinutes,
                    ttlHours = view.TtlHours,
                    source = "session"
                });
            if (adminGate is not null && http.Items[GmScopeItem] as string == GmScopeFull)
                return Results.Json(new
                {
                    ok = true,
                    user = adminGate.User,
                    issuedAt = (DateTimeOffset?)null,
                    lastSeen = (DateTimeOffset?)null,
                    expiresAt = (DateTimeOffset?)null,
                    idleLeftSeconds = 0,
                    idleMinutes = 0,
                    ttlHours = 0,
                    source = "token"
                });
            return Results.Json(new { ok = false, error = "会话已过期或需要登录" }, statusCode: StatusCodes.Status401Unauthorized);
        });
        // 心跳：走同一条鉴权链，命中即刷新 lastSeen（5 分钟一次即可，别再密）。
        app.MapGet("/api/heartbeat", (HttpContext http) => Results.Json(new
        {
            ok = true,
            user = http.Items[GmUserItem] as string ?? "",
            at = DateTimeOffset.UtcNow
        }));
        MapAccounts(app, data, registerThrottle, registerPolicy);
        app.MapGet("/api/accounts/{account}/characters", (string account) =>
            data.Characters(account) is { } rows ? Results.Json(rows) : Results.NotFound(new { error = "账号不存在" }));
        MapRegisterPolicy(app, registerPolicy, registerThrottle, compatThrottle);
        MapReads(app, data);
        MapWrites(app, data);
        MapOperations(app, data);
        MapCharacterOperations(app, data);
        MapQuestCareer(app, data);
        MapAvatar(app, data);
        MapConfigurations(app, data);
        MapGmUi(app, gmToken, gmRegisterToken);
        MapLauncher(app, options);
    }

    // 注册策略里「窗口内最多账号数 / 窗口小时」的当前值，供限速器动态取用。
    // 策略不覆盖这个口（applyTo=token|compat）或已关闭时回 (0, 0)，限速器据此视为不限。
    internal static (int Limit, TimeSpan Window) PolicyQuota(RegisterPolicyStore store, string port)
    {
        var policy = store.Current();
        if (!policy.AppliesTo(port)) return (0, TimeSpan.Zero);
        return policy.Enabled ? (policy.MaxAccounts, TimeSpan.FromHours(policy.WindowHours)) : (0, TimeSpan.Zero);
    }

    // 只读详情与物品库：全部是已有 GM 查询命令的 JSON 结果，不改库。
    static void MapReads(WebApplication app, IGmWebData data)
    {
        app.MapGet("/api/professions", () => Reply(data.Command("profession-options")));
        app.MapGet("/api/characters/{account}/{name}/identity", (string account, string name) =>
        {
            if (!Token.IsMatch(account) || !Token.IsMatch(name)) return Bad("账号或角色名无效");
            var character = data.Characters(account)?.SingleOrDefault(row => row.Name == name);
            return character is null ? Results.NotFound(new { ok = false, error = "角色不存在，请刷新账号名册" }) :
                Results.Json(new { ok = true, data = new { account, character.Id, character.Name, character.Job, character.GrowType, character.Level, character.Revision } });
        });
        app.MapGet("/api/characters/{account}/{name}/{section}", (string account, string name, string section, string? q, string? category, string? status, int? page, int? pageSize, string? job) =>
        {
            if (!Token.IsMatch(account) || !Token.IsMatch(name)) return Bad("账号或角色名无效");
            string? command = section switch
            {
                "inventory" => $"account {account} items {name}",
                "mails" => $"account {account} mails {name}",
                "wallet" => $"account {account} wallet {name}",
                "summary" => $"account {account} show {name}",
                "quests" => $"account {account} quests {name}",
                "skills" => $"account {account} skills {name}",
                "stats" => $"account {account} stats {name}",
                "skill-list" => $"account {account} skill-list {name}",
                "equip-slots" => $"account {account} equip-slots {name}",
                "appearance" => $"account {account} appearance {name}",
                "expert-job" => $"account {account} expert-job {name}",
                "growth" => $"account {account} grow-options {name}",
                "guild-create-info" => $"account {account} guild-create-info {name}",
                "adventure" => $"account {account} adventure status",
                "lucky-profession" => $"account {account} lucky-profession {name} status",
                "titles" when q is null || Keyword(q) => $"account {account} title-list {name} {q}".TrimEnd(),
                "quest-search" when (q is null || Keyword(q) && !Regex.IsMatch(q, "(^| )(cat|st|job|page|size):")) && (category is null || category == "*" || Regex.IsMatch(category, "^[a-z]{1,16}$"))
                    && (status is null || status is "*" or "todo" or "active" or "done") && (job is null || job is "mine" or "any") =>
                    $"account {account} quest-search {name} cat:{(string.IsNullOrEmpty(category) ? "*" : category)} st:{(string.IsNullOrEmpty(status) ? "*" : status)} job:{(job ?? "mine")} page:{Math.Clamp(page ?? 1, 1, 100000)} size:{Math.Clamp(pageSize ?? 50, 1, 500)} {q}".TrimEnd(),
                _ => null
            };
            return command is null ? Results.NotFound(new { error = "未知分区" }) : Reply(data.Command(command));
        });
        app.MapGet("/api/exp-table", () => Reply(data.Command("exp-table")));
        app.MapGet("/api/debug", (string? account) => account is not null && !Token.IsMatch(account)
            ? Bad("账号无效") : Results.Json(new { ok = true, data = DebugState(data, account) }));
        app.MapGet("/api/support-companions", () => Reply(data.Command("support-profile")));
        app.MapPost("/api/support-companions", (HttpContext http, SupportCompanionsBody b) =>
        {
            if (b.Confirm != true) return Bad("需要二次确认");
            if (b.Companions is null || b.Companions.Length > 3 ||
                b.Companions.Any(name => name is not ("wangfugui" or "guangbing" or "female-crusader" or "enchantress" or "nen-emperor")))
                return Bad("支援兵名单无效");
            string[] names = ["wangfugui", "female-crusader", "enchantress"];
            if (b.Tiers is null || b.Tiers.Count != names.Length ||
                names.Any(name => !b.Tiers.TryGetValue(name, out var tier) || tier is not ("entry" or "graduate" or "huge")))
                return Bad("请同时提交奶爸、奶妈、小魔女的门槛、毕业或超大档次");
            string selection = b.Companions.Length == 0 ? "off" : string.Join(',', b.Companions);
            string command = $"support-profile {selection} {string.Join(' ', names.Select(name => b.Tiers[name]))}";
            return Run(http, data, "support-companions", "-", "-", command, "support-profile");
        });
        app.MapPost("/api/disconnect", (HttpContext http, KickBody b) =>
        {
            if (!Token.IsMatch(b.Account)) return Bad("账号无效");
            if (b.Confirm != true) return Bad("需要二次确认");
            bool ok = data.Disconnect(b.Account);
            string result = ok ? "OK 已断开该账号的连接" : "ERR 账号不在线";
            data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "disconnect", b.Account + "/*", "disconnect " + b.Account, ok, "", "", result));
            return Reply(result);
        });
        app.MapGet("/api/items/categories", () => Reply(data.Command("item-categories")));
        // /api/item-options 与 /api/items/categories 同源：物品库与发放表单的下拉选项（最大精炼、职业、分类、武器子类）。
        app.MapGet("/api/item-options", () => Reply(data.Command("item-categories")));
        // /api/items 是 /api/items/search 的别名（100 版客户端按 /api/items 取物品库），limit 视作 pageSize。
        app.MapGet("/api/items", (int? offset, int? page, int? pageSize, int? limit, int? min, int? max, string? rarity, string? tag, string? job, string? grow, string? q,
            string? tags, string? kind, string? sub, string? real, string? sort) =>
            ItemSearchReply(data, offset, page, pageSize ?? limit, min, max, rarity, tag, job, grow, q, tags, kind, sub, real, sort));
        app.MapGet("/api/items/search", (int? offset, int? page, int? pageSize, int? min, int? max, string? rarity, string? tag, string? job, string? grow, string? q,
            string? tags, string? kind, string? sub, string? real, string? sort) =>
            ItemSearchReply(data, offset, page, pageSize, min, max, rarity, tag, job, grow, q, tags, kind, sub, real, sort));
        static IResult ItemSearchReply(IGmWebData data, int? offset, int? page, int? pageSize, int? min, int? max, string? rarity, string? tag, string? job, string? grow, string? q,
            string? tags, string? kind, string? sub, string? real, string? sort)
        {
            if (SearchOptionTokens(tags, kind, sub, real, sort, out string extra) is { } invalid) return Bad(invalid);
            if (rarity is not null && rarity != "*" && !Regex.IsMatch(rarity, "^[0-9]{1,3}$")) return Bad("稀有度无效");
            if (tag is not null && tag != "*" && !Regex.IsMatch(tag, @"^[^\p{C}]{1,80}$")) return Bad("分类无效");
            if (job is not null && job != "*" && !Regex.IsMatch(job, "^([0-9]|1[0-5])$")) return Bad("职业无效");
            if (grow is not null && grow != "*" && !Regex.IsMatch(grow, "^([0-9]|1[0-5])$")) return Bad("分支无效");
            if (q is not null && !Keyword(q)) return Bad("关键字无效");
            string tagToken = string.IsNullOrEmpty(tag) || tag == "*" ? "*" : tag.Replace(' ', '_');
            string jobToken = (string.IsNullOrEmpty(job) || job == "*" ? "" : " job:" + job) + (string.IsNullOrEmpty(grow) || grow == "*" ? "" : " grow:" + grow);
            return Reply(data.Command($"item-search {PageToken(offset, page, pageSize)} {Math.Clamp(min ?? 0, 0, 255)} {Math.Clamp(max ?? 0, 0, 255)} " +
                $"{(string.IsNullOrEmpty(rarity) ? "*" : rarity)} {tagToken}{jobToken}{extra} {q}".TrimEnd()));
        }
        app.MapGet("/api/items/filter", (int? offset, int? page, int? pageSize, int? min, int? max, string? rarity, string? tag, string? stat, string? period, string? skillJob, string? job, string? grow, string? q,
            string? tags, string? kind, string? sub, string? real, string? sort) =>
        {
            if (SearchOptionTokens(tags, kind, sub, real, sort, out string extra) is { } invalid) return Bad(invalid);
            if (rarity is not null && rarity != "*" && !Regex.IsMatch(rarity, "^[0-9]{1,3}$")) return Bad("稀有度无效");
            if (tag is not null && tag != "*" && !Regex.IsMatch(tag, @"^[^\p{C}]{1,80}$")) return Bad("分类无效");
            if (stat is not null && stat != "*" && !Regex.IsMatch(stat, "^[a-z_ ]{1,40}$")) return Bad("词条无效");
            if (period is not null && period is not ("*" or "none" or "rel" or "abs" or "any")) return Bad("期限无效");
            if (skillJob is not null && skillJob != "*" && !Regex.IsMatch(skillJob, "^[a-z_ ]{1,20}$")) return Bad("技能职业无效");
            if (job is not null && job != "*" && !Regex.IsMatch(job, "^([0-9]|1[0-5])$")) return Bad("职业无效");
            if (grow is not null && grow != "*" && !Regex.IsMatch(grow, "^([0-9]|1[0-5])$")) return Bad("分支无效");
            if (q is not null && !Keyword(q)) return Bad("关键字无效");
            string S(string? value, string fallback = "*") => string.IsNullOrEmpty(value) ? fallback : value.Replace(' ', '_');
            string jobToken = (string.IsNullOrEmpty(job) || job == "*" ? "" : " job:" + job) + (string.IsNullOrEmpty(grow) || grow == "*" ? "" : " grow:" + grow);
            return Reply(data.Command($"item-filter {PageToken(offset, page, pageSize)} {Math.Clamp(min ?? 0, 0, 255)} {Math.Clamp(max ?? 0, 0, 255)} " +
                $"{S(rarity)} {S(tag)} {S(stat)} {S(period)} {S(skillJob)}{jobToken}{extra} {q}".TrimEnd()));
        });
        app.MapGet("/api/items/stat-keys", () =>
        {
            // 词条命中数来自词条索引（未就绪时 ready=false，只给词条名；前端稍后重试即可显示命中数）。
            var counts = new Dictionary<string, int>(); bool ready = false;
            try
            {
                using var document = JsonDocument.Parse(data.Command("item-stat-counts") is { } text && text.StartsWith("OK ", StringComparison.Ordinal) ? text[3..] : "{}");
                if (document.RootElement.TryGetProperty("ready", out var flag) && flag.ValueKind == JsonValueKind.True)
                {
                    ready = true;
                    foreach (var entry in document.RootElement.GetProperty("counts").EnumerateObject()) counts[entry.Name] = entry.Value.GetInt32();
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }
            return Results.Text(JsonSerializer.Serialize(new
            {
                ok = true, ready,
                data = GmItemStatSpecs.Table.Values.GroupBy(spec => spec.Key).Select(group => new
                {
                    key = group.Key.Replace(' ', '_'), label = group.First().Label, count = ready ? counts.GetValueOrDefault(group.Key.Replace(' ', '_')) : (int?)null
                }).OrderBy(row => row.label)
            }), "application/json");
        });
        app.MapGet("/api/index-status", () => Reply(data.Command("index-status")));
        app.MapGet("/api/items/{id:int}", (int id) => ItemDetail(data, id));
        app.MapGet("/api/items/{id:int}/icon", (int id, HttpContext http) =>
        {
            byte[]? png = data.ItemIcon(id);
            if (png is null) return Results.NoContent();
            http.Response.Headers.CacheControl = "private, max-age=3600";
            return Results.File(png, "image/png");
        });
        // ImagePacks2 排查：根目录与指定 IMG 可读性（只读，管理端鉴权）。
        app.MapGet("/api/imagepacks/probe", (string? path) => Results.Json(new { ok = true, data = data.ImagePacksProbe(path) }));

        // 原始脚本文本（text/plain）：仅用于排查纸娃娃/图标取材，管理端鉴权与其它接口一致。
        app.MapGet("/api/items/{id:int}/script", (int id) =>
            data.ItemScriptRaw(id) is { } text
                ? Results.Text(text, "text/plain; charset=utf-8")
                : Results.Json(new { ok = false, error = "PVF 中没有这个物品" }, statusCode: 404));

        // PVF 文本排查（只有 .ani/.lst/.chr/.etc 这几类纯文本，用来核对光环动画的图层与坐标）。
        app.MapGet("/api/pvf/text", (string? path) =>
        {
            if (string.IsNullOrWhiteSpace(path)) return Bad("缺少 path");
            string normalized = path.Replace('\\', '/').TrimStart('/');
            if (normalized.Contains("..", StringComparison.Ordinal) || !PvfTextPath.IsMatch(normalized))
                return Bad("只允许读取 .ani/.lst/.chr/.etc 文本");
            return data.PvfText(normalized) is { } text
                ? Results.Text(text, "text/plain; charset=utf-8")
                : Results.Json(new { ok = false, error = "PVF 里没有这个文本" }, statusCode: 404);
        });

        app.MapGet("/api/items/{id:int}/preview", (int id) =>
            data.ItemPreview(id) is { } preview ? Results.Json(new { ok = true, data = preview }) : Results.Json(new { ok = false, error = "PVF 中没有这个物品" }, statusCode: 404));
        app.MapGet("/api/audit", (HttpContext http, int? limit, int? page, int? pageSize, string? account, string? action, string? from, string? to, string? ok, string? format) =>
        {
            if ((account is not null && !Token.IsMatch(account)) || (action is not null && !Token.IsMatch(action))) return Bad("过滤参数含空白或控制字符");
            DateTimeOffset? start = null, end = null;
            if (from is not null) { if (!DateTimeOffset.TryParse(from, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out var f)) return Bad("from 时间格式无效"); start = f; }
            if (to is not null) { if (!DateTimeOffset.TryParse(to, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out var t)) return Bad("to 时间格式无效"); end = t; if (System.Text.RegularExpressions.Regex.IsMatch(to, "^[0-9]{4}-[0-9]{2}-[0-9]{2}$")) end = t.AddDays(1).AddTicks(-1); }
            bool? success = ok is "1" or "true" ? true : ok is "0" or "false" ? false : null;
            var all = data.Audit.Query(page is null ? limit ?? 200 : 5000, account, action, start, end, success);
            var rows = all;
            if (page is { } pageNo)
            {
                // 分页：总数放在 X-Total-Count 响应头里，响应体仍是行数组（兼容旧调用）。
                int size = Math.Clamp(pageSize ?? 50, 1, 500);
                http.Response.Headers["X-Total-Count"] = all.Length.ToString();
                rows = [.. all.Skip((Math.Clamp(pageNo, 1, 100000) - 1) * size).Take(size)];
            }
            if (string.Equals(format, "csv", StringComparison.Ordinal))
                return Results.File(System.Text.Encoding.UTF8.GetBytes(GmAudit.ToCsv(rows)), "text/csv; charset=utf-8", "gm-audit.csv");
            return Results.Json(rows);
        });
    }

    // 写操作：邮件发放、强制小退、钱包/等级/转职（后三者由开发 GM 的在线提交或租约路径执行）。
    static void MapWrites(WebApplication app, IGmWebData data)
    {
        app.MapPost("/api/mail/item", (HttpContext http, MailItemBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.ItemId <= 0 || b.Count is < 1 or > 99999 || b.Refine is < 0 or > 99 ||
                b.Amp is not null && !Amplify.IsMatch(b.Amp) && b.Amp != "amp:0:0" || b.Ability is < 0 or > 65535) return Bad("物品参数无效");
            if (b.ClearPeriod == true && b.Expire is not null) return Bad("期限不能同时改为不过期和指定时间");
            if (b.Expire is < 1) return Bad("到期时间无效");
            if (b.Quality is < 1 or > 100) return Bad("品级要填 1-100（100 = 最上级）");
            if (GrantItemInvalid(data, b.ItemId, b.Upgrade, b.Amp, b.AmpAttribute, b.AmpLevel, out string ampToken) is { } badItem) return badItem;
            return Run(http, data, "mail-item", b.Account, b.Name, $"account {b.Account} grant {b.Name} {b.ItemId} {b.Count} {b.Upgrade} {b.Refine} mail{(ampToken.Length == 0 ? "" : " " + ampToken)}{(b.Unseal == true ? " seal:open" : "")}{(b.Ability is null ? "" : " ability:" + b.Ability)}{(b.Quality is null ? "" : " quality:" + b.Quality)}{(b.ClearPeriod == true ? " period:off" : "")}{(b.Expire is null ? "" : " expire:" + b.Expire)}", null);
        });
        app.MapPost("/api/mail/set", (HttpContext http, MailSetBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.SetIndex <= 0 || b.Upgrade is < 0 or > 31 || b.Refine is < 0 or > 99 || !ValidSetMembers(b.Members)) return Bad("套装参数无效");
            return Run(http, data, "mail-set", b.Account, b.Name, $"account {b.Account} set-grant {b.Name} {b.SetIndex} {b.Upgrade} {b.Refine} mail members:{string.Join(',', b.Members!)}", null);
        });
        app.MapPost("/api/mail/gold", (HttpContext http, MailGoldBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.Gold is < 1 or > 2_000_000_000) return Bad("金币须在 1–2000000000");
            string text = string.IsNullOrWhiteSpace(b.Text) ? "开发GM发放金币" : b.Text.Trim();
            if (text.Length > 60 || text.Any(char.IsControl)) return Bad("邮件文字无效");
            return Run(http, data, "mail-gold", b.Account, b.Name, $"mail-gold {b.Account} {b.Name} {b.Gold}", null,
                () => data.DeliverGoldMail(b.Account, b.Name, (uint)b.Gold, text));
        });
        // 全服公告：复用 GM notice 命令（标题固定「系统公告」、正文按 UTF-8 最多 600 字节），只投在线连接，不写库。
        app.MapPost("/api/notice", (HttpContext http, NoticeBody b) =>
        {
            if (b.Confirm != true) return Bad("需要二次确认");
            if (string.IsNullOrWhiteSpace(b.Text)) return Bad("公告正文不能为空");
            string text = b.Text.Trim();
            if (text.Any(char.IsControl)) return Bad("公告正文不能包含控制字符");
            if (System.Text.Encoding.UTF8.GetByteCount(text) > 600) return Bad("公告正文须在 600 字节以内（UTF-8）");
            return Run(http, data, "notice", "-", "all", $"notice all {text}", null);
        });
        app.MapPost("/api/kick", async (HttpContext http, KickBody b) =>
        {
            if (!Token.IsMatch(b.Account) || b.Name is not null && !Token.IsMatch(b.Name)) return Bad("账号或角色名无效");
            if (b.Confirm != true) return Bad("需要二次确认");
            bool ok = await data.ForceReturnAsync(b.Account, b.Name);
            string result = ok ? "OK 已让角色回到选角" : "ERR 账号不在线，或指定角色不在游戏中";
            data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "force-return", b.Account + "/" + (b.Name ?? "*"), "force-return",
                ok, "", "", result));
            return Reply(result);
        });
        app.MapPost("/api/gold", (HttpContext http, GoldBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.Gold is < 0 or > int.MaxValue) return Bad("金币须在 0–2147483647");
            return Run(http, data, "gold", b.Account, b.Name, $"account {b.Account} gold {b.Name} {b.Gold}", $"account {b.Account} wallet {b.Name}");
        });
        app.MapPost("/api/currency", (HttpContext http, CurrencyBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (!Token.IsMatch(b.Key) || b.Op is not ("set" or "add" or "sub") || b.Amount is < 0 or > int.MaxValue) return Bad("货币参数无效");
            return Run(http, data, "currency", b.Account, b.Name, $"account {b.Account} currency {b.Name} {b.Key} {b.Op} {b.Amount}", $"account {b.Account} wallet {b.Name}");
        });
        app.MapPost("/api/level", (HttpContext http, LevelBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.Level is < 1 or > 95) return Bad("等级须在 1–95");
            return Run(http, data, "level", b.Account, b.Name, $"account {b.Account} level {b.Name} {b.Level}", $"account {b.Account} show {b.Name}");
        });
        // 剧情等级（story 命令，0–95）：只改角色的剧情进度等级，不改等级、经验和任务。
        app.MapPost("/api/story", (HttpContext http, LevelBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.Level is < 0 or > 95) return Bad("剧情等级须在 0–95");
            return Run(http, data, "story", b.Account, b.Name, $"account {b.Account} story {b.Name} {b.Level}", $"account {b.Account} show {b.Name}");
        });
        app.MapPost("/api/exp", (HttpContext http, ExpBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.Exp is < 0 or > 6_000_000_000L) return Bad("累计经验须在 0–6000000000");
            string table = data.Command("exp-table");
            if (!table.StartsWith("OK ", StringComparison.Ordinal)) return Reply(table);
            using var document = System.Text.Json.JsonDocument.Parse(table[3..]);
            int level = 1;
            foreach (var row in document.RootElement.GetProperty("levels").EnumerateArray())
                if (row.GetProperty("start").GetUInt64() <= (ulong)b.Exp) level = row.GetProperty("level").GetInt32();
            return Run(http, data, "level", b.Account, b.Name, $"account {b.Account} level {b.Name} {level}", $"account {b.Account} show {b.Name}");
        });
        app.MapPost("/api/job", (HttpContext http, JobBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.Branch is < 0 or > 5 || b.Awakening is < 0 or > 2) return Bad("分支或觉醒无效");
            if (b.Job is < 0 or > 15) return Bad("基础职业无效");
            string command = b.Job is { } job
                ? $"account {b.Account} profession {b.Name} {job} {b.Branch} {b.Awakening}"
                : $"account {b.Account} grow {b.Name} {b.Branch} {b.Awakening}";
            return Run(http, data, "job", b.Account, b.Name, command, $"account {b.Account} show {b.Name}");
        });
        // 黑钻会员（契约类型 56）：账号级资格，与命令行 black-diamond 同一提交入口；天数 0 清空到期时间。
        app.MapPost("/api/black-diamond", (HttpContext http, BlackDiamondBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.Days is < 0 or > 3650) return Bad("黑钻天数须在 0–3650");
            return Run(http, data, "black-diamond", b.Account, b.Name, $"account {b.Account} black-diamond {b.Name} {b.Days}", $"account {b.Account} wallet {b.Name}");
        });
        // 副职业类型与等级：等级按 PVF [expertness exp] 阈值换算成累计熟练度写入（1–11 级）。
        app.MapPost("/api/expert-job", (HttpContext http, ExpertJobBody b) =>
        {
            if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
            if (b.Type is < 1 or > 4) return Bad("副职业类型须为 1–4");
            if (b.Level is < 1 or > 11) return Bad("副职业等级须在 1–11");
            return Run(http, data, "expert-job", b.Account, b.Name,
                $"account {b.Account} expert-job {b.Name} {b.Type} {b.Level}", $"account {b.Account} expert-job {b.Name}");
        });
        app.MapGet("/api/characters/{account}/{name}/set/{index:int}", (string account, string name, int index) =>
        {
            if (!Token.IsMatch(account) || !Token.IsMatch(name) || index <= 0) return Bad("账号、角色或套装编号无效");
            return Reply(data.Command($"account {account} set-members {name} {index}"));
        });
        app.MapGet("/api/characters/{account}/{name}/growth", (string account, string name) =>
            !Token.IsMatch(account) || !Token.IsMatch(name) ? Bad("账号或角色名无效") : Reply(data.Command($"account {account} grow-options {name}")));
        app.MapPost("/api/debug", (HttpContext http, DebugBody b) =>
        {
            if (b.Confirm != true) return Bad("需要二次确认");
            if (b.Key == "support-companions")
            {
                // 这里只校验传输标记，分组数量与重复项由同一开发命令执行器原子校验。
                string[] names = b.Value?.Split(',') ?? [];
                if (b.Value != "off" && (names.Length is < 1 or > 3 ||
                    names.Any(name => name is not ("wangfugui" or "guangbing" or "female-crusader" or "enchantress" or "nen-emperor"))))
                    return Bad("支援兵选择无效");
                return Run(http, data, "debug", "-", b.Key, $"{b.Key} {b.Value}", b.Key);
            }
            if (b.Key == "support-companion")
            {
                if (b.Value is not ("off" or "wangfugui" or "guangbing" or "female-crusader" or "enchantress" or "nen-emperor"))
                    return Bad("支援兵选择无效");
                return Run(http, data, "debug", "-", b.Key, $"{b.Key} {b.Value}", b.Key);
            }
            if (b.Value is not ("on" or "off")) return Bad("开关须为 on 或 off");
            if (b.Key == "infinite-fatigue")
            {
                if (string.IsNullOrEmpty(b.Account) || !Token.IsMatch(b.Account)) return Bad("须指定当前账号");
                return Run(http, data, "debug", b.Account, b.Key, $"account {b.Account} infinite-fatigue {b.Value}", $"account {b.Account} infinite-fatigue");
            }
            if (b.Key is not ("infinite-fatigue" or "cash-shop-expiration" or "cash-shop-usable-period" or "pc-room" or
                "summon-wangfugui" or "summon-guangbing" or "summon-female-crusader" or "summon-enchantress")) return Bad("未知调试开关");
            return Run(http, data, "debug", "-", b.Key, $"{b.Key} {b.Value}", b.Key);
        });
    }

    // ── 任务页与职业页 ──────────────────────────────────────────────────────────────
    // 两个页面都只复用开发 GM 命令层（quest-search / quest-add / quest-del / profession-options /
    // profession / grow / skill-list），网页进程内不再另写一套任务或技能状态机。
    // 写操作先复核“角色是否存在、目录里有没有这个编号、当前状态是否允许”，再交给命令层原子提交；
    // 每个通过或拒绝的写尝试都写审计，只读请求不写。
    static void MapQuestCareer(WebApplication app, IGmWebData data)
    {
        // 单条任务操作：complete=完成（写完成标记并清进行中槽）、reset=重置/放弃（删完成与进行中记录）、accept=接取。
        app.MapPost("/api/quests/action", (HttpContext http, QuestActionBody b) => QuestAction(http, data, b));
        // 职业页读取聚合：职业/转职/觉醒、SP/TP、技能列表与职业表选项一次返回。
        app.MapGet("/api/characters/{account}/{name}/career", (string account, string name) => Career(data, account, name));
        // 转职/觉醒：换基础职业走 profession（命令层要求账号离线），同职业改分支/觉醒走 grow（在线由会话 owner 提交）。
        app.MapPost("/api/career/transfer", (HttpContext http, CareerTransferBody b) => CareerTransfer(http, data, b));
        // 重置技能点：按当前分支/觉醒重放 grow，命令层按等级重建双技能树并把 SP/TP 恢复为完整额度。
        app.MapPost("/api/career/reset-skills", (HttpContext http, NameBody b) => CareerReset(http, data, b));
    }

    static IResult QuestAction(HttpContext http, IGmWebData data, QuestActionBody b)
    {
        if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
        string action = b.Action switch
        {
            "complete" => "quest-complete",
            "reset" => "quest-reset",
            "accept" => "quest-accept",
            _ => ""
        };
        if (action.Length == 0)
            return RejectWrite(http, data, "quest-invalid", b.Account, b.Name, "", "任务操作须为 complete、reset 或 accept");
        if (b.Quest is < 1 or > 29999)
            return RejectWrite(http, data, action, b.Account, b.Name, "", "任务编号须在 1–29999");
        string command = b.Action switch
        {
            "complete" => $"account {b.Account} quest-add {b.Name} {b.Quest}",
            "reset" => $"account {b.Account} quest-del {b.Name} {b.Quest}",
            _ => ""
        };
        if (FindCharacter(data, b.Account, b.Name) is null)
            return RejectWrite(http, data, action, b.Account, b.Name, command, "角色不存在，请刷新账号名册");
        // 任务目录与当前状态取自只读 quest-search（job:mine 同时按职业/分支/觉醒过滤），只按编号精确取一行。
        string reply = data.Command($"account {b.Account} quest-search {b.Name} cat:* st:* job:mine page:1 size:50 {b.Quest}");
        if (!reply.StartsWith("OK ", StringComparison.Ordinal)) return Reply(reply);
        JsonElement row;
        try { row = FindQuestRow(reply, b.Quest); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return RejectWrite(http, data, action, b.Account, b.Name, command, "任务查询结果格式无效，请刷新后重试");
        }
        if (row.ValueKind == JsonValueKind.Undefined)
            return RejectWrite(http, data, action, b.Account, b.Name, command,
                $"任务不存在：该角色当前职业与版本下没有任务 #{b.Quest}");
        string status = row.TryGetProperty("status", out var statusValue) ? statusValue.GetString() ?? "" : "";
        string category = row.TryGetProperty("category", out var categoryValue) ? categoryValue.GetString() ?? "" : "";
        string name = row.TryGetProperty("name", out var nameValue) ? nameValue.GetString() ?? "" : "";
        string label = string.IsNullOrEmpty(name) ? "#" + b.Quest : "「" + name + "」(#" + b.Quest + ")";
        if (b.Action == "accept")
        {
            if (status == "done") return RejectWrite(http, data, action, b.Account, b.Name, command, $"任务 {label} 已完成，不能再接取");
            if (status == "active") return RejectWrite(http, data, action, b.Account, b.Name, command, $"任务 {label} 已在进行中，无需接取");
            // 接取路径带前置、等级、职业与发奖校验，服务端只对 NPC 任务面板开放；GM 侧只做完成/重置。
            return RejectWrite(http, data, action, b.Account, b.Name, command,
                $"任务 {label} 当前可接取，但本服没有 GM 接取入口：接取由游戏内 NPC 任务面板按前置、等级与职业校验后提交，GM 只提供完成与重置");
        }
        if (b.Action == "complete")
        {
            if (status == "done") return RejectWrite(http, data, action, b.Account, b.Name, command, $"任务 {label} 已经是完成状态，无需重复完成");
            if (category is "daily" or "repeat")
                return RejectWrite(http, data, action, b.Account, b.Name, command,
                    $"任务 {label} 属于每日/重复任务，写永久完成标记会挡住当天再接，请在游戏内完成");
        }
        else if (status == "todo")
        {
            return RejectWrite(http, data, action, b.Account, b.Name, command, $"任务 {label} 没有完成或进行中的记录，无需重置");
        }
        return Run(http, data, action, b.Account, b.Name, command, $"account {b.Account} quests {b.Name}");
    }

    // 从 quest-search 的 OK JSON 里按编号取一行；没有时返回 Undefined。
    static JsonElement FindQuestRow(string reply, int quest)
    {
        using var document = JsonDocument.Parse(reply[3..]);
        if (!document.RootElement.TryGetProperty("quests", out var rows) || rows.ValueKind != JsonValueKind.Array) return default;
        foreach (var row in rows.EnumerateArray())
            if (row.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt32() == quest)
                return row.Clone();
        return default;
    }

    static GmWebCharacter? FindCharacter(IGmWebData data, string account, string name) =>
        data.Characters(account)?.FirstOrDefault(row => string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase));

    static bool IsOnline(IGmWebData data, string account, string name) =>
        data.Online().Any(row => string.Equals(row.Account, account, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase));

    // 前置校验拒绝：不执行命令，但同样写一条失败审计（写尝试要留痕，只读请求不写）。
    static IResult RejectWrite(HttpContext http, IGmWebData data, string action, string account, string name, string command, string message)
    {
        data.Audit.Append(new(DateTimeOffset.Now, Operator(http), action, account + "/" + name, command, false, "", "", message));
        return Bad(message);
    }

    static IResult Career(IGmWebData data, string account, string name)
    {
        if (!Token.IsMatch(account) || !Token.IsMatch(name)) return Bad("账号或角色名无效");
        if (FindCharacter(data, account, name) is not { } character)
            return Results.NotFound(new { ok = false, error = "角色不存在，请刷新账号名册" });
        string options = data.Command("profession-options");
        if (!options.StartsWith("OK ", StringComparison.Ordinal)) return Reply(options);
        string skills = data.Command($"account {account} skill-list {name}");
        if (!skills.StartsWith("OK ", StringComparison.Ordinal)) return Reply(skills);
        try
        {
            using var optionsDocument = JsonDocument.Parse(options[3..]);
            using var skillsDocument = JsonDocument.Parse(skills[3..]);
            var root = skillsDocument.RootElement;
            var jobs = optionsDocument.RootElement.GetProperty("jobs");
            int job = root.GetProperty("job").GetInt32();
            int grow = character.GrowType, branch = grow & 15, awakening = grow >> 4;
            // JSON 元素必须在释放 JsonDocument 之前取成 CLR 值（响应是在方法返回后才序列化的）。
            int? Number(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
                ? value.GetInt32() : null;
            return Results.Json(new
            {
                ok = true,
                data = new
                {
                    account, name, character.Id, rev = character.Revision, character.Level, job, growType = grow, branch, awakening,
                    jobName = CareerName(jobs, job, branch, awakening, 0),
                    branchName = CareerName(jobs, job, branch, awakening, 1),
                    awakeningName = CareerName(jobs, job, branch, awakening, 2),
                    online = IsOnline(data, account, name),
                    initialized = root.GetProperty("initialized").GetBoolean(),
                    sp = Number("sp"), tp = Number("tp"),
                    bonusSp = Number("bonusSp") ?? 0, bonusTp = Number("bonusTp") ?? 0,
                    skills = root.GetProperty("skills").Clone(),
                    options = jobs.Clone()
                }
            });
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return Bad("职业或技能数据格式无效：" + ex.Message);
        }
    }

    // 从 profession-options 取 基础职业(0)/分支(1)/觉醒(2) 的显示名；找不到时回退为编号文本。
    static string CareerName(JsonElement jobs, int job, int branch, int awakening, int kind)
    {
        foreach (var jobRow in jobs.EnumerateArray())
        {
            if (!jobRow.TryGetProperty("job", out var jobValue) || jobValue.GetInt32() != job) continue;
            string jobName = jobRow.TryGetProperty("name", out var nameValue) ? nameValue.GetString() ?? "" : "";
            if (kind == 0) return jobName;
            if (!jobRow.TryGetProperty("branches", out var branches)) break;
            foreach (var branchRow in branches.EnumerateArray())
            {
                if (!branchRow.TryGetProperty("branch", out var branchValue) || branchValue.GetInt32() != branch) continue;
                string branchName = branchRow.TryGetProperty("name", out var branchNameValue) ? branchNameValue.GetString() ?? "" : "";
                if (kind == 1) return branchName;
                if (!branchRow.TryGetProperty("awakenings", out var awakenings)) break;
                foreach (var stageRow in awakenings.EnumerateArray())
                    if (stageRow.TryGetProperty("stage", out var stageValue) && stageValue.GetInt32() == awakening &&
                        stageRow.TryGetProperty("name", out var stageName))
                        return stageName.GetString() ?? "";
                return awakening == 0 ? "未觉醒" : branchName + " " + awakening + "觉";
            }
            return "分支" + branch;
        }
        return kind switch { 0 => "职业" + job, 1 => "分支" + branch, _ => awakening == 0 ? "未觉醒" : awakening + "觉" };
    }

    // 职业三元组必须存在于服务端职业表；返回 null 表示合法，否则是给用户看的中文原因。
    static string? CareerInvalid(JsonElement jobs, int job, int branch, int awakening)
    {
        JsonElement jobRow = default;
        foreach (var row in jobs.EnumerateArray())
            if (row.TryGetProperty("job", out var value) && value.GetInt32() == job) { jobRow = row; break; }
        if (jobRow.ValueKind == JsonValueKind.Undefined) return "职业ID无效：服务端职业表没有基础职业 " + job;
        string jobName = jobRow.TryGetProperty("name", out var jobNameValue) ? jobNameValue.GetString() ?? ("职业 " + job) : "职业 " + job;
        if (!jobRow.TryGetProperty("branches", out var branches)) return "职业ID无效：该职业没有转职分支数据";
        JsonElement branchRow = default;
        foreach (var row in branches.EnumerateArray())
            if (row.TryGetProperty("branch", out var value) && value.GetInt32() == branch) { branchRow = row; break; }
        if (branchRow.ValueKind == JsonValueKind.Undefined) return "转职分支无效：" + jobName + " 没有分支 " + branch;
        if (!branchRow.TryGetProperty("awakenings", out var awakenings)) return "觉醒阶段无效：该分支没有觉醒数据";
        bool found = false;
        int maximum = 0;
        foreach (var row in awakenings.EnumerateArray())
            if (row.TryGetProperty("stage", out var value))
            {
                maximum = Math.Max(maximum, value.GetInt32());
                found |= value.GetInt32() == awakening;
            }
        return found ? null : "觉醒阶段无效：该分支最高 " + maximum + " 觉";
    }

    static async Task<IResult> CareerTransfer(HttpContext http, IGmWebData data, CareerTransferBody b)
    {
        if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
        if (b.Job is < 0 or > 15)
            return RejectWrite(http, data, "career-transfer", b.Account, b.Name, "", "职业ID无效：基础职业须在 0–15");
        if (b.Branch is < 0 or > 5)
            return RejectWrite(http, data, "career-transfer", b.Account, b.Name, "", "转职分支无效：须在 0–5");
        if (b.Awakening is < 0 or > 2)
            return RejectWrite(http, data, "career-transfer", b.Account, b.Name, "", "觉醒阶段无效：须在 0–2");
        if (FindCharacter(data, b.Account, b.Name) is null)
            return RejectWrite(http, data, "career-transfer", b.Account, b.Name, "", "角色不存在，请刷新账号名册");
        string options = data.Command("profession-options");
        if (!options.StartsWith("OK ", StringComparison.Ordinal)) return Reply(options);
        string skills = data.Command($"account {b.Account} skill-list {b.Name}");
        if (!skills.StartsWith("OK ", StringComparison.Ordinal)) return Reply(skills);
        int currentJob;
        try
        {
            using var optionsDocument = JsonDocument.Parse(options[3..]);
            using var skillsDocument = JsonDocument.Parse(skills[3..]);
            currentJob = skillsDocument.RootElement.GetProperty("job").GetInt32();
            if (CareerInvalid(optionsDocument.RootElement.GetProperty("jobs"), b.Job, b.Branch, b.Awakening) is { } invalid)
                return RejectWrite(http, data, "career-transfer", b.Account, b.Name, "", invalid);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return Bad("职业或技能数据格式无效：" + ex.Message);
        }
        bool online = IsOnline(data, b.Account, b.Name);
        bool jobChange = b.Job != currentJob;
        string command = jobChange
            ? $"account {b.Account} profession {b.Name} {b.Job} {b.Branch} {b.Awakening}"
            : $"account {b.Account} grow {b.Name} {b.Branch} {b.Awakening}";
        // 命令层的 profession 会拒绝在线账号；这里提前给出可操作的中文提示，避免先执行再报错。
        if (jobChange && online)
            return RejectWrite(http, data, "career-transfer", b.Account, b.Name, command,
                "角色在线：更换基础职业须先回到选角（可先点「踢回选角」再提交）");
        return await CareerRun(http, data, "career-transfer", b.Account, b.Name, command, online);
    }

    static async Task<IResult> CareerReset(HttpContext http, IGmWebData data, NameBody b)
    {
        if (Invalid(b.Account, b.Name, b.Confirm) is { } bad) return bad;
        if (FindCharacter(data, b.Account, b.Name) is not { } character)
            return RejectWrite(http, data, "skill-reset", b.Account, b.Name, "", "角色不存在，请刷新账号名册");
        string skills = data.Command($"account {b.Account} skill-list {b.Name}");
        if (!skills.StartsWith("OK ", StringComparison.Ordinal)) return Reply(skills);
        bool initialized;
        try
        {
            using var document = JsonDocument.Parse(skills[3..]);
            initialized = document.RootElement.GetProperty("initialized").GetBoolean();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return Bad("技能数据格式无效：" + ex.Message);
        }
        if (!initialized)
            return RejectWrite(http, data, "skill-reset", b.Account, b.Name, "", "该角色技能树尚未初始化：请先进入一次角色，再重置技能点");
        int branch = character.GrowType & 15, awakening = character.GrowType >> 4;
        string command = $"account {b.Account} grow {b.Name} {branch} {awakening}";
        return await CareerRun(http, data, "skill-reset", b.Account, b.Name, command, IsOnline(data, b.Account, b.Name));
    }

    // 执行职业/技能写命令并审计；成功且角色在线时让它回到选角，重新进入后按新的职业与技能树投影。
    static async Task<IResult> CareerRun(HttpContext http, IGmWebData data, string action, string account, string name, string command, bool online)
    {
        string before = data.Command($"account {account} show {name}");
        string result = data.Command(command);
        bool ok = result.StartsWith("OK ", StringComparison.Ordinal);
        string note = "";
        if (ok && online)
        {
            bool returned = await data.ForceReturnAsync(account, name);
            note = returned ? "已让角色回到选角，重新进入后按新的职业/技能树投影。" : "在线会话未能自动小退，请手动回选角后重新进入。";
            data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "force-return", account + "/" + name,
                "force-return（" + action + " 后刷新投影）", returned, "", "", returned ? "OK 已回到选角" : "ERR 未能回到选角"));
        }
        string after = ok ? data.Command($"account {account} show {name}") : "";
        data.Audit.Append(new(DateTimeOffset.Now, Operator(http), action, account + "/" + name, command, ok, before, after, note + result));
        return Reply(result, note.Length != 0);
    }

    // 发放物品的强化/增幅复核：普通装备 0–31 且可增幅，工会勋章 0–20 且不能增幅；
    // 增幅等级 0–31，属性为空/「无增幅」时等级须为 0；合法时输出命令参数 amp:<类型1-4>:<等级>。
    static IResult? GrantItemInvalid(IGmWebData data, int itemId, int upgrade, string? legacyAmp, string? attribute, int? ampLevel, out string ampToken)
    {
        ampToken = "";
        if (upgrade < 0) return Bad("强化等级须在 0–31");
        string info = data.Command($"item-info {itemId}");
        if (!info.StartsWith("OK ", StringComparison.Ordinal)) return Reply(info);
        string kind;
        int maxUpgrade;
        bool amplifiable;
        try
        {
            using var document = JsonDocument.Parse(info[3..]);
            var root = document.RootElement;
            kind = root.TryGetProperty("kind", out var kindValue) ? kindValue.GetString() ?? "" : "";
            maxUpgrade = root.TryGetProperty("maxUpgrade", out var maxValue) && maxValue.ValueKind == JsonValueKind.Number
                ? maxValue.GetInt32() : 0;
            amplifiable = root.TryGetProperty("amplifiable", out var flag) && flag.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return Bad("物品信息格式无效，请重新校验物品");
        }
        if (upgrade > maxUpgrade)
            return Bad(kind switch
            {
                "GuildMedal" => "工会勋章强化等级最大 " + maxUpgrade,
                "Equipment" => "强化等级最大 " + maxUpgrade,
                _ => "该物品不能设置强化等级"
            });
        // 旧 amp 字符串（amp:<类型>:<异次元值>）优先，保持既有调用方语义；新字段只在未给 amp 时生效。
        if (legacyAmp is not null) { ampToken = legacyAmp; return null; }
        int level = ampLevel ?? 0;
        if (level is < 0 or > 31) return Bad("增幅等级须在 0–31");
        bool none = string.IsNullOrWhiteSpace(attribute) || attribute is "无" or "无增幅" or "none";
        if (none)
        {
            if (level != 0) return Bad("增幅属性为「无」时增幅等级须为 0");
            return null;
        }
        int type = attribute switch
        {
            "力量" or "strength" => 3,
            "智力" or "intelligence" => 4,
            "体力" or "vitality" => 1,
            "精神" or "spirit" => 2,
            _ => 0
        };
        if (type == 0) return Bad("增幅属性只能是 无增幅、力量、智力、体力 或 精神");
        if (!amplifiable)
            return Bad(kind == "GuildMedal" ? "工会勋章不能设置增幅属性" : "只有普通装备可以设置增幅属性");
        if (level == 0) return Bad("选择增幅属性时增幅等级须在 1–31");
        ampToken = $"amp:{type}:{level}";
        return null;
    }

    internal sealed record QuestActionBody(string Account, string Name, int Quest, string Action, bool? Confirm);
    internal sealed record CareerTransferBody(string Account, string Name, int Job, int Branch, int Awakening, bool? Confirm);

    static Dictionary<string, object?> DebugState(IGmWebData data, string? account = null)
    {
        bool? Flag(string command, string property)
        {
            string result = data.Command(command);
            if (!result.StartsWith("OK ", StringComparison.Ordinal)) return null;
            try
            {
                using var document = JsonDocument.Parse(result[3..]);
                return document.RootElement.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? value.GetBoolean() : null;
            }
            catch (JsonException) { return null; }
        }
        string[]? selections = null;
        JsonElement? companionTiers = null, companionProfiles = null, supportedCompanions = null, unavailableCompanions = null;
        string companion = data.Command("support-companion");
        if (companion.StartsWith("OK ", StringComparison.Ordinal))
        {
            try
            {
                using var document = JsonDocument.Parse(companion[3..]);
                if (document.RootElement.TryGetProperty("supportCompanionTiers", out var tiers) && tiers.ValueKind == JsonValueKind.Object)
                    companionTiers = tiers.Clone();
                if (document.RootElement.TryGetProperty("profiles", out var profiles) && profiles.ValueKind == JsonValueKind.Array)
                    companionProfiles = profiles.Clone();
                if (document.RootElement.TryGetProperty("supportedCompanions", out var supported) && supported.ValueKind == JsonValueKind.Array)
                    supportedCompanions = supported.Clone();
                if (document.RootElement.TryGetProperty("unavailableCompanions", out var unavailable) && unavailable.ValueKind == JsonValueKind.Array)
                    unavailableCompanions = unavailable.Clone();
                if (document.RootElement.TryGetProperty("supportCompanions", out var values) && values.ValueKind == JsonValueKind.Array &&
                    values.EnumerateArray().All(value => value.ValueKind == JsonValueKind.String &&
                        value.GetString() is "wangfugui" or "guangbing" or "female-crusader" or "enchantress"))
                {
                    selections = values.EnumerateArray().Select(value => value.GetString()!).ToArray();
                }
                else if (document.RootElement.TryGetProperty("supportCompanion", out var value) && value.ValueKind == JsonValueKind.String &&
                    value.GetString() is "off" or "wangfugui" or "guangbing" or "female-crusader" or "enchantress")
                    selections = value.GetString() == "off" ? [] : [value.GetString()!];
            }
            catch (JsonException) { }
        }
        return new()
        {
            ["infiniteFatigue"] = account is null ? null : Flag($"account {account} infinite-fatigue", "infiniteFatigue"),
            ["ignoreAbsoluteExpiration"] = Flag("cash-shop-expiration", "ignoreAbsoluteExpiration"),
            ["ignoreUsablePeriod"] = Flag("cash-shop-usable-period", "ignoreUsablePeriod"),
            ["premiumPcRoom"] = Flag("pc-room", "premiumPcRoom"),
            ["supportCompanion"] = selections is null ? null : selections.FirstOrDefault(name => name != "guangbing") ?? selections.FirstOrDefault() ?? "off",
            ["supportCompanions"] = selections,
            ["supportedCompanions"] = supportedCompanions,
            ["unavailableCompanions"] = unavailableCompanions,
            ["supportCompanionTiers"] = companionTiers,
            ["profiles"] = companionProfiles,
            ["supportAuxiliary"] = selections is null ? null : selections.FirstOrDefault(name => name != "guangbing") ?? "off",
            ["supportSynergies"] = selections?.Where(name => name == "guangbing").ToArray(),
            ["supportAuxiliaryLimit"] = 1,
            ["supportSynergyLimit"] = 2,
            ["summonWangFugui"] = selections?.Contains("wangfugui"),
            ["summonGuangbing"] = selections?.Contains("guangbing"),
            ["summonFemaleCrusader"] = selections?.Contains("female-crusader"),
            ["summonEnchantress"] = selections?.Contains("enchantress")
        };
    }

    internal sealed record MailItemBody(string Account, string Name, int ItemId, int Count, int Upgrade, int Refine, string? Amp, bool? Confirm, bool? Unseal = null, int? Ability = null, bool? ClearPeriod = null, int? Expire = null, int? Quality = null, string? AmpAttribute = null, int? AmpLevel = null);
    internal sealed record MailSetBody(string Account, string Name, int SetIndex, int Upgrade, int Refine, bool? Confirm, int[]? Members = null);
    internal sealed record MailGoldBody(string Account, string Name, long Gold, string? Text, bool? Confirm);
    internal sealed record KickBody(string Account, string? Name, bool? Confirm);
    internal sealed record NoticeBody(string? Text, bool? Confirm);
    internal sealed record GoldBody(string Account, string Name, long Gold, bool? Confirm);
    internal sealed record CurrencyBody(string Account, string Name, string Key, string Op, long Amount, bool? Confirm);
    internal sealed record LevelBody(string Account, string Name, int Level, bool? Confirm);
    internal sealed record JobBody(string Account, string Name, int Branch, int Awakening, bool? Confirm, int? Job = null);
    internal sealed record BlackDiamondBody(string Account, string Name, int Days, bool? Confirm);
    internal sealed record ExpertJobBody(string Account, string Name, int Type, int Level, bool? Confirm);
    internal sealed record DebugBody(string Key, string Value, bool? Confirm, string? Account = null);
    internal sealed record SupportCompanionsBody(string[]? Companions, Dictionary<string, string>? Tiers, bool? Confirm);

    // 物品分页：page/pageSize（pageSize 1–200，默认 50）；兼容旧的 offset。命令偏移参数写成 "偏移/每页条数"。
    // /api/items/search 与 /filter 的扩展参数（都可省略，省略时与旧版完全一致）：
    //   tags=coat,pants,creature@e,g:pet   多分类并集（@e 只要装备，@s 只要道具）
    //   kind=e|s   sub=katana,beamsword   real=1（隐藏占位模板）   sort=id|-id|level|-level|rarity|-rarity|name
    // 转成 item-search 关键字区的 tags:/kind:/sub:/real:/sort: 选项，由命令端严格校验。
    // item-search / item-filter 关键字区的扩展选项（与 job:/grow: 同写法，空格写成 _）；全空时不追加任何 token。
    internal static string? SearchOptionTokens(string? tags, string? kind, string? sub, string? real, string? sort, out string extra)
    {
        extra = "";
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(tags))
        {
            if (!Regex.IsMatch(tags, @"^[^\p{C},]{1,80}(,[^\p{C},]{1,80}){0,63}$")) return "tags 无效";
            parts.Add("tags:" + tags.Replace(' ', '_'));
        }
        if (!string.IsNullOrEmpty(kind))
        {
            if (kind is not ("e" or "s" or "equipment" or "stackable")) return "kind 须为 e 或 s";
            parts.Add("kind:" + kind);
        }
        if (!string.IsNullOrEmpty(sub))
        {
            if (!Regex.IsMatch(sub, "^[a-z0-9 _]{1,40}(,[a-z0-9 _]{1,40}){0,63}$")) return "sub 无效";
            parts.Add("sub:" + sub.Replace(' ', '_'));
        }
        if (!string.IsNullOrEmpty(real))
        {
            if (real is not ("1" or "0" or "true" or "false")) return "real 须为 1 或 0";
            parts.Add("real:" + real);
        }
        if (!string.IsNullOrEmpty(sort))
        {
            if (sort is not ("id" or "-id" or "level" or "-level" or "rarity" or "-rarity" or "name")) return "sort 无效";
            parts.Add("sort:" + sort);
        }
        extra = parts.Count == 0 ? "" : " " + string.Join(' ', parts);
        return null;
    }

    // 物品分页：page/pageSize 优先，缺省回退 offset；每页 1–200，默认 50。命令端写成「偏移/每页条数」。
    static string PageToken(int? offset, int? page, int? pageSize)
    {
        int size = Math.Clamp(pageSize ?? 50, 1, 200);
        int start = page is { } p ? (Math.Clamp(p, 1, 100000) - 1) * size : Math.Clamp(offset ?? 0, 0, 1_000_000);
        return $"{start}/{size}";
    }

    // 物品详情：旧 item-info 只有 11 个字段，这里并入同一份 PVF 脚本解析出的图标、说明、属性行、品级与套装效果，
    // 供物品详情面板一次请求拿全（预览原始字段仍完整放在 preview 里）。
    static IResult ItemDetail(IGmWebData data, int id)
    {
        string info = data.Command($"item-info {id}");
        if (!info.StartsWith("OK ", StringComparison.Ordinal) || data.ItemPreview(id) is not { } preview) return Reply(info);
        JsonElement detail;
        Dictionary<string, object?> fields = [];
        try
        {
            using var document = JsonDocument.Parse(info[3..]);
            foreach (var property in document.RootElement.EnumerateObject()) fields[property.Name] = property.Value.Clone();
            detail = JsonSerializer.SerializeToElement(preview);
        }
        catch (JsonException) { return Reply(info); }
        fields["icon"] = detail.TryGetProperty("hasIcon", out var icon) && icon.ValueKind == JsonValueKind.True;
        fields["description"] = detail.TryGetProperty("explain", out var explain) && explain.ValueKind == JsonValueKind.String ? explain.GetString() ?? "" : "";
        foreach (string key in new[] { "stats", "grade", "durability", "price", "trade", "attachType", "weaponSub", "expiration", "enchant", "avatarAbility", "skillBonus", "booster" })
            if (detail.TryGetProperty(key, out var value)) fields[key] = value.Clone();
        if (detail.TryGetProperty("setBonus", out var set) && set.ValueKind == JsonValueKind.Object)
        {
            fields["setIndex"] = set.TryGetProperty("index", out var index) ? index.Clone() : 0;
            fields["setName"] = set.TryGetProperty("name", out var name) ? name.Clone() : "";
            fields["setBonus"] = set.Clone();
        }
        fields["preview"] = detail.Clone();
        return Results.Json(new { ok = true, data = fields });
    }

    static bool Keyword(string value) => value.Length <= 40 && value.All(c => !char.IsControl(c));

    static IResult? Invalid(string account, string name, bool? confirm) =>
        !Token.IsMatch(account ?? "") || !Token.IsMatch(name ?? "") ? Bad("账号或角色名无效") :
        confirm != true ? Bad("需要二次确认") : null;

    // 账号租约被占用（并发写同一账号）是可重试的冲突，返回 409 而不是参数错误 400。
    static IResult Bad(string message) => Results.Json(new { ok = false, error = message },
        statusCode: message.Contains("账号正在使用", StringComparison.Ordinal) ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest);

    static string Operator(HttpContext http) => "本机 " + http.Connection.RemoteIpAddress + ":" + http.Connection.RemotePort;

    // 执行写命令并审计：前后摘要取自只读命令（如钱包/概要），结果截断记录。
    static IResult Run(HttpContext http, IGmWebData data, string action, string account, string name, string command,
        string? snapshot, Func<string>? execute = null)
    {
        string before = snapshot is null ? "" : data.Command(snapshot);
        string result = execute is null ? data.Command(command) : execute();
        bool ok = result.StartsWith("OK ", StringComparison.Ordinal);
        string after = ok && snapshot is not null ? data.Command(snapshot) : "";
        if (ok && action.StartsWith("mail-", StringComparison.Ordinal)) data.NotifyMailArrived(account, name);
        data.Audit.Append(new(DateTimeOffset.Now, Operator(http), action, account + "/" + name, command, ok, before, after, result));
        return Reply(result);
    }

    // "OK {json}" 返回 data，"OK 文本" 返回 text，"ERR …" 返回 400。
    internal static IResult Reply(string result, bool returned = false)
    {
        if (result.StartsWith("OK ", StringComparison.Ordinal))
        {
            string body = result[3..];
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    return returned ? Results.Json(new { ok = true, data = document.RootElement.Clone(), returned = true }) : Results.Json(new { ok = true, data = document.RootElement.Clone() });
            }
            catch (JsonException) { }
            return returned ? Results.Json(new { ok = true, text = body, returned = true }) : Results.Json(new { ok = true, text = body });
        }
        return Bad(result.StartsWith("ERR ", StringComparison.Ordinal) ? result[4..] : result);
    }

    // 内嵌静态资源：只允许白名单文件名。
    static class Assets
    {
        public static string Text(string file)
        {
            using var stream = typeof(GmWebServer).Assembly.GetManifestResourceStream("DfoServer.GmWeb." + file)
                ?? throw new InvalidDataException("程序集缺少内嵌 GM 资源：" + file);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        public static byte[] Bytes(string file)
        {
            using var stream = typeof(GmWebServer).Assembly.GetManifestResourceStream("DfoServer.GmWeb." + file)
                ?? throw new InvalidDataException("程序集缺少内嵌网页资源：" + file);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }
    }
}
