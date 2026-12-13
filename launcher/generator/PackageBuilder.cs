// S5A9Gen —— 打包：把 Web 登录器 + ui\ + 兜底 WinForms 版 + launcher.json + README 组成一个可分发目录，
// 顺手改 exe 的图标与版本信息、签名、打 zip，最后做一轮自检（不通过就不许说成功）。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace S5A9Gen;

internal sealed class FileRecord
{
    public string RelativePath = "";
    public long Size;
    public string Sha256 = "";
}

internal sealed class BuildResult
{
    public bool Ok;
    public string PackDir = "";
    public string ZipPath = "";
    public string Title = "";
    public readonly List<string> Checks = new();
    public readonly List<string> Errors = new();
    public readonly List<FileRecord> Files = new();

    public void Check(bool ok, string what)
    {
        var line = (ok ? "✔ " : "✘ ") + what;
        Checks.Add(line);
        if (!ok) Errors.Add(what);
    }
}

internal static class PackageBuilder
{
    private const string WebExeName = "S5A9Launcher.Web.exe";
    /// <summary>v2.0 起产品包里**不再**带 47 MB 的原生兜底 exe（对外发行版已无原生面板）：
    /// 「核心 exe」就是 Web 登录器本身。名字保留，是为了让门禁/自检的措辞与历史包对得上。</summary>
    private const string CoreExeName = WebExeName;
    /// <summary>core 与 Web 壳是不是两个不同文件（1.x 时代是；2.0 起不是）。</summary>
    private static readonly bool HasSeparateCoreExe = !string.Equals(CoreExeName, WebExeName, StringComparison.Ordinal);
    /// <summary>GM 23103 是 HTTPS 自签（S5A9 Dev CA），客户端要拿这张 CA 做链校验，必须随包发布。</summary>
    private const string CaFileName = "s5a9-ca.crt";
    /// <summary>v1.14：生成器的「背景大图」落成包里的品牌壁纸，文件名固定（ui\img\wallpaper\brand.png）。</summary>
    private const string WallpaperBrandFile = "brand.png";
    private static readonly int[] IconSizes = { 16, 24, 32, 48, 64, 128, 256 };

    /// <summary>安全门槛：允许打进产品包的登录器 exe sha256 白名单（版本要 ≥ CoreExeMinVersion）。
    /// · 2.0.1.0 2C333787… ← dist\S5A9-Launcher-Release-v2.0.1-win-x64 的**当前正式产物**
    ///   （2.0.0.0 的补丁轮：改密错误文案分型修复 + 浅色主题标题块/壁纸条洗白；
    ///   仍然是 PUBLIC_BUILD 对外发行版 / 231,984 B / 界面无 GM 与生成器入口）。B 包 payload\ 用的就是它。
    /// · 2.0.0.0 7F13964F… ← dist\S5A9-Launcher-Release-v2.0-win-x64（2.0.1 的上一轮产物）
    /// · 2.0.0.0 3826BE12… / F6E785C2… —— 同一份源的前两轮产物。签名带时间戳，所以
    ///   「同一份源重编一次哈希就会变」—— 每出一轮 A 包就把新哈希加进来，老哈希留着不删。
    /// · 1.15.1.0 08DDFC95… / 1.12.0.0 D535E286… / 1.8.0.0 0AFE73A0… —— **只作代际识别**：
    ///   留在清单里是为了让已经发出去的旧品牌包能查到出处；CoreExeMinVersion 已抬到 2.0，
    ///   这三个版本现在会被版本门槛直接挡住，打不出包。
    /// 不在白名单或版本低于门槛就拒绝生成，不允许静默降级。</summary>
    private static readonly string[] CoreExeWhitelist =
    {
        // 2.1.1.0 (2026-12-12/13, 2.1.1 注册策略轮): 对外发行版 A 包的 S5A9Launcher.Web.exe。
        // 自包含包与框架依赖包各自签名（RFC3161 时间戳不同），所以两个哈希都收进来。
        "9CF760D265427A7E633CE99D611EF947F343A617C58E8D93FAD7C126F493391C",  // selfcontained
        "B58CACF560E5B12E5F7AC0D221CDE4D182EFF5CA3378A61A1A7C29F334613734",  // framework-dependent
        // 2.1.0-selfcontained 目录里实际放的是 2.1.1.0 的 exe（打包时点错 flavor），实测值如下。
        "3E442742998FBAA4BEAC1EA3EBCADD397D3339DB0D27EC7862FF8324BC3DC5C1",
        // 2.1.0.0 8934803B... (2026-12-12, web5 定稿): 对外发行版 A 包（框架依赖）与自包含包的
        // S5A9Launcher.Web.exe **同一份字节**——未签名的 apphost 两种发布方式完全一致，所以复用同一
        // 个已签名文件，哈希跨 flavor / 跨重建都稳定。B 包 payload 用的就是它。
        "8934803BFA5A48E538ECE21AFB6A381EB121B1670DCEC18B65738FA3C324928B",
        // 2.0.1.0 2C333787... (旧 A 包，代际识别)
        "2C3337872CD37744A2E40487D56C8E2FD758367679CE8A57F08050AEA4874155",
        "7F13964F11A4A298B8C7F50E434DB2A6F634D8667F035787AE9CA867E81CD811",
        "3826BE12DC0E82128E80B008ECC0A9EA6520004E89E3CC63A39E68A5D063AA23",
        "F6E785C2DE0F4E1758AD8E24E810F07BEA497FBB4958BAE741FF86363B9199D2",
        "08DDFC952D324817801B78BDE264DA9B93CA1760544BD8D338675A8759D88BBC",
        "D535E28652777649ED54E9A9827DA103918F854955A1B2E4C6211A9F57661539",
        "0AFE73A0CFF864216F1E72F0191BB672ADA1295E6959AB201817F98BC323A816",
    };

    private static readonly Version CoreExeMinVersion = new(2, 1, 0, 0);

    /// <summary>我们自己的代码签名证书指纹（CN=S5A9 Studio，2031-12-10 到期）。
    /// v1.22.2 起门禁以「签名者指纹 + 内容摘要 + 版本」为主口径：只有本机装了这张私钥才签得出这个指纹，
    /// 所以它能取代「每出一版登录器就往白名单里加哈希」的笨办法。哈希白名单保留为兜底口径。</summary>
    private const string OurCertThumbprint = "<SIGN_CERT_THUMBPRINT>";

    /// <summary>Web 壳（S5A9Launcher.Web.exe）的最低版本。2.0 才有：对外发行版（无 GM 设置 / 无生成器 /
    /// 无调试入口）+ 烘死配置 + 框架依赖目录式发布。低于此版本拒绝打包，避免打出一份旧壳品牌包。</summary>
    private static readonly Version WebExeMinVersion = new(2, 1, 0, 0);

