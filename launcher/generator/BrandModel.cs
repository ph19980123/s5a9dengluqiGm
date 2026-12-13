// S5A9Gen —— 品牌字段模型：界面填的东西 → brand.json / launcher.json / README 的文本
// 字段与 ui\app.js 读取的 brand.* 一一对应；改这里要同步 app.js。

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace S5A9Gen;

internal sealed class NoticeItem
{
    public string Type = "公告";
    public string Title = "";
    public string Date = "";
}

internal sealed class BrandModel
{
    public string Title = "再战魔界 · S5A9 登录器";
    public string Capsule = "95 级 · 本地联机";
    public string LogoText = "S5A9";
    public string LogoSub = "再战魔界";
    public string LogoEn = "ARAD · LEVEL 95";
    public string LogoImage = "";
    public string BackgroundImage = "";
    public string CardTitle = "95 级版本";
    public string CardSubtitle = "阿拉德再启程";
    public string CardTagline = "巴卡尔 · 攻坚战 · 本地联机";
    public string NoticesText = "";
    public string Host = "<YOUR_HOST>";
    public int ChannelPort = 15100;
    public int GamePort = 15101;
    public int GmPort = 23103;
    public int WebPort = 15104;
    public string Theme = "dark";
    public string ClientDir = "";
    public bool FooterOn = true;
    public string FooterText = "本地服务端 · 打开登录器自动起服 · 关闭登录器自动关服";
    public string RegisterToken = "";
    // v1.22.1 注册限制（schema 与 launcher.json 的 register 块一致；服务端口径 账号 1–30 / 口令 6–64）
    public bool RegisterEnabled = true;
    public int RegMinAccount = 1;
    public int RegMaxAccount = 30;
    public int RegMinPassword = 6;
    public int RegMaxPassword = 64;
    public string RegisterHint = "";
    public string Copyright = "S5A9 Studio";
    public string Version = "1.7.0";
    public string OutputDir = "";

    /// <summary>
    /// 「保留原签名」模式（--no-patch / 界面勾选）：不改图标、不改版本信息、不重签，
    /// 两个 exe 原样拷贝（与 payload 逐字节一致）。用于出包机器没有代码签名证书的场景 ——
    /// 那种机器上改资源会让签名失效，而"改过又签不上"比"没改"更糟。
    /// </summary>
    public bool NoPatch;

