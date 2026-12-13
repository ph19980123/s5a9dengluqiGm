// 再战魔界（S5A9 / 95JP 客户端）自建服务器登录器  Ver1.7
//
// 设计要点（全部来自反编译官方 DnfLauncher.Web.dll 的 GameLauncher.cs）：
//   1) 95JP.dll 的启动门禁 = 环境变量 S5A9_LAUNCHER_SESSION（任意 32 位 GUID 即可）；
//   2) 真正让客户端用“自建服登录”的是启动票据（命令行参数）：
//        99?<host>?<port>?<account>?<md5(password) 小写 hex>?1?0?0?0?0?0?2?0?0?0?0
//      没有票据时客户端发零售登录帧，服务端 NativeLoginRequest 会抛 "Login field bounds"；
//   3) 环境变量 S5A9_CLIENT_WEB_PORT 官方硬编码 23104，本登录器用配置值（现为 15104）覆盖。
//
// v1.2：客户端路径选择与校验、GM 网页入口、四端口自检、公告读取、完整性清单、记住密码、浅/深色。
// v1.3：内置注册 / 改密（直连 GM 工作台 23103，令牌可配、掩码可切换），改密前用原生登录探针
//       校验旧密码、改密后用新密码复验；错误分型文案、输入校验、重复启动处理、DPI 等比缩放、
//       配置原子写、关闭记住密码即清盘。
// v1.4：服务端双令牌 —— gmToken（全权：GM 网页 + 所有 GM 接口）与 registerToken（只允许
//       GET /api/accounts + POST register/password）。注册/改密优先用注册令牌，未配置则回退全权令牌；
//       注册令牌绝不出现在 URL / 日志明文 / 截图；403 按令牌角色分型提示。
//       注：v1.7 起登录器只保留注册令牌，gmToken / 全权令牌已按用户要求整体移除（见 v1.7 行）。
// v1.5：账号必须先注册（登录前用注册令牌单账号查询预判，404 直接拦下不拉 ARAD）；注册限速 429
//       按 resetAt 换算本地时间显示；单账号查询新契约兼容（裸数组 / {ok,data}）。
// v1.6：注册限速改成「出口 IP + 设备标识」分桶 —— 取主网卡 MAC → SHA256 前 16 hex 作 deviceId，
//       注册/改密请求带 X-Device-Mac；GM 工作台改用管理员口令登录（挑战-响应），
//       gmUrl 默认 http://host:23103/gm/ 不再拼 ?k=，历史配置里的 ?k= 启动时自动清理。
//
// 说明：注册/改密只能走 GM 工作台 23103（15104 是客户端内嵌网页/充值口，/api/accounts 返回 403）。
//
// v1.7：皮肤体系（Skin\ 全自绘：深/浅色 + 壁纸、卡片布局、标题栏 chip：居中/壁纸/主题）；
//       启动崩溃自愈（TEMP 写入被拒时回退到 %LOCALAPPDATA%\S5A9Launcher\temp）+ 全局异常兜底写
//       %LOCALAPPDATA%\S5A9Launcher\crash.log；构建后强制校验 Authenticode 签名（见 Startup.cs）；
//       移除「全权令牌」（只留注册令牌，GM 设置里默认明文可见 + 复制），GM 工作台改用管理员口令登录。
//
// v1.8：改密必须先证明知道旧口令 —— 客户端先走 15101 原生握手本地校验（旧密码错就当场拦住，
//       一个写请求都不发），通过后再带 oldPassword 提交；服务端校验是第二道防线。
//       password 落盘改 DPAPI（CurrentUser + 固定 entropy，旧明文配置自动迁移）；
//       gmPort 遗留 23102 统一回 23103 并落盘；全部自绘控件补 AccessibleName（UIA 可按名点按钮）；
//       新增无 UI 自检入口 --auth-check / --gm-contract（tools\verify-v18.ps1 用）。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Draw = S5A9LauncherUI.Draw;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class Program
{
    internal const string AppTitle = "再战魔界 · S5A9 登录器";
    internal const string AppVersion = "1.15.4";
    internal const string DefaultClientDir = @"E:\BaiduNetdiskDownload\再战魔界-正式服客户端-20261203";
    // v1.7：全权令牌（原 DefaultGmToken）已移除，登录器只认注册令牌这一种身份
    internal const string DefaultRegisterToken = "<REGISTER_TOKEN>";
    internal const int DefaultWebPort = 15104;  // 客户端内嵌网页/充值页（服务端 --recharge-web-port=15104；23104 已被安全组 DROP）
    internal const int LegacyWebPort = 23104;   // 旧端口，读到配置里的它就自动迁移到 15104
    internal const int DefaultGmPort = 23103;   // GM 工作台（v1.10 起 HTTPS/TLS1.3，注册/改密唯一入口）
    internal const int LegacyGmPort = 23102;    // 旧端口（安全组里是关的），读到就统一回 23103
    internal const int GmApiPort = 23103;       // 15104 上 /api/accounts 返回 403，写死给提示文案用

    // v1.15：在线状态感知的两个自测钩子（只影响"能不能开游戏"的判定与公告来源，不改变任何业务逻辑）
    //   --sim-offline      假装 15100/15101 都不通（截图 / verify 断言用）
    //   --sim-online       假装都通（无服务端时也能拍"恢复后"的截图）
    //   --notice-file=P    公告改读本地 JSON（不依赖真实服务器的维护状态）
    internal static bool SimOffline;
    internal static bool SimOnline;
    internal static string NoticeFile = "";

    /// <summary>开发用：--scale=1.25 / 1.5 等比放大整个窗口，用于在 100% DPI 机器上验证 125%/150% 布局。</summary>
    internal static float UiScale = 1f;

    /// <summary>v1.8：--ui-selfcheck 模式（不弹首启/自安装对话框，纯离线建窗）。</summary>
    internal static bool SelfCheckMode;

    [STAThread]
    private static void Main(string[] args)
    {
        foreach (var a in args)
        {
            if (a.StartsWith("--scale=", StringComparison.OrdinalIgnoreCase) &&
                float.TryParse(a[8..], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var s) && s >= 0.75f && s <= 2.5f)
            {
                UiScale = s;
            }
        }

        // v1.15：在线状态自测钩子（必须在 Cli.Run 之前解析，--gate-check 也要吃到）
        foreach (var a in args)
        {
            if (a.Equals("--sim-offline", StringComparison.OrdinalIgnoreCase)) SimOffline = true;
            else if (a.Equals("--sim-online", StringComparison.OrdinalIgnoreCase)) SimOnline = true;
            else if (a.StartsWith("--notice-file=", StringComparison.OrdinalIgnoreCase)) NoticeFile = Program.ResolvePath(a[14..].Trim('"'));
        }

        // v1.8 无 UI 自检入口：不建窗体、不拉 ARAD、结果可被脚本判定（tools\verify-v18.ps1 调用）。
        // 只认白名单，其余参数照旧忽略，保证双击启动的行为不变。
        var cli = Cli.Run(args);
        if (cli >= 0)
        {
            Environment.ExitCode = cli;
            return;
        }

        // v1.7 崩溃修复：EnableVisualStyles() 要往 %TEMP% 写激活上下文清单（*.ivu），该目录写入被拒时
        // 会抛 UnauthorizedAccessException 把进程直接打死在 Main 里（真机已复现）。这里先真写文件探测 TEMP，
        // 不可写就兜底到 %LOCALAPPDATA%\S5A9Launcher\temp；再把初始化整段包进 try/catch —— 任何异常都不许退出。
        StartupHooks.PrepareTemp();
        StartupHooks.InstallGlobalHandlers();

        try
        {
            ApplicationConfiguration.Initialize();
        }
        catch (Exception ex)
        {
            StartupHooks.Note("[启动自检] 视觉样式/DPI 初始化失败（已忽略，继续启动）：" + StartupHooks.OneLine(ex));
            try { Application.EnableVisualStyles(); }
            catch (Exception ex2) { StartupHooks.Note("[启动自检] EnableVisualStyles 重试仍失败（已忽略）：" + StartupHooks.OneLine(ex2)); }
            try { Application.SetCompatibleTextRenderingDefault(false); } catch { }
        }

        try
        {
            var form = new LauncherForm();
            form.Shown += (_, __) => { form.FlushStartupNotes(); form.OfferSelfInstall(); };
            Application.Run(form);
        }
        catch (Exception ex)
        {
            StartupHooks.ReportFatal(ex, "主窗体（Program.Main）");
        }
    }

    /// <summary>GM 工作台地址（v1.6 起不带 ?k= 令牌：/gm/ 走管理员口令登录，令牌只在 API 头里用）。
    /// v1.10：23103 已改 HTTPS（TLS1.3），这里固定 https://。</summary>
    internal static string BuildGmUrl(string host, int port) => "https://" + host + ":" + port + "/gm/";
    /// <summary>v1.15：命令行里的相对路径一律按 exe 所在目录解析（--notice-file 等），不受调用方 CWD 影响。</summary>
    internal static string ResolvePath(string p)
        => string.IsNullOrWhiteSpace(p) || Path.IsPathRooted(p) ? p : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, p));

    /// <summary>把历史配置里带 ?k= 的 GM 地址清成干净 URL（只去 query，不动令牌字段）。
    /// v1.10：历史 <c>http://…:23103/gm/</c> 自动升级成 <c>https://</c>（同端口换协议，不动 host/port），
    /// 免得老配置升级后还往 HTTPS 口发明文、被服务端直接断连。</summary>
    internal static string CleanGmUrl(string url)
    {
        var u = (url ?? "").Trim();
        if (u.Length == 0) return u;
        if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            u = "https://" + u.Substring("http://".Length);
        else if (!u.Contains("://", StringComparison.Ordinal))
            u = "https://" + u;
        var q = u.IndexOf('?');
        if (q >= 0) u = u.Substring(0, q);
        if (!u.EndsWith("/", StringComparison.Ordinal)) u += "/";
        return u;
    }
}

/// <summary>设备标识（v1.6）：取主网卡 MAC → 归一化 12 位小写 hex → SHA256 前 16 hex。
/// 只用于注册限速分桶（服务端 X-Device-Mac），真实 MAC 不落盘、不进日志。</summary>
internal static class DeviceIdentity
{
    internal static string Value = "";
    internal static bool Ok => Value.Length == 16;
    internal static string? MacHint = null;

    private static readonly string[] VirtualHints =
    {
        "virtual", "vmware", "virtualbox", "hyper-v", "vethernet", "tap", "tun",
        "loopback", "npcap", "wintun", "wireguard", "openvpn", "bluetooth", "teredo",
        "isatap", "6to4", "docker", "wsl", "zerotier", "tailscale", "vpn",
    };

    internal static void Detect()
    {
        try
        {
            var best = new List<NetworkInterface>();
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback
                    || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                var mac = ni.GetPhysicalAddress();
                if (mac is null || mac.GetAddressBytes().Length != 6) continue;
                if (mac.GetAddressBytes().All(b => b == 0)) continue;

                var label = (ni.Name + " " + ni.Description).ToLowerInvariant();
                if (VirtualHints.Any(h => label.Contains(h, StringComparison.Ordinal))) continue;

                var hasV4 = ni.GetIPProperties().UnicastAddresses
                    .Any(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                              && !System.Net.IPAddress.IsLoopback(a.Address));
                if (!hasV4) continue;
                best.Add(ni);
            }

            // 优先有默认网关的（就是真正出网那张卡），其次第一张
            var pick = best.FirstOrDefault(n => n.GetIPProperties().GatewayAddresses.Count > 0) ?? best.FirstOrDefault();
            if (pick is null)
            {
                Value = "";
                MacHint = null;
                return;
            }

            var hex = Convert.ToHexString(pick.GetPhysicalAddress().GetAddressBytes()).ToLowerInvariant();
            MacHint = pick.Name + "/" + pick.NetworkInterfaceType;
            using var sha = System.Security.Cryptography.SHA256.Create();
            var digest = Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(hex))).ToLowerInvariant();
            Value = digest.Substring(0, 16);
        }
        catch
        {
            Value = "";
            MacHint = null;
        }
    }
}

/// <summary>原子写：先写 .tmp 再替换，避免崩溃/断电留下半截文件。</summary>
internal static class AtomicFile
{
    public static void WriteAllText(string path, string text)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        try
        {
            if (File.Exists(path)) File.Replace(tmp, path, null, true);
            else File.Move(tmp, path);
        }
        catch
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch
            {
                try { File.Delete(tmp); } catch { }
                throw;
            }
        }
    }
}

/// <summary>客户端目录下的 client.ini 与 launcher.json 读写（写回前备份并保留未知键，落盘原子）。</summary>
internal sealed class ClientConfig
{
    public string ClientDir { get; }
    public string ExePath => Path.Combine(ClientDir, "ARAD.exe");
    public string IniPath => Path.Combine(ClientDir, "client.ini");
    public string JsonPath => Path.Combine(ClientDir, "launcher.json");

    public string Host { get; set; } = "<YOUR_HOST>";
    public int ChannelPort { get; set; } = 15100;
    public int GamePort { get; set; } = 15101;
    public int WebPort { get; set; } = Program.DefaultWebPort;
    public int GmPort { get; set; } = Program.DefaultGmPort;

    /// <summary>v1.8：launcher.json 里读到过期的 GM 端口（历史 gmPort=23102 / gmWebPort=23102）时为 true，
    /// 由主窗体在启动收口时把文件改写一次（写回 23103 + 清掉打架的 gmPort），之后不再重复迁移。</summary>
    public bool GmPortMigrated { get; private set; }

    /// <summary>v1.12：生成器路径（可选覆盖）。launcher.json 里叫 <c>generator.path</c>（相对路径按 exe 目录解析）；
    /// 兼容 v1.9 的顶层 <c>generatorPath</c> 与 <c>client.generatorPath</c>。</summary>
    public string GeneratorPath { get; private set; } = "";

    /// <summary>v1.12：起生成器时是否把 host / 游戏端口 / GM 端口作为参数传过去。
    /// 默认 false —— S5A9Gen 的 GUI 把 argv[1] 当 preset 文件路径，无脑传参会报「找不到参数文件」。</summary>
    public bool GeneratorPassServerArgs { get; private set; }

    /// <summary>v1.10：期望的 GM 工作台叶子证书 SHA-256（可选指纹固定）。
    /// 读 <c>launcher.json → gm.certSha256</c>（也兼容 <c>server.gmCertSha256</c>）；空 = 只做链校验。</summary>
    public string GmCertSha256 { get; private set; } = "";

    private ClientConfig(string dir) => ClientDir = dir;

    public static ClientConfig Load(string dir)
    {
        var cfg = new ClientConfig(dir);
        try
        {
            if (File.Exists(cfg.JsonPath))
            {
                var root = JsonNode.Parse(File.ReadAllText(cfg.JsonPath, Encoding.UTF8));
                // v1.12：生成器路径。优先 launcher.json → generator.path（新口径），兼容旧顶层 generatorPath / client.generatorPath
                cfg.GeneratorPath = (root?["generator"]?["path"]?.ToString()
                                     ?? root?["generatorPath"]?.ToString()
                                     ?? root?["client"]?["generatorPath"]?.ToString() ?? "").Trim();
                var passArgs = root?["generator"]?["passServerArgs"];
                cfg.GeneratorPassServerArgs = passArgs is not null && passArgs.GetValueKind() == System.Text.Json.JsonValueKind.True;
                // v1.10：证书指纹固定（顶层 gm.certSha256 / server.gmCertSha256 都认，大小写不敏感）
                cfg.GmCertSha256 = (root?["gm"]?["certSha256"]?.ToString()
                                    ?? root?["server"]?["gmCertSha256"]?.ToString()
                                    ?? root?["gmCertSha256"]?.ToString() ?? "").Trim().ToLowerInvariant();
                var srv = root?["server"];
                if (srv is not null)
                {
                    cfg.Host = srv["host"]?.ToString() ?? cfg.Host;
                    cfg.ChannelPort = ReadInt(srv["channelPort"], cfg.ChannelPort);
                    cfg.GamePort = ReadInt(srv["gamePort"], cfg.GamePort);

                    // v1.8：老版本往 server 里写过 gmPort（23102，安全组已关），它和 gmWebPort 是同一个东西。
                    // 规则：gmWebPort 优先；只有 gmPort 时才用它；任何一个读到 23102 → 内存里统一 23103 并标记迁移。
                    var webNode = srv["gmWebPort"];
                    var legacyNode = srv["gmPort"];
                    int web = ReadInt(webNode, 0);
                    int legacy = ReadInt(legacyNode, 0);
                    if (web > 0) cfg.GmPort = web;
                    else if (legacy > 0) cfg.GmPort = legacy;
                    if (cfg.GmPort == Program.LegacyGmPort) cfg.GmPort = Program.DefaultGmPort;
                    // 文件里只要还留着「不是 23103」的 gmPort，就算历史脏值，需要落盘清理
                    if (legacyNode is not null && legacy != Program.DefaultGmPort) cfg.GmPortMigrated = true;
                    if (web == Program.LegacyGmPort) cfg.GmPortMigrated = true;
                }
            }
            else if (File.Exists(cfg.IniPath))
            {
                foreach (var line in File.ReadAllLines(cfg.IniPath, Encoding.UTF8))
                {
                    var t = line.Trim();
                    if (t.StartsWith("address=", StringComparison.OrdinalIgnoreCase)) cfg.Host = t[8..].Trim();
                    else if (t.StartsWith("port=", StringComparison.OrdinalIgnoreCase) && int.TryParse(t[5..].Trim(), out var p)) cfg.ChannelPort = p;
                }
            }
        }
        catch
        {
            // 配置坏了就用默认值，不影响启动
        }
        return cfg;
    }

    private static int ReadInt(JsonNode? node, int fallback) =>
        int.TryParse(node?.ToString(), out var v) && v > 0 && v <= 65535 ? v : fallback;

    public void Save()
    {
        WriteIni();
        WriteJson();
    }

    /// <summary>只改写 [server] 段的 address / port，其它键与注释原样保留。</summary>
    private void WriteIni()
    {
        Backup(IniPath);

        var list = new List<string>();
        if (File.Exists(IniPath))
        {
            try { list.AddRange(File.ReadAllLines(IniPath, Encoding.UTF8)); } catch { list.Clear(); }
        }
        if (list.Count == 0)
        {
            list.Add("[server]");
        }

        int secStart = list.FindIndex(l => l.Trim().Equals("[server]", StringComparison.OrdinalIgnoreCase));
        if (secStart < 0)
        {
            list.Insert(0, "[server]");
            secStart = 0;
        }

        int secEnd = list.Count;
        for (int i = secStart + 1; i < list.Count; i++)
        {
            if (list[i].TrimStart().StartsWith("[", StringComparison.Ordinal)) { secEnd = i; break; }
        }

        int addrIdx = -1, portIdx = -1;
        for (int i = secStart + 1; i < secEnd; i++)
        {
            var t = list[i].Trim();
            if (t.StartsWith("address=", StringComparison.OrdinalIgnoreCase)) addrIdx = i;
            else if (t.StartsWith("port=", StringComparison.OrdinalIgnoreCase)) portIdx = i;
        }

        if (addrIdx >= 0) list[addrIdx] = "address=" + Host;
        else { list.Insert(secEnd, "address=" + Host); secEnd++; }
        if (portIdx >= 0) list[portIdx] = "port=" + ChannelPort;
        else list.Insert(secEnd, "port=" + ChannelPort);

        AtomicFile.WriteAllText(IniPath, string.Join("\r\n", list) + "\r\n");
    }

    private void WriteJson()
    {
        JsonObject root;
        try
        {
            root = File.Exists(JsonPath)
                ? (JsonNode.Parse(File.ReadAllText(JsonPath, Encoding.UTF8)) as JsonObject ?? new JsonObject())
                : new JsonObject();
        }
        catch
        {
            root = new JsonObject();
        }

        Backup(JsonPath);

        root["version"] ??= "1.0.0";
        var srv = root["server"] as JsonObject ?? new JsonObject();
        srv["host"] = Host;
        srv["channelPort"] = ChannelPort;
        srv["gamePort"] = GamePort;
        srv["webPort"] = WebPort;
        srv["gmWebPort"] = GmPort;
        // v1.8：gmPort 是历史键，统一写成同一个值（23103），不再出现「gmPort=23102 / gmWebPort=23103」两个真相。
        srv["gmPort"] = GmPort;
        root["server"] = srv;

        var cli = root["client"] as JsonObject ?? new JsonObject();
        cli["executablePath"] = cli["executablePath"]?.ToString() is { Length: > 0 } p ? p : "ARAD.exe";
        cli["arguments"] ??= "";
        root["client"] = cli;

        var opt = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        AtomicFile.WriteAllText(JsonPath, root.ToJsonString(opt));
    }

    /// <summary>第一次覆盖前留一份 .bak，后续不再覆盖备份。</summary>
    private static void Backup(string path)
    {
        try
        {
            if (File.Exists(path) && !File.Exists(path + ".bak"))
                File.Copy(path, path + ".bak", true);
        }
        catch
        {
            // 备份失败不阻断写入
        }
    }
}

internal sealed record ManifestEntry(string Name, long Size, string Sha256);