    /// <summary>玩家机器普遍没装 .NET 10 桌面运行时，包里的登录器必须自带运行时。
    /// 目录式自包含发布的 S5A9Launcher.Web.exe 只有 ~230 KB，运行时在旁边的 dll 里：
    /// 所以门槛看的是「发布目录根部的运行时总字节」而不是单个 exe 的体积。</summary>
    private const long RuntimeMinBytes = 50L * 1024 * 1024;

    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>素材目录名（v1.22 起叫「资源文件」；旧包叫 payload，启动时自动迁移）。</summary>
    internal const string PayloadDirName = "资源文件";

    /// <summary>旧素材目录名（1.21 及更早的包）。只用于一次性自动改名迁移。</summary>
    internal const string LegacyPayloadDirName = "payload";

    /// <summary>
    /// 解析素材目录，并顺手把旧的 payload\ 迁移成 资源文件\：
    ///   1) 资源文件\ 存在 → 直接用；
    ///   2) 只有 payload\ → 先尝试同盘 Directory.Move；失败就 robocopy /E 后删源；
    ///      两条都失败 → **回落用 payload\** 并返回红字提示（不让生成卡死）。
    /// 幂等：反复调用只会命中第 1 条分支。
    /// </summary>
    internal static (string Dir, string? Note) EnsurePayloadDir()
    {
        var baseDir = AppContext.BaseDirectory;
        var canonical = Path.Combine(baseDir, PayloadDirName);
        var legacy = Path.Combine(baseDir, LegacyPayloadDirName);
        if (Directory.Exists(canonical)) return (canonical, null);
        if (!Directory.Exists(legacy)) return (canonical, null); // 两个都没有：返回规范名，后面的报错文案指向它

        try
        {
            Directory.Move(legacy, canonical);
            return (canonical, "已把旧 payload\\ 自动改名为 " + PayloadDirName + "\\（" + GenForm.RelToBase(canonical) + "）");
        }
        catch (Exception moveEx)
        {
            try
            {
                var psi = new ProcessStartInfo("robocopy",
                    "\"" + legacy + "\" \"" + canonical + "\" /E /NFL /NDL /NJH /NJS /NP /R:2 /W:1")
                { UseShellExecute = false, CreateNoWindow = true };
                using var p = Process.Start(psi);
                p?.WaitForExit();
                if (Directory.Exists(canonical) && Directory.GetFileSystemEntries(canonical).Length > 0)
                {
                    try { Directory.Delete(legacy, true); } catch { /* 删不掉就留着，不影响使用 */ }
                    return (canonical, "已用 robocopy 把旧 payload\\ 迁移到 " + PayloadDirName + "\\（Move 失败：" + moveEx.Message + "）");
                }
            }
            catch { /* 落到下面的回落分支 */ }
            return (legacy, "正在使用旧 payload\\，建议改名为 " + PayloadDirName + "\\（自动迁移失败：" + moveEx.Message + "）");
        }
    }

    /// <summary>找打包要用的素材（Web 发布目录 / ui / 兜底 exe / 默认图标）。</summary>
    private static (string? WebDir, string? UiDir, string? CoreExe, string? AppIco) ResolvePayload()
    {
        var baseDir = AppContext.BaseDirectory;
        var (payloadRoot, _) = EnsurePayloadDir();
        var candidates = new List<string> { payloadRoot };
        // 回落到旧目录时也要能找素材
        if (!string.Equals(payloadRoot, Path.Combine(baseDir, PayloadDirName), StringComparison.OrdinalIgnoreCase))
            candidates.Add(Path.Combine(baseDir, PayloadDirName));
        // 开发机直跑 bin\Release\net10.0-windows\win-x64 时，素材在 launcher\ 下（往上 5 层就是 launcher\）
        foreach (var up in new[] { 5, 4 })
        {
            var root = Path.GetFullPath(Path.Combine(baseDir, string.Join("\\", Enumerable.Repeat("..", up))));
            // publish\single 放在 publish 前面：那里是自包含单文件版，玩家机器没装运行时也能起
            candidates.Add(Path.Combine(root, "S5A9Launcher.Web", "publish", "single"));
            candidates.Add(Path.Combine(root, "S5A9Launcher.Web", "publish"));
            candidates.Add(Path.Combine(root, "S5A9Launcher.Web", "bin", "Release", "net10.0-windows", "win-x64"));
            candidates.Add(Path.Combine(root, "S5A9Launcher", "publish"));
        }

        string? webDir = null, uiDir = null, coreExe = null, appIco = null;
        foreach (var dir in candidates)
        {
            if (webDir is null && File.Exists(Path.Combine(dir, WebExeName))) webDir = dir;
            if (uiDir is null && File.Exists(Path.Combine(dir, "ui", "index.html"))) uiDir = Path.Combine(dir, "ui");
            if (coreExe is null && File.Exists(Path.Combine(dir, CoreExeName))) coreExe = Path.Combine(dir, CoreExeName);
            if (appIco is null && File.Exists(Path.Combine(dir, "app.ico"))) appIco = Path.Combine(dir, "app.ico");
        }

        if (coreExe is null)
        {
            foreach (var up in new[] { 5, 4 })
            {
                var publish = Path.GetFullPath(Path.Combine(baseDir, string.Join("\\", Enumerable.Repeat("..", up)), "S5A9Launcher", "publish", CoreExeName));
                if (File.Exists(publish)) { coreExe = publish; break; }
            }
        }
        if (appIco is null && File.Exists(Path.Combine(baseDir, "app.ico"))) appIco = Path.Combine(baseDir, "app.ico");
        return (webDir, uiDir, coreExe, appIco);
    }

    /// <summary>品牌实时预览要用的 ui 目录（和打包用的是同一份 资源文件\ui；找不到返回 null）。</summary>
    internal static string? ResolvePreviewUiDir() => ResolvePayload().UiDir;