    public List<NoticeItem> ParseNotices(out List<string> errors)
    {
        errors = new List<string>();
        var list = new List<NoticeItem>();
        var lines = (NoticesText ?? "").Replace("\r", "").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i].Trim();
            if (raw.Length == 0) continue;
            var parts = raw.Split('|');
            if (parts.Length < 2)
            {
                errors.Add($"公告第 {i + 1} 行格式不对（要「类型|标题|日期」，实际：{raw}）");
                continue;
            }
            var type = parts[0].Trim();
            if (type.Length == 0) type = "公告";
            if (type is not ("公告" or "更新" or "指南" or "说明")) type = "说明";
            list.Add(new NoticeItem
            {
                Type = type,
                Title = parts[1].Trim(),
                Date = parts.Length > 2 ? parts[2].Trim() : "",
            });
        }
        return list;
    }

    /// <summary>校验；返回错误列表（空 = 通过）。</summary>
    public List<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Title)) errors.Add("登录器标题不能为空");
        if (string.IsNullOrWhiteSpace(Host)) errors.Add("服务器地址不能为空");
        if (ChannelPort is <= 0 or > 65535) errors.Add("频道端口不合法（1–65535）");
        if (GamePort is <= 0 or > 65535) errors.Add("游戏端口不合法（1–65535）");
        if (GmPort is <= 0 or > 65535) errors.Add("GM 端口不合法（1–65535）");
        if (WebPort is <= 0 or > 65535) errors.Add("本地 web 端口不合法（1–65535）");
        if (!string.IsNullOrWhiteSpace(LogoImage) && !File.Exists(LogoImage)) errors.Add("Logo 图不存在：" + LogoImage);
        if (!string.IsNullOrWhiteSpace(BackgroundImage) && !File.Exists(BackgroundImage)) errors.Add("背景大图不存在：" + BackgroundImage);
        if (!string.IsNullOrWhiteSpace(ClientDir) && !Directory.Exists(ClientDir)) errors.Add("客户端目录不存在：" + ClientDir);
        if (string.IsNullOrWhiteSpace(OutputDir)) errors.Add("输出目录不能为空");
        if (!VersionLooksOk(Version)) errors.Add("版本号格式要像 1.7.0 或 1.7.0.0");

        // v1.22.1 注册设置：与服务端 AccountPasswordPolicy 对齐（账号 1–30、口令 6–64）
        if (RegisterEnabled)
        {
            if (RegMinAccount < 1) errors.Add("注册设置：账号长度下限不能小于 1（服务端口径）");
            if (RegMaxAccount > 30) errors.Add("注册设置：账号长度上限不能大于 30（服务端口径）");
            if (RegMaxAccount < 1) errors.Add("注册设置：账号长度上限要填 1–30 的整数");
            if (RegMinAccount > RegMaxAccount) errors.Add("注册设置：账号下限不能大于上限");
            if (RegMinPassword < 6) errors.Add("注册设置：口令长度下限不能小于 6（服务端口径）");
            if (RegMaxPassword > 64) errors.Add("注册设置：口令长度上限不能大于 64（服务端口径）");
            if (RegMaxPassword < 1) errors.Add("注册设置：口令长度上限要填 6–64 的整数");
            if (RegMinPassword > RegMaxPassword) errors.Add("注册设置：口令下限不能大于上限");
        }
        if (RegisterHint is { Length: > 200 }) errors.Add("注册设置：注册页提示不能超过 200 字");

        ParseNotices(out var noticeErrors);
        errors.AddRange(noticeErrors);
        return errors;
    }

    /// <summary>注册设置块（launcher.json / pack.json / 预设 / 默认值.json 共用这一份 schema）。</summary>
    public JsonObject ToRegisterJson() => new()
    {
        ["enabled"] = RegisterEnabled,
        ["minAccount"] = RegMinAccount,
        ["maxAccount"] = RegMaxAccount,
        ["minPassword"] = RegMinPassword,
        ["maxPassword"] = RegMaxPassword,
        ["hint"] = RegisterHint ?? "",
    };

    /// <summary>读 register 块；缺的键保留当前值（便于老预设/老默认值兼容）。</summary>
    public void ApplyRegisterJson(JsonObject? block)
    {
        if (block is null) return;
        bool B(string key, bool fallback) => block[key] is JsonNode n && bool.TryParse(n.ToString(), out var v) ? v : fallback;
        int I(string key, int fallback) => block[key] is JsonNode n && int.TryParse(n.ToString(), out var v) ? v : fallback;
        string S(string key, string fallback) => block[key] is JsonNode n && n.GetValueKind() == System.Text.Json.JsonValueKind.String ? n.ToString() : fallback;

        RegisterEnabled = B("enabled", RegisterEnabled);
        RegMinAccount = I("minAccount", RegMinAccount);
        RegMaxAccount = I("maxAccount", RegMaxAccount);
        RegMinPassword = I("minPassword", RegMinPassword);
        RegMaxPassword = I("maxPassword", RegMaxPassword);
        RegisterHint = S("hint", RegisterHint);
    }

    private static bool VersionLooksOk(string v)
    {
        var parts = (v ?? "").Split('.');
        if (parts.Length is < 2 or > 4) return false;
        foreach (var p in parts)
            if (!int.TryParse(p, out var n) || n < 0) return false;
        return true;
    }

    public string NormalizedVersion =>
        VersionLooksOk(Version) ? (Version.Split('.').Length == 4 ? Version : Version + ".0") : "1.0.0.0";

    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public JsonObject ToBrandJson(List<NoticeItem> notices, string bgRelPath, string logoRelPath, string wallpaperRelPath = "")
    {
        var arr = new JsonArray();
        foreach (var n in notices)
            arr.Add(new JsonObject { ["type"] = n.Type, ["title"] = n.Title, ["date"] = n.Date });

        var root = new JsonObject
        {
            ["title"] = Title,
            ["capsule"] = Capsule,
            ["logoText"] = LogoText,
            ["logoSub"] = LogoSub,
            ["logoEn"] = LogoEn,
            ["background"] = bgRelPath,
            ["backgroundDark"] = bgRelPath,
            // 用户没换背景图时，浅色主题仍用随包附带的浅色大图；换了就用同一张（一套素材走两个主题）
            ["backgroundLight"] = bgRelPath.Contains("bg-custom", StringComparison.OrdinalIgnoreCase) ? bgRelPath : "img/bg-light.png",
            ["cardTitle"] = CardTitle,
            ["cardSubtitle"] = CardSubtitle,
            ["cardTagline"] = CardTagline,
            ["host"] = Host,
            ["channelPort"] = ChannelPort,
            ["gamePort"] = GamePort,
            ["gmPort"] = GmPort,
            ["webPort"] = WebPort,
            ["clientDir"] = ClientDir,
            ["registerToken"] = RegisterToken,
            ["theme"] = Theme == "light" ? "light" : "dark",
            ["footerOn"] = FooterOn,
            ["footerText"] = FooterText,
            ["copyright"] = Copyright,
            ["generator"] = "S5A9Gen " + (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.17.0"),
            ["generatedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            ["announcements"] = arr,
        };
        if (!string.IsNullOrWhiteSpace(logoRelPath)) root["logoImage"] = logoRelPath;
        // v1.14：品牌壁纸（生成器「背景大图」→ ui\img\wallpaper\brand.png），首屏直接用它
        if (!string.IsNullOrWhiteSpace(wallpaperRelPath)) root["wallpaper"] = Path.GetFileName(wallpaperRelPath);
        return root;
    }

    public JsonObject ToLauncherJson()
    {
        return new JsonObject
        {
            ["version"] = "1.0.0",
            ["server"] = new JsonObject
            {
                ["host"] = Host,
                ["channelPort"] = ChannelPort,
                ["gamePort"] = GamePort,
                ["webPort"] = WebPort,
                ["gmWebPort"] = GmPort,
            },
            ["client"] = new JsonObject
            {
                ["executablePath"] = "ARAD.exe",
                ["arguments"] = "",
            },
            // v1.22.1：注册限制（生成器「注册设置」写这里；pack.json 同写一份）
            ["register"] = ToRegisterJson(),
        };
    }

    /// <summary>v1.22.1：产物包里的「部署建议.txt」——服务端该配的参数清单，值取自生成器当前填写值。</summary>
    public string ToDeployAdvice(string packName, DateTime buildTime)
    {
        var sb = new StringBuilder();
        sb.AppendLine("S5A9 服务端部署建议");
        sb.AppendLine("由 S5A9Gen 生成 · " + buildTime.ToString("yyyy-MM-dd HH:mm:ss") + " · 包名：" + packName);
        sb.AppendLine("================================================================");
        sb.AppendLine();
        sb.AppendLine("一、注册");
        sb.AppendLine("  --gm-compat-register=" + (RegisterEnabled ? "on" : "off") + "         # 是否开放自助注册（本包：" + (RegisterEnabled ? "开放" : "关闭") + "）");
        sb.AppendLine("  --gm-register-token=" + (string.IsNullOrWhiteSpace(RegisterToken) ? "<令牌>" : RegisterToken) + "       # 注册令牌，与包内 launcher.json 的 registerToken 一致");
        sb.AppendLine("  --register-limit=3               # 同 IP 24 小时内最多注册账号数（服务端强制，生成器不可改）");
        sb.AppendLine("  --register-window-hours=24       # 上述限流窗口（小时）");
        sb.AppendLine();
        sb.AppendLine("二、端口");
        sb.AppendLine("  --gm-port=" + GmPort + "               # GM 网页端口（登录器改密/验证走这里）");
        sb.AppendLine("  --gm-web-port=" + WebPort + "             # 本地 Web 桥端口");
        sb.AppendLine("  # 频道/游戏端口：" + ChannelPort + " / " + GamePort + "（登录器 launcher.json 已写死这一组）");
        sb.AppendLine();
        sb.AppendLine("三、账号与口令策略（客户端按包内 launcher.json 的 register 块校验）");
        sb.AppendLine("  账号长度：" + RegMinAccount + "–" + RegMaxAccount + "    口令长度：" + RegMinPassword + "–" + RegMaxPassword);
        if (!string.IsNullOrWhiteSpace(RegisterHint))
            sb.AppendLine("  注册页提示：" + RegisterHint);
        sb.AppendLine();
        sb.AppendLine("说明：注册频次上限由服务端 unit 强制，改了这里不会生效；要调整请改服务器 unit 后重启。");
        return sb.ToString();
    }

    public string ToReadme(string packName, DateTime buildTime)
    {
        var sb = new StringBuilder();
        sb.AppendLine("S5A9 登录器（WebView2 富界面版）· " + packName);
        sb.AppendLine("================================================================");
        sb.AppendLine();
        sb.AppendLine("一、怎么用");
        sb.AppendLine("  1) 双击 S5A9Launcher.Web.exe 启动登录器（界面为 HTML/CSS 渲染，资源全在 ui\\ 目录，不联网）。");
        sb.AppendLine("     ★ 如果双击后没反应 / 一闪而过：改用同目录的「启动登录器.cmd」启动。");
        sb.AppendLine("       原因：单文件 exe 会先解压到 %TEMP%\\.net\\ 再跑，杀毒软件或管家锁住 TEMP 时就会直接退出；");
        sb.AppendLine("       cmd 里把解压目录改成了本包的 .extract\\，绕开 TEMP。");
        sb.AppendLine("  2) 填账号密码 → [测试连接] 确认四端口 → [登录游戏] 拉起客户端。");
        sb.AppendLine("  3) 客户端目录在 [设置] 里改，默认值：" + (string.IsNullOrWhiteSpace(ClientDir) ? "（未设置）" : ClientDir));
        sb.AppendLine();
        sb.AppendLine("二、这份包的服务器参数");
        sb.AppendLine("  服务器地址：" + Host);
        sb.AppendLine("  频道端口：" + ChannelPort + "    游戏端口：" + GamePort + "    GM 网页：" + GmPort + "    本地 web：" + WebPort);
        sb.AppendLine("  主题：" + (Theme == "light" ? "浅色" : "深色") + "    版本：" + NormalizedVersion);
        sb.AppendLine();
        sb.AppendLine("三、目录里都有什么");
        sb.AppendLine("  S5A9Launcher.Web.exe   主登录器（WebView2 富界面；单文件自包含，没装 .NET 也能跑）");
        sb.AppendLine("  启动登录器.cmd          启动脚本：把单文件解压目录固定在包内 .extract\\，TEMP 不可写时的备用入口");
        sb.AppendLine("  ui\\                    界面资源（index.html / app.js / app.css / brand.json / img\\）");
        sb.AppendLine("  S5A9Launcher.exe       兜底：本机没有 WebView2 运行时的时候自动拉起这个原版登录器");
        sb.AppendLine("  launcher.json          客户端用的服务器参数（host / 端口）");
        sb.AppendLine("  s5a9-ca.crt            GM 网页（" + GmPort + "）的 HTTPS 自签根证书；登录器只信任这张 CA");
        sb.AppendLine("  pack.json              本包的生成记录（字段、哈希、签名状态）");
        sb.AppendLine();
        sb.AppendLine("四、WebView2 运行时");
        sb.AppendLine("  Windows 11 与大部分 Windows 10 已自带；如果提示缺少运行时，");
        sb.AppendLine("  装一次「Microsoft Edge WebView2 Runtime（Evergreen）」即可，登录器不会白屏。");
        sb.AppendLine();
        sb.AppendLine("五、HTTPS / 自签 CA 与指纹放行");
        sb.AppendLine("  GM 工作台跑在 https://" + Host + ":" + GmPort + "/gm/ ，证书由 S5A9 Dev CA 自签。");
        sb.AppendLine("  登录器不关校验，而是：① 只用随包 s5a9-ca.crt 做链校验（不依赖系统根存储）；");
        sb.AppendLine("  ② 主机名 / IP 必须与证书 SAN 匹配；③ 叶子证书 DER 的 SHA-256 必须等于内置白名单");
        sb.AppendLine("     <TLS_LEAF_SHA256>");
        sb.AppendLine("     （可用 launcher.json 的 gmCertSha256 或环境变量 S5A9_GM_CERT_SHA256 覆盖）。");
        sb.AppendLine("  指纹对得上：页面顶部出现黄条「已按证书指纹放行自签 CA（S5A9 Dev CA）」；");
        sb.AppendLine("  对不上：直接阻止连接并显示实际指纹（不会静默放行）。");
        sb.AppendLine("  换证书时：把新 CA 覆盖成 s5a9-ca.crt，并把新叶子证书的 SHA-256 填进 gmCertSha256。");
        sb.AppendLine();
        sb.AppendLine("七、签名状态与「保留原签名」模式");
        sb.AppendLine("  本包的打包方式：");
        sb.AppendLine(NoPatch
            ? "    · 保留原签名（--no-patch）：没改图标、没改版本信息、没重签，两个 exe 与构建方提供的"
            : "    · 标准模式：改了 exe 的图标/版本信息后重新做过 Authenticode 签名，");
        sb.AppendLine(NoPatch
            ? "      正版 exe 逐字节相同（哈希与发布包一致，可拿 sha256 比对验证）。"
            : "      因此 exe 的 sha256 与构建方发布包里那份不同（改资源一定会改哈希，这是正常的）。");
        sb.AppendLine("  校验签名（PowerShell）：");
        sb.AppendLine("    Get-AuthenticodeSignature '.\\S5A9Launcher.Web.exe' | Select-Object Status, StatusMessage");
        sb.AppendLine("    Get-AuthenticodeSignature '.\\S5A9Launcher.exe'     | Select-Object Status, StatusMessage");
        sb.AppendLine("  期望 Status = Valid。若是 NotSigned / HashMismatch，说明这份包被第三方改动过，别用。");
        sb.AppendLine("  想自己重新出包（S5A9Gen）：出包机器必须装好 CN=S5A9 Studio 代码签名证书，");
        sb.AppendLine("  或用 S5A9_SIGN_PFX + S5A9_SIGN_PWD 指定 pfx；两者都没有时请改用 --no-patch");
        sb.AppendLine("  （界面上的「保留原签名」勾选），否则生成器会直接报错、不会产出 zip。");
        sb.AppendLine();
        sb.AppendLine("八、由 S5A9Gen 生成于 " + buildTime.ToString("yyyy-MM-dd HH:mm:ss"));
        return sb.ToString();
    }

    // ------------------------------------------------------------------ 参数预设（命令行 / 保存载入）

    public static JsonObject ToPresetJson(BrandModel m)
    {
        var arr = new JsonArray();
        foreach (var raw in m.NoticesText.Replace("\r\n", "\n").Split('\n'))
            if (!string.IsNullOrWhiteSpace(raw)) arr.Add(raw.Trim());
        return new JsonObject
        {
            ["title"] = m.Title,
            ["capsule"] = m.Capsule,
            ["logoText"] = m.LogoText,
            ["logoSub"] = m.LogoSub,
            ["logoImage"] = m.LogoImage,
            ["backgroundImage"] = m.BackgroundImage,
            ["cardTitle"] = m.CardTitle,
            ["cardSubtitle"] = m.CardSubtitle,
            ["cardTagline"] = m.CardTagline,
            ["notices"] = arr,
            ["host"] = m.Host,
            ["channelPort"] = m.ChannelPort,
            ["gamePort"] = m.GamePort,
            ["gmPort"] = m.GmPort,
            ["webPort"] = m.WebPort,
            ["theme"] = m.Theme,
            ["clientDir"] = m.ClientDir,
            ["footerOn"] = m.FooterOn,
            ["footerText"] = m.FooterText,
            ["registerToken"] = m.RegisterToken,
            ["register"] = m.ToRegisterJson(),
            ["copyright"] = m.Copyright,
            ["version"] = m.Version,
            ["outputDir"] = m.OutputDir,
            ["noPatch"] = m.NoPatch,
        };
    }

    public static void ApplyPresetJson(BrandModel m, string jsonText)
    {
        var o = JsonNode.Parse(jsonText) as JsonObject ?? throw new InvalidDataException("参数文件不是 JSON 对象");
        string S(string key, string fallback) => o[key] is JsonNode n && n.GetValueKind() == System.Text.Json.JsonValueKind.String ? n.ToString() : fallback;
        int I(string key, int fallback) => o[key] is JsonNode n && int.TryParse(n.ToString(), out var v) ? v : fallback;
        bool B(string key, bool fallback) => o[key] is JsonNode n && bool.TryParse(n.ToString(), out var v) ? v : fallback;

        m.Title = S("title", m.Title);
        m.Capsule = S("capsule", m.Capsule);
        m.LogoText = S("logoText", m.LogoText);
        m.LogoSub = S("logoSub", m.LogoSub);
        m.LogoImage = S("logoImage", m.LogoImage);
        m.BackgroundImage = S("backgroundImage", m.BackgroundImage);
        m.CardTitle = S("cardTitle", m.CardTitle);
        m.CardSubtitle = S("cardSubtitle", m.CardSubtitle);
        m.CardTagline = S("cardTagline", m.CardTagline);
        if (o["notices"] is JsonArray arr)
        {
            var lines = new List<string>();
            foreach (var item in arr)
            {
                if (item is null) continue;
                if (item.GetValueKind() == System.Text.Json.JsonValueKind.String) { lines.Add(item.ToString()); continue; }
                if (item is JsonObject no)
                    lines.Add(no["type"]?.ToString() + "|" + no["title"]?.ToString() + "|" + no["date"]?.ToString());
            }
            if (lines.Count > 0) m.NoticesText = string.Join(Environment.NewLine, lines);
        }
        m.Host = S("host", m.Host);
        m.ChannelPort = I("channelPort", m.ChannelPort);
        m.GamePort = I("gamePort", m.GamePort);
        m.GmPort = I("gmPort", m.GmPort);
        m.WebPort = I("webPort", m.WebPort);
        m.Theme = S("theme", m.Theme);
        m.ClientDir = S("clientDir", m.ClientDir);
        m.FooterOn = B("footerOn", m.FooterOn);
        m.FooterText = S("footerText", m.FooterText);
        m.RegisterToken = S("registerToken", m.RegisterToken);
        m.ApplyRegisterJson(o["register"] as JsonObject);
        m.Copyright = S("copyright", m.Copyright);
        m.Version = S("version", m.Version);
        m.OutputDir = S("outputDir", m.OutputDir);
        m.NoPatch = B("noPatch", m.NoPatch);
    }
}