/// <summary>客户端目录体检：文件存在性、完整性清单、公告。</summary>
internal static class ClientInspector
{
    public static (bool Ok, string Text) Validate(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return (false, "未选择客户端目录");
        if (!Directory.Exists(dir)) return (false, "目录不存在");
        var missing = new List<string>();
        foreach (var f in new[] { "ARAD.exe", "95JP.dll", "Script.pvf" })
        {
            if (!File.Exists(Path.Combine(dir, f))) missing.Add(f);
        }
        return missing.Count > 0 ? (false, "缺少 " + string.Join(" / ", missing)) : (true, "客户端已就绪");
    }

    public static List<ManifestEntry> LoadManifest(string dir)
    {
        var list = new List<ManifestEntry>();
        if (string.IsNullOrWhiteSpace(dir)) return list;
        var path = Path.Combine(dir, "client-managed.json");
        if (!File.Exists(path)) return list;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (root?["files"] is not JsonArray arr) return list;
            foreach (var node in arr)
            {
                if (node is null) continue;
                var name = node["name"]?.ToString() ?? node["path"]?.ToString();
                if (string.IsNullOrWhiteSpace(name)) continue;
                long size = 0;
                var sizeNode = node["size"] ?? node["length"];
                if (sizeNode is not null) long.TryParse(sizeNode.ToString(), out size);
                list.Add(new ManifestEntry(name!, size, node["sha256"]?.ToString() ?? ""));
            }
        }
        catch
        {
            // 清单坏了就当作没有
        }
        return list;
    }

    /// <summary>只比对大小（启动时用，快）。</summary>
    public static (int Total, int Bad, string Detail) CompareSizes(string dir, List<ManifestEntry> manifest)
    {
        if (manifest.Count == 0) return (0, 0, "未找到 client-managed.json");
        var bad = new List<string>();
        foreach (var e in manifest)
        {
            var path = Path.Combine(dir, e.Name);
            if (!File.Exists(path)) { bad.Add(e.Name + " 缺失"); continue; }
            var len = new FileInfo(path).Length;
            if (e.Size > 0 && len != e.Size) bad.Add(e.Name + " 大小 " + len + " ≠ " + e.Size);
        }
        var detail = "清单 " + manifest.Count + " 项，异常 " + bad.Count + " 项";
        if (bad.Count > 0) detail += "（" + string.Join("；", bad) + "）";
        return (manifest.Count, bad.Count, detail);
    }

    /// <summary>大小 + sha256 全量校验（点“检查客户端”时用，调用方放到后台线程）。</summary>
    public static (int Bad, string Detail, List<string> Lines) VerifyHashes(string dir, List<ManifestEntry> manifest)
    {
        var lines = new List<string>();
        int bad = 0;
        foreach (var e in manifest)
        {
            var path = Path.Combine(dir, e.Name);
            if (!File.Exists(path))
            {
                bad++;
                lines.Add("✗ " + e.Name + "：缺失");
                continue;
            }
            var info = new FileInfo(path);
            if (e.Size > 0 && info.Length != e.Size)
            {
                bad++;
                lines.Add("✗ " + e.Name + "：大小 " + info.Length + " ≠ 清单 " + e.Size + "（跳过 sha256）");
                continue;
            }
            if (string.IsNullOrWhiteSpace(e.Sha256))
            {
                lines.Add("· " + e.Name + "：大小一致（清单无 sha256）");
                continue;
            }
            try
            {
                using var fs = File.OpenRead(path);
                var actual = Convert.ToHexStringLower(SHA256.HashData(fs));
                if (string.Equals(actual, e.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    lines.Add("✓ " + e.Name + "：大小与 sha256 一致");
                }
                else
                {
                    bad++;
                    lines.Add("✗ " + e.Name + "：sha256 " + actual[..16] + "… ≠ 清单 " + e.Sha256[..Math.Min(16, e.Sha256.Length)] + "…");
                }
            }
            catch (Exception ex)
            {
                bad++;
                lines.Add("✗ " + e.Name + "：读取失败 " + ex.Message);
            }
        }
        return (bad, "清单 " + manifest.Count + " 项，异常 " + bad + " 项", lines);
    }

    /// <summary>公告：launcher.json 的 announcementsPath → 同目录 announcements.json / 公告.txt → Web\announcements.json。</summary>
    public static string LoadAnnouncement(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return "";
        var candidates = new List<string>();
        try
        {
            var lp = Path.Combine(dir, "launcher.json");
            if (File.Exists(lp))
            {
                var root = JsonNode.Parse(File.ReadAllText(lp, Encoding.UTF8));
                var ap = root?["announcementsPath"]?.ToString();
                if (!string.IsNullOrWhiteSpace(ap))
                    candidates.Add(Path.Combine(dir, ap.Replace('/', '\\')));
            }
        }
        catch
        {
            // 忽略：公告读不到就显示“暂无公告”
        }
        candidates.Add(Path.Combine(dir, "announcements.json"));
        candidates.Add(Path.Combine(dir, "公告.txt"));
        candidates.Add(Path.Combine(dir, "Web", "announcements.json"));

        foreach (var file in candidates)
        {
            if (!File.Exists(file)) continue;
            try
            {
                if (file.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var line in File.ReadAllLines(file, Encoding.UTF8))
                    {
                        if (line.Trim().Length > 0) return Clip(line.Trim(), 110);
                    }
                    continue;
                }

                var root = JsonNode.Parse(File.ReadAllText(file, Encoding.UTF8));
                JsonNode? first = null;
                if (root?["items"] is JsonArray items && items.Count > 0) first = items[0];
                else if (root is JsonArray arr && arr.Count > 0) first = arr[0];
                else if (root?["title"] is not null) first = root;
                if (first is null) continue;

                var title = first["title"]?.ToString() ?? first["text"]?.ToString();
                if (string.IsNullOrWhiteSpace(title)) continue;
                var date = first["date"]?.ToString();
                return Clip((string.IsNullOrWhiteSpace(date) ? "" : "[" + date + "] ") + title, 110);
            }
            catch
            {
                // 换下一个候选
            }
        }
        return "";
    }

    private static string Clip(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}

// ====================================================================== GM 工作台接口

internal sealed class GmException : Exception
{
    public int Status { get; }

    /// <summary>429（注册限速）时服务端给的窗口重置时间；按本地时区解析，解析不出为 null。</summary>
    public DateTimeOffset? ResetAt { get; init; }

    /// <summary>服务端原始响应体（&gt;=400 时尽量带上，日志排查用）。</summary>
    public string? Body { get; init; }

    public GmException(int status, string message) : base(message) => Status = status;
}

internal sealed record GmAccount(
    [property: JsonPropertyName("account")] string Account,
    [property: JsonPropertyName("revision")] int Revision,
    [property: JsonPropertyName("disabled")] bool Disabled,
    [property: JsonPropertyName("characters")] int Characters);

/// <summary>单账号查询结果（Ver1.5）：Exists=false 表示服务端 404（账号未注册）。</summary>
internal sealed record GmAccountLookup(bool Exists, int Revision, bool Disabled, string Nonce = "");