    /// <summary>整目录复制，跳过指定子目录与文件（发布目录是自包含的，dll 一大堆，全都要带上）。</summary>
    private static void CopyDirExcept(string src, string dst, ISet<string> skipDirs, ISet<string> skipFiles)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.GetFiles(src))
        {
            var name = Path.GetFileName(file);
            if (skipFiles.Contains(name)) continue;
            File.Copy(file, Path.Combine(dst, name), true);
        }
        foreach (var dir in Directory.GetDirectories(src))
        {
            var name = Path.GetFileName(dir);
            if (skipDirs.Contains(name)) continue;
            CopyDirExcept(dir, Path.Combine(dst, name), skipDirs, skipFiles);
        }
    }

    private static string SafeName(string text)
    {
        var sb = new StringBuilder();
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_') sb.Append(ch);
            else if (ch is ' ' or '·' or '—' or '/' or '·') { /* 空格与分隔符直接丢掉，包名干净些 */ }
        }
        var s = sb.ToString().Trim('_');
        if (s.Length == 0) s = "S5A9";
        return s.Length > 40 ? s[..40] : s;
    }

    private static string Sha256Of(string path)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(fs));
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.GetFiles(src))
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), true);
        foreach (var dir in Directory.GetDirectories(src))
            CopyDir(dir, Path.Combine(dst, Path.GetFileName(dir)));
    }

    private static void WriteUtf8NoBom(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    /// <summary>
    /// v1.14：把「背景大图」落成包里的品牌壁纸。源本身就是 PNG 就直接拷（零二次编码损失），
    /// 其它格式（jpg/jpeg/webp/bmp）用 GDI+ 转 PNG，产物统一叫 brand.png，CSP 只认本地文件。
    /// </summary>
    private static void WriteBrandPng(string src, string dst)
    {
        if (string.Equals(Path.GetExtension(src), ".png", StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(src, dst, true);
            return;
        }
        using var img = System.Drawing.Image.FromFile(src);
        img.Save(dst, System.Drawing.Imaging.ImageFormat.Png);
    }

    /// <summary>
    /// v1.16：把「背景大图」登记进壁纸清单 `ui\img\wallpaper\wallpaper.json`，
    /// 排在第一项、标题固定「自定义背景」，这样产物首屏就是品牌图，缩略图条也能点回来。
    /// 清单缺省/损坏时按最小结构重建，不让包因为清单而打不出来。
    /// </summary>
    private static void InjectBrandWallpaperItem(string wallDir, string? version)
    {
        var path = Path.Combine(wallDir, "wallpaper.json");
        JsonObject root;
        try
        {
            root = File.Exists(path)
                ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject()
                : new JsonObject();
        }
        catch
        {
            root = new JsonObject();
        }
        var items = root["items"] as JsonArray;
        var head = new JsonObject
        {
            ["file"] = "wallpaper/" + WallpaperBrandFile,
            ["title"] = "自定义背景",
            ["tag"] = string.IsNullOrWhiteSpace(version) ? "品牌图" : version,
            ["mode"] = "cover",
            ["safe"] = "right",
        };
        // 直接 construct 新数组：JsonNode 不能同时挂在两个父节点下，
        // 先收集到临时数组再 Add 会抛 InvalidOperationException: The node already has a parent.
        var merged = new JsonArray { head };
        if (items is not null)
        {
            foreach (var node in items)
            {
                var file = node?["file"]?.ToString() ?? "";
                if (file.EndsWith(WallpaperBrandFile, StringComparison.OrdinalIgnoreCase)) continue;
                merged.Add(node?.DeepClone());
            }
        }
        root["items"] = merged;
        if (root["badge"] is null) root["badge"] = "95 级版本 · 巴卡尔攻坚战 · S5A9";
        WriteUtf8NoBom(path, root.ToJsonString(Pretty));
    }

    /// <summary>
    /// 包内启动脚本。v1.18 起主交付是「目录版」（自包含、非单文件，压根不碰 TEMP）；
    /// 包里也可能带单文件 exe（可选形态）——单文件会先解压再跑，默认解压到
    /// %TEMP%\.net\&lt;名字&gt;\，玩家机器上杀软/管家锁住 TEMP 时直接失败（双击没反应）。
    /// 所以脚本自己钉解压目录：① 包内 .extract\（可写探测通过就用，最稳）
    /// ② %LOCALAPPDATA%\S5A9\bundle（安装目录只读时）③ 兜底不管，交给 .NET。
    /// 内容保持纯 ASCII + CRLF：cmd 代码页因机器而异，带中文必然乱码。
    /// </summary>
    private static void WriteLauncherCmd(string packDir)
    {
        const string cmd = """
@echo off
setlocal enableextensions
rem =====================================================================
rem  S5A9 Launcher - start script (v1.18)
rem  Main delivery is the DIRECTORY build: double-click S5A9Launcher.Web.exe
rem  and it never touches %TEMP%.
rem  Optional SINGLE-FILE build: it must unpack first, so we pin the dir:
rem    1) .extract\ next to this script  (if writable)
rem    2) %LOCALAPPDATA%\S5A9\bundle    (read-only install dirs)
rem  Keep this file pure ASCII with CRLF.
rem =====================================================================
set "HERE=%~dp0"
set "DONE="

rem Directory build ships coreclr.dll next to the exe: no unpacking at all.
if exist "%HERE%coreclr.dll" set "DONE=1"

if not defined DONE (
    if not exist "%HERE%.extract" mkdir "%HERE%.extract" >nul 2>nul
    if exist "%HERE%.extract" (
        break>"%HERE%.extract\.wtest" 2>nul
        if exist "%HERE%.extract\.wtest" (
            del /q "%HERE%.extract\.wtest" >nul 2>nul
            set "DOTNET_BUNDLE_EXTRACT_BASE_DIR=%HERE%.extract"
            set "DONE=1"
        )
    )
)

if not defined DONE (
    set "EXTRACT=%LOCALAPPDATA%\S5A9\bundle"
    if not exist "%EXTRACT%" mkdir "%EXTRACT%" >nul 2>nul
    if exist "%EXTRACT%" (
        break>"%EXTRACT%\.wtest" 2>nul
        if exist "%EXTRACT%\.wtest" (
            del /q "%EXTRACT%\.wtest" >nul 2>nul
            set "DOTNET_BUNDLE_EXTRACT_BASE_DIR=%EXTRACT%"
            set "DONE=1"
        )
    )
)

if /i "%S5A9_FORCE_NATIVE%"=="1" goto :native

if exist "%HERE%S5A9Launcher.Web.exe" (
    pushd "%HERE%"
    start "" "S5A9Launcher.Web.exe" %*
    popd
    goto :eof
)

:native
if exist "%HERE%S5A9Launcher.exe" (
    pushd "%HERE%"
    start "" "S5A9Launcher.exe" %*
    popd
    goto :eof
)

echo [S5A9] S5A9Launcher.Web.exe / S5A9Launcher.exe not found in "%HERE%"
pause
""";
        var path = Path.Combine(packDir, "启动登录器.cmd");
        File.WriteAllText(path, cmd.Replace("\r\n", "\n").Replace("\n", "\r\n"), Encoding.ASCII);
    }


    private static string? FindPfx()
    {
        var env = Environment.GetEnvironmentVariable("S5A9_SIGN_PFX");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "s5a9-codesign.pfx"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "deploy", "s5a9-codesign.pfx")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "..", "deploy", "s5a9-codesign.pfx")),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public static BuildResult Build(BrandModel m, Action<string> log)
    {
        var result = new BuildResult { Title = m.Title };
        var buildTime = DateTime.Now;

        void Log(string s) { log(s); }

        var errors = m.Validate();
        if (errors.Count > 0)
        {
            foreach (var e in errors) { result.Errors.Add(e); Log("✘ " + e); }
            return result;
        }

        // 素材目录：旧包叫 payload\，v1.22 起叫 资源文件\ —— 启动时自动迁移并在这里记一笔实际用的是哪个
        var (payloadRoot, payloadNote) = EnsurePayloadDir();
        if (payloadNote is not null) Log("· " + payloadNote);
        Log("· 素材目录：" + GenForm.RelToBase(payloadRoot));

        // v1.22 完全隔离：**只认生成器文件夹内的素材**，不去父目录或别的拷贝里「找」——
        // 上溯候选表更危险：它会把旁边那份旧登录器找出来打进新包。
        if (!Directory.Exists(payloadRoot))
        {
            result.Errors.Add(PayloadDirName + "\\ 缺失，请把 dist\\S5A9-Launcher-Release-v2.1.0-selfcontained-win-x64\\ 的内容同步进来（README 有命令）。");
            Log("✘ " + result.Errors[^1]);
            return result;
        }

        var (webDir, uiDir, coreExe, appIco) = ResolvePayload();
        var webExe = webDir is null ? null : Path.Combine(webDir, WebExeName);
        if (webDir is null) { result.Errors.Add(PayloadDirName + "\\ 里找不到 " + WebExeName + "（请把 dist\\S5A9-Launcher-Release-v2.1.0-selfcontained-win-x64\\ 的内容同步进来）"); Log("✘ " + result.Errors[^1]); return result; }
        if (uiDir is null) { result.Errors.Add(PayloadDirName + "\\ 里找不到 ui\\index.html（请把 dist\\S5A9-Launcher-Release-v2.1.0-selfcontained-win-x64\\ui\\ 同步进来）"); Log("✘ " + result.Errors[^1]); return result; }
        if (coreExe is null) { result.Errors.Add(PayloadDirName + "\\ 里找不到登录器 " + CoreExeName + "（生成器不读取文件夹外的任何东西）"); Log("✘ " + result.Errors[^1]); return result; }

        Log("素材：web=" + webDir + "（" + Directory.GetFiles(webDir, "*", SearchOption.AllDirectories).Length + " 个文件）");
        Log("素材：ui=" + uiDir);
        Log("素材：core=" + coreExe);

        // ---- 门槛 1：登录器 exe 必须是我们签的（签名者指纹 + 内容摘要 + 版本），或在哈希白名单里
        //      v1.22.2 起改成「签名口径优先、哈希兜底」：以前每出一版 A 包就得重编生成器，下游根本跟不上；
        //      现在只要 exe 是我们的证书签的、内容没被改过、版本 ≥ 2.1.0 就放行。
        //      1.x 的哈希仍留在白名单里（留痕/识别已发出去的旧包），但版本门槛会挡住它们 —— 有意为之：
        //      1.x 的界面还带 GM 设置 / 生成器入口。
        var coreInfo = FileVersionInfo.GetVersionInfo(coreExe);
        var coreVersion = coreInfo.FileVersion ?? "0.0.0.0";
        var coreSha = Sha256Of(coreExe);
        var coreVersionOk = Version.TryParse(coreVersion, out var parsedCore) && parsedCore >= CoreExeMinVersion;
        var coreHashOk = CoreExeWhitelist.Contains(coreSha, StringComparer.OrdinalIgnoreCase);
        var signature = Authenticode.Verify(coreExe, OurCertThumbprint);
        var coreSignOk = coreVersionOk && signature.State == ExeSignatureState.Ours;

        if (!coreSignOk && !(coreHashOk && coreVersionOk))
        {
            result.Errors.Add("登录器 exe 不合格，拒绝生成：" + Path.GetFileName(coreExe)
                + " FileVersion=" + coreVersion + "（要求 >= " + CoreExeMinVersion + "）");
            result.Errors.Add("签名=" + signature.Describe() + " sha256=" + coreSha
                + (coreHashOk ? "" : "（不在允许清单内）"));
            result.Errors.Add("请改用 dist\\S5A9-Launcher-Release-v2.1.1-win-x64（A 包，231,984 B / 2.1.1.0）"
                + "或 dist\\S5A9-Launcher-Release-v2.1.1-selfcontained-win-x64（同尺寸 / 2.1.1.0）");
            foreach (var line in result.Errors) Log("✘ " + line);
            return result;
        }
        Log("✔ 登录器 exe：v" + coreVersion + " sha256=" + coreSha[..16] + "…（"
            + (coreSignOk ? "签名口径：CN=S5A9 Studio + 内容摘要一致" : "哈希口径：白名单命中") + "）");

        // ---- 门槛 2：登录器必须自带运行时（玩家机器没装 .NET 10 桌面运行时）
        //      2.0 是**目录式**自包含发布：exe 只有 ~230 KB，运行时全在旁边的 dll 里。
        //      所以这里看的是「资源文件 根部运行时总字节」，而不是单个 exe 的体积。
        var webLength = new FileInfo(webExe!).Length;
        var runtimeBytesInPayload = Directory.GetFiles(webDir!, "*", SearchOption.TopDirectoryOnly)
            .Sum(f => new FileInfo(f).Length);
        var hasCoreClr = File.Exists(Path.Combine(webDir!, "coreclr.dll"));
        if (!hasCoreClr || runtimeBytesInPayload < RuntimeMinBytes)
        {
            result.Errors.Add(PayloadDirName + " 里的登录器不是自包含发布（根目录运行时 " + (runtimeBytesInPayload / 1024 / 1024) + " MB，coreclr.dll "
                + (hasCoreClr ? "在" : "缺") + "；要求 >= " + (RuntimeMinBytes / 1024 / 1024) + " MB 且带 coreclr.dll）。"
                + "玩家机器没装 .NET 10 桌面运行时双击起不来。请把自包含包（dist\\S5A9-Launcher-Release-v2.1.0-selfcontained-win-x64，"
                + "去掉 S5A9Launcher.exe 与 启动登录器.cmd）整个放进 " + PayloadDirName + "\\。");
            Log("✘ " + result.Errors[^1]);
            return result;
        }
        Log("✔ 登录器自带运行时：" + (runtimeBytesInPayload / 1024d / 1024d).ToString("0.0") + " MB（目录式自包含，exe " + webLength / 1024 + " KB + coreclr.dll 等）");

        // ---- 门槛 3：Web 壳版本必须 ≥ v2.0（1.x 壳的界面带 GM 设置 / 生成器 / 令牌）
        var webInfo = FileVersionInfo.GetVersionInfo(webExe!);
        var webVersion = webInfo.FileVersion ?? "0.0.0.0";
        var webVersionOk = Version.TryParse(webVersion, out var parsedWeb) && parsedWeb >= WebExeMinVersion;
        if (!webVersionOk)
        {
            result.Errors.Add("Web 登录器版本不合格，拒绝生成：" + WebExeName + " FileVersion=" + webVersion
                + "（要求 >= " + WebExeMinVersion + "）。请用 A 包的 v2.1.0（231,984 B / 2.1.0.0）。");
            Log("✘ " + result.Errors[^1]);
            return result;
        }
        Log("✔ Web 登录器版本：v" + webVersion + "（>= " + WebExeMinVersion + "）");

        // 单文件 bundle 版（1.x 发布方式）：exe 自带全部运行时。2.0 起是目录式，这里恒为 false。
        var selfContainedWeb = !hasCoreClr;
        // 单文件 bundle 的尾巴在改资源时会被 Win32 截掉，打包前后各量一次，缩水就报错（不要静默产出坏 exe）
        var webBundleTailBefore = ResourcePatcher.HasBundleTail(webExe!);
        // payload 原始哈希：--no-patch 模式下要断言包内 exe 与它逐字节相等
        var payloadWebSha = Sha256Of(webExe!);
        var payloadCoreSha = Sha256Of(coreExe);
        if (m.NoPatch) Log("· 保留原签名模式（--no-patch）：不改图标/版本、不重签，包内 exe 必须与 " + PayloadDirName + " 里的原件逐字节一致");

        var packName = "S5A9_" + SafeName(m.Title) + "_v" + m.NormalizedVersion.TrimEnd('.', '0').TrimEnd('.');
        if (packName.EndsWith("_v")) packName = "S5A9_" + SafeName(m.Title) + "_v" + m.NormalizedVersion;
        var packDir = Path.Combine(m.OutputDir, packName);

        // 只覆盖上一轮自己生成的包（认 pack.json 或本轮中途失败留下的 .s5a9gen-partial），不碰用户别的东西
        var partialMark = Path.Combine(packDir, ".s5a9gen-partial");
        if (Directory.Exists(packDir))
        {
            if (!File.Exists(Path.Combine(packDir, "pack.json")) && !File.Exists(partialMark))
            {
                result.Errors.Add("输出目录已存在同名文件夹且不是本工具生成的（没有 pack.json）：" + packDir);
                Log("✘ " + result.Errors[^1]);
                return result;
            }
            Log("清理上一轮同名包：" + packDir);
            try { Directory.Delete(packDir, true); }
            catch (Exception ex)
            {
                result.Errors.Add("删除旧包失败（可能有进程占用）：" + ex.Message);
                Log("✘ " + result.Errors[^1]);
                return result;
            }
        }

        try
        {
            Directory.CreateDirectory(packDir);
            // 中途失败（比如缺证书）会留下素材目录：写个标记，让同一品牌能重试而不是被自己的残骸挡住
            try { WriteUtf8NoBom(partialMark, "created=" + DateTime.Now.ToString("s") + "\r\n"); } catch { /* 标记写不了不影响出包 */ }

            // 1) 整个 Web 发布目录（自包含运行时 + exe），ui\ 由下一步单独复制
            var skipDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ui" };
            var skipFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CopyDirExcept(webDir!, packDir, skipDirs, skipFiles);
            var dstWeb = Path.Combine(packDir, WebExeName);
            var dstCore = Path.Combine(packDir, CoreExeName);
            // 2.0 起 core 就是 Web 壳本身（已在上面整目录复制过来），没有第二个 exe 要拷
            if (HasSeparateCoreExe) File.Copy(coreExe, dstCore, true);
            Log("已复制 Web 运行时：" + Directory.GetFiles(packDir, "*", SearchOption.TopDirectoryOnly).Length + " 个根文件，exe "
                + new FileInfo(dstWeb).Length / 1024 + " KB" + (HasSeparateCoreExe ? " + 兜底 " + new FileInfo(dstCore).Length / 1024 / 1024 + " MB" : "（core=Web 壳，无独立兜底 exe）"));

            // 1.5) 随包 CA：GM 23103 是 HTTPS 自签，客户端靠这张 CA 做链校验（缺了就红字报错，不静默失败）
            var caSrc = new[]
            {
                Path.Combine(webDir!, CaFileName),
                Path.Combine(AppContext.BaseDirectory, CaFileName),
                Path.Combine(AppContext.BaseDirectory, PayloadDirName, CaFileName),
            }.FirstOrDefault(File.Exists);
            if (caSrc is null)
            {
                result.Errors.Add("找不到随包 CA " + CaFileName + "（GM 23103 是 HTTPS 自签，缺了客户端无法校验链）。"
                    + "请把 S5A9Launcher.Web\\s5a9-ca.crt 连同 Web 发布目录一起放到 " + PayloadDirName + "\\ 下。");
                Log("✘ " + result.Errors[^1]);
                return result;
            }
            File.Copy(caSrc, Path.Combine(packDir, CaFileName), true);
            Log("✔ 随包 CA：" + CaFileName + "（" + new FileInfo(Path.Combine(packDir, CaFileName)).Length + " B，来源 " + caSrc + "）");

            // 2) ui
            var dstUi = Path.Combine(packDir, "ui");
            CopyDir(uiDir, dstUi);
            Log("已复制 ui\\：" + Directory.GetFiles(dstUi, "*", SearchOption.AllDirectories).Length + " 个文件");

            // 3) 图片：品牌壁纸 / Logo
            var imgDir = Path.Combine(dstUi, "img");
            Directory.CreateDirectory(imgDir);
            // v1.14：「背景大图」不再塞进 img\ 当双主题大图，而是落到 ui\img\wallpaper\brand.png，
            // 由登录器的壁纸层（#bg-wall）首屏加载；brand.json 里同时写 wallpaper=brand.png。
            var bgRel = "img/bg-dark.png";
            var wallpaperRel = "";
            if (!string.IsNullOrWhiteSpace(m.BackgroundImage) && File.Exists(m.BackgroundImage))
            {
                var wallDir = Path.Combine(dstUi, "img", "wallpaper");
                Directory.CreateDirectory(wallDir);
                var dstWall = Path.Combine(wallDir, WallpaperBrandFile);
                try
                {
                    WriteBrandPng(m.BackgroundImage, dstWall);
                    wallpaperRel = "img/wallpaper/" + WallpaperBrandFile;
                    Log("已写入品牌壁纸：" + Path.GetFileName(m.BackgroundImage) + " → ui\\img\\wallpaper\\"
                        + WallpaperBrandFile + "（" + new FileInfo(dstWall).Length / 1024 + " KB）");
                }
                catch (Exception ex)
                {
                    result.Errors.Add("背景大图转 PNG 失败：" + m.BackgroundImage + " —— " + ex.GetType().Name + ": " + ex.Message);
                    Log("✘ " + result.Errors[^1]);
                    return result;
                }

                // 清单登记单独兜：清单坏掉不该被误报成「转 PNG 失败」
                try
                {
                    InjectBrandWallpaperItem(wallDir, m.Version);
                    Log("壁纸清单已登记品牌图：首项 title=自定义背景 / file=wallpaper/" + WallpaperBrandFile);
                }
                catch (Exception ex)
                {
                    result.Errors.Add("壁纸清单登记失败（ui\\img\\wallpaper\\wallpaper.json）—— "
                        + ex.GetType().Name + ": " + ex.Message);
                    Log("✘ " + result.Errors[^1]);
                    return result;
                }
            }
            var logoRel = "";
            if (!string.IsNullOrWhiteSpace(m.LogoImage) && File.Exists(m.LogoImage))
            {
                var ext = Path.GetExtension(m.LogoImage).ToLowerInvariant();
                if (ext is not (".png" or ".jpg" or ".jpeg" or ".webp")) ext = ".png";
                var name = "logo-custom" + ext;
                File.Copy(m.LogoImage, Path.Combine(imgDir, name), true);
                logoRel = "img/" + name;
                Log("已替换 Logo：" + Path.GetFileName(m.LogoImage) + " → ui\\img\\" + name);
            }

            // 4) brand.json
            var notices = m.ParseNotices(out _);
            var brand = m.ToBrandJson(notices, bgRel, logoRel, wallpaperRel);
            var brandPath = Path.Combine(dstUi, "brand.json");
            WriteUtf8NoBom(brandPath, brand.ToJsonString(Pretty));
            Log("已写 brand.json（公告 " + notices.Count + " 条" + (wallpaperRel.Length > 0 ? "，壁纸 brand.png" : "") + "）");

            // 5) launcher.json / README / 启动脚本 / 部署建议 / pack.json
            WriteUtf8NoBom(Path.Combine(packDir, "launcher.json"), m.ToLauncherJson().ToJsonString(Pretty));
            WriteUtf8NoBom(Path.Combine(packDir, "README.txt"), m.ToReadme(packName, buildTime));
            WriteUtf8NoBom(Path.Combine(packDir, "部署建议.txt"), m.ToDeployAdvice(packName, buildTime));
            WriteLauncherCmd(packDir);
            Log("已写 launcher.json / README.txt / 部署建议.txt / 启动登录器.cmd");

            // 6) 改图标 + 版本信息
            // 单文件自包含 exe 的 PE 资源改写会把 bundle 弄坏（Win32 EndUpdateResource 会截掉镜像后的数据，
            // 补回尾巴后 Authenticode 又认不出来），所以单文件模式只改兜底登录器，Web exe 保持发布原样：
            // 它的品牌标题/公告走 brand.json，玩家入口 S5A9Launcher.exe 已打品牌图标。
            var iconSource = !string.IsNullOrWhiteSpace(m.LogoImage) && File.Exists(m.LogoImage)
                ? m.LogoImage
                : appIco;
            var patchWebIcon = !m.NoPatch && !selfContainedWeb && iconSource is not null;
            if (m.NoPatch)
            {
                Log("· 保留原签名：跳过改图标 / 改版本（改资源会破坏 Authenticode，没证书的机器上等于产出坏包）");
            }
            else if (iconSource is not null && !patchWebIcon)
            {
                Log("· Web exe 是自包含单文件，跳过改图标/版本（改写会破坏 bundle）；品牌信息走 brand.json");
            }
            else if (iconSource is null)
            {
                Log("· 没给 Logo 图，也没找到 app.ico，跳过改图标");
            }
            if (patchWebIcon)
            {
                try
                {
                    // 临时 ico 落在输出目录（%TEMP% 在受限环境里可能不可写）
                    var icoTmp = Path.Combine(m.OutputDir, ".s5a9gen-" + Guid.NewGuid().ToString("N") + ".ico");
                    Directory.CreateDirectory(m.OutputDir);
                    ResourcePatcher.ImageToIco(iconSource!, icoTmp, IconSizes);
                    var iconResult = ResourcePatcher.ApplyIcon(dstWeb, icoTmp);
                    try { File.Delete(icoTmp); } catch { /* 临时 ico 删不掉不影响结果 */ }
                    Log((iconResult.StartsWith("OK", StringComparison.Ordinal) ? "✔ " : "✘ ") + "图标：" + iconResult + "（来源 " + Path.GetFileName(iconSource!) + "）");
                    if (!iconResult.StartsWith("OK", StringComparison.Ordinal)) result.Errors.Add("图标写入失败：" + iconResult);
                }
                catch (Exception ex)
                {
                    result.Errors.Add("图标处理失败：" + ex.Message);
                    Log("✘ 图标处理失败：" + ex.Message);
                }
            }
            if (!selfContainedWeb && !m.NoPatch)
            {
                try
                {
                    var vi = new ResourcePatcher.VersionInfo
                    {
                        FileDescription = m.Title,
                        ProductName = m.Title,
                        CompanyName = "S5A9 Studio",
                        LegalCopyright = "© " + m.Copyright,
                        OriginalFilename = WebExeName,
                        InternalName = "S5A9Launcher.Web",
                        // FileVersion 保持 2.0 壳的版本（更新比较与外壳识别都看它，不能被品牌版本覆盖）；
                        // 品牌版本写进 ProductVersion —— 属性页里"产品版本"才是服主自己的版本号。
                        FileVersion = webVersion,
                        ProductVersion = m.NormalizedVersion,
                    };
                    var verResult = ResourcePatcher.ApplyVersion(dstWeb, vi);
                    Log((verResult.StartsWith("OK", StringComparison.Ordinal) ? "✔ " : "✘ ") + "版本信息：" + verResult);
                    if (!verResult.StartsWith("OK", StringComparison.Ordinal)) result.Errors.Add("版本信息写入失败：" + verResult);
                }
                catch (Exception ex)
                {
                    result.Errors.Add("版本信息处理失败：" + ex.Message);
                    Log("✘ 版本信息处理失败：" + ex.Message);
                }
            }

            // 6.5) 单文件 bundle 完整性：改过资源后 exe 尾巴必须还在，否则双击起不来（宁可报错也别产出坏包）
            if (webBundleTailBefore)
            {
                var tailOk = ResourcePatcher.HasBundleTail(dstWeb);
                var sizeNow = new FileInfo(dstWeb).Length;
                var sizeOk = sizeNow > webLength * 9 / 10;
                result.Check(tailOk && sizeOk,
                    "单文件 bundle 完整：改资源后 " + (sizeNow / 1024d / 1024d).ToString("0.0") + " MB（源 "
                    + (webLength / 1024d / 1024d).ToString("0.0") + " MB，尾巴" + (tailOk ? "在" : "丢了") + "）");
            }

            // 7) 签名
            // · 标准模式：改过资源必须重签，否则签名失效 —— 签不上就是失败，绝不产出"改过又签不上"的包
            //   （换一台没有 CN=S5A9 Studio 证书的机器时，那种包会比不签名更糟：Windows 提示签名损坏）。
            // · --no-patch：不碰资源也不重签，payload 原样进包，签名状态由自检断言仍为 Valid。
            var pfx = FindPfx();
            var pwd = Environment.GetEnvironmentVariable("S5A9_SIGN_PWD") ?? "s5a9sign";
            var sigWeb = (Ok: true, Detail: "跳过（保留原签名）");
            var sigCore = (Ok: true, Detail: "跳过（保留原签名）");
            if (m.NoPatch)
            {
                Log("· 保留原签名模式：不重签，校验 payload 原签名是否仍有效");
                var preW = Authenticode.Verify(dstWeb);
                sigWeb = (preW.Valid, preW.Detail);
                Log((preW.Valid ? "✔ " : "✘ ") + "Web exe 原签名：" + preW.Detail);
                if (HasSeparateCoreExe)
                {
                    var preC = Authenticode.Verify(dstCore);
                    sigCore = (preC.Valid, preC.Detail);
                    Log((preC.Valid ? "✔ " : "✘ ") + "兜底 exe 原签名：" + preC.Detail);
                }
            }
            else
            {
                Log(pfx is null ? "· 没找到 s5a9-codesign.pfx，尝试用证书库里已有的 S5A9 证书签名" : "签名证书：pfx " + pfx);
                sigWeb = Authenticode.Sign(dstWeb, pfx, pwd, force: true);
                Log((sigWeb.Ok ? "✔ " : "✘ ") + "Web exe 签名：" + sigWeb.Detail);
                if (HasSeparateCoreExe)
                {
                    sigCore = Authenticode.Sign(dstCore, pfx, pwd, force: true);
                    Log((sigCore.Ok ? "✔ " : "✘ ") + "兜底 exe 签名：" + sigCore.Detail);
                }
            }
            if (!sigWeb.Ok || !sigCore.Ok)
            {
                var why = sigWeb.Ok ? "" : (" Web exe：" + sigWeb.Detail) + "；";
                why += sigCore.Ok ? "" : ("兜底 exe：" + sigCore.Detail);
                result.Errors.Add("签名失败（缺签名证书？）：" + why.Trim()
                    + " —— 请设置环境变量 S5A9_SIGN_PFX（pfx 路径）+ S5A9_SIGN_PWD（口令），"
                    + "或在出包机器上安装 CN=S5A9 Studio 代码签名证书；"
                    + "没有证书时请改用 --no-patch（界面勾选「保留原签名」），"
                    + "那种模式不改资源、不需要证书。本次不产出 zip。");
                Log("✘ " + result.Errors[^1]);
                // 不 throw：下面统一判断 result.Errors，有错就不写 pack.json、不产出 zip（只留素材目录供排查）
            }

            // 签名不过就到此为止：不写 pack.json、不出 zip（半成品包比没有包更危险）
            if (result.Errors.Count > 0)
            {
                result.Ok = false;
                result.PackDir = packDir;
                Log("=== 有 " + result.Errors.Count + " 项错误，已中止：不产出 zip（素材目录保留：" + GenForm.RelToBase(packDir) + "）===");
                return result;
            }

            // 8) pack.json
            var packJson = new JsonObject
            {
                ["generator"] = "S5A9Gen " + (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.17.0"),
                ["generatedAt"] = buildTime.ToString("yyyy-MM-dd HH:mm:ss"),
                ["title"] = m.Title,
                ["version"] = m.NormalizedVersion,
                ["host"] = m.Host,
                ["ports"] = new JsonObject
                {
                    ["channel"] = m.ChannelPort,
                    ["game"] = m.GamePort,
                    ["gm"] = m.GmPort,
                    ["web"] = m.WebPort,
                },
                ["theme"] = m.Theme,
                ["clientDir"] = m.ClientDir,
                // v1.14：品牌壁纸（相对 ui\ 的路径；空串表示用随包的三张内置壁纸）
                ["wallpaper"] = wallpaperRel,
                ["pack"] = packName,
                // v1.22.1：注册限制（与 launcher.json 同一份 register 块，运维不启动客户端也能查）
                ["register"] = m.ToRegisterJson(),
                // 记录签名口径：改过资源再重签的包哈希必然与 payload 不同，保留原签名的包逐字节相同
                ["signature"] = m.NoPatch ? "payload-untouched" : "resources-patched-resigned",
                ["noPatch"] = m.NoPatch,
            };
            WriteUtf8NoBom(Path.Combine(packDir, "pack.json"), packJson.ToJsonString(Pretty));
            try { if (File.Exists(partialMark)) File.Delete(partialMark); } catch { /* 留着也无害 */ }

            // 9) 自检
            Log("—— 自检 ——");
            var required = new List<string>
            {
                WebExeName, "launcher.json", "README.txt", "启动登录器.cmd", "pack.json", "部署建议.txt", CaFileName,
                Path.Combine("ui", "index.html"), Path.Combine("ui", "app.js"), Path.Combine("ui", "app.css"),
                Path.Combine("ui", "brand.json"), Path.Combine("ui", bgRel.Replace('/', '\\')),
            };
            // 2.0 起 core 就是 Web 壳（同一条目），只有历史版本才有独立的兜底 exe
            if (HasSeparateCoreExe && !required.Contains(CoreExeName)) required.Add(CoreExeName);
            // v1.17：壁纸改为清单驱动（ui\img\wallpaper\wallpaper.json + 同名缩略图），
            // 缺清单时登录器回退 bg-dark.png；这里只要求「清单或品牌壁纸至少存在一个」。
            var manifestRel = Path.Combine("ui", "img", "wallpaper", "wallpaper.json");
            var hasManifest = File.Exists(Path.Combine(packDir, manifestRel));
            var hasBrandWall = wallpaperRel.Length > 0 && File.Exists(Path.Combine(packDir, "ui", wallpaperRel.Replace('/', '\\')));
            result.Check(hasManifest || hasBrandWall,
                "壁纸资源：" + (hasManifest ? "wallpaper.json（清单驱动）" : "无清单") + " / " + (hasBrandWall ? "brand.png" : "无品牌壁纸"));
            // 自包含单文件模式下运行时都压在 exe 里，没有独立 dll 可查；只有目录式发布才要求那些 dll
            if (!selfContainedWeb)
            {
                required.Add("S5A9Launcher.Web.dll");
                required.Add("S5A9Launcher.Core.dll");
                required.Add("Microsoft.Web.WebView2.Core.dll");
                required.Add("System.Runtime.dll");
            }
            foreach (var rel in required)
            {
                var full = Path.Combine(packDir, rel);
                var exists = File.Exists(full);
                result.Check(exists && new FileInfo(full).Length > 0, "文件齐全：" + rel + (exists ? "（" + new FileInfo(full).Length + " B）" : "（缺失）"));
            }

            // brand.json 可解析且字段与输入一致
            try
            {
                var back = JsonNode.Parse(File.ReadAllText(brandPath, Encoding.UTF8)) as JsonObject;
                var ok = back is not null
                         && back["title"]?.ToString() == m.Title
                         && back["host"]?.ToString() == m.Host
                         && back["announcements"] is JsonArray na && na.Count == notices.Count;
                result.Check(ok, "brand.json 可解析且字段一致（title/host/announcements）");
                if (wallpaperRel.Length > 0)
                {
                    result.Check(back?["wallpaper"]?.ToString() == Path.GetFileName(wallpaperRel),
                        "brand.json.wallpaper = " + back?["wallpaper"]?.ToString());
                }
            }
            catch (Exception ex)
            {
                result.Check(false, "brand.json 解析失败：" + ex.Message);
            }

            // ui\app.js 的对外契约（2.0 发行版）：
            //  · 改密功能必须在 —— 2.0 的改密是 WebView2 桥：app.js 只负责 call('changePassword', …)，
            //    真正发请求是 C# 侧，端口用编译期烘死的 gmPort（界面不露出，值不能丢）
            //  · 不许再出现 GM 地址拼接（app.js 的 gmUrlFrom 已随 GM 面板一起下线）
            try
            {
                var appJs = File.ReadAllText(Path.Combine(dstUi, "app.js"), Encoding.UTF8);
                var hasPwdCall = appJs.Contains("'changePassword'", StringComparison.Ordinal);
                var hasGmUrl = appJs.Contains("'/gm/'", StringComparison.Ordinal);
                result.Check(hasPwdCall, "ui\\app.js 保留改密功能（call('changePassword', …)，内部走烘死的 gmPort）");
                result.Check(!hasGmUrl, "ui\\app.js 不含 GM 地址拼接（'/gm/' 已下线）");
                result.Check(m.GmPort == 23103, "brand.json 内部 gmPort=" + m.GmPort + "（期望烘死值 23103，界面不露出）");
            }
            catch (Exception ex)
            {
                result.Check(false, "ui\\app.js 读取失败：" + ex.Message);
            }

            // Web 壳版本已经在门禁阶段断言过（payload 的 exe >= 2.0.0.0）；
            // FileVersion 保持 2.0 壳版本（签名模式也不再覆盖它），品牌版本走 ProductVersion。

            // exe 版本信息 / 图标 / 签名（自包含单文件模式下 Web exe 保持发布原样，版本信息不校验）
            var fvi = System.Diagnostics.FileVersionInfo.GetVersionInfo(dstWeb);
            if (!selfContainedWeb && !m.NoPatch)
            {
                result.Check(string.Equals(fvi.ProductName, m.Title, StringComparison.Ordinal),
                    "exe 版本信息 ProductName=「" + fvi.ProductName + "」（期望「" + m.Title + "」）");
                result.Check(fvi.FileVersion == webVersion,
                    "exe FileVersion=" + fvi.FileVersion + "（保持 2.0 壳版本，期望 " + webVersion + "）");
                result.Check(fvi.ProductVersion == m.NormalizedVersion,
                    "exe ProductVersion=" + fvi.ProductVersion + "（品牌版本，期望 " + m.NormalizedVersion + "）");
                result.Check(ResourcePatcher.HasIconGroup(dstWeb), "exe 图标资源存在（RT_GROUP_ICON）");
            }

            var vw = Authenticode.Verify(dstWeb);
            result.Check(vw.Valid, WebExeName + " 签名：" + vw.Detail);
            var vc = HasSeparateCoreExe ? Authenticode.Verify(dstCore) : vw;
            if (HasSeparateCoreExe) result.Check(vc.Valid, CoreExeName + " 签名：" + vc.Detail);

            // 签名模式的双向硬断言：
            //  · 标准模式 —— 证书必须是 S5A9 Studio（换了别人的证书等于品牌方不明，下游会一脸问号）
            //  · --no-patch —— 包内 exe 必须与 payload 逐字节相同（证明没被悄悄改过，也没有多签一次）
            if (m.NoPatch)
            {
                var shaW = Sha256Of(dstWeb);
                result.Check(string.Equals(shaW, payloadWebSha, StringComparison.OrdinalIgnoreCase),
                    "保留原签名：" + WebExeName + " 与 " + PayloadDirName + " 原件逐字节一致（sha256 " + shaW[..16] + "…）");
                if (HasSeparateCoreExe)
                {
                    var shaC = Sha256Of(dstCore);
                    result.Check(string.Equals(shaC, payloadCoreSha, StringComparison.OrdinalIgnoreCase),
                        "保留原签名：" + CoreExeName + " 与 " + PayloadDirName + " 原件逐字节一致（sha256 " + shaC[..16] + "…）");
                }
            }
            else
            {
                result.Check(vw.Detail.Contains("S5A9", StringComparison.OrdinalIgnoreCase),
                    "签名证书 Subject 含 S5A9（" + (vw.Detail.Contains("S5A9", StringComparison.OrdinalIgnoreCase) ? vw.Detail : vw.Detail + " ← 不是 S5A9 Studio 证书") + "）");
                if (HasSeparateCoreExe)
                {
                    result.Check(vc.Detail.Contains("S5A9", StringComparison.OrdinalIgnoreCase),
                        "兜底 exe 签名证书 Subject 含 S5A9（" + vc.Detail + "）");
                }
            }

            // 目录式自包含：玩家机器没装 .NET 10 桌面运行时也能起，靠的是包根部的 coreclr.dll + 那一堆 dll
            var webSize = new FileInfo(dstWeb).Length;
            var runtimeBytes = Directory.GetFiles(packDir, "*", SearchOption.TopDirectoryOnly)
                .Sum(f => new FileInfo(f).Length);
            result.Check(File.Exists(Path.Combine(packDir, "coreclr.dll")), "自带运行时：coreclr.dll 在包根部");
            result.Check(webSize >= 100L * 1024, WebExeName + " 大小合理：" + webSize + " B（目录式发布，约 230 KB）");
            result.Check(runtimeBytes > RuntimeMinBytes,
                "自包含运行时齐全：" + (runtimeBytes / 1024 / 1024) + " MB（>" + (RuntimeMinBytes / 1024 / 1024) + " MB，没装 .NET 的机器也能跑）");

            // 10) 哈希清单 + zip
            foreach (var f in Directory.GetFiles(packDir, "*", SearchOption.AllDirectories).OrderBy(x => x))
            {
                result.Files.Add(new FileRecord
                {
                    RelativePath = Path.GetRelativePath(packDir, f).Replace('\\', '/'),
                    Size = new FileInfo(f).Length,
                    Sha256 = Sha256Of(f),
                });
            }
            Log("包内文件 " + result.Files.Count + " 个");

            var zipPath = Path.Combine(m.OutputDir, packName + ".zip");
            try
            {
                if (File.Exists(zipPath)) File.Delete(zipPath);
            }
            catch (Exception ex)
            {
                result.Errors.Add("旧 zip 删不掉（被别的程序占用：资源管理器预览 / 杀软扫描 / 上一轮还没退出）："
                    + Path.GetFileName(zipPath) + " —— " + ex.Message + "。关掉占用后重试，或先把旧 zip 改名。");
                Log("✘ " + result.Errors[^1]);
                result.Ok = false;
                result.PackDir = packDir;
                return result;
            }
            ZipFile.CreateFromDirectory(packDir, zipPath, CompressionLevel.Optimal, false);
            result.ZipPath = zipPath;
            var zipSize = new FileInfo(zipPath).Length;
            result.Check(zipSize > 5L * 1024 * 1024, "zip 已生成：" + Path.GetFileName(zipPath) + "（" + (zipSize / 1024 / 1024) + " MB）");
            Log("zip：" + GenForm.RelToBase(zipPath) + "（" + (zipSize / 1024 / 1024) + " MB）");
            Log("包目录：" + packDir);

            result.PackDir = packDir;
            result.Ok = result.Errors.Count == 0;
            Log(result.Ok ? "=== 自检全部通过 ===" : "=== 自检有 " + result.Errors.Count + " 项没通过 ===");
        }
        catch (Exception ex)
        {
            result.Errors.Add("打包异常：" + ex.Message);
            result.Ok = false;
            Log("✘ 打包异常：" + ex);
        }
        return result;
    }
}