/// <summary>
/// GM 工作台（端口 23103）账号接口客户端。
/// 契约（2026-12-10 srv-gm 实测核定）：
/// · 只走 GM 工作台端口 23103（15104 是客户端内嵌网页/充值口，/api/accounts 一律 403，没有建号路由）；
/// · 必须带 X-GM-Token: &lt;token&gt; 且 X-GM-Request: 1；URL 必须带端口；令牌放 ?k= 只对 GET 有效；
/// · **不要设 Origin**（不设即 200；设错成无端口形式会 403）；Content-Type: application/json；
/// · register body = {account,password,confirm:true}（不需要 revision）；
/// · password body = {account,password,revision,confirm:true}，revision 必须先 GET /api/accounts 取；
/// · 401/403 与 400 语义不同：403＝令牌/请求头问题，400＝业务错误（账号已存在、revision 冲突…）。
/// GET /api/accounts 返回裸数组 [{account,disabled,revision,characters}]；POST 返回 {ok,data} 或 {ok:false,error}。
/// </summary>
internal sealed class GmClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _base;
    private readonly string _token;
    private readonly Action<string>? _log;
    private readonly string _deviceId;

    public string BaseUrl => _base;

    /// <summary>v1.7：只保留注册令牌这一种身份（全权令牌已按用户要求移除）。
    /// 403 的文案按"注册令牌越权"解释，不再有全权/注册两套说法。</summary>
    public GmClient(string host, int port, string token, Action<string>? log = null,
        string? deviceId = null)
    {
        _base = "https://" + host + ":" + port;
        _token = token ?? "";
        _log = log;
        _deviceId = deviceId ?? DeviceIdentity.Value;
        // v1.10：23103 走 HTTPS，信任实现统一在 GmTls（随包 CA 自定义链 + SAN + 可选指纹固定）。
        // 连接超时 4 s、整体超时 8 s：接口实测 46–61 ms，超过这个量级不是网络问题，日志里能看到耗时。
        _http = new HttpClient(GmTls.CreateHandler()) { Timeout = TimeSpan.FromSeconds(8) };
    }

    /// <summary>v1.10：GET /api/tls，并把接口报的 certSha256 与 TLS 层真实叶子证书交叉比对。
    /// 不一致说明有人给了假 JSON（中间人），直接抛错；一致则返回原始 JSON 供状态行/日志展示。</summary>
    public async Task<string> TlsInfoAsync()
    {
        var text = await SendAsync(Req(HttpMethod.Get, "/api/tls", null)).ConfigureAwait(false);
        string apiSha = "";
        try { apiSha = (JsonNode.Parse(text)?["certSha256"]?.ToString() ?? "").Trim().ToLowerInvariant(); }
        catch { /* 非 JSON：交给下面按不一致处理 */ }
        var tlsSha = (GmTls.LastLeafSha256 ?? "").ToLowerInvariant();
        if (apiSha.Length == 0 || tlsSha.Length == 0 || !string.Equals(apiSha, tlsSha, StringComparison.Ordinal))
        {
            var detail = (apiSha.Length == 0 ? "接口未给出 certSha256" : apiSha) + " vs TLS " + (tlsSha.Length == 0 ? "未取到" : tlsSha);
            _log?.Invoke("！/api/tls 交叉比对失败：" + detail);
            throw new GmException(0, "/api/tls 与 TLS 层证书不一致（疑似中间人）：接口报 " + GmTls.ShortPin(apiSha)
                                      + " vs 实际 " + GmTls.ShortPin(tlsSha)) { Body = text };
        }
        return text;
    }

    private HttpRequestMessage Req(HttpMethod method, string path, object? body)
    {
        var req = new HttpRequestMessage(method, _base + path);
        // 受限头只能用 TryAddWithoutValidation 加（HttpClient 默认会拒绝 X-GM-Request）
        // 注意：故意不设 Origin —— 实测不设即 200，设成不带端口的 SourceOrigin 反而 403。
        req.Headers.TryAddWithoutValidation("X-GM-Token", _token);
        req.Headers.TryAddWithoutValidation("X-GM-Request", "1");
        // v1.6：注册限速按「出口 IP + 设备标识」分桶；拿不到网卡时干脆不带这个头（服务端退回纯 IP 桶）
        if (_deviceId.Length > 0) req.Headers.TryAddWithoutValidation("X-Device-Mac", _deviceId);
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body);
            // v2.1.1：S5A9_GM_TRACE=1 时把请求体写日志（只用于抓包留证，口令一律打码）
            if (Environment.GetEnvironmentVariable("S5A9_GM_TRACE") == "1")
                _log?.Invoke("请求体 " + method.Method + " " + path + "：" + RedactSecret(json));
            req.Content = new StringContent(json, new UTF8Encoding(false), "application/json");
        }
        return req;
    }

    /// <summary>把请求体里的口令字段打码（trace 用，绝不把明文口令写进日志）。</summary>
    private static string RedactSecret(string json) =>
        System.Text.RegularExpressions.Regex.Replace(
            json,
            "(\"(?:password|newPassword|oldPassword|confirmPassword)\"\\s*:\\s*)\"[^\"]*\"",
            "$1\"***\"",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private async Task<string> SendAsync(HttpRequestMessage req)
    {
        var path = req.RequestUri?.AbsolutePath ?? "?";
        var method = req.Method.Method;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var resp = await _http.SendAsync(req).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            sw.Stop();
            var code = (int)resp.StatusCode;
            _log?.Invoke("HTTP " + method + " " + path + " → " + code + " / " + sw.ElapsedMilliseconds
                         + " ms（X-GM-Token " + (_token.Length > 0 ? "已带" : "空") + "，X-GM-Request: 1"
                         + "，X-Device-Mac " + (_deviceId.Length > 0 ? "=" + _deviceId : "未带") + "，未设 Origin）");
            if (code == 403)
            {
                // v2.1.1：403 保留响应体，上层按 error 码细分（device_required / ip_blocked / register_disabled）
                throw new GmException(code, "该注册令牌没有调用此接口的权限（403）——注册令牌只允许账号查询 / 注册 / 改密，"
                                            + "其它 GM 操作请用管理员口令登录 GM 工作台") { Body = text };
            }
            if (code == 401)
                throw new GmException(code, "GM 认证失败（401）——[GM 设置] 里核对注册令牌（令牌只走 23103 端口）");
            if (code == 429)
            {
                // 注册限速（每来源 IP 24h 最多 N 个）：解析 data.resetAt 并转成本地时间，绝不当成网络错误。
                var limit = ParseRateLimit(text);
                _log?.Invoke("限速：window=24h limit=" + limit.Limit + " source=" + (limit.Bucket ?? "ip")
                             + "，已用 " + limit.Used + "/" + limit.Limit
                             + (string.IsNullOrWhiteSpace(limit.Bucket) ? "" : "（bucket=" + limit.Bucket + "）")
                             + "（resetAt=" + (limit.RawResetAt ?? "未给出")
                             + (limit.ResetAt is null ? "" : " → 本地 " + FormatLocal(limit.ResetAt.Value)) + "）");
                throw new GmException(code, limit.Message) { ResetAt = limit.ResetAt, Body = text };
            }
            if (code == 404)
            {
                // 单账号查询：404 = 账号不存在（业务态，不是错误），把 body 里的 error 原文带上便于排查。
                var detail = TryReadRawError(text);
                _log?.Invoke("· HTTP 404（" + (detail ?? "无响应体") + "）");
                throw new GmException(code, detail is null ? "账号不存在（HTTP 404）" : "账号不存在：" + detail)
                { Body = text };
            }
            if (code >= 400)
            {
                var msg = TryReadError(text);
                throw new GmException(code, "GM 工作台返回错误：" + msg + "（HTTP " + code + "）") { Body = text };
            }
            return text;
        }
        catch (GmException) { throw; }
        catch (OperationCanceledException)
        {
            sw.Stop();
            _log?.Invoke("HTTP " + method + " " + path + " → 超时 / " + sw.ElapsedMilliseconds + " ms");
            throw new GmException(0, "GM 工作台响应超时（" + _base + " 用时 " + sw.ElapsedMilliseconds + " ms），检查 23103 是否放通");
        }
        catch (HttpRequestException ex) when (IsTlsError(ex))
        {
            sw.Stop();
            // v1.10：证书类错误单独成文（不要混成"连不上"），四种失败文案由 GmTls 给。
            var problem = GmTls.LastProblem != TlsProblem.None ? GmTls.LastProblem : TlsProblem.Protocol;
            var msg = GmTls.Describe(problem);
            _log?.Invoke("HTTP " + method + " " + path + " → TLS 失败 / " + sw.ElapsedMilliseconds + " ms：" + msg
                         + "（" + ex.Message + (ex.InnerException is null ? "" : " / " + ex.InnerException.Message) + "）");
            throw new GmException(0, msg);
        }
        catch (HttpRequestException ex)
        {
            sw.Stop();
            _log?.Invoke("HTTP " + method + " " + path + " → 失败 / " + sw.ElapsedMilliseconds + " ms：" + ex.Message);
            throw new GmException(0, "连不上 GM 工作台 " + _base + "（" + DescribeNet(ex) + "）");
        }
        catch (SocketException ex)
        {
            sw.Stop();
            _log?.Invoke("HTTP " + method + " " + path + " → 失败 / " + sw.ElapsedMilliseconds + " ms：" + ex.Message);
            throw new GmException(0, "连不上 GM 工作台 " + _base + "（" + DescribeNet(ex) + "）");
        }
    }

    private static string DescribeNet(Exception ex) => ex switch
    {
        SocketException se when se.SocketErrorCode == SocketError.ConnectionRefused => "连接被拒绝，服务端可能未启动",
        SocketException se when se.SocketErrorCode == SocketError.TimedOut => "连接超时，安全组可能未放通",
        SocketException se => se.SocketErrorCode.ToString(),
        HttpRequestException hre when hre.InnerException is SocketException se2 => DescribeNet(se2),
        _ => ex.Message,
    };

    /// <summary>v1.10：判断异常是不是证书/握手类（决定给"证书校验失败"还是"连不上"）。</summary>
    private static bool IsTlsError(Exception ex)
    {
        if (GmTls.LastProblem != TlsProblem.None) return true;
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is System.Security.Authentication.AuthenticationException) return true;
            var m = e.Message ?? "";
            if (m.Contains("SSL", StringComparison.OrdinalIgnoreCase)
                || m.Contains("TLS", StringComparison.OrdinalIgnoreCase)
                || m.Contains("证书", StringComparison.Ordinal)
                || m.Contains("certificate", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string TryReadError(string text)
    {
        try
        {
            var node = JsonNode.Parse(text);
            var err = node?["error"]?.ToString();
            if (!string.IsNullOrWhiteSpace(err)) return TranslateError(err);
        }
        catch
        {
            // 非 JSON
        }
        return string.IsNullOrWhiteSpace(text) ? "无响应体" : text.Trim();
    }

    private static string? TryReadRawError(string text)
    {
        try
        {
            var node = JsonNode.Parse(text);
            var err = node?["error"]?.ToString();
            return string.IsNullOrWhiteSpace(err) ? null : err;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatLocal(DateTimeOffset t) =>
        t.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    internal sealed record RateLimitInfo(
        string Message, DateTimeOffset? ResetAt, string? RawResetAt, int Limit, int Used, string? Bucket);

    /// <summary>解析 429 限速响应：{"ok":false,"error":"…","data":{"limit":2,"used":2,"resetAt":"2026-12-11T07:00:00Z"}}。
    /// resetAt 容错解析（Z / +08:00 / 纯本地都吃），解析失败只退回「请稍后再试」，不影响分型。</summary>
    private static RateLimitInfo ParseRateLimit(string text)
    {
        string? rawReset = null;
        DateTimeOffset? reset = null;
        var limit = 2;
        var used = 0;
        string? serverError = null;
        string? bucket = null;
        try
        {
            var node = JsonNode.Parse(text);
            serverError = node?["error"]?.ToString();
            var data = node?["data"];
            rawReset = data?["resetAt"]?.ToString();
            bucket = data?["bucket"]?.ToString();
            if (int.TryParse(data?["limit"]?.ToString(), out var l) && l > 0) limit = l;
            if (int.TryParse(data?["used"]?.ToString(), out var u) && u >= 0) used = u;
            if (!string.IsNullOrWhiteSpace(rawReset))
            {
                // 宽容解析：Z / +00:00 / +08:00 / 纯本地都吃（服务端实测给 +00:00，不是 Z）
                if (DateTimeOffset.TryParse(rawReset, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
                    || DateTimeOffset.TryParse(rawReset, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out dt))
                    reset = dt;
            }
        }
        catch
        {
            // 不是 JSON 就按默认文案
        }

        var msg = reset is null
            ? "本机 24 小时内最多注册 " + limit + " 个账号，请稍后再试（HTTP 429）"
            : "本机 24 小时内最多注册 " + limit + " 个账号，请 " + FormatLocal(reset.Value) + " 后再试（HTTP 429）";
        if (!string.IsNullOrWhiteSpace(serverError) && reset is null) msg = serverError!.Trim();
        return new RateLimitInfo(msg, reset, rawReset, limit, used, bucket);
    }

    /// <summary>把服务端错误码翻成人话，保证“账号已存在 / 密码不符 / 版本冲突 / 账号在线”能分开。</summary>
    public static string TranslateError(string raw)
    {
        // v1.15.2：账号租约（在线/正在处理）必须先判 —— 服务端那句
        //   「账号在线或正在处理其他操作，请退出账号后重新读取」里带「重新读取」，
        //   旧顺序被版本分支先吃掉，把「账号正在游戏里」误报成「revision 不一致」（真机已复现）。
        // 判定顺序（硬要求）：旧密码|旧口令 → 已存在 → 在线|正在处理|请退出账号 → 版本已改变 → 其余。
        if (raw.Contains("旧密码", StringComparison.Ordinal) || raw.Contains("旧口令", StringComparison.Ordinal))
            return "旧密码不正确（服务端校验未通过），改密未提交：" + raw;
        if (raw.Contains("已存在", StringComparison.Ordinal))
            return "该账号已存在（服务端未覆盖原密码），可直接用原密码登录";
        if (raw.Contains("在线", StringComparison.Ordinal) || raw.Contains("正在处理", StringComparison.Ordinal)
            || raw.Contains("请退出账号", StringComparison.Ordinal))
            return "账号正在游戏中（或正在保存存档），请先退出游戏再改密";
        if (raw.Contains("版本已改变", StringComparison.Ordinal))
            return "账号版本已改变（revision 不一致），请重新读取账号后再试";
        if (raw.Contains("需要明确账号操作", StringComparison.Ordinal) || raw.Contains("confirm", StringComparison.OrdinalIgnoreCase))
            return "服务端要求 confirm=true（登录器已带；仍报错说明令牌/端口不对）";
        if (raw.Contains("账号应为", StringComparison.Ordinal))
            return "账号需 1–30 位字母、数字、下划线或短横线";
        if (raw.Contains("密码须为", StringComparison.Ordinal) || raw.Contains("密码应为", StringComparison.Ordinal)
            || raw.Contains("invalid_password", StringComparison.OrdinalIgnoreCase) || raw.Contains("6至64", StringComparison.Ordinal))
            return "密码需 6–64 个字符";
        if (raw.Contains("不存在", StringComparison.Ordinal))
            return "账号不存在（先注册，或账号还没出现在 /api/accounts 列表里）";
        return raw;
    }

    /// <summary>权限边界探针：注册令牌调 POST /api/kick 必须 403（目标是查无此人的探针账号，
    /// 即便服务端漏了限制也只会 400，不会真的踢到人）。</summary>
    public async Task<string> ProbeRestrictedAsync()
    {
        using var req = Req(HttpMethod.Post, "/api/kick", new { account = "s5a9probe_nobody" });
        return await SendAsync(req).ConfigureAwait(false);
    }

    public async Task<List<GmAccount>> ListAccountsAsync()
    {
        using var req = Req(HttpMethod.Get, "/api/accounts", null);
        var text = await SendAsync(req).ConfigureAwait(false);
        // 兼容裸数组与 {ok,data:[...]} 两种返回
        var node = JsonNode.Parse(text);
        var arr = node as JsonArray ?? node?["data"] as JsonArray;
        var list = new List<GmAccount>();
        if (arr is null) return list;
        foreach (var item in arr)
        {
            if (item is null) continue;
            var acc = item["account"]?.ToString();
            if (string.IsNullOrWhiteSpace(acc)) continue;
            list.Add(new GmAccount(
                acc!,
                int.TryParse(item["revision"]?.ToString(), out var r) ? r : 0,
                item["disabled"]?.ToString() is { } d && d.Equals("true", StringComparison.OrdinalIgnoreCase),
                int.TryParse(item["characters"]?.ToString(), out var c) ? c : 0));
        }
        return list;
    }

    /// <summary>
    /// Ver1.5 单账号查询：GET /api/accounts?account=&lt;账号&gt;（注册令牌只允许这个形态）。
    /// 200 → {ok:true,data:{account,revision,disabled}}；404 → 账号不存在（不抛异常，返回 Exists=false）；
    /// 400「需要 account 参数」等其它错误照常抛 GmException。
    /// </summary>
    public async Task<GmAccountLookup> GetAccountAsync(string account)
    {
        var path = "/api/accounts?account=" + Uri.EscapeDataString(account ?? "");
        using var req = Req(HttpMethod.Get, path, null);
        try
        {
            var text = await SendAsync(req).ConfigureAwait(false);
            var node = JsonNode.Parse(text);
            // 新契约：{ok:true,data:{account,revision,disabled}}；若服务端回裸数组（旧版把 ?account= 当无参数），
            // 这里兼容成"在数组里找这条"，两种形态都不会抛异常。
            if (node is JsonArray oldList)
            {
                foreach (var item in oldList)
                {
                    if (item is not JsonObject row) continue;
                    if (!string.Equals(row["account"]?.ToString(), account, StringComparison.OrdinalIgnoreCase)) continue;
                    return new GmAccountLookup(
                        true,
                        int.TryParse(row["revision"]?.ToString(), out var rr) ? rr : 0,
                        row["disabled"]?.ToString() is { } dd && dd.Equals("true", StringComparison.OrdinalIgnoreCase),
                        row["nonce"]?.ToString() ?? "");
                }
                return new GmAccountLookup(false, 0, false);
            }
            var data = node?["data"] as JsonObject ?? node as JsonObject;
            if (data is null) return new GmAccountLookup(false, 0, false);
            var acc = data["account"]?.ToString();
            if (string.IsNullOrWhiteSpace(acc))
                return new GmAccountLookup(false, 0, false);   // 兼容：查无数据但状态 200
            return new GmAccountLookup(
                true,
                int.TryParse(data["revision"]?.ToString(), out var r) ? r : 0,
                data["disabled"]?.ToString() is { } d && d.Equals("true", StringComparison.OrdinalIgnoreCase),
                data["nonce"]?.ToString() ?? "");
        }
        catch (GmException ex) when (ex.Status == 404)
        {
            return new GmAccountLookup(false, 0, false);
        }
    }

    public async Task<int> EnsureRevisionAsync(string account)
    {
        var hit = await GetAccountAsync(account).ConfigureAwait(false);
        if (!hit.Exists)
            throw new GmException(404, "账号 " + account + " 未注册，请先点 [注册账号]");
        if (hit.Disabled) throw new GmException(0, "账号 " + account + " 已被禁用，改密/登录都会被拒绝");
        return hit.Revision;
    }

    public async Task<int> RegisterAsync(string account, string password)
        => await RegisterAsync(account, password, null, null).ConfigureAwait(false);

    /// <summary>
    /// v2.1.1：注册请求带设备软指纹（服务端按 ip+device 分桶）。
    /// deviceId 为空时**不带这个字段**（不发空串），老服务端照旧能用。
    /// </summary>
    public async Task<int> RegisterAsync(string account, string password, string? deviceId, string? requestId)
    {
        // 注册不需要 revision（服务端只认 account/password/confirm，2.1.1 起多了 deviceId/requestId）
        var rid = string.IsNullOrWhiteSpace(requestId) ? Guid.NewGuid().ToString("N") : requestId!;
        object body = string.IsNullOrWhiteSpace(deviceId)
            ? new { account, password, confirm = true, requestId = rid }
            : new { account, password, confirm = true, requestId = rid, deviceId = deviceId! };
        using var req = Req(HttpMethod.Post, "/api/accounts/register", body);
        var text = await SendAsync(req).ConfigureAwait(false);
        return ParseRevision(text);
    }

    /// <summary>v1.8 改密：oldPassword + 一次性 nonce（服务端 22:26 契约）。nonce 与 revision 从 GET 单账号读取。</summary>
    public async Task<int> ChangePasswordAsync(string account, string password, int revision, string oldPassword, string nonce)
    {
        using var req = Req(HttpMethod.Post, "/api/accounts/password",
            new { account, password, oldPassword, nonce, revision, confirm = true });
        var text = await SendAsync(req).ConfigureAwait(false);
        return ParseRevision(text);
    }

    /// <summary>
    /// v1.8 对外改密入口：**每次**先 GET 单账号拿新 nonce（一次性，不能复用），再提交；
    /// nonce 过期/被用掉（400 含「凭据」）时重读一次重试，避免用户看到莫名其妙的失败。
    /// </summary>
    public async Task<int> ChangePasswordFreshAsync(string account, string password, string oldPassword)
    {
        for (int attempt = 0; ; attempt++)
        {
            var hit = await GetAccountAsync(account).ConfigureAwait(false);
            if (!hit.Exists) throw new GmException(404, "账号 " + account + " 未注册，请先点 [注册账号]");
            if (hit.Disabled) throw new GmException(0, "账号 " + account + " 已被禁用，改密会被拒绝");
            try
            {
                return await ChangePasswordAsync(account, password, hit.Revision, oldPassword, hit.Nonce).ConfigureAwait(false);
            }
            catch (GmException ex) when (attempt == 0 && ex.Status == 400 &&
                                         (ex.Message.Contains("凭据") || ex.Message.Contains("nonce", StringComparison.OrdinalIgnoreCase)))
            {
                LogStatic("改密凭据（nonce）已失效，重读账号后重试一次");
            }
        }
    }

    private void LogStatic(string s) => _log?.Invoke(s);

    private static int ParseRevision(string text)
    {
        try
        {
            var node = JsonNode.Parse(text);
            var ok = node?["ok"]?.ToString();
            if (ok is not null && ok.Equals("false", StringComparison.OrdinalIgnoreCase))
                throw new GmException(0, TranslateError(node?["error"]?.ToString() ?? "未知错误"));
            var rev = node?["data"]?["revision"]?.ToString();
            return int.TryParse(rev, out var v) ? v : 0;
        }
        catch (GmException) { throw; }
        catch
        {
            return 0;
        }
    }

    public void Dispose() => _http.Dispose();
}

// ====================================================================== 原生登录探针

// v2.1.0：15101 原生握手探针原样迁到 S5A9Launcher.Core\NativeAuth.cs（原生与 Web 两端共用一份实现），
// 本文件只保留调用点（--auth-check / --change-pw / UI 改密前校验），行为与输出不变。

// ====================================================================== 无 UI 自检入口（v1.8）

/// <summary>
/// v1.8 无界面自检：给 tools\verify-v18.ps1 与人工排障用。
/// 全部走与 UI 完全相同的组件（NativeAuth / GmClient / DpapiSecret），不建窗体、不拉 ARAD、不改角色数据。
/// 退出码：0=通过 / 2=不通过 / 1=用法错误。未识别的参数返回 -1，交回 Main 正常启动 UI。
/// </summary>
internal static class Cli
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    private static string? _outFile;

    /// <summary>v1.9：stdout 统一 UTF-8（调用方 PowerShell/.NET 与 --out 文件同一编码，避免 GBK 字节被当 UTF-8 读成乱码）。</summary>
    private static void EnsureUtf8Console()
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
    }

    /// <summary>输出同时写 stdout 与 --out= 文件（GUI 子系统进程从计划任务/资源管理器启动时没有 stdout）。</summary>
    private static void Out(string line)
    {
        try { Console.WriteLine(line); } catch { }
        if (_outFile is null) return;
        try { File.AppendAllText(_outFile, line + Environment.NewLine, new UTF8Encoding(false)); } catch { }    }

    private static string? Arg(string[] args, string name)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) return args[i + 1];
            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase)) return args[i][(name.Length + 1)..];
        }
        return null;
    }

    public static int Run(string[] args)
    {
        if (args.Length == 0 || !args[0].StartsWith("--", StringComparison.Ordinal)) return -1;
        var cmd = args[0].ToLowerInvariant();
        if (cmd is not ("--auth-check" or "--gm-contract" or "--change-pw" or "--tls-check" or "--gen-path" or "--gen-check" or "--gm-url" or "--gate-check" or "--notice-check" or "--translate" or "--ui-selfcheck" or "--version" or "--help" or "-h" or "-v"))
            return -1;

        try { AttachConsole(-1); } catch { }
        EnsureUtf8Console();
        _outFile = Arg(args, "--out");
        if (_outFile is not null)
        {
            try { File.WriteAllText(_outFile, "", new UTF8Encoding(true)); } catch { _outFile = null; }
        }

        var host = Arg(args, "--host") ?? "<YOUR_HOST>";
        int port = int.TryParse(Arg(args, "--port"), out var p) ? p : 0;
        int timeout = int.TryParse(Arg(args, "--timeout"), out var t) ? Math.Clamp(t, 1000, 30000) : 8000;

        switch (cmd)
        {
            case "--version":
            case "-v":
                Out(Program.AppTitle + " Ver" + Program.AppVersion);
                Out("build " + typeof(Program).Assembly.GetName().Version);
                return 0;

            case "--help":
            case "-h":
                Out("S5A9Launcher Ver" + Program.AppVersion + " 自检入口：");
                Out("  --auth-check <账号> <口令> [--host=H] [--port=15101] [--timeout=ms] [--out=文件]");
                Out("  --gm-contract <账号> <当前口令> [--host=H] [--port=23103]  → 旧密码契约是否已上线");
                Out("  --change-pw <账号> <旧口令> <新口令> [--host=H] [--port=23103]  → 与 UI 同一套改密链路");
                Out("  --tls-check [--host=H] [--port=23103] [--out=文件]  → HTTPS 证书校验（随包 CA + 指纹固定 + /api/tls 交叉比对）");
                Out("  --gen-path  → 与「生成登录器」按钮同一套查找逻辑，打印命中的 S5A9Gen.exe 与 payload 版本");
                Out("  --gen-check → 生成器验收：找到打印路径+版本+GEN OK（退出 0），找不到打印 GEN MISSING（退出 3）");
                Out("  --gm-url [--host=H] [--port=23103]  → 打印 BuildGmUrl 的结果（v1.10 起必须是 https://）");
                Out("  --gate-check [--host=H] [--chan=15100] [--game=15101] [--notice-file=F] [--sim-offline|--sim-online]");
                Out("             → 在线门禁：打印 GATE ... play=OK|BLOCKED reason=ok|offline|maintenance（0=可玩 / 2=禁玩）");
                Out("  --notice-check [--notice-file=F|--host=H --port=23103]  → 只解析公告 maintenance 块，打印 NOTICE/BANNER");
                Out("  --translate <服务端原话>  → 只跑错误文案映射（不联网），打印 TRANSLATE <映射结果>");
                Out("  --ui-selfcheck [--out=文件]  → 建主窗体（不显示）并列出全部控件的 UIA 名字/角色/默认动作");
                Out("  --version");
                return 0;

            case "--translate":
            {
                // v1.15.2：只跑错误文案映射，不联网、不改任何数据。
                // 用途：把服务端原话直接喂给 GmClient.TranslateError，验收「在线」与「revision」不再串味。
                var rawText = Arg(args, "--translate");
                if (rawText is null && !args[1].StartsWith("--", StringComparison.Ordinal)) rawText = args[1];
                if (string.IsNullOrWhiteSpace(rawText)) { Out("用法：--translate <服务端原话>"); return 1; }
                Out("TRANSLATE " + GmClient.TranslateError(rawText));
                return 0;
            }

            case "--auth-check":
            {
                if (args.Length < 3) { Out("用法：--auth-check <账号> <口令>"); return 1; }
                var (ok, detail) = global::S5A9Launcher.Core.NativeAuth.Check(host, port <= 0 ? 15101 : port, args[1], args[2], timeout);
                Out((ok ? "AUTH OK " : "AUTH FAIL ") + detail);
                return ok ? 0 : 2;
            }

            case "--gm-contract":
            {
                if (args.Length < 3) { Out("用法：--gm-contract <账号> <当前口令>"); return 1; }
                return GmContractProbe(host, port <= 0 ? 23103 : port, args[1], args[2], timeout);
            }

            case "--change-pw":
            {
                if (args.Length < 4) { Out("用法：--change-pw <账号> <旧口令> <新口令>"); return 1; }
                return ChangePassword(host, port <= 0 ? 23103 : port, args[1], args[2], args[3], timeout);
            }
            case "--gen-check":
            {
                // v1.12：验收用。找到 → 路径 + 版本 + GEN OK（退出 0）；找不到 → GEN MISSING（退出 3）
                string cfgG = "";
                try { cfgG = ClientConfig.Load(Program.DefaultClientDir).GeneratorPath; } catch { }
                var bdir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
                var g = GeneratorFinder.Resolve(bdir, cfgG, out var gTried);
                if (g is null)
                {
                    Out("GEN CHECK base=" + bdir + " cfgPath=" + (cfgG.Length == 0 ? "-" : cfgG));
                    Out("tried " + gTried);
                    Out("GEN MISSING");
                    return 3;
                }

                var gv = System.Diagnostics.FileVersionInfo.GetVersionInfo(g);
                Out("GEN PATH " + g);
                Out("GEN VERSION " + (gv.FileVersion ?? "?") + " size=" + new FileInfo(g).Length);
                Out("GEN OK");
                return 0;
            }

case "--gen-path":
            {
                // 与「生成登录器」按钮共用 GeneratorFinder（脚本靠它保证与运行时完全一致）
                string cfgGen = "";
                try { cfgGen = ClientConfig.Load(Program.DefaultClientDir).GeneratorPath; } catch { }
                var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
                var hit = GeneratorFinder.Resolve(baseDir, cfgGen, out var tried);
                Out("GENPATH base=" + baseDir + " cfgPath=" + (cfgGen.Length == 0 ? "-" : cfgGen));
                if (hit is null)
                {
                    Out("GENPATH MISS");
                    Out("tried " + tried);
                    return 2;
                }

                Out("GENPATH HIT " + hit);
                var pl = Path.Combine(Path.GetDirectoryName(hit) ?? "", "payload", "S5A9Launcher.exe");
                var plv = File.Exists(pl)
                    ? (System.Diagnostics.FileVersionInfo.GetVersionInfo(pl).FileVersion ?? "?")
                    : "MISSING";
                Out("payload " + plv + " " + pl);
                return 0;
            }

            case "--gm-url":
            {
                var u = Program.BuildGmUrl(host, port <= 0 ? 23103 : port);
                Out("GMURL " + u);
                return u.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 0 : 2;
            }

            case "--tls-check":
            {
                var pin = Arg(args, "--pin");
                if (!string.IsNullOrWhiteSpace(pin)) GmTls.ExpectedSha256 = pin.Trim().ToLowerInvariant();
                else
                {
                    try { GmTls.ExpectedSha256 = ClientConfig.Load(Program.DefaultClientDir).GmCertSha256; } catch { }
                }

                try
                {
                    using var gm = new GmClient(host, port <= 0 ? 23103 : port, Program.DefaultRegisterToken);
                    var json = gm.TlsInfoAsync().GetAwaiter().GetResult();
                    Out("TLS OK " + gm.BaseUrl);
                    Out("leaf " + GmTls.LastLeafSha256 + " subject=" + GmTls.LastLeafSubject
                        + " notAfter=" + GmTls.LastLeafNotAfter.ToString("yyyy-MM-dd"));
                    Out("ca   " + (GmTls.LastCaSubject.Length > 0 ? GmTls.LastCaSubject : "(未加载)") + " file=" + GmTls.CaPath);
                    Out("pin  " + (GmTls.ExpectedSha256.Length == 64 ? GmTls.ExpectedSha256 : "(未固定，仅链校验)"));
                    Out("api  " + OneLine(json));
                    return 0;
                }
                catch (Exception ex)
                {
                    Out("TLS FAIL " + OneLine(ex.Message));
                    Out("leaf " + (GmTls.LastLeafSha256.Length > 0 ? GmTls.LastLeafSha256 : "-"));
                    return 2;
                }
            }

            case "--ui-selfcheck":
                return UiSelfCheck();

            // v1.15：在线状态门禁（与 UI 的「开始游戏」判定同一份 NetGate/LauncherNotice）
            case "--gate-check":
            {
                var chan = int.TryParse(Arg(args, "--chan"), out var cp) ? cp : 15100;
                var game = int.TryParse(Arg(args, "--game"), out var gp) ? gp : 15101;
                var nf = Arg(args, "--notice-file");
                if (string.IsNullOrWhiteSpace(nf)) nf = Program.NoticeFile; else nf = Program.ResolvePath(nf);
                var notice = nf.Length > 0 ? LauncherNotice.Parse(File.Exists(nf) ? File.ReadAllText(nf) : null) : null;
                if (notice is null)
                {
                    using var http0 = new HttpClient(GmTls.CreateHandler()) { Timeout = TimeSpan.FromSeconds(5) };
                    notice = LauncherNotice.FetchAsync(http0, host, port <= 0 ? 23103 : port,
                        null, CancellationToken.None).GetAwaiter().GetResult() ?? new MaintenanceInfo { Enabled = false };
                }
                var g = NetGate.EvaluateAsync(host, chan, game, notice,
                    Program.SimOffline, Program.SimOnline).GetAwaiter().GetResult();
                Out("GATE host=" + host + " chan=" + chan + (g.ChanOk ? " up" : " down")
                    + " game=" + game + (g.GameOk ? " up" : " down")
                    + " maint=" + (g.Maintenance ? "on" : "off")
                    + " play=" + (g.Blocked ? "BLOCKED" : "OK") + " reason=" + g.Reason);
                Out("DETAIL " + g.Detail);
                return g.Blocked ? 2 : 0;
            }

            // v1.15：只解析公告（不探端口），用于确认 maintenance 块是否被正确读取
            case "--notice-check":
            {
                var nf = Arg(args, "--notice-file");
                if (string.IsNullOrWhiteSpace(nf)) nf = Program.NoticeFile; else nf = Program.ResolvePath(nf);
                MaintenanceInfo? info = null;
                if (nf.Length > 0 && File.Exists(nf)) info = LauncherNotice.Parse(File.ReadAllText(nf));
                else
                {
                    using var http1 = new HttpClient(GmTls.CreateHandler()) { Timeout = TimeSpan.FromSeconds(5) };
                    info = LauncherNotice.FetchAsync(http1, host, port <= 0 ? 23103 : port, null,
                        CancellationToken.None).GetAwaiter().GetResult();
                }
                if (info is null) { Out("NOTICE unavailable"); return 2; }
                Out("NOTICE enabled=" + (info.Enabled ? "true" : "false")
                    + " message=\"" + info.Message + "\""
                    + " endAt=" + (info.EndAt?.ToString("yyyy-MM-ddTHH:mm:sszzz") ?? "-"));
                Out("BANNER " + (info.Enabled ? info.Banner() : "(无维护)"));
                return 0;
            }
        }
        return -1;
    }

    /// <summary>
    /// 只读探针：用「当前口令」当新口令 + 故意写错的 oldPassword 提交一次改密。
    /// 服务端已按新契约校验 → 400 + 「旧密码不正确」（revision 不变）；仍是旧契约 → 200（口令值没变，只是 revision+1）。
    /// 因此这个探针永远不改变账号口令，可以随便重复跑。
    /// </summary>
    private static int GmContractProbe(string host, int port, string account, string current, int timeout)
    {
        try
        {
            using var gm = new GmClient(host, port, Program.DefaultRegisterToken);
            var hit = gm.GetAccountAsync(account).GetAwaiter().GetResult();
            if (!hit.Exists) { Out("CONTRACT ERROR 账号不存在：单账号查询 404"); return 2; }
            Out("GET revision=" + hit.Revision + " disabled=" + hit.Disabled);
            try
            {
                var r = gm.ChangePasswordAsync(account, current, hit.Revision, "__v18_contract_probe_wrong__", hit.Nonce).GetAwaiter().GetResult();
                Out("CONTRACT NOT-READY 服务端接受了错误 oldPassword（返回 200，revision=" + r + "）；口令值未变，但服务端仍未校验旧密码");
                return 2;
            }
            catch (GmException ex)
            {
                var body = ex.Message ?? "";
                if (ex.Status == 400 && body.Contains("旧密码"))
                {
                    Out("CONTRACT READY 错误 oldPassword 被拒：HTTP 400 / " + OneLine(body));
                    return 0;
                }
                Out("CONTRACT ERROR HTTP " + ex.Status + " / " + OneLine(body));
                return 2;
            }
        }
        catch (Exception ex)
        {
            Out("CONTRACT ERROR " + ex.GetType().Name + " / " + OneLine(ex.Message));
            return 2;
        }
    }

    /// <summary>CLI 版改密：与 LauncherForm.ChangePasswordFlowAsync 同一顺序 —— 先原生握手验旧口令，再写。</summary>
    private static int ChangePassword(string host, int port, string account, string oldPw, string newPw, int timeout)
    {
        var (ok, detail) = global::S5A9Launcher.Core.NativeAuth.Check(host, 15101, account, oldPw, timeout);
        if (!ok)
        {
            Out("CHANGE FAIL 旧密码不正确（本地原生握手未通过，未发任何写请求）：" + detail);
            return 2;
        }
        Out("AUTH OK 旧口令通过 15101 握手：" + detail);
        try
        {
            using var gm = new GmClient(host, port, Program.DefaultRegisterToken);
            var r = gm.ChangePasswordFreshAsync(account, newPw, oldPw).GetAwaiter().GetResult();
            Out("CHANGE OK 新 revision " + r + "（oldPassword + 一次性 nonce 已带上）");
            var (ok2, detail2) = global::S5A9Launcher.Core.NativeAuth.Check(host, 15101, account, newPw, timeout);
            Out((ok2 ? "NEWPW OK " : "NEWPW FAIL ") + detail2);
            return ok2 ? 0 : 2;
        }
        catch (GmException ex)
        {
            Out("CHANGE FAIL HTTP " + ex.Status + " / " + OneLine(ex.Message));
            return 2;
        }
        catch (Exception ex)
        {
            Out("CHANGE FAIL " + ex.GetType().Name + " / " + OneLine(ex.Message));
            return 2;
        }
    }

    /// <summary>
    /// v1.8 可测性自检：在独立 STA 线程里建主窗体（不 Show、不拉 ARAD），遍历全部控件，
    /// 打印每个控件的 UIA 名字 / MSAA 角色 / 默认动作，并核对关键控件名字是否齐全。
    /// 供 tools\verify-v18.ps1 判定，返回 0=齐全，2=有缺失。
    /// </summary>
    private static int UiSelfCheck()
    {
        int rc = 2;
        var th = new Thread(() =>
        {
            try
            {
                // v1.9：自检也先做 TEMP 探测回落 —— 只读 TEMP 环境下 EnableVisualStyles() 要写 *.ivu 激活
                // 上下文清单，被拒会抛 UnauthorizedAccessException；CLI 路径排在 Main 的 PrepareTemp 之前，
                // 这里补一次，保证只读 TEMP 的机器/CI 上 --ui-selfcheck 仍然可判定。
                try { StartupHooks.PrepareTemp(); } catch { }
                try { Application.EnableVisualStyles(); }
                catch (Exception ex) { Out("UICHECK WARN EnableVisualStyles 被忽略：" + StartupHooks.OneLine(ex)); }
                try { Application.SetCompatibleTextRenderingDefault(false); } catch { }
                Program.SelfCheckMode = true;
                using var f = new LauncherForm();
                f.CreateControl();

                var required = new[]
                {
                    "accBox", "pwBox", "regBtn", "changePwBtn", "gmWebBtn", "gmCfgBtn",
                    "testBtn", "saveBtn", "checkBtn", "playBtn", "verifyBtn", "openDirBtn", "browseBtn",
                    "genBtn", "genHintLabel",
                    // v1.10：忽略证书校验时的红色横幅（S5A9_ALLOW_INSECURE_TLS=1）
                    "tlsBannerLabel",
                    // v1.15：在线状态（服务端灯）+ 维护公告黄条
                    "serverState", "maintBannerLabel",
                };
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var sb = new StringBuilder();

                void Walk(Control c)
                {
                    var an = c.AccessibleName ?? "";
                    if (an.Length > 0) seen.Add(an);
                    string role = "?";
                    string act = "";
                    try
                    {
                        var ao = c.AccessibilityObject;
                        role = ao.Role.ToString();
                        act = ao.DefaultAction ?? "";
                    }
                    catch (Exception ex) { role = "ERR:" + ex.GetType().Name; }
                    sb.AppendLine("UICTL name=" + (an.Length == 0 ? "-" : an)
                        + " ctl=" + c.GetType().Name
                        + " ctlName=" + (c.Name ?? "")
                        + " role=" + role
                        + (act.Length > 0 ? " action=" + act : ""));
                    foreach (Control ch in c.Controls) Walk(ch);
                }

                Walk(f);
                var missing = required.Where(r => !seen.Contains(r)).ToList();
                foreach (var line in sb.ToString().Split('\n'))
                {
                    var t = line.TrimEnd('\r');
                    if (t.Length > 0) Out(t);
                }
                Out("UICHECK required=" + required.Length + " found=" + (required.Length - missing.Count)
                    + " missing=" + (missing.Count == 0 ? "-" : string.Join(",", missing)));
                if (missing.Count == 0)
                {
                    Out("UICHECK PASS");
                    rc = 0;
                }
                else
                {
                    Out("UICHECK FAIL");
                    rc = 2;
                }
            }
            catch (Exception ex)
            {
                Out("UICHECK FAIL " + ex.GetType().Name + " / " + OneLine(ex.Message));
                rc = 2;
            }
        });
        th.SetApartmentState(ApartmentState.STA);
        th.IsBackground = true;
        th.Start();
        th.Join(30000);
        if (th.IsAlive) { Out("UICHECK FAIL 超时（30s）"); return 2; }
        return rc;
    }

    private static string OneLine(string? s) => (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
}

/// <summary>
/// v1.10：生成器查找的**唯一实现**。UI 的「生成登录器」与 tools\verify-v18.ps1（--gen-path）共用这一份，
/// 脚本不再另写一套上溯逻辑 —— 避免「脚本说没命中、运行时能命中」这类两边打架。
/// 顺序：① S5A9_GEN_PATH ② launcher.json → generatorPath（相对路径按 exe 目录解析）
/// ③ exe 目录起最多 7 层上溯 × 4 个相对候选（同目录 / gen\ / 仓库 publish / 仓库 bin）。
/// </summary>
internal static class GeneratorFinder
{
    internal const int MaxUp = 7;

    internal static readonly string[] RelCandidates =
    {
        "S5A9Gen.exe",
        @"gen\S5A9Gen.exe",
        @"S5A9Gen\publish\single\S5A9Gen.exe",
        @"S5A9Gen\bin\Release\net10.0-windows\win-x64\S5A9Gen.exe",
    };

    internal static List<string> Candidates(string baseDir, string cfgPath)
    {
        var cand = new List<string>();

        void Add(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            try
            {
                var full = Path.IsPathRooted(p) ? Path.GetFullPath(p) : Path.GetFullPath(Path.Combine(baseDir, p));
                if (!cand.Contains(full, StringComparer.OrdinalIgnoreCase)) cand.Add(full);
            }
            catch
            {
                // 非法路径直接跳过，不影响其它候选
            }
        }

        Add(Environment.GetEnvironmentVariable("S5A9_GEN_PATH"));
        Add(cfgPath);

        var dir = baseDir;
        for (int up = 0; up < MaxUp && !string.IsNullOrEmpty(dir); up++)
        {
            foreach (var r in RelCandidates) Add(Path.Combine(dir, r));
            dir = Path.GetDirectoryName(dir);
        }
        // v1.12：自安装形态（登录器被拷到 %LOCALAPPDATA%\S5A9\）时，生成器也可能被放在同一处
        try
        {
            var lad = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(lad)) Add(Path.Combine(lad, "S5A9", "S5A9Gen.exe"));
        }
        catch { }
        return cand;
    }

    internal static string? Resolve(string baseDir, string cfgPath, out string tried)
    {
        var cand = Candidates(baseDir, cfgPath);
        tried = string.Join(" ; ", cand);
        foreach (var p in cand) if (File.Exists(p)) return p;
        return null;
    }
}

// ====================================================================== 配色

internal static class Palette
{
    // v1.7：旧 Palette 退化成"转调垫片" —— 所有取值来自皮肤的唯一真源（S5A9LauncherUI.Palette），
    // 保证旧的 7 处 Palette.* 引用与新皮肤控件不会出现两套色表打架。
    private static S5A9LauncherUI.Palette Skin(bool dark) =>
        dark ? S5A9LauncherUI.Palette.DarkTheme : S5A9LauncherUI.Palette.LightTheme;

    public static Color Bg(bool dark) => Skin(dark).BgBase;
    public static Color Panel(bool dark) => Skin(dark).Surface;
    public static Color Fg(bool dark) => Skin(dark).TextPrimary;
    public static Color BoxBg(bool dark) => Skin(dark).FieldBg;
    public static Color BoxFg(bool dark) => Skin(dark).TextPrimary;
    public static Color Accent(bool dark) => Skin(dark).Gold;
    public static Color Muted(bool dark) => Skin(dark).TextMuted;
    public static Color Border(bool dark) => Skin(dark).Border;

    public static void Apply(Form f, bool dark)
    {
        f.BackColor = Bg(dark);
        f.ForeColor = Fg(dark);
        foreach (Control c in f.Controls)
        {
            switch (c)
            {
                case Label l:
                    l.BackColor = Bg(dark);
                    l.ForeColor = Equals(l.Tag, "muted") ? Muted(dark) : (Equals(l.Tag, "accent") ? Accent(dark) : Fg(dark));
                    break;
                case TextBox tb:
                    tb.BackColor = BoxBg(dark);
                    tb.ForeColor = BoxFg(dark);
                    break;
                case CheckBox cb:
                    cb.BackColor = Bg(dark);
                    cb.ForeColor = Fg(dark);
                    cb.FlatStyle = FlatStyle.Flat;
                    break;
                case Button b:
                    b.FlatStyle = FlatStyle.Flat;
                    b.FlatAppearance.BorderColor = Border(dark);
                    if (Equals(b.Tag, "primary"))
                    {
                        b.BackColor = Skin(dark).Gold;
                        b.ForeColor = Skin(dark).OnGold;
                    }
                    else if (Equals(b.Tag, "accent"))
                    {
                        b.BackColor = Skin(dark).SurfaceRaised;
                        b.ForeColor = dark ? Skin(dark).GoldBright : Skin(dark).CrimsonDeep;
                    }
                    else
                    {
                        b.BackColor = Panel(dark);
                        b.ForeColor = Fg(dark);
                    }
                    break;
            }
        }
    }
}

// ====================================================================== GM 设置对话框（只有注册令牌）

internal sealed class GmSettingsDialog : S5A9LauncherUI.Controls.SkinForm
{
    private readonly TextBox _regToken = new();
    private readonly Label _result = new();
    private readonly Label _tls = new();
    private readonly Button _copy = new();
    private readonly string _host;
    private readonly int _port;
    private bool _dark;

    /// <summary>注册令牌（低权：账号查询 / 注册 / 改密）。保存前已保证非空。</summary>
    public string RegisterToken => _regToken.Text.Trim();

    /// <param name="registerToken">当前注册令牌。v1.7 起构造函数**只**收注册令牌一个令牌参数，
    /// 参数顺序不会再串（历史上那个 (token, registerToken) 双参版本已删除）。</param>
    public GmSettingsDialog(string host, int port, string registerToken, bool dark)
    {
        _host = host;
        _port = port;
        _dark = dark;
        Text = "GM 设置 · " + Program.AppTitle;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(600, 300);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        Font = new Font("Microsoft YaHei UI", 9.5f);

        // ---- 注册令牌：默认明文可见（低权令牌，不算秘密；也不再复用任何“全权令牌”的掩码开关）
        Controls.Add(new Label { Text = "注册令牌", Location = new Point(24, 27), AutoSize = true });
        _regToken.Location = new Point(124, 24);
        _regToken.Width = 300;
        _regToken.BorderStyle = BorderStyle.FixedSingle;
        _regToken.UseSystemPasswordChar = false;
        _regToken.Text = registerToken ?? "";
        _regToken.Name = "regTokenBox";
        _regToken.AccessibleName = "regTokenBox";   // v1.8：UIA 抓取把手
        Controls.Add(_regToken);

        _copy.Text = "复制";
        _copy.Location = new Point(432, 22);
        _copy.Size = new Size(60, 27);
        _copy.Name = "copyRegTokenButton";
        _copy.AccessibleName = "copyRegTokenButton";
        _copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(RegisterToken);
                _copy.Text = "已复制";
            }
            catch
            {
                _copy.Text = "复制失败";
            }
        };
        Controls.Add(_copy);

        var testReg = new Button { Text = "验注册", Location = new Point(500, 22), Size = new Size(76, 27), Name = "testRegTokenButton", AccessibleName = "testRegTokenButton" };
        testReg.Click += async (_, _) => await TestTokenAsync();
        Controls.Add(testReg);

        Controls.Add(new Label
        {
            Text = "注册令牌只允许：读账号列表 / 单账号查询 / 注册 / 改密，其它 GM 接口一律 403。\r\n"
                 + "令牌只存在本机配置里，不出现在 URL / 日志明文 / 截图中。",
            Location = new Point(24, 60),
            AutoSize = false,
            Size = new Size(552, 38),
            Tag = "muted",
        });

        Controls.Add(new Label
        {
            Text = "「全权令牌」已移除 —— GM 工作台请用管理员口令在网页里登录（口令由服务端设置，不随登录器分发）。",
            Location = new Point(24, 102),
            AutoSize = false,
            Size = new Size(552, 38),
            Tag = "muted",
        });

        _result.Location = new Point(24, 168);
        _result.AutoSize = false;
        _result.Size = new Size(552, 44);
        _result.Name = "resultLabel";
        Controls.Add(_result);

        // v1.10：TLS 状态（https + 随包 CA 链校验 + 可选指纹固定）。打开对话框时先显示"正在校验…"，
        // 后台用同一套 handler 探一次 /api/tls，回来再刷新文案。
        _tls.Location = new Point(24, 142);
        _tls.AutoSize = false;
        _tls.Size = new Size(552, 20);
        _tls.Name = "tlsStatusLabel";
        _tls.AccessibleName = "tlsStatusLabel";
        _tls.Font = new Font("Microsoft YaHei UI", 8.5f);
        _tls.Text = "TLS：正在校验…";
        Controls.Add(_tls);
        _ = Task.Run(() =>
        {
            try
            {
                using var gm = new GmClient(_host, _port, registerToken ?? "", null, null);
                gm.TlsInfoAsync().GetAwaiter().GetResult();
            }
            catch
            {
                // 失败原因已记录到 GmTls.LastProblem，状态行照它显示即可
            }
            try
            {
                if (IsDisposed) return;
                BeginInvoke(new Action(() => { _tls.Text = "TLS：" + GmTls.StatusText(); }));
            }
            catch
            {
                // 窗口已经关了，忽略
            }
        });

        var ok = new Button { Text = "保 存", Location = new Point(364, 248), Size = new Size(104, 32), Tag = "primary", Name = "saveButton", AccessibleName = "saveButton" };
        ok.Click += (_, _) => SaveAndClose();
        Controls.Add(ok);

        var cancel = new Button { Text = "取消", Location = new Point(478, 248), Size = new Size(104, 32), DialogResult = DialogResult.Cancel, Name = "cancelButton", AccessibleName = "cancelButton" };
        Controls.Add(cancel);

        AcceptButton = ok;
        CancelButton = cancel;
        Palette.Apply(this, _dark);
        _result.ForeColor = Palette.Muted(_dark);
        SkinifyDialogs();
    }

    /// <summary>保存校验：空值直接挡住（空令牌只会让注册/改密 403，用户看不出原因）。
    /// 与内置默认值不同是允许的 —— 自建服务器可以换令牌。</summary>
    private void SaveAndClose()
    {
        if (RegisterToken.Length == 0)
        {
            _result.ForeColor = _dark ? Color.IndianRed : Color.FromArgb(170, 40, 40);
            _result.Text = "注册令牌不能为空（清空后注册 / 改密都会 403）";
            _regToken.Focus();
            return;
        }
        DialogResult = DialogResult.OK;
        Close();
    }

    /// <summary>把旧式 Label/Button/TextBox 统一刷成当前主题色（弹窗里没有皮肤控件时兜底）。</summary>
    private void SkinifyDialogs()
    {
        var p = S5A9LauncherUI.Theme.P;
        BackColor = p.BgBase;
        ForeColor = p.TextPrimary;
        foreach (Control c in Controls)
        {
            switch (c)
            {
                case Label lb:
                    lb.BackColor = Color.Transparent;
                    lb.ForeColor = lb.Name == "hint" ? p.TextMuted : p.TextSecondary;
                    break;
                case Button b:
                    b.FlatStyle = FlatStyle.Flat;
                    b.BackColor = b.Tag as string == "primary" ? p.Gold : p.BtnBg;
                    b.ForeColor = b.Tag as string == "primary" ? p.OnGold : p.TextPrimary;
                    b.FlatAppearance.BorderColor = b.Tag as string == "primary" ? p.GoldDeep : p.GoldLine;
                    b.FlatAppearance.BorderSize = 1;
                    break;
                case TextBox tb:
                    tb.BorderStyle = BorderStyle.FixedSingle;
                    tb.BackColor = p.FieldBg;
                    tb.ForeColor = p.TextPrimary;
                    break;
            }
        }
    }

    /// <summary>验注册令牌：单账号查询必须可用（200=命中 / 404=账号不存在，两种都证明令牌有效），
    /// 再用 POST /api/kick 反证权限边界（应当 403）。</summary>
    private async Task TestTokenAsync()
    {
        var tok = RegisterToken;
        if (tok.Length == 0)
        {
            _result.ForeColor = _dark ? Color.IndianRed : Color.FromArgb(170, 40, 40);
            _result.Text = "注册令牌为空，先填再验";
            return;
        }

        _result.ForeColor = Palette.Muted(_dark);
        _result.Text = "正在连接 " + _host + ":" + _port + " …";
        try
        {
            using var gm = new GmClient(_host, _port, tok);
            var look = await gm.GetAccountAsync("100000");
            var lookupText = look.Exists ? "单账号查询 200" : "单账号查询 404（账号不存在，令牌正常）";
            try
            {
                await gm.ProbeRestrictedAsync();
                _result.ForeColor = _dark ? Color.Goldenrod : Color.FromArgb(150, 110, 0);
                _result.Text = "注册令牌可用（" + lookupText + "），但 /api/kick 竟放行了\r\n服务端权限没拆干净（风险高，请立即轮换注册令牌）";
            }
            catch (GmException ex) when (ex.Status == 403)
            {
                _result.ForeColor = _dark ? Color.LightGreen : Color.FromArgb(22, 120, 58);
                _result.Text = "注册令牌有效：" + lookupText + "\r\n/api/kick 已按权限拒绝（403）✓ 只有注册/改密权限";
            }
        }
        catch (GmException ex)
        {
            _result.ForeColor = _dark ? Color.IndianRed : Color.FromArgb(170, 40, 40);
            _result.Text = ex.Message;
        }
    }
}

// ====================================================================== 主窗体

internal sealed class LauncherForm : S5A9LauncherUI.Controls.SkinForm
{
    private ClientConfig _cfg;
    private string _clientDir;
    private string _registerToken = "";
    private bool _dark = true;
    private bool _loading = true;
    private string _lastAutoUrl = "";
    private Color _statusColor = Color.Gainsboro;
    private Color _clientColor = Color.Gainsboro;
    private Color _integrityColor = Color.Gainsboro;

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    // ---- v1.7 皮肤控件（视觉层全部来自 S5A9LauncherUI，业务逻辑仍在本类）
    private readonly S5A9LauncherUI.Controls.Card _cardClient = new(), _cardServer = new(), _cardAccount = new(), _cardOps = new(), _cardLog = new();
    private readonly S5A9LauncherUI.Controls.SkinField _dirBox = new();
    private readonly S5A9LauncherUI.Controls.SkinField _hostBox = new();
    private readonly S5A9LauncherUI.Controls.SkinNumber _chanBox = new();
    private readonly S5A9LauncherUI.Controls.SkinNumber _gameBox = new();
    private readonly S5A9LauncherUI.Controls.SkinNumber _webBox = new();
    private readonly S5A9LauncherUI.Controls.SkinNumber _gmPortBox = new();
    private readonly S5A9LauncherUI.Controls.SkinField _gmUrlBox = new();
    private readonly S5A9LauncherUI.Controls.SkinField _accBox = new();
    private readonly S5A9LauncherUI.Controls.SkinField _pwBox = new();
    private readonly S5A9LauncherUI.Controls.SkinCheck _remember = new();
    private readonly S5A9LauncherUI.Controls.StatusPill _clientPill = new();
    private readonly S5A9LauncherUI.Controls.StatusPill _status = new();
    // v1.15：在线状态（服务端灯 / 门禁结果 / 公告轮询 / ARAD 退出码）
    private readonly S5A9LauncherUI.Controls.StatusPill _serverPill = new();
    private GateResult? _gate;
    private System.Diagnostics.Process? _arad;
    private System.Windows.Forms.Timer? _noticeTimer;
    private System.Windows.Forms.Timer? _tickTimer;
    private HttpClient? _noticeHttp;
    private string _lastGateLog = "";
    private readonly Label _announce = new();
    /// <summary>v1.10：S5A9_ALLOW_INSECURE_TLS=1 时的红色横幅（绝不静默跳过证书校验）。</summary>
    private readonly Label _tlsBanner = new();
    private readonly Label _maintBanner = new();
    private bool _maintOn;
    private int _tlsH => GmTls.AllowInsecure ? 28 : 0;
    private int _maintH => _maintOn ? 26 : 0;
    private int BannerH => _tlsH + _maintH;
    /// <summary>v1.10：红条把标题栏按钮/胶囊压住过一次——记录已下移量，保证 LayoutAll 可重复调用不累加。</summary>
    private int _hdrShift;
    private readonly Label _integrity = new();
    private readonly Label _footer = new();
    private readonly S5A9LauncherUI.Controls.LogPane _log = new();
    private readonly S5A9LauncherUI.Controls.SkinButton _btnBrowse = new();
    private readonly S5A9LauncherUI.Controls.SkinButton _btnOpenDir = new();
    private readonly S5A9LauncherUI.Controls.SkinButton _btnTest = new();
    private readonly S5A9LauncherUI.Controls.SkinButton _btnSave = new();
    private readonly S5A9LauncherUI.Controls.SkinButton _btnCheck = new();
    private readonly S5A9LauncherUI.Controls.SkinButton _btnPlay = new();
    private readonly S5A9LauncherUI.Controls.SkinButton _btnRegister = new();
    private readonly S5A9LauncherUI.Controls.SkinButton _btnChangePw = new();
    private readonly S5A9LauncherUI.Controls.SkinButton _btnGm = new();
    private readonly S5A9LauncherUI.Controls.SkinButton _btnGmSet = new();
    private readonly S5A9LauncherUI.Controls.SkinButton _btnProbe = new();
    private readonly S5A9LauncherUI.Controls.SkinButton _btnGen = new();
    private Label? _genHint;
    private readonly S5A9LauncherUI.Controls.SkinButton _chipTheme = new();
    private readonly S5A9LauncherUI.Controls.SkinButton _chipWall = new();
    private readonly S5A9LauncherUI.Controls.SkinButton _chipAlign = new();
    private readonly S5A9LauncherUI.Controls.SkinButton _btnMin = new();
    private readonly S5A9LauncherUI.Controls.SkinButton _btnClose = new();
    private readonly S5A9LauncherUI.Controls.SkinProgress _busy = new();
    private readonly List<Label> _cardLabels = new();
    private int _ox = 64;
    private bool _left;
    private bool _wallOn = true;

    public LauncherForm()
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        DeviceIdentity.Detect();   // v1.6：注册限速分桶用的 deviceId（主网卡 MAC 的 SHA256 前 16 hex）
        var ui = ReadUiState(baseDir);
        var dirtyUrl = false;
        if (!string.IsNullOrWhiteSpace(ui.GmUrl))
        {
            var clean = Program.CleanGmUrl(ui.GmUrl);
            dirtyUrl = !string.Equals(clean, ui.GmUrl, StringComparison.Ordinal);
            if (dirtyUrl) ui.GmUrl = clean;   // 历史配置里的 ?k= 令牌链接自动清理（只改 URL，不动令牌字段）
        }
        _clientDir = PickClientDir(ui.ClientDir, baseDir);
        _cfg = ClientConfig.Load(_clientDir);
        // v1.10：把 launcher.json 里的期望证书指纹交给 TLS 层（空 = 只做链校验）
        GmTls.ExpectedSha256 = _cfg.GmCertSha256;
        _registerToken = (ui.RegisterToken ?? "").Trim();
        if (_registerToken.Length == 0) _registerToken = Program.DefaultRegisterToken;   // 空值不可用，回填默认

        // v1.7：壁纸目录（exe 同级 wallpaper\）+ 上次选择；面板对齐
        S5A9LauncherUI.Controls.Wallpaper.Init(baseDir);
        if (!string.IsNullOrWhiteSpace(ui.WallpaperName)) S5A9LauncherUI.Controls.Wallpaper.SelectByName(ui.WallpaperName);
        S5A9LauncherUI.Controls.Wallpaper.Set(ui.WallpaperOn);
        _left = ui.AlignLeft;
        SelfInstallAsked = ui.RelocateAsked;

        BuildUi();
        LoadUiFromState(ui);
        ApplyTheme(ui.Dark);
        _loading = false;
        if (dirtyUrl) SaveUiState();
        // v1.8：老明文口令 / 老 GM 端口 一次性迁移并落盘（迁移后不再重复）
        bool portMigrated = ui.GmPortMigrated || _cfg.GmPortMigrated;
        if (ui.PasswordWasPlain || portMigrated) SaveUiState();
        // GM 端口迁移还要把 launcher.json 一起改掉，否则文件里仍是 23102（两个真相）
        if (portMigrated) SaveConfig(true);

        RefreshClientState();
        RefreshAnnouncement();
        RefreshIntegrity();

        Log("客户端目录：" + _clientDir);
        Log("配置文件：client.ini" + Mark(Path.Combine(_clientDir, "client.ini"))
            + "  launcher.json" + Mark(Path.Combine(_clientDir, "launcher.json"))
            + "  ARAD.exe" + Mark(_cfg.ExePath)
            + "  95JP.dll" + Mark(Path.Combine(_clientDir, "95JP.dll")));
        Log("填账号密码 → [测试连接] → [开始游戏]。账号注册/改密用 [注册账号] / [改密] 按钮（直接调 GM 工作台 " + Program.GmApiPort + " 的账号接口，用注册令牌）；令牌在 [GM 设置] 改。");
        Log("注册令牌：" + MaskToken(_registerToken) + "（只用于账号查询 / 注册 / 改密；v1.7 起没有全权令牌，GM 工作台用管理员口令登录）");
        Log(DeviceIdentity.Ok
            ? "设备标识 deviceId=" + DeviceIdentity.Value + "（主网卡 " + DeviceIdentity.MacHint + "，已按 X-Device-Mac 头带上）"
            : "设备标识：未取到物理网卡（全虚拟/已断开），注册请求不带 X-Device-Mac，退回纯 IP 限额");
        if (dirtyUrl) Log("GM 网页 URL 已清理为干净地址（去掉历史 ?k= 令牌参数）：" + _gmUrlBox.Text.Trim());
        if (ui.PasswordWasPlain) Log("本机口令已从明文迁移为 DPAPI 密文（CurrentUser + 固定熵，s5a9-launcher-ui.json 的 password 现在以 dpapi:v1: 开头）");
        if (portMigrated) Log("GM 端口 23102（安全组已关）已统一为 " + Program.DefaultGmPort + "，并写回 launcher.json（gmPort / gmWebPort 两处同值）");

        StartOnlineState();   // v1.15：首次门禁 + 公告轮询 + 倒计时
    }

    // ─────────────────────────────────────────────────────────────────────
    //  v1.15 在线状态：启动门禁 + 维护公告轮询 + 倒计时刷新
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>启动阶段跑一次门禁，然后挂 15s 公告轮询与 1s 倒计时刷新。</summary>
    private void StartOnlineState()
    {
        _noticeHttp ??= new HttpClient(GmTls.CreateHandler()) { Timeout = TimeSpan.FromSeconds(5) };
        _lastBannerH = BannerH;   // 首次门禁只按现状渲染，不要"减 26"把窗口缩小

        _noticeTimer = new System.Windows.Forms.Timer { Interval = 15_000 };
        _noticeTimer.Tick += async (_, _) => await RefreshNoticeAsync(true);
        _noticeTimer.Start();

        _tickTimer = new System.Windows.Forms.Timer { Interval = 1_000 };
        _tickTimer.Tick += (_, _) =>
        {
            if (!_maintOn) return;
            _maintBanner.Text = _gate?.Notice.Banner() ?? (_maintenance?.Banner() ?? "");
        };
        _tickTimer.Start();

        _ = InitOnlineAsync();
    }

    /// <summary>先跑一次门禁（结论立刻可见），再拉公告；公告若带 maintenance 会再刷一次状态。</summary>
    private async Task InitOnlineAsync()
    {
        await ApplyGateAsync();
        await RefreshNoticeAsync(false);
    }

    private MaintenanceInfo? _maintenance;

    /// <summary>拉公共公告（失败静默；不刷日志），成功后刷新黄条与按钮可用性。</summary>
    private async Task RefreshNoticeAsync(bool periodic)
    {
        var host = _hostBox.Text.Trim();
        var port = (int)_gmPortBox.Value;
        MaintenanceInfo? info;
        try
        {
            info = await LauncherNotice.FetchAsync(_noticeHttp!, host, port, Program.NoticeFile, CancellationToken.None);
        }
        catch
        {
            info = null;    // 静默：维护期公告接口挂了不该刷屏
        }

        if (info is null) return;      // 拉不到就保持上次状态，不清空
        _maintenance = info;
        if (!periodic) Log(info.Enabled
            ? "公告：维护中 —— " + info.Message + (info.EndAt.HasValue ? "（预计 " + info.EndAt.Value.ToString("HH:mm") + " 恢复）" : "")
            : "公告：读取成功（无维护）");
        await ApplyGateAsync(logWhenSame: periodic);
    }

    /// <summary>跑一次门禁并把结果刷到「开始游戏」/服务端灯/黄条上。</summary>
    private async Task<GateResult> ApplyGateAsync(bool logWhenSame = false)
    {
        var host = _hostBox.Text.Trim();
        var chan = (int)_chanBox.Value;
        var game = (int)_gameBox.Value;
        _gate = await NetGate.EvaluateAsync(host, chan, game, _maintenance, Program.SimOffline, Program.SimOnline);

        var g = _gate;
        _serverPill.State = g.Reach ? S5A9LauncherUI.Controls.PillState.Ok : S5A9LauncherUI.Controls.PillState.Idle;
        _serverPill.Text = g.Maintenance ? "服务端：维护中"
            : g.Reach ? ("服务端：在线 " + chan + "/" + game)
            : "服务端不可达";

        _maintOn = g.Maintenance && _maintenance is { Enabled: true };
        if (_maintOn) _maintBanner.Text = _maintenance!.Banner();
        if (BannerH != _lastBannerH)
        {
            _lastBannerH = BannerH;
            ClientSize = new Size(ClientSize.Width, ClientSize.Height + (_maintOn ? 26 : -26));
            MinimumSize = new Size(720, 830 + BannerH);
            LayoutAll();
        }

        _btnPlay.Enabled = !g.Blocked;
        if (g.Blocked) _btnPlay.Text = "开始游戏（暂不可用）";
        else _btnPlay.Text = "开始游戏";

        var line = "门禁 " + g.Reason + "：" + g.Detail;
        if (logWhenSame || line != _lastGateLog)
        {
            _lastGateLog = line;
            Log(g.Blocked ? "! " + line : "✓ " + line);
        }
        return g;
    }

    private int _lastBannerH = -1;


    private static string Mark(string path) => File.Exists(path) ? " ✓" : " ✗";

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (Math.Abs(Program.UiScale - 1f) > 0.001f)
        {
            // 开发用 --scale=1.25 / 1.5：在 100% DPI 机器上等比放大，验证高 DPI 布局不重叠
            AutoScaleMode = AutoScaleMode.None;
            SuspendLayout();
            Scale(new SizeF(Program.UiScale, Program.UiScale));
            // 顺序很重要：Scale() 已经把子控件几何放大过一次，若 DevScale 提前生效，LayoutAll()
            // 会再乘一次 → 卡片变成 1.5² 大小被裁掉。所以先 Scale，再让绘制/布局层按同一倍数重排。
            S5A9LauncherUI.Dpi.DevScale = Program.UiScale;
            ResumeLayout(true);
            // Scale() 对 976 的落地值有取整误差（1.5×→1460 而不是 1464），底部页脚最后一行会被切掉，
            // 所以布局恢复后把客户区钉回设计值×倍数，再重排一次。
            ClientSize = new Size((int)Math.Round(860 * Program.UiScale), (int)Math.Round((976 + BannerH) * Program.UiScale));
            LayoutAll();
            Invalidate(true);
            Log("界面按 " + Program.UiScale.ToString("0.##") + "× 等比缩放（--scale 测试开关）");
        }
    }

    // ---------------------------------------------------------------- UI

    private void BuildUi()
    {
        // v1.7：无边框皮肤窗体（SkinForm 已设 FormBorderStyle.None / Dpi 缩放 / 圆角），这里只管内容
        Text = Program.AppTitle + " Ver" + Program.AppVersion;
        TitleText = "再战魔界 · S5A9 ｜ 自建服登录器";
        ClientSize = new Size(860, 976 + BannerH);
        MinimumSize = new Size(720, 830 + BannerH);
        MaximizeBox = true;
        BackColor = Color.FromArgb(12, 10, 10);

        SuspendLayout();

        // ---- 标题栏右侧：主题 / 壁纸 / 对齐 / 最小化 / 关闭
        Chip(_chipTheme, "深色", S5A9LauncherUI.Glyph.Moon, 860 - 92 - 70 - 8 - 76, 5, 76, "chipTheme");
        Chip(_chipWall, "壁纸", S5A9LauncherUI.Glyph.Image, 860 - 92 - 70 - 8 - 76 - 8 - 70, 5, 70, "chipWallpaper");
        Chip(_chipAlign, "居中", S5A9LauncherUI.Glyph.LayoutCenter, 860 - 92 - 70 - 8 - 76 - 8 - 70 - 8 - 70, 5, 70, "chipAlign");
        _btnMin.Role = S5A9LauncherUI.Controls.BtnRole.Window;
        _btnMin.Glyph = S5A9LauncherUI.Glyph.Minimize;
        _btnMin.IconOnly = true;
        _btnMin.TabStop = false;
        _btnMin.Name = "btnMin";
        _btnMin.AccessibleName = "btnMin";
        _btnMin.SetBounds(776, 5, 36, 28);
        _btnClose.Role = S5A9LauncherUI.Controls.BtnRole.WindowClose;
        _btnClose.Glyph = S5A9LauncherUI.Glyph.Close;
        _btnClose.IconOnly = true;
        _btnClose.TabStop = false;
        _btnClose.Name = "btnClose";
        _btnClose.AccessibleName = "btnClose";
        _btnClose.SetBounds(816, 5, 36, 28);
        Controls.AddRange(new Control[] { _chipTheme, _chipWall, _chipAlign, _btnMin, _btnClose });

        // v1.10：忽略证书校验时，标题栏这排按钮要下移红条高度（放在这里做，否则会被上面的 SetBounds 覆盖）
        if (BannerH > 0)
        {
            int bh = BannerH;
            foreach (var c in new Control[] { _chipAlign, _chipWall, _chipTheme, _btnMin, _btnClose })
                c.Top += bh;
            _hdrShift = bh;
        }

        _chipTheme.Click += (_, _) => { ApplyTheme(!_dark); SaveUiState(); };
        _chipWall.Click += (_, _) =>
        {
            if (!_dark)
            {
                Log("[壁纸] 浅色主题不启用壁纸（切到深色再点）。");
                return;
            }
            if (S5A9LauncherUI.Controls.Wallpaper.Files.Count == 0)
            {
                Log("[壁纸] 未找到图片：把 png/jpg 放进 wallpaper\\ 目录即可（当前无壁纸）。");
                return;
            }
            S5A9LauncherUI.Controls.Wallpaper.Toggle();
            _wallOn = S5A9LauncherUI.Controls.Wallpaper.Enabled;
            Log("[壁纸] " + (_wallOn ? "已开启：" + S5A9LauncherUI.Controls.Wallpaper.CurrentName : "已关闭（纯色卡片）"));
            ApplyTheme(_dark);
            SaveUiState();
        };
        _chipAlign.Click += (_, _) =>
        {
            _left = !_left;
            LayoutAll();
            ApplyTheme(_dark);
            SaveUiState();
        };
        _btnMin.Click += (_, _) => WindowState = FormWindowState.Minimized;
        _btnClose.Click += (_, _) => Close();

        // ---- 卡片 1：客户端
        _cardClient.Title = "客户端";
        _cardClient.Chip = "ARAD.exe · 95JP.dll";
        Card(_cardClient, 140, 100);
        Lbl(_cardClient, "客户端目录", 18, 45, 88, "dirLabel");
        Field(_cardClient, _dirBox, 110, 40, 510, "dirBox");
        _dirBox.ReadOnly = true;
        Btn(_btnBrowse, "浏览", S5A9LauncherUI.Controls.BtnRole.Secondary, S5A9LauncherUI.Glyph.FolderOpen, 630, 40, 84, 30, "browseBtn");
        _btnBrowse.Click += (_, _) => BrowseClientDir();
        _clientPill.Text = "客户端：检测中…";
        _clientPill.Height = 20;
        _clientPill.Name = "clientState";
        _clientPill.SetBounds(110, 76, 230, 20);
        _clientPill.State = S5A9LauncherUI.Controls.PillState.Idle;
        _cardClient.Controls.Add(_clientPill);

        // v1.15：服务端状态灯（15100/15101 探活结果）—— 不可达时变灰 + 文案「服务端不可达」
        _serverPill.Text = "服务端：检测中…";
        _serverPill.Height = 20;
        _serverPill.Name = "serverState";
        _serverPill.AccessibleName = "serverState";
        _serverPill.SetBounds(348, 76, 220, 20);
        _serverPill.State = S5A9LauncherUI.Controls.PillState.Idle;
        _cardClient.Controls.Add(_serverPill);

        // ---- 卡片 2：服务器与端口
        _cardServer.Title = "服务器";
        _cardServer.Chip = "channel 15100 / game 15101";
        Card(_cardServer, 248, 124);
        Lbl(_cardServer, "服务器地址", 18, 43, 88, "hostLabel");
        Field(_cardServer, _hostBox, 110, 38, 170, "hostBox");
        _hostBox.TextChanged += (_, _) => { if (!_loading) SyncGmUrl(); };
        Lbl(_cardServer, "登录端口", 292, 43, 64, "chanLabel");
        Num(_cardServer, _chanBox, 360, 38, 80, "chanBox");
        Lbl(_cardServer, "游戏端口", 452, 43, 64, "gameLabel");
        Num(_cardServer, _gameBox, 520, 38, 80, "gameBox");
        Lbl(_cardServer, "网页端口", 18, 83, 88, "webLabel");
        Num(_cardServer, _webBox, 110, 78, 80, "webBox");
        Lbl(_cardServer, "GM 端口", 200, 83, 64, "gmPortLabel");
        Num(_cardServer, _gmPortBox, 268, 78, 80, "gmPortBox");
        _gmPortBox.ValueChanged += (_, _) => { if (!_loading) SyncGmUrl(); };
        Lbl(_cardServer, "GM 网页 URL", 364, 83, 58, "gmUrlLabel");
        Field(_cardServer, _gmUrlBox, 428, 78, 286, "gmUrlBox");

        // ---- 卡片 3：账号
        _cardAccount.Title = "账号";
        _cardAccount.Chip = "本机保存 · 不明文回传";
        Card(_cardAccount, 380, 120);
        Lbl(_cardAccount, "账号", 18, 43, 44, "accLabel");
        Field(_cardAccount, _accBox, 66, 38, 170, "accBox");
        Lbl(_cardAccount, "密码", 248, 43, 44, "pwLabel");
        Field(_cardAccount, _pwBox, 296, 38, 170, "pwBox");
        _pwBox.UseSystemPasswordChar = true;
        _pwBox.Revealable = true;
        _remember.Text = "记住密码";
        _remember.Name = "rememberBox";
        _remember.AccessibleName = "rememberBox";   // v1.8：UIA 抓取把手
        _remember.Checked = false;
        _remember.SetBounds(486, 42, 120, 24);
        _remember.CheckedChanged += (_, _) => { if (!_loading) SaveUiState(); };
        _cardAccount.Controls.Add(_remember);
        _status.Text = "状态：未检测";
        _status.Height = 22;
        _status.Name = "statusLabel";
        _status.SetBounds(18, 78, 300, 22);
        _status.State = S5A9LauncherUI.Controls.PillState.Idle;
        _cardAccount.Controls.Add(_status);
        _busy.Value = -1;
        _busy.Visible = false;
        _busy.Name = "busyBar";
        _busy.SetBounds(330, 87, 384, 4);
        _cardAccount.Controls.Add(_busy);

        // ---- 卡片 4：操作
        _cardOps.Title = "操作";
        _cardOps.Chip = "";
        Card(_cardOps, 552, 172);
        Btn(_btnTest, "测试连接", S5A9LauncherUI.Controls.BtnRole.Secondary, S5A9LauncherUI.Glyph.Link, 18, 40, 124, 34, "testBtn");
        _btnTest.Click += async (_, _) => await TestAsync();
        Btn(_btnSave, "保存配置", S5A9LauncherUI.Controls.BtnRole.Secondary, S5A9LauncherUI.Glyph.Check, 150, 40, 110, 34, "saveBtn");
        _btnSave.Click += (_, _) => { SaveUiState(); SaveConfig(false); };
        Btn(_btnCheck, "检查客户端", S5A9LauncherUI.Controls.BtnRole.Secondary, S5A9LauncherUI.Glyph.Shield, 268, 40, 124, 34, "checkBtn");
        _btnCheck.Click += async (_, _) => await CheckClientAsync();
        Btn(_btnPlay, "开始游戏", S5A9LauncherUI.Controls.BtnRole.Primary, S5A9LauncherUI.Glyph.Play, 400, 40, 314, 34, "playBtn");
        _btnPlay.Font = S5A9LauncherUI.Fonts.ButtonPrimary;
        _btnPlay.Click += (_, _) => Play();

        Btn(_btnRegister, "注册账号", S5A9LauncherUI.Controls.BtnRole.Accent, S5A9LauncherUI.Glyph.UserPlus, 18, 84, 110, 30, "regBtn");
        // 用 BeginInvoke 把模态弹窗挪出点击处理器：UIA Invoke / 用户点击都能立刻返回，不会再“点了没反应”。
        _btnRegister.Click += (_, _) => BeginInvoke(new Action(() => _ = RegisterFlowAsync()));
        Btn(_btnChangePw, "改密", S5A9LauncherUI.Controls.BtnRole.Accent, S5A9LauncherUI.Glyph.Key, 136, 84, 96, 30, "changePwBtn");
        _btnChangePw.Click += (_, _) => BeginInvoke(new Action(() => _ = ChangePasswordFlowAsync()));
        Btn(_btnGm, "GM 网页", S5A9LauncherUI.Controls.BtnRole.Accent, S5A9LauncherUI.Glyph.Globe, 240, 84, 110, 30, "gmWebBtn");
        _btnGm.Click += (_, _) => OpenGm();
        Btn(_btnGmSet, "GM 设置", S5A9LauncherUI.Controls.BtnRole.Secondary, S5A9LauncherUI.Glyph.Gear, 358, 84, 110, 30, "gmCfgBtn");
        _btnGmSet.Click += (_, _) => OpenGmSettings();
        // 配色/壁纸/对齐 只保留标题栏 chip 一处入口（v1.7 验收：不要两套并存）
        Btn(_btnOpenDir, "打开客户端目录", S5A9LauncherUI.Controls.BtnRole.Secondary, S5A9LauncherUI.Glyph.Folder, 18, 122, 150, 30, "openDirBtn");
        _btnOpenDir.Click += (_, _) => OpenClientDir();
        Btn(_btnProbe, "验证登录", S5A9LauncherUI.Controls.BtnRole.Secondary, S5A9LauncherUI.Glyph.Terminal, 176, 122, 110, 30, "verifyBtn");
        _btnProbe.Click += (_, _) => BeginInvoke(new Action(() => _ = ProbeLoginAsync()));
        var hint = Lbl(_cardOps, "验证登录＝只向 15101 做一次原生握手，不改账号数据", 296, 126, 418, "probeHint");
        hint.Font = S5A9LauncherUI.Fonts.Tiny;
        // v1.9：生成登录器（第 2 行右端空位 476–586，不动第 3 行 y=122，1024×768 与 860×976 都不叠压）
        Btn(_btnGen, "生成登录器", S5A9LauncherUI.Controls.BtnRole.Secondary, S5A9LauncherUI.Glyph.Diamond, 476, 84, 110, 30, "genBtn");
        _btnGen.Click += (_, _) => BeginInvoke(new Action(OpenGenerator));
        // v1.12：生成器就绪状态（UIA: genHintLabel）—— 第 2 行右端剩余 122px，不压任何控件
        _genHint = Lbl(_cardOps, "生成器：未检测", 592, 90, 122, "genHintLabel");
        _genHint.Font = S5A9LauncherUI.Fonts.Tiny;
        _genHint.TextAlign = ContentAlignment.MiddleRight;

        // ---- 卡片 5：运行日志
        _cardLog.Title = "运行日志";
        _cardLog.Chip = "";
        Card(_cardLog, 732, 148);
        _log.Name = "logBox";
        _log.SetBounds(18, 42, 696, 94);
        _cardLog.Controls.Add(_log);

        // ---- 公告 / 完整性 / 页脚（窗口级，不随卡片内部坐标走）
        _announce.AutoSize = false;
        _announce.AutoEllipsis = true;
        _announce.BackColor = Color.Transparent;
        _announce.Font = S5A9LauncherUI.Fonts.Small;
        _announce.TextAlign = ContentAlignment.MiddleLeft;
        _announce.Name = "announceLabel";
        Controls.Add(_announce);

        // v1.10：忽略证书校验时的红色横幅（只有 S5A9_ALLOW_INSECURE_TLS=1 才可见；不静默）
        _tlsBanner.AutoSize = false;
        _tlsBanner.TextAlign = ContentAlignment.MiddleCenter;
        _tlsBanner.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
        _tlsBanner.BackColor = Color.FromArgb(122, 30, 30);
        _tlsBanner.ForeColor = Color.FromArgb(255, 230, 225);
        _tlsBanner.Text = "⚠ 已忽略证书校验（仅调试）· " + GmTls.InsecureEnv + "=1";
        _tlsBanner.Name = "tlsBannerLabel";
        _tlsBanner.AccessibleName = "tlsBannerLabel";
        _tlsBanner.Visible = GmTls.AllowInsecure;
        Controls.Add(_tlsBanner);

        // v1.15：维护公告黄条（notice.maintenance.enabled=true 时才出现；位置在红条下方，两者可叠加）
        _maintBanner.AutoSize = false;
        _maintBanner.TextAlign = ContentAlignment.MiddleCenter;
        _maintBanner.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
        _maintBanner.BackColor = Color.FromArgb(122, 92, 18);
        _maintBanner.ForeColor = Color.FromArgb(255, 240, 205);
        _maintBanner.Text = "";
        _maintBanner.Name = "maintBannerLabel";
        _maintBanner.AccessibleName = "maintBannerLabel";
        _maintBanner.Visible = false;
        Controls.Add(_maintBanner);

        _integrity.AutoSize = false;
        _integrity.AutoEllipsis = true;
        _integrity.BackColor = Color.Transparent;
        _integrity.Font = S5A9LauncherUI.Fonts.Small;
        _integrity.TextAlign = ContentAlignment.MiddleLeft;
        _integrity.Name = "integrityLabel";
        Controls.Add(_integrity);

        _footer.AutoSize = false;
        _footer.BackColor = Color.Transparent;
        _footer.Font = S5A9LauncherUI.Fonts.Tiny;
        _footer.Name = "footerLabel";
        _footer.Text = "未实现（见 v1.9 待办）：伤害统计 / 连发 / 战斗力 / 多开。\r\n"
                     + "注册/改密走 GM 工作台 " + Program.GmApiPort + "（[GM 网页] 用管理员口令登录；令牌只给 API 用，见 [GM 设置]）。";
        _footer.TextAlign = ContentAlignment.MiddleLeft;
        Controls.Add(_footer);

        LayoutAll();
        ResumeLayout(true);

        FormClosing += (_, _) => SaveUiState();
    }

    // ---------------------------------------------------------------- 皮肤控件落位（v1.7）

    /// <summary>当前落位目标卡片：Btn() 跟随最近一次 Card() 调用。</summary>
    private Control _host = null!;

    private void Card(S5A9LauncherUI.Controls.Card c, int y, int h)
    {
        c.SetBounds(64, y, 732, h);
        Controls.Add(c);
        _host = c;
    }

    private void Chip(S5A9LauncherUI.Controls.SkinButton b, string text, S5A9LauncherUI.Glyph glyph, int x, int y, int w, string name)
    {
        b.Text = text;
        b.Role = S5A9LauncherUI.Controls.BtnRole.Chip;
        b.Glyph = glyph;
        b.Name = name;
        b.AccessibleName = name;   // v1.8：给 UIA 留把手（自绘控件靠 AccessibleName 才能按名字点到）
        b.SetBounds(x, y, w, 28);
        Controls.Add(b);
    }

    private Label Lbl(Control parent, string text, int x, int y, int w, string name)
    {
        var l = new Label
        {
            Text = text,
            AutoSize = false,
            BackColor = Color.Transparent,
            Name = name,
            AccessibleName = name,   // v1.8：UIA 抓取把手
            Font = S5A9LauncherUI.Fonts.Small,
            TextAlign = ContentAlignment.MiddleLeft,
        };
        l.SetBounds(x, y + 6, w, 20);
        parent.Controls.Add(l);
        _cardLabels.Add(l);
        return l;
    }

    private static void Field(Control parent, S5A9LauncherUI.Controls.SkinField f, int x, int y, int w, string name)
    {
        f.SetBounds(x, y, w, 32);
        f.Inner.Name = name;
        f.AccessibleName = name;          // v1.8：UIA 抓取把手
        f.Inner.AccessibleName = name;
        parent.Controls.Add(f);
    }

    private static void Num(Control parent, S5A9LauncherUI.Controls.SkinNumber n, int x, int y, int w, string name)
    {
        n.Minimum = 1;
        n.Maximum = 65535;
        n.SetBounds(x, y, w, 32);
        n.Inner.Name = name;
        n.AccessibleName = name;          // v1.8：UIA 抓取把手
        n.Inner.AccessibleName = name;
        parent.Controls.Add(n);
    }

    private void Btn(S5A9LauncherUI.Controls.SkinButton b, string text, S5A9LauncherUI.Controls.BtnRole role,
                     S5A9LauncherUI.Glyph glyph, int x, int y, int w, int h, string name)
    {
        b.Text = text;
        b.Role = role;
        b.Glyph = glyph;
        b.Name = name;
        b.AccessibleName = name;          // v1.8：UIA 抓取把手（自绘按钮没有 AutomationId，只能靠这个）
        b.SetBounds(x, y, w, h);
        _host.Controls.Add(b);
    }

    /// <summary>按窗口宽度摆放 5 张卡片与底部三行：居中（默认）或靠左，DPI 一致缩放。</summary>
    private void LayoutAll()
    {
        float sc = S5A9LauncherUI.Dpi.S(this);
        if (sc <= 0) sc = 1f;
        int contentW = (int)Math.Round(732 * sc);
        int minOx = (int)Math.Round(64 * sc);
        _ox = _left ? minOx : Math.Max(minOx, (Width - contentW) / 2);

        void Place(Control c, int y, int h)
        {
            int yy = (int)Math.Round((y + BannerH) * sc);
            c.SetBounds(_ox, yy, contentW, h > 0 ? (int)Math.Round(h * sc) : c.Height);
        }

        // v1.10：忽略证书校验时顶部的红色横幅（把整个内容区下移 BannerH）
        if (_tlsBanner is not null)
            _tlsBanner.SetBounds(0, 0, Width, Math.Max(0, (int)Math.Round(BannerH * sc)));

        // v1.15：维护黄条贴在红条下面（红条不显示时 y=0）；两块的合计高度就是 BannerH
        if (_maintBanner is not null)
        {
            int tlsPx = Math.Max(0, (int)Math.Round(_tlsH * sc));
            int mPx = Math.Max(0, (int)Math.Round(_maintH * sc));
            _maintBanner.SetBounds(0, tlsPx, Width, mPx);
            _maintBanner.Visible = _maintOn;
        }

        // v1.10：红条高度变化时，标题栏的胶囊/最小化/关闭也同步下移同一个量（否则压住红条文字）
        int wantShift = Math.Max(0, (int)Math.Round(BannerH * sc));
        if (wantShift != _hdrShift)
        {
            int delta = wantShift - _hdrShift;
            _hdrShift = wantShift;
            foreach (var c in new Control[] { _chipAlign, _chipWall, _chipTheme, _btnMin, _btnClose })
                if (c is not null) c.Top += delta;
        }

        Place(_cardClient, 140, 100);
        Place(_cardServer, 248, 124);
        Place(_cardAccount, 380, 120);
        Place(_cardOps, 552, 172);
        Place(_cardLog, 732, 148);
        Place(_announce, 890, 20);
        Place(_integrity, 912, 20);
        Place(_footer, 926, 42);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_cardLog is null) return;
        LayoutAll();
    }

    /// <summary>标题区（卡片上方 44–134 设计像素）：eyebrow + 字形描边标题 + 版本胶囊 + 副标题 + 金色分隔线。</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        var p = S5A9LauncherUI.Theme.P;
        float sc = S5A9LauncherUI.Dpi.S(this);
        if (sc <= 0) sc = 1f;
        var st = g.Save();
        g.ScaleTransform(sc, sc);
        float ox = _ox / sc;
        float w = 732;
        // v1.10：忽略证书校验时顶部有红色横幅，标题区整体下移
        float bh = BannerH;

        Draw.Text(g, "OPERATIONS  /  S5A9", S5A9LauncherUI.Fonts.Eyebrow, p.Gold,
            new RectangleF(ox, 52 + bh, 420, 16), StringAlignment.Near, StringAlignment.Center);

        var wm = "再战魔界";
        Draw.StrokedText(g, wm, S5A9LauncherUI.Fonts.Wordmark, new RectangleF(ox - 2, 66 + bh, 420, 40),
            S5A9LauncherUI.Palette.A(p.GoldDeep, 255), p.GoldBright, p.Gold, 1.6f);
        float wmW = Draw.MeasureStroked(g, wm, S5A9LauncherUI.Fonts.Wordmark);

        var ver = "Ver" + Program.AppVersion;
        var vs = Draw.Measure(g, ver, S5A9LauncherUI.Fonts.Tiny);
        var vr = new RectangleF(ox + wmW + 12, 76 + bh, vs.Width + 20, 18);
        Draw.FillRound(g, vr, 9f, S5A9LauncherUI.Palette.A(p.Gold, p.Dark ? 26 : 34));
        Draw.StrokeRound(g, vr, 9f, S5A9LauncherUI.Palette.A(p.GoldLine, 90), 1f);
        Draw.Text(g, ver, S5A9LauncherUI.Fonts.Tiny, S5A9LauncherUI.Palette.A(p.GoldBright, 235), vr,
            StringAlignment.Center, StringAlignment.Center);

        Draw.Text(g, "自建服 · 带启动票据拉起 ARAD.exe（channel 15100 / game 15101 / web 15104）",
            S5A9LauncherUI.Fonts.Small, p.TextMuted, new RectangleF(ox, 112 + bh, w, 18), StringAlignment.Near, StringAlignment.Center);

        Draw.GoldRule(g, new RectangleF(ox, 134 + bh, w, 1.5f), p.GoldLine, 120);
        g.Restore(st);
    }

    private void ApplyTheme(bool dark)
    {
        _dark = dark;
        S5A9LauncherUI.Theme.Set(dark);
        RefreshTheme();

        foreach (var l in _cardLabels) l.ForeColor = S5A9LauncherUI.Theme.P.TextSecondary;
        _announce.ForeColor = S5A9LauncherUI.Theme.P.TextSecondary;
        _integrity.ForeColor = S5A9LauncherUI.Theme.P.TextMuted;
        _footer.ForeColor = S5A9LauncherUI.Theme.P.TextMuted;
        _status.ForeColor = S5A9LauncherUI.Theme.P.TextPrimary;

        _chipTheme.Text = dark ? "深色" : "浅色";
        _chipTheme.Glyph = dark ? S5A9LauncherUI.Glyph.Moon : S5A9LauncherUI.Glyph.Sun;
        _chipWall.Text = _wallOn ? "壁纸" : "无壁纸";
        _chipAlign.Text = _left ? "靠左" : "居中";
        _chipAlign.Glyph = _left ? S5A9LauncherUI.Glyph.LayoutLeft : S5A9LauncherUI.Glyph.LayoutCenter;
        Invalidate(true);
    }

    private Color OkColor => _dark ? Color.LightGreen : Color.FromArgb(22, 120, 58);
    private Color WarnColor => _dark ? Color.Khaki : Color.FromArgb(150, 100, 0);
    private Color BadColor => _dark ? Color.IndianRed : Color.FromArgb(170, 40, 40);
    private Color MutedColor => S5A9LauncherUI.Theme.P.TextMuted;

    private S5A9LauncherUI.Controls.PillState StateOf(Color c)
    {
        if (c == OkColor) return S5A9LauncherUI.Controls.PillState.Ok;
        if (c == WarnColor) return S5A9LauncherUI.Controls.PillState.Warn;
        if (c == BadColor) return S5A9LauncherUI.Controls.PillState.Error;
        return S5A9LauncherUI.Controls.PillState.Idle;
    }

    private void SetStatus(string text, Color color)
    {
        _statusColor = color;
        _status.Text = "状态：" + text;
        _status.State = StateOf(color);
    }

    /// <summary>忙状态：状态行 + 跑马灯进度条 + 等待光标。网络请求期间用它代替“界面像冻住”。</summary>
    private void SetBusy(bool on, string? message)
    {
        _busy.Active = on;
        UseWaitCursor = on;
        if (on) _status.State = S5A9LauncherUI.Controls.PillState.Running;
        if (message is not null) SetStatus(message, MutedColor);
    }

    private void SetClientState(string text, Color color)
    {
        _clientColor = color;
        _clientPill.Text = text;
        _clientPill.State = StateOf(color);
    }

    private void SetIntegrity(string text, Color color)
    {
        _integrityColor = color;
        _integrity.Text = "完整性：" + text;
        _integrity.ForeColor = color;
    }

    // ---------------------------------------------------------------- 配置加载

    private sealed class UiState
    {
        public string Account = "";
        public string Password = "";
        public bool Remember;
        public string ClientDir = "";
        public string Host = "";
        public string RegisterToken = "";
        public int? ChannelPort;
        public int? GamePort;
        public int? WebPort;
        public int? GmPort;
        public string GmUrl = "";
        public bool Dark = true;
        public bool WallpaperOn = true;
        public string WallpaperName = "";
        public bool AlignLeft;
        /// <summary>v1.7：「复制到 %LOCALAPPDATA%」只问一次，结果记在这里，之后不再提示。</summary>
        public bool RelocateAsked;
        /// <summary>v1.8：读到的 password 是历史明文（没有 dpapi: 前缀），下次保存时自动加密。</summary>
        public bool PasswordWasPlain;
        /// <summary>v1.8：GM 端口读到的是已废弃的 23102，已统一回 23103。</summary>
        public bool GmPortMigrated;
    }

    private static string UiStatePath(string baseDir) => Path.Combine(baseDir, "s5a9-launcher-ui.json");

    private UiState ReadUiState(string baseDir)
    {
        var ui = new UiState();
        try
        {
            var path = UiStatePath(baseDir);
            if (!File.Exists(path)) return ui;
            var root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (root is null) return ui;
            ui.Account = root["account"]?.ToString() ?? "";
            // v1.8：口令用 DPAPI 加密存；历史明文原样读出来（并在下次保存时自动加密）
            var rawPw = root["password"]?.ToString() ?? "";
            ui.Password = DpapiSecret.Unprotect(rawPw);
            ui.PasswordWasPlain = rawPw.Length > 0 && !DpapiSecret.IsProtected(rawPw);
            // v1.1 的状态文件总是明文存密码（没有 rememberPassword 键），按“已记住”迁移
            ui.Remember = root["rememberPassword"] is null
                ? ui.Password.Length > 0
                : bool.TryParse(root["rememberPassword"]?.ToString(), out var r) && r;
            ui.ClientDir = root["clientDir"]?.ToString() ?? "";
            ui.Host = root["host"]?.ToString() ?? "";
            // v1.7：旧的 gmToken（全权令牌）读到就忽略，不报错；下次保存自然把它从文件里删掉
            if (root["gmToken"] is not null) RemoveLegacyGmToken(path);
            var regNode = root["registerToken"];
            ui.RegisterToken = regNode is null ? Program.DefaultRegisterToken : (regNode.ToString() ?? "");
            ui.ChannelPort = ParseNullableInt(root["channelPort"]);
            ui.GamePort = ParseNullableInt(root["gamePort"]);
            ui.WebPort = ParseNullableInt(root["webPort"]);
            ui.GmPort = ParseNullableInt(root["gmPort"]);
            ui.GmUrl = root["gmUrl"]?.ToString() ?? "";
            if (root["theme"]?.ToString() is { } theme) ui.Dark = !theme.Equals("light", StringComparison.OrdinalIgnoreCase);
            ui.WallpaperOn = root["wallpaperOn"] is null || (bool.TryParse(root["wallpaperOn"]?.ToString(), out var wo) && wo);
            ui.WallpaperName = root["wallpaperName"]?.ToString() ?? "";
            ui.AlignLeft = bool.TryParse(root["alignLeft"]?.ToString(), out var al) && al;
            ui.RelocateAsked = bool.TryParse(root["relocateAsked"]?.ToString(), out var ra) && ra;
        }
        catch
        {
            // 状态文件坏了就用默认值
        }
        return ui;
    }

    private static int? ParseNullableInt(JsonNode? node) =>
        int.TryParse(node?.ToString(), out var v) && v > 0 && v <= 65535 ? v : null;

    /// <summary>v1.7：把配置里遗留的 `gmToken`（全权令牌）静默删掉 —— 读到就忽略、不报错。
    /// 删除失败也无所谓：下一次 SaveUiState 写出来的文件本来就不含这个键了。</summary>
    private static void RemoveLegacyGmToken(string path)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is not JsonObject root) return;
            if (!root.Remove("gmToken")) return;
            var opt = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            AtomicFile.WriteAllText(path, root.ToJsonString(opt));
        }
        catch
        {
            // 配置清理失败不影响启动
        }
    }

    private string UiStateFile => UiStatePath(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));

    private void SaveUiState()
    {
        try
        {
            var root = new JsonObject
            {
                ["account"] = _accBox.Text.Trim(),
                ["rememberPassword"] = _remember.Checked,
                ["clientDir"] = _clientDir,
                ["host"] = _hostBox.Text.Trim(),
                ["channelPort"] = (int)_chanBox.Value,
                ["gamePort"] = (int)_gameBox.Value,
                ["webPort"] = (int)_webBox.Value,
                ["gmPort"] = (int)_gmPortBox.Value,
                ["gmUrl"] = _gmUrlBox.Text.Trim(),
                ["registerToken"] = _registerToken,
                ["theme"] = _dark ? "dark" : "light",
                ["wallpaperOn"] = S5A9LauncherUI.Controls.Wallpaper.Enabled,
                ["wallpaperName"] = S5A9LauncherUI.Controls.Wallpaper.CurrentName,
                ["alignLeft"] = _left,
                ["relocateAsked"] = SelfInstallAsked,
            };
            // 只有勾了「记住密码」才落盘；没勾就整个文件不含 password 键（旧密码不会残留）
            // v1.8：落盘的是 DPAPI 密文（dpapi:v1:<base64>，CurrentUser 范围），不再是明文
            if (_remember.Checked) root["password"] = DpapiSecret.Protect(_pwBox.Text);

            var opt = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            AtomicFile.WriteAllText(UiStateFile, root.ToJsonString(opt));
        }
        catch
        {
            // 本地便利存储，写不进去不影响启动
        }
    }

    private static string PickClientDir(string saved, string baseDir)
    {
        bool HasArad(string d) => !string.IsNullOrWhiteSpace(d) && File.Exists(Path.Combine(d, "ARAD.exe"));
        if (HasArad(saved)) return saved;
        if (HasArad(baseDir)) return baseDir;
        if (Directory.Exists(Program.DefaultClientDir)) return Program.DefaultClientDir;
        return baseDir;
    }

    private void LoadUiFromState(UiState ui)
    {
        _dirBox.Text = _clientDir;
        _hostBox.Text = string.IsNullOrWhiteSpace(ui.Host) ? _cfg.Host : ui.Host;
        SetNum(_chanBox, ui.ChannelPort ?? _cfg.ChannelPort);
        SetNum(_gameBox, ui.GamePort ?? _cfg.GamePort);
        var webPort = ui.WebPort ?? Program.DefaultWebPort;
        if (webPort == Program.LegacyWebPort) webPort = Program.DefaultWebPort;   // 老配置里的 23104 自动迁移
        SetNum(_webBox, webPort);
        // v1.8：GM 端口统一到 23103 —— 老配置/launcher.json 里的 23102（安全组已关）自动迁移
        var gmPort = ui.GmPort ?? _cfg.GmPort;
        if (gmPort == Program.LegacyGmPort) { gmPort = Program.DefaultGmPort; ui.GmPortMigrated = true; }
        SetNum(_gmPortBox, gmPort);

        _lastAutoUrl = Program.BuildGmUrl(_hostBox.Text.Trim(), (int)_gmPortBox.Value);
        _gmUrlBox.Text = string.IsNullOrWhiteSpace(ui.GmUrl) ? _lastAutoUrl : ui.GmUrl;

        _accBox.Text = ui.Account;
        _pwBox.Text = ui.Password;
        _remember.Checked = ui.Remember;
    }

    private static void SetNum(S5A9LauncherUI.Controls.SkinNumber box, int value) =>
        box.Value = Math.Clamp(value, box.Minimum, box.Maximum);

    private void SyncGmUrl()
    {
        var host = _hostBox.Text.Trim();
        int port = (int)_gmPortBox.Value;
        var current = _gmUrlBox.Text.Trim();
        var auto = Program.BuildGmUrl(host, port);
        if (current.Length == 0 || string.Equals(current, _lastAutoUrl, StringComparison.OrdinalIgnoreCase))
        {
            _lastAutoUrl = auto;
            _gmUrlBox.Text = auto;
            return;
        }
        // v1.8：手改过的 URL 也做端口对齐 —— host 与本机配置相同就把端口纠正成 GM 端口，
        // 保证「端口输入框 / 保存下来的 gmWebPort / GM 网页跳转」三处永远是同一个值。
        if (Uri.TryCreate(Program.CleanGmUrl(current), UriKind.Absolute, out var u) &&
            string.Equals(u.Host, host, StringComparison.OrdinalIgnoreCase) && u.Port != port)
        {
            _gmUrlBox.Text = new UriBuilder(u) { Port = port }.Uri.ToString();
        }
    }

    // ---------------------------------------------------------------- 客户端目录

    private void BrowseClientDir()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "选择再战魔界客户端目录（含 ARAD.exe / 95JP.dll / Script.pvf）",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
        };
        if (Directory.Exists(_clientDir)) dlg.SelectedPath = _clientDir;
        else if (Directory.Exists(Program.DefaultClientDir)) dlg.SelectedPath = Program.DefaultClientDir;

        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        SetClientDir(dlg.SelectedPath);
    }

    private void SetClientDir(string dir)
    {
        _clientDir = dir;
        _cfg = ClientConfig.Load(dir);
        _dirBox.Text = dir;
        RefreshClientState();
        RefreshAnnouncement();
        RefreshIntegrity();
        SaveUiState();
        Log("客户端目录已切换：" + dir);
        var v = ClientInspector.Validate(dir);
        if (v.Ok) Log("  ARAD.exe / 95JP.dll / Script.pvf 均已找到");
        else Log("  ！" + v.Text);
    }

    private void RefreshClientState()
    {
        var v = ClientInspector.Validate(_clientDir);
        SetClientState(v.Text, v.Ok ? OkColor : BadColor);
    }

    private void RefreshAnnouncement()
    {
        string text;
        try
        {
            text = ClientInspector.LoadAnnouncement(_clientDir);
        }
        catch
        {
            text = "";
        }
        _announce.Text = "公告：" + (string.IsNullOrWhiteSpace(text) ? "暂无公告" : text);
    }

    private void RefreshIntegrity()
    {
        var manifest = ClientInspector.LoadManifest(_clientDir);
        var r = ClientInspector.CompareSizes(_clientDir, manifest);
        var color = manifest.Count == 0 ? WarnColor : (r.Bad == 0 ? OkColor : WarnColor);
        var brief = manifest.Count == 0 ? "未找到 client-managed.json" : "清单 " + r.Total + " 项，异常 " + r.Bad + " 项";
        SetIntegrity(brief + "（点 [检查客户端] 做 sha256 全量校验）", color);
        if (manifest.Count > 0 && r.Bad > 0) Log("完整性：" + r.Detail);
    }

    private void OpenClientDir()
    {
        try
        {
            if (!Directory.Exists(_clientDir))
            {
                Log("！客户端目录不存在：" + _clientDir);
                return;
            }
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + _clientDir + "\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log("！打开目录失败：" + ex.Message);
        }
    }

    private async Task CheckClientAsync()
    {
        var manifest = ClientInspector.LoadManifest(_clientDir);
        if (manifest.Count == 0)
        {
            Log("！客户端目录没有 client-managed.json，无法比对完整性");
            SetIntegrity("未找到 client-managed.json", WarnColor);
            return;
        }

        _btnCheck.Enabled = false;
        SetStatus("正在校验客户端 sha256…", MutedColor);
        Log("—— 客户端完整性校验（大小 + sha256）——");
        try
        {
            var dir = _clientDir;
            // 大文件哈希放后台线程，UI 不卡死
            var result = await Task.Run(() => ClientInspector.VerifyHashes(dir, manifest));
            foreach (var line in result.Lines) Log(line);
            SetIntegrity(result.Detail, result.Bad == 0 ? OkColor : BadColor);
            SetStatus(result.Bad == 0 ? "客户端校验通过" : "客户端校验发现 " + result.Bad + " 项异常", result.Bad == 0 ? OkColor : BadColor);
            if (result.Bad > 0)
                Log("提示：Script.pvf 若被换过补丁版本，大小/哈希就会与官方清单不一致（不影响本登录器直接启动）。");
        }
        catch (Exception ex)
        {
            Log("！校验失败：" + ex.Message);
        }
        finally
        {
            _btnCheck.Enabled = true;
        }
    }

    // ---------------------------------------------------------------- 配置保存 / 启动

    private bool PullConfigFromUi(bool quiet)
    {
        var host = _hostBox.Text.Trim();
        if (host.Length == 0)
        {
            if (!quiet) Log("！服务器地址不能为空");
            return false;
        }
        if (!Regex.IsMatch(host, @"^[A-Za-z0-9\.\-_]+$"))
        {
            if (!quiet) Log("！服务器地址只能是 IP 或域名");
            return false;
        }
        _cfg.Host = host;
        _cfg.ChannelPort = (int)_chanBox.Value;
        _cfg.GamePort = (int)_gameBox.Value;
        _cfg.WebPort = (int)_webBox.Value;
        _cfg.GmPort = (int)_gmPortBox.Value;
        // v1.8：保存前把 GM 网页 URL 的端口对齐到 gmPort，避免 s5a9-launcher-ui.json 里留旧端口
        if (!_loading) SyncGmUrl();
        return true;
    }

    private void SaveConfig(bool quiet)
    {
        if (!PullConfigFromUi(quiet)) return;
        try
        {
            _cfg.Save();
            if (quiet) Log("配置已保存（client.ini / launcher.json）");
            else
            {
                Log("已写入 client.ini：address=" + _cfg.Host + " port=" + _cfg.ChannelPort);
                Log("已写入 launcher.json：host=" + _cfg.Host + " channelPort=" + _cfg.ChannelPort + " gamePort=" + _cfg.GamePort + " gmWebPort=" + _cfg.GmPort);
            }
        }
        catch (Exception ex)
        {
            Log("！保存失败：" + ex.Message);
        }
    }

    /// <summary>账号 / 密码 / 客户端目录的输入校验：返回 null 表示通过。</summary>
    private string? ValidateLoginInputs(string account, string password)
    {
        if (string.IsNullOrWhiteSpace(_clientDir)) return "未选择客户端目录";
        if (!Directory.Exists(_clientDir)) return "客户端目录不存在：" + _clientDir;
        if (!File.Exists(_cfg.ExePath)) return "客户端目录没有 ARAD.exe：" + _clientDir;
        if (account.Length == 0) return "请先填写账号（开发账号 100000 / 123456）";
        if (!Regex.IsMatch(account, @"^[A-Za-z0-9_\-]{1,30}$")) return "账号只能是 1–30 位字母 / 数字 / 下划线 / 减号";
        if (account.Contains('?')) return "账号不能包含 ?（会破坏启动票据）";
        if (password.Length == 0) return "密码不能为空";
        if (password.Length < 6 || password.Length > 64) return "密码需 6–64 个字符";
        return null;
    }

    private async void Play()
    {
        if (!PullConfigFromUi(false)) return;

        // v1.15：启动前先过在线门禁（15100/15101 不通 或 公告维护中 → 不拉起 ARAD，别让玩家先等 ARAD 再看到 -1）
        while (true)
        {
            var gate = await ApplyGateAsync();
            if (!gate.Blocked) break;

            var head = gate.Maintenance
                ? "服务器维护中，游戏无法启动。"
                : "服务器维护中或暂时离线，游戏无法启动。";
            var detail = gate.Maintenance ? (_maintenance?.Banner() ?? gate.Detail) : gate.Detail;
            SetStatus(gate.Maintenance ? ("维护中：" + (gate.Notice.Message ?? "")) : "服务端不可达，已阻止启动", BadColor);
            Log("！已阻止启动：" + gate.Detail + "（未拉起 ARAD）");
            var ans = MessageBox.Show(this,
                head + "\n\n" + detail + "\n\n点「重试」重新检测；服务恢复后「开始游戏」会自动变回可点。",
                Program.AppTitle, MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning);
            if (ans != DialogResult.Retry) return;
        }

        var account = _accBox.Text.Trim();
        var password = _pwBox.Text;
        var invalid = ValidateLoginInputs(account, password);
        if (invalid is not null)
        {
            Log("！" + invalid);
            SetStatus(invalid, BadColor);
            MessageBox.Show(this, invalid, Program.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            if (account.Length == 0) _accBox.Focus(); else _pwBox.Focus();
            return;
        }

        SaveUiState();

        // Ver1.5：先判定账号是否存在（服务端已取消 15101 自动建号），未注册就不拉起客户端
        if (!await PreflightAccountAsync(account, "开始游戏", modal: true)) return;

        // 同一台机器开第二个客户端会被客户端自身拒绝（ARAD 单实例门禁），先明确处理
        var running = Process.GetProcessesByName("ARAD");
        if (running.Length > 0)
        {
            Log("检测到已有客户端在运行：ARAD.exe pid " + string.Join(", ", running.Select(p => p.Id)) + "（客户端不允许双开）");
            var ans = MessageBox.Show(this,
                "已有客户端在运行（ARAD.exe pid " + string.Join(", ", running.Select(p => p.Id)) + "）。\r\n"
                + "客户端不允许同一台机器双开。\r\n\r\n"
                + "是：关闭旧客户端并用当前账号重新登录\r\n否：保留现状，什么都不做",
                Program.AppTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (ans != DialogResult.Yes)
            {
                SetStatus("已有客户端在运行，已取消本次启动", WarnColor);
                return;
            }
            foreach (var p in running)
            {
                try { p.Kill(true); p.WaitForExit(5000); } catch { }
            }
            Log("已关闭旧的客户端进程");
        }

        // v1.15.4：拉起 ARAD 前必须在线校验口令（与 Web 侧策略一致）——
        // 之前只判账号是否存在，口令输错照样拉起客户端（等于绕过登录）。
        // 网络类失败（超时/不可达）放行，只用黄条提醒，不拦玩家。
        var auth = await Task.Run(() => global::S5A9Launcher.Core.NativeAuth.Check(
            _cfg.Host, _cfg.GamePort > 0 ? _cfg.GamePort : 15101, account, password, 8000));
        if (!auth.Ok)
        {
            if (auth.Detail.Contains("账号或密码不正确", StringComparison.Ordinal))
            {
                Log("！登录预检：口令校验失败 —— " + auth.Detail + "（未拉起 ARAD）");
                SetStatus("账号或密码不正确，请检查后重试", BadColor);
                MessageBox.Show(this, "账号或密码不正确，请检查后重试。\r\n\r\n忘记密码请联系服主在 GM 工作台重置。",
                    Program.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;                      // 关键：不产生 ARAD 进程
            }
            Log("！登录预检未能完成口令校验（" + auth.Detail + "），按网络问题放行");
            SetStatus("口令未能在线校验（网络问题），继续启动游戏", WarnColor);
        }
        else
        {
            Log("· 登录预检：口令校验通过（15101，账号 " + account + "）");
        }

        SaveConfig(true);

        try
        {
            var ticket = BuildTicket(_cfg.Host, _cfg.ChannelPort, account, Md5Hex(password));
            var session = Guid.NewGuid().ToString("N");
            var psi = new ProcessStartInfo(_cfg.ExePath)
            {
                WorkingDirectory = _clientDir,
                UseShellExecute = false,
                Arguments = "\"" + ticket + "\"",
            };
            psi.Environment["S5A9_LAUNCHER_SESSION"] = session;
            psi.Environment["S5A9_CLIENT_WEB_PORT"] = _cfg.WebPort.ToString();
            var proc = Process.Start(psi);
            Log("已启动 ARAD.exe（pid " + (proc?.Id.ToString() ?? "?") + "）：服务器 " + _cfg.Host + ":" + _cfg.ChannelPort + "，账号 " + account);
            Log("启动票据：" + MaskTicket(ticket));
            Log("环境：S5A9_LAUNCHER_SESSION=" + session[..8] + "…，S5A9_CLIENT_WEB_PORT=" + _cfg.WebPort);
            SetStatus("客户端已启动，等待进入游戏…", OkColor);

            // v1.15：客户端退出码 -1 / 4294967295 / 1 → 很可能是被服务器重启踢下线，给友好文案（不弹红框）
            _arad = proc;
            if (proc is not null)
            {
                proc.EnableRaisingEvents = true;
                proc.Exited += (_, _) => { try { BeginInvoke(() => OnAradExited(proc.ExitCode)); } catch { } };
            }
        }
        catch (Exception ex)
        {
            Log("！启动失败：" + ex.Message);
            SetStatus("启动失败：" + ex.Message, BadColor);
        }
    }

    // ---------------------------------------------------------------- 注册 / 改密 / 验证登录

    /// <summary>
    /// v1.15：客户端退出码判定。ARAD 被服务器重启踢掉时常见 -1 / 0xFFFFFFFF / 1，
    /// 这类不是"启动失败"，写友好文案即可，不弹错误框；维护中时该文案不会被维护提示盖掉。
    /// </summary>
    private void OnAradExited(int code)
    {
        bool kicked = code == -1 || code == unchecked((int)0xFFFFFFFF) || code == 1;
        if (kicked)
        {
            var msg = "客户端已断开（可能是服务器重启维护，请等提示消失后重试）";
            Log("· " + msg + "（ARAD 退出码 " + code + "）");
            if (!(_maintenance is { Enabled: true }))
                SetStatus(msg, WarnColor);
            else
                SetStatus("维护中：" + (_maintenance!.Message ?? ""), WarnColor);
        }
        else
        {
            Log("· 客户端已退出（退出码 " + code + "）");
        }
        _arad = null;
    }

    private GmClient NewGmClient() => new(_hostBox.Text.Trim(), (int)_gmPortBox.Value, _registerToken, Log);

    /// <summary>日志里只写令牌角色，永不写令牌值。</summary>
    private string TokenRoleText() => "注册令牌";

    /// <summary>注册/改密/单账号查询统一用注册令牌（v1.7 起没有全权令牌可回退）。
    /// 令牌为空时由 [GM 设置] 的保存校验挡住；启动时也已回填默认值，这里不再做降级。</summary>
    private GmClient NewRegisterGmClient()
    {
        var token = _registerToken.Length > 0 ? _registerToken : Program.DefaultRegisterToken;
        return new GmClient(_hostBox.Text.Trim(), (int)_gmPortBox.Value, token, Log);
    }

    /// <summary>
    /// Ver1.5：拉 ARAD / 验证登录前的统一账号预判（只有这一份实现，别写两套）。
    /// 单账号查询 404 → 未注册（返回 false，调用方不拉起 ARAD）；200 → 通过；
    /// 查不了（GM 服务不可达等）→ 记日志放行，交给服务端最终判定。
    /// </summary>
    private async Task<bool> PreflightAccountAsync(string account, string action, bool modal)
    {
        if (string.IsNullOrWhiteSpace(account)) return true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var gm = NewRegisterGmClient();
            var look = await gm.GetAccountAsync(account);
            Log("预检账号存在性 → " + (look.Exists ? "200" : "404") + " / " + sw.ElapsedMilliseconds
                + " ms（账号 " + account + "，" + action + "）");
            if (look.Exists) return true;

            var msg = "该账号未注册，请先点 [注册账号]（账号 " + account + "）";
            SetStatus(msg, BadColor);
            if (modal)
                MessageBox.Show(this, msg + "\r\n\r\n服务端已取消「登录时自动建号」，账号必须先注册才能进入游戏。",
                    Program.AppTitle + " · 账号未注册", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        catch (Exception ex)
        {
            Log("预检账号存在性失败（" + ex.Message + " / " + sw.ElapsedMilliseconds + " ms），跳过预判继续");
            return true;
        }
    }

    private async Task RegisterFlowAsync()
    {
        if (!PullConfigFromUi(false)) return;
        using var dlg = new AccountDialog(false, _accBox.Text.Trim(), _dark);
        // v1.8：失焦 300ms 防抖预检 + 点 [注册] 时的提交前预检，走同一个单账号查询实现
        dlg.Precheck = async acc =>
        {
            try
            {
                using var probe = NewRegisterGmClient();
                var hit = await probe.GetAccountAsync(acc);
                Log("预检（失焦）：GET /api/accounts?account=" + acc + " → " + (hit.Exists ? "200" : "404"));
                return new AccountPrecheck(hit.Exists, hit.Revision, null);
            }
            catch (Exception ex)
            {
                Log("预检（失焦）失败：" + ex.Message);
                return new AccountPrecheck(null, 0, ex.Message);
            }
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        var account = dlg.Account;
        var password = dlg.NewPassword;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _btnRegister.Enabled = false;
        SetBusy(true, "正在注册（先读账号列表，再提交）…");
        Log("—— 注册账号（GM 工作台 " + NewGmClient().BaseUrl + "，令牌：" + TokenRoleText() + "）——");
        Log(DeviceIdentity.Ok
            ? "设备标识 deviceId=" + DeviceIdentity.Value + "（X-Device-Mac 已带，服务端按 IP+设备 分桶计数）"
            : "设备标识：未取到物理网卡，本次不带 X-Device-Mac（服务端按纯 IP 计数）");
        try
        {
            using var gm = NewRegisterGmClient();
            // Ver1.5：注册令牌只允许单账号查询（不再拉全量列表，避免账号名外泄）
            var look = await gm.GetAccountAsync(account);
            Log("预检：GET /api/accounts?account=" + account + " → " + (look.Exists ? "200" : "404")
                + " / " + sw.ElapsedMilliseconds + " ms");
            if (look.Exists)
            {
                // 幂等：服务端不会覆盖已有账号，本次不提交、不重试。
                Log("· 账号 " + account + " 已存在（revision=" + look.Revision
                    + "）：服务端不覆盖密码，本次不提交、不重试。");
                _accBox.Text = account;
                SaveUiState();
                SetStatus("账号 " + account + " 已存在，请换一个或直接登录（点 [开始游戏]）", WarnColor);
                MessageBox.Show(this,
                    "账号 " + account + " 已经注册过了。\r\n\r\n"
                    + "服务端不会覆盖原密码，所以本次没有提交。\r\n"
                    + "请换一个账号注册，或直接用原密码点 [开始游戏]。",
                    Program.AppTitle + " · 账号已存在", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var rev = await gm.RegisterAsync(account, password);
            Log("✓ 注册成功：账号 " + account + "，revision=" + rev + "（账号密码已自动填入登录框，累计 "
                + sw.ElapsedMilliseconds + " ms）");
            _accBox.Text = account;
            _pwBox.Text = password;
            SaveUiState();
            SetStatus("注册成功：账号密码已填入登录框，点 [开始游戏] 即可进入", OkColor);
        }
        catch (GmException ex) when (ex.Status == 429)
        {
            // 限速：SendAsync 里已打过「限速：window=24h limit=N source=ip…」一行，这里补业务结论
            Log("！注册被限速（" + account + "）：" + ex.Message + "（累计 " + sw.ElapsedMilliseconds + " ms）");
            SetStatus(ex.Message, WarnColor);
            MessageBox.Show(this,
                ex.Message + "\r\n\r\n"
                + "服务端按「出口 IP + 设备标识」各计 24 小时窗口：同一网络下不同设备各自 2 个额度，"
                + "同一台设备用满 2 个就会限速（登录器已带 X-Device-Mac）。\r\n"
                + "换设备/网络，或等到上面提示的时间之后再注册；已有账号可直接登录。",
                Program.AppTitle + " · 注册限速", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (GmException ex) when (ex.Status == 400 && ex.Message.Contains("已存在", StringComparison.Ordinal))
        {
            Log("· 账号 " + account + " 已存在（服务端未覆盖密码）：直接登录即可，本次不重试。");
            _accBox.Text = account;
            _pwBox.Text = "";
            SaveUiState();
            SetStatus("账号已存在，请用原密码登录（点 [开始游戏]）", WarnColor);
        }
        catch (GmException ex)
        {
            Log("！注册失败：" + ex.Message + "（累计 " + sw.ElapsedMilliseconds + " ms）");
            SetStatus("注册失败：" + ex.Message, BadColor);
            MessageBox.Show(this, ex.Message, Program.AppTitle + " · 注册失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            Log("！注册异常：" + ex.Message);
            SetStatus("注册异常：" + ex.Message, BadColor);
        }
        finally
        {
            _btnRegister.Enabled = true;
            SetBusy(false, null);
            if ((int)_gmPortBox.Value != Program.GmApiPort)
                Log("提示：注册/改密接口只在 GM 工作台 " + Program.GmApiPort + " 上开放，当前 GM 端口填的是 "
                    + (int)_gmPortBox.Value + "，若失败请改回 " + Program.GmApiPort);
        }
    }

    private async Task ChangePasswordFlowAsync()
    {
        if (!PullConfigFromUi(false)) return;
        using var dlg = new AccountDialog(true, _accBox.Text.Trim(), _dark);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        var account = dlg.Account;
        var oldPw = dlg.OldPassword;
        var newPw = dlg.NewPassword;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _btnChangePw.Enabled = false;
        SetBusy(true, "正在校验旧密码（15101 原生握手）…");
        Log("—— 修改密码（账号 " + account + "，令牌：" + TokenRoleText() + "）——");
        Log(DeviceIdentity.Ok
            ? "设备标识 deviceId=" + DeviceIdentity.Value + "（X-Device-Mac 已带；改密不计入注册限额）"
            : "设备标识：未取到物理网卡，本次不带 X-Device-Mac");
        try
        {
            // v1.8：先用 15101 原生握手确认「账号 + 旧口令」成立 —— 旧密码错就到此为止，
            // 不读 revision、不发 POST（服务端那条也会再校验一次，这里只是提前给友好提示）。
            var probe = await Task.Run(() => global::S5A9Launcher.Core.NativeAuth.Check(_cfg.Host, _cfg.GamePort, account, oldPw, 8000));
            if (!probe.Ok)
            {
                Log("！旧密码校验未通过：" + probe.Detail + "（" + sw.ElapsedMilliseconds + " ms）—— 未提交改密");
                SetStatus("旧密码不正确，未提交改密（账号 " + account + "）", BadColor);
                MessageBox.Show(this,
                    "旧密码不正确，本次没有提交改密。\r\n\r\n"
                    + "校验结果：" + probe.Detail + "\r\n"
                    + "账号 " + account + " 的口令没有任何变化，revision 也没被占用。\r\n"
                    + "请确认旧口令后重试；忘了旧密码请联系服主在 GM 工作台重置。",
                    Program.AppTitle + " · 旧密码不正确", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Log("✓ 旧密码校验通过：" + probe.Detail + "（" + sw.ElapsedMilliseconds + " ms）");
            SetBusy(true, "旧密码通过，正在读 revision → 提交改密…");

            using var gm = NewRegisterGmClient();
            var rev = await gm.ChangePasswordFreshAsync(account, newPw, oldPw);
            Log("✓ 改密成功：账号 " + account + "，revision → " + rev + "（累计 "
                + sw.ElapsedMilliseconds + " ms；每次改密都重读账号拿一次性 nonce）");
            Log("提示：要让客户端用新密码进游戏，直接把新密码填在登录框点 [开始游戏]；想单独验证密码可点 [验证登录]。");
            if (string.Equals(_accBox.Text.Trim(), account, StringComparison.OrdinalIgnoreCase))
                _pwBox.Text = newPw;
            else
            {
                _accBox.Text = account;
                _pwBox.Text = newPw;
            }
            SaveUiState();
            SetStatus("改密成功：新密码已填入登录框（revision " + rev + "）", OkColor);
        }
        catch (GmException ex) when (ex.Message.Contains("旧密码", StringComparison.Ordinal))
        {
            // 服务端二次校验没过（客户端探针通过但服务端仍拒绝：口令刚被改、或服务端规则更严）
            Log("！改密被服务端拒绝（旧密码）：" + ex.Message + "（累计 " + sw.ElapsedMilliseconds + " ms）");
            SetStatus("旧密码不正确，改密未提交（服务端校验）", BadColor);
            MessageBox.Show(this, ex.Message, Program.AppTitle + " · 旧密码不正确", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (GmException ex)
        {
            Log("！改密失败：" + ex.Message + "（累计 " + sw.ElapsedMilliseconds + " ms）");
            SetStatus("改密失败：" + ex.Message, BadColor);
            MessageBox.Show(this, ex.Message, Program.AppTitle + " · 改密失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            Log("！改密异常：" + ex.Message);
            SetStatus("改密异常：" + ex.Message, BadColor);
        }
        finally
        {
            _btnChangePw.Enabled = true;
            SetBusy(false, null);
        }
    }

    /// <summary>独立的登录探针：真实走 15101 原生握手，确认“账号 + 密码”成立（不改任何账号数据）。</summary>
    private async Task ProbeLoginAsync()
    {
        if (!PullConfigFromUi(false)) return;
        var account = _accBox.Text.Trim();
        var password = _pwBox.Text;
        var bad = ValidateLoginInputs(account, password);
        if (bad is not null)
        {
            Log("！验证登录：" + bad);
            SetStatus( bad, BadColor);
            return;
        }
        _btnProbe.Enabled = false;
        SetBusy(true, "正在用原生协议验证账号密码…");
        Log("—— 验证登录（原生握手 " + _cfg.Host + ":" + _cfg.GamePort + "，账号 " + account + "）——");
        try
        {
            // Ver1.5：与 [开始游戏] 同一个预判实现（未注册的账号直接给出准确提示）
            if (!await PreflightAccountAsync(account, "验证登录", modal: false))
            {
                _btnProbe.Enabled = true;
                SetBusy(false, null);
                return;
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = await Task.Run(() => global::S5A9Launcher.Core.NativeAuth.Check(_cfg.Host, _cfg.GamePort, account, password, 8000));
            Log((r.Ok ? "✓ " : "！") + "验证登录：" + r.Detail + "（" + sw.ElapsedMilliseconds + " ms）");
            SetStatus(r.Ok ? "账号密码验证通过（15101 原生登录成功）" : "账号密码验证失败：" + r.Detail,
                r.Ok ? OkColor : BadColor);
        }
        catch (Exception ex)
        {
            Log("！验证登录异常：" + ex.Message);
            SetStatus("验证登录异常：" + ex.Message, BadColor);
        }
        finally
        {
            _btnProbe.Enabled = true;
            SetBusy(false, null);
        }
    }

    private void OpenGmSettings()
    {
        using var dlg = new GmSettingsDialog(_hostBox.Text.Trim(), (int)_gmPortBox.Value, _registerToken, _dark);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _registerToken = dlg.RegisterToken;
        _lastAutoUrl = Program.BuildGmUrl(_hostBox.Text.Trim(), (int)_gmPortBox.Value);
        _gmUrlBox.Text = _lastAutoUrl;
        SaveUiState();
        Log("注册令牌已更新：" + MaskToken(_registerToken) + "（只用于账号查询 / 注册 / 改密）");
        SyncGmUrl();
    }

    // ------------------------------------------------------ 生成登录器（S5A9Gen）

    /// <summary>
    /// v1.9：找 S5A9Gen.exe（生成器把 v1.8 兜底登录器 + 注册令牌打成一个单文件交付给用户）。
    /// 查找顺序：① S5A9_GEN_PATH 环境变量 / launcher.json 的 generatorPath（显式覆盖）
    /// ② 登录器同目录的 S5A9Gen.exe 与 gen\ 子目录（交付形态）
    /// ③ 从 exe 所在目录逐级向上找仓库里的 S5A9Gen\publish\single\ 与
    ///    S5A9Gen\bin\Release\net10.0-windows\win-x64\（开发形态，build/publish 输出目录都能命中）。
    /// 生成器白名单只认 v1.8 登录器 —— 所以打包内容永远是它 payload\ 里那份 v1.8，本机 v1.9 不会拿自己当 payload。
    /// </summary>
    private string? ResolveGeneratorPath(out string tried) =>
        GeneratorFinder.Resolve(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar), _cfg?.GeneratorPath ?? "", out tried);

    /// <summary>v1.12：刷新「生成器：已就绪 / 未找到」状态标签（不写状态行、不弹窗）。</summary>
    internal void RefreshGenHint()
    {
        if (_genHint is null) return;
        try
        {
            var exe = ResolveGeneratorPath(out _);
            _genHint.Text = exe is null ? "生成器：未找到" : "生成器：已就绪";
            _genHint.ForeColor = exe is null ? BadColor : OkColor;
        }
        catch { }
    }

    /// <summary>v1.12：起 S5A9Gen（独立进程、不阻塞 UI）。查找顺序见 GeneratorFinder，可用 launcher.json → generator.path 覆盖。</summary>
    private void OpenGenerator()
    {
        try
        {
            var exe = ResolveGeneratorPath(out var tried);
            if (exe is null)
            {
                SetStatus("未找到 S5A9Gen.exe，请把生成器放到登录器同目录或设置 generator.path", BadColor);
                Log("生成登录器：未找到 S5A9Gen.exe，请把生成器放到登录器同目录或设置 generator.path");
                Log("已尝试：" + tried);
                RefreshGenHint();
                return;
            }

            var work = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory;
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = work };

            // v1.12：默认不传参 —— S5A9Gen 的 GUI 把 argv[1] 当 preset 文件路径（传 --host=… 会报「找不到参数文件」）。
            // 需要把服务器地址/端口带过去时打开 generator.passServerArgs；TEMP 兜底由 PrepareTemp 写进进程环境，子进程自动继承。
            if (_cfg?.GeneratorPassServerArgs == true)
            {
                psi.ArgumentList.Add(_hostBox.Text.Trim());
                psi.ArgumentList.Add(((int)_gameBox.Value).ToString(System.Globalization.CultureInfo.InvariantCulture));
                psi.ArgumentList.Add(((int)_gmPortBox.Value).ToString(System.Globalization.CultureInfo.InvariantCulture));
                Log("生成登录器：已按 generator.passServerArgs=true 传参 host=" + _hostBox.Text.Trim()
                    + " gamePort=" + (int)_gameBox.Value + " gmPort=" + (int)_gmPortBox.Value);
            }

            Process.Start(psi);
            SetStatus("已启动生成器：" + exe, OkColor);
            Log("已启动生成器：" + exe);
            RefreshGenHint();
        }
        catch (Exception ex)
        {
            SetStatus("生成器启动失败：" + ex.Message, BadColor);
            Log("生成登录器：启动失败 —— " + ex.Message);
            RefreshGenHint();
        }
    }
    // ---------------------------------------------------------------- GM 网页

    private async void OpenGm()
    {
        SyncGmUrl();   // v1.8：跳转前按 gmPort 对齐一次，杜绝 URL 里还带 23102
        var url = Program.CleanGmUrl(_gmUrlBox.Text.Trim());
        if (url.Length == 0)
        {
            url = Program.BuildGmUrl(_hostBox.Text.Trim(), (int)_gmPortBox.Value);
        }
        if (!string.Equals(url, _gmUrlBox.Text.Trim(), StringComparison.Ordinal)) _gmUrlBox.Text = url;

        // v1.10：先把证书用登录器自己的信任链验一遍，验不过就不打开浏览器（别把人送进浏览器的"继续访问"里）。
        var gh = _hostBox.Text.Trim();
        var gp = (int)_gmPortBox.Value;
        SetStatus("校验证书…", MutedColor);
        try
        {
            await Task.Run(() =>
            {
                using var gm = new GmClient(gh, gp, _registerToken);
                gm.TlsInfoAsync().GetAwaiter().GetResult();
            });
            Log("TLS：https 校验通过 " + GmTls.ShortPin(GmTls.LastLeafSha256) + "（" + GmTls.StatusText() + "）");
            SetStatus("证书校验通过，正在打开 GM 工作台", OkColor);
        }
        catch (Exception ex)
        {
            SetStatus("证书校验失败：" + ex.Message, BadColor);
            Log("！GM 网页未打开 —— " + ex.Message);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            Log("已打开 GM 工作台：" + url);
            Log("GM 工作台需要管理员口令登录（挑战-响应，口令不出浏览器）；登录器不带任何令牌链接，"
                + "注册令牌只给登录器的账号接口用，工作台登录不在登录器里存口令。");
        }
        catch (Exception ex)
        {
            Log("！打开浏览器失败：" + ex.Message);
        }
    }

    // ---------------------------------------------------------------- 端口自检

    private async Task TestAsync()
    {
        if (!PullConfigFromUi(false)) return;

        _btnTest.Enabled = false;
        try
        {
            SetStatus("检测中…", MutedColor);
            Log("—— 端口自检 ——");

            var channel = await ProbeAsync(_cfg.Host, _cfg.ChannelPort, 4000);
            Log("TCP " + _cfg.Host + ":" + _cfg.ChannelPort + "  登录 channel → " + Describe(channel));

            var game = await ProbeAsync(_cfg.Host, _cfg.GamePort, 4000);
            Log("TCP " + _cfg.Host + ":" + _cfg.GamePort + "  游戏 game    → " + Describe(game));

            var web = await ProbeAsync(_cfg.Host, _cfg.WebPort, 3000);
            Log("TCP " + _cfg.Host + ":" + _cfg.WebPort + "  内嵌网页     → " + Describe(web) + "（客户端内嵌网页/充值页，登录器以 S5A9_CLIENT_WEB_PORT 覆盖）");

            var gmUrl = _gmUrlBox.Text.Trim();
            var gmHttp = await ProbeHttpAsync(gmUrl, 8000);
            Log("HTTP " + MaskUrl(gmUrl) + " → " + gmHttp.Text);

            int ok = 0;
            if (channel.Ok) ok++;
            if (game.Ok) ok++;
            if (web.Ok) ok++;
            if (gmHttp.Ok) ok++;

            if (!channel.Ok)
            {
                SetStatus("登录端口 " + _cfg.ChannelPort + " 不通 —— 服务端未启动或安全组未放通（" + ok + "/4 通）", BadColor);
            }
            else if (ok == 4)
            {
                SetStatus("登录 / 游戏 / 网页 / GM 网页 全部正常（channel " + channel.Ms + " ms）", OkColor);
            }
            else
            {
                SetStatus("部分端口不通（" + ok + "/4），详见日志", WarnColor);
            }
        }
        finally
        {
            _btnTest.Enabled = true;
        }
    }

    private static string Describe((bool Ok, int Ms, string Err) r) =>
        r.Ok ? "通（" + r.Ms + " ms）" : "不通（" + r.Err + "，" + r.Ms + " ms）";

    private static async Task<(bool Ok, int Ms, string Err)> ProbeAsync(string host, int port, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var client = new TcpClient();
            var task = client.ConnectAsync(host, port);
            var done = await Task.WhenAny(task, Task.Delay(timeoutMs));
            sw.Stop();
            if (done != task) return (false, (int)sw.ElapsedMilliseconds, "超时");
            await task;
            return (true, (int)sw.ElapsedMilliseconds, "");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, (int)sw.ElapsedMilliseconds, ex is SocketException se ? se.SocketErrorCode.ToString() : ex.GetType().Name);
        }
    }

    private static async Task<(bool Ok, int Ms, string Text)> ProbeHttpAsync(string url, int timeoutMs)
    {
        if (string.IsNullOrWhiteSpace(url)) return (false, 0, "URL 为空");
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            using var resp = await Http.GetAsync(url, cts.Token);
            sw.Stop();
            var code = (int)resp.StatusCode;
            return (code >= 200 && code < 400, (int)sw.ElapsedMilliseconds,
                code + " " + resp.ReasonPhrase + "（" + sw.ElapsedMilliseconds + " ms）");
        }
        catch (Exception ex)
        {
            sw.Stop();
            var msg = ex is OperationCanceledException ? "超时" : ex.Message;
            return (false, (int)sw.ElapsedMilliseconds, "不通（" + msg + "）");
        }
    }

    private static string MaskUrl(string url) =>
        Regex.Replace(url ?? "", @"([?&]k=)[^&]*", "$1***");

    private static string MaskToken(string token) =>
        string.IsNullOrWhiteSpace(token) ? "(空)" : token[..4] + "…" + token[^4..] + "（" + token.Length + " 位）";

    // ---------------------------------------------------------------- 票据

    private static string BuildTicket(string host, int port, string account, string passwordMd5) =>
        "99?" + host + "?" + port + "?" + account + "?" + passwordMd5 + "?1?0?0?0?0?0?2?0?0?0?0";

    private static string MaskTicket(string ticket)
    {
        var parts = ticket.Split('?');
        if (parts.Length > 4) parts[4] = "****";
        return string.Join("?", parts);
    }

    private static string Md5Hex(string text) =>
        Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text ?? "")));

    /// <summary>v1.7：把启动自检结论（TEMP 是否回退、视觉样式初始化是否被兜住）写进日志面板。</summary>
    internal void FlushStartupNotes()
    {
        foreach (var note in StartupHooks.TakeNotes()) Log(note);
        RefreshGenHint();   // v1.12：启动就把「生成器：已就绪 / 未找到」显示出来
    }

    /// <summary>
    /// v1.7：首启检查启动位置。从数据盘直接双击时，Windows 外壳（explorer.exe）可能弹
    /// 「打开文件 - 安全警告 / 你想运行此文件吗？」——实测与签名无关，只跟 exe 所在卷/路径有关；
    /// 复制到 %LOCALAPPDATA%\S5A9\ 并用桌面快捷方式启动即可 3/3 不再弹。只问一次，结果进 ui.json。
    /// </summary>
    internal void OfferSelfInstall()
    {
        if (Program.SelfCheckMode) return;   // --ui-selfcheck 不弹窗、不复制
        try
        {
            var lines = SelfInstall.OfferIfNeeded(this, SelfInstallAsked);
            if (lines.Count == 0) return;
            foreach (var line in lines) Log(line);
            if (!SelfInstallAsked)
            {
                SelfInstallAsked = true;   // 问过一次就不再打扰（无论 Yes/No）
                SaveUiState();
            }
        }
        catch (Exception ex)
        {
            Log("[启动] 自安装检查失败（已忽略，不影响使用）：" + StartupHooks.OneLine(ex));
        }
    }

    /// <summary>v1.7：「复制到 %LOCALAPPDATA%」是否已经问过（存 ui.json 的 relocateAsked）。</summary>
    internal bool SelfInstallAsked;

    private void Log(string line)
    {
        var lvl = S5A9LauncherUI.Controls.LogLevel.Info;
        if (line.Contains("✓") || line.StartsWith("状态：") || line.Contains("登录被接受")) lvl = S5A9LauncherUI.Controls.LogLevel.Ok;
        else if (line.Contains("✗") || line.Contains("失败") || line.Contains("异常") || line.Contains("HTTP 4") || line.Contains("409") || line.Contains("429") || line.Contains("403") || line.Contains("404")) lvl = S5A9LauncherUI.Controls.LogLevel.Error;
        else if (line.StartsWith("[")) lvl = S5A9LauncherUI.Controls.LogLevel.Accent;
        _log.Append(line, lvl);
    }
}
