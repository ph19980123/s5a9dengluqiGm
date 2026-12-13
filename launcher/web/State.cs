// S5A9Launcher.Web —— 本地状态 / 路径 / 日志
// 状态文件沿用原登录器"就近存 exe 目录"的习惯（s5a9-launcher-ui.json），
// 这里用独立文件名 s5a9-launcher-web.json，避免两个登录器互相覆盖对方的状态。

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using S5A9Launcher.Core;

namespace S5A9Launcher.Web;

internal static class AppPaths
{
    private static string? _workDir;

    public static string BaseDir => AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);

    /// <summary>
    /// 可写数据目录（状态 / 日志 / ui.json / WebView2 用户数据）。顺序：
    ///   1) 环境变量 S5A9_DATA_DIR（排障与自动化用）
    ///   2) %LOCALAPPDATA%\S5A9（v1.17 起的正式位置：客户端目录只读、exe 目录也可能只读，配置一律搬这里）
    ///   3) exe 目录下的 data\（%LOCALAPPDATA% 不可写的极端环境）
    /// 每个候选都做一次真实写盘探测，不可写就换下一个 —— 不会因为目录不可写把界面搞崩。
    /// </summary>
    public static string WorkDir => _workDir ??= ResolveWorkDir();

    /// <summary>%LOCALAPPDATA%\S5A9（拿不到就是 null）。</summary>
    public static string? LocalDataDir
    {
        get
        {
            try
            {
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return string.IsNullOrWhiteSpace(local) ? null : Path.Combine(local, "S5A9");
            }
            catch { return null; }
        }
    }

    private static string ResolveWorkDir()
    {
        var candidates = new List<string>();
        var env = Environment.GetEnvironmentVariable("S5A9_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(env)) candidates.Add(env.Trim());
        if (LocalDataDir is { } local) candidates.Add(local);
        candidates.Add(Path.Combine(BaseDir, "data"));

        foreach (var dir in candidates)
        {
            try
            {
                Directory.CreateDirectory(dir);
                var probe = Path.Combine(dir, ".wtest");
                File.WriteAllText(probe, "1", new UTF8Encoding(false));
                File.Delete(probe);
                return dir;
            }
            catch
            {
                // 换下一个候选
            }
        }

        // 全都不行：退回 exe 目录，日志/状态写失败也只是丢日志，不影响登录
        return BaseDir;
    }

    public static string LocalDir => WorkDir;

    /// <summary>状态文件：v1.17 起统一放工作目录（%LOCALAPPDATA%\S5A9），老版本 exe 同级的那份首次启动时迁移过来。</summary>
    public static string StateFile
    {
        get
        {
            var path = Path.Combine(WorkDir, "s5a9-launcher-web.json");
            MigrateBeside("s5a9-launcher-web.json", path);
            return path;
        }
    }

    /// <summary>壁纸选择 ui.json（键与原生登录器一致：wallpaperOn / wallpaperName），同样落在工作目录。</summary>
    public static string UiJson
    {
        get
        {
            var path = Path.Combine(WorkDir, "ui.json");
            MigrateBeside("ui.json", path);
            return path;
        }
    }

    /// <summary>把老版本写在 exe 同级的配置文件搬一次（目标已存在就不动），迁移失败只是丢一次偏好，不影响启动。</summary>
    private static void MigrateBeside(string name, string target)
    {
        try
        {
            var beside = Path.Combine(BaseDir, name);
            if (!File.Exists(beside) || File.Exists(target)) return;
            if (string.Equals(Path.GetFullPath(beside), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) return;
            File.Copy(beside, target, overwrite: false);
        }
        catch { /* 迁移失败忽略 */ }
    }

    public static string LogFile => Path.Combine(WorkDir, "launcher.log");

    /// <summary>
    /// WebView2 用户数据目录。传 useSeparate=true 时用独立目录：
    /// WebView2 的"同一用户数据目录共用一个浏览器进程"特性会让后启动实例的
    /// AdditionalBrowserArguments（例如 --remote-debugging-port）被忽略，
    /// 所以自动化调试必须换一个干净目录，才能真的开出调试端口。
    /// </summary>
    public static string WebViewDataDir(bool useSeparate = false)
    {
        var dir = Path.Combine(WorkDir, useSeparate ? "WebView2-cdp" : "WebView2");
        try { Directory.CreateDirectory(dir); } catch { /* 交给 WebView2 自己报错 */ }
        return dir;
    }

    public static string UiDir => Path.Combine(BaseDir, "ui");
}

internal static class Log
{
    private static readonly object Gate = new();

    public static void Write(string line)
    {
        var text = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + line;
        lock (Gate)
        {
            try
            {
                File.AppendAllText(AppPaths.LogFile, text + Environment.NewLine, new UTF8Encoding(false));
            }
            catch
            {
                // 日志写不进去不影响业务
            }
        }
    }

    public static void Error(string context, Exception ex) =>
        Write(context + " 异常：" + ex.GetType().Name + ": " + ex.Message);
}

/// <summary>
/// 壁纸偏好（v1.14）。键名与原生登录器 ui.json 完全一致：wallpaperOn / wallpaperName，
/// 所以两个壳可以共用同一份配置；Web 壳这边落在 exe 目录的 ui.json（不可写时退到工作目录）。
/// 优先级：ui.json（用户选过的）> ui\brand.json 的 wallpaper（生成器打的品牌图）> 内置第一张。
/// </summary>
internal static class WallpaperStore
{
    public const string BrandFile = "brand.png";
    public const string ManifestName = "wallpaper.json";

    /// <summary>一张壁纸的元数据。File/Src 相对 ui\img\，Name 是纯文件名（ui.json 里存的就是它）。</summary>
    internal sealed record Item(string File, string BrandTitle, string Tag, string Mode, string Safe, bool Focus, string Thumb)
    {
        public string Name
        {
            get
            {
                var i = File.LastIndexOf('/');
                return i >= 0 ? File[(i + 1)..] : File;
            }
        }

        public string Src => "img/" + File;

        public string ThumbSrc => Thumb.Length > 0 ? "img/" + Thumb : Src;
    }

    /// <summary>ui.json：v1.17 起落在 %LOCALAPPDATA%\S5A9\（客户端目录只读也得能存偏好）。</summary>
    public static string ConfigPath => AppPaths.UiJson;

    private static string ManifestPath => Path.Combine(AppPaths.UiDir, "img", "wallpaper", ManifestName);

    /// <summary>清单文件存在吗（删掉它就回退到双主题底图，界面不许白屏）。</summary>
    public static bool ManifestExists => File.Exists(ManifestPath);

    /// <summary>
    /// 可用壁纸：<c>img\wallpaper\wallpaper.json</c> 清单驱动（品牌图 brand.png 永远排第一），
    /// 清单缺失时只认 brand.png（生成器包），再没有就空列表（前端回退 bg-dark）。
    /// </summary>
    public static List<Item> Available()
    {
        var list = new List<Item>();
        var dir = Path.Combine(AppPaths.UiDir, "img", "wallpaper");

        // 1) 品牌图（生成器打的包，第一张）
        if (File.Exists(Path.Combine(dir, BrandFile)))
            list.Add(new Item("wallpaper/" + BrandFile, "自定义背景", "品牌", "cover", "right", false, ""));

        // 2) 清单
        if (File.Exists(ManifestPath))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(ManifestPath, Encoding.UTF8)) is JsonObject root &&
                    root["items"] is JsonArray arr)
                {
                    foreach (var node in arr)
                    {
                        if (node is not JsonObject it) continue;
                        var file = NormPath(it["file"]?.ToString());
                        if (file.Length == 0) continue;
                        if (!File.Exists(Path.Combine(AppPaths.UiDir, "img", file.Replace('/', Path.DirectorySeparatorChar)))) continue;
                        if (string.Equals(file, "wallpaper/" + BrandFile, StringComparison.OrdinalIgnoreCase)) continue;
                        var title = (it["title"]?.ToString() ?? "").Trim();
                        if (title.Length == 0) title = file[(file.LastIndexOf('/') + 1)..];
                        list.Add(new Item(
                            file,
                            title,
                            (it["tag"]?.ToString() ?? "").Trim(),
                            string.Equals(it["mode"]?.ToString(), "contain", StringComparison.OrdinalIgnoreCase) ? "contain" : "cover",
                            NormSafe(it["safe"]?.ToString()),
                            it["focus"] is JsonValue fv && fv.TryGetValue<bool>(out var fb) && fb,
                            NormPath(it["thumb"]?.ToString())));
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error("读 wallpaper.json 清单", ex);
            }
        }
        return list;
    }

    /// <summary>ui.json 里写的名字（纯文件名或相对路径都行）是否落到某张可用壁纸。</summary>
    public static bool Exists(string? file) => Find(Available(), file) is not null;

    /// <summary>归一成"相对 ui\img\ 的路径"，用于清单比对。</summary>
    public static string Normalize(string? name)
    {
        var n = NormPath(name);
        if (n.Length == 0) return "";
        return n.Contains('/') ? n : "wallpaper/" + n;
    }

    /// <summary>纯文件名（ui.json 落盘用，与原登录器键值一致）。</summary>
    public static string BaseName(string? file)
    {
        var n = NormPath(file);
        var i = n.LastIndexOf('/');
        return i >= 0 ? n[(i + 1)..] : n;
    }

    public static JsonArray ToJson(List<Item> items)
    {
        var arr = new JsonArray();
        foreach (var it in items)
        {
            arr.Add(new JsonObject
            {
                ["file"] = it.File,
                ["name"] = it.Name,
                ["src"] = it.Src,
                ["thumb"] = it.ThumbSrc,
                ["title"] = it.BrandTitle,
                ["tag"] = it.Tag,
                ["mode"] = it.Mode,
                ["safe"] = it.Safe,
                ["focus"] = it.Focus,
            });
        }
        return arr;
    }

    public static (bool On, string Name) Read(JsonNode? brand)
    {
        var items = Available();
        var first = items.Count > 0 ? items[0] : null;

        // 1) ui.json（用户上次的选择，键与原生登录器一致）
        try
        {
            var path = ConfigPath;
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is JsonObject r)
            {
                var on = bool.TryParse(r["wallpaperOn"]?.ToString(), out var b) ? b : items.Count > 0;
                var picked = Find(items, r["wallpaperName"]?.ToString());
                if (picked is null && !string.IsNullOrWhiteSpace(r["wallpaperName"]?.ToString()) && items.Count > 0)
                    picked = null; // 记的名字已不在清单里 → 走默认（下面统一处理）
                if (picked is not null || !on)
                {
                    var name = on && picked is not null ? picked.Name : "";
                    Log.Write("[壁纸] 读 ui.json：" + path + " → on=" + on + " name=" + (name.Length > 0 ? name : "<关>"));
                    return (on, name);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("读取 ui.json 壁纸设置", ex);
        }

        // 2) brand.json 的品牌图（生成器打出来的包，首屏就用它）
        var picked2 = Find(items, brand?["wallpaper"]?.ToString());
        if (picked2 is not null) return (true, picked2.Name);

        // 3) 默认：开，用第一张（有品牌图时它就是 brand.png）
        Log.Write("[壁纸] 未找到 ui.json 偏好（或不可用），默认：" + (first is not null ? first.Name : "<无壁纸>"));
        return (first is not null, first?.Name ?? "");
    }

    /// <summary>合并式写 ui.json：只改两个壁纸键，别把原生登录器的其它字段（账号/主题/令牌）冲掉。</summary>
    public static void Write(bool on, string name)
    {
        try
        {
            var path = ConfigPath;
            JsonObject root;
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is JsonObject old) root = old;
            else root = new JsonObject();
            root["wallpaperOn"] = on;
            root["wallpaperName"] = on ? BaseName(name) : "";
            var opts = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            AtomicFile.WriteAllText(path, root.ToJsonString(opts));
            Log.Write("[壁纸] 已写入 " + path + "：on=" + on + " name=" + (on ? BaseName(name) : "<关>"));
        }
        catch (Exception ex)
        {
            Log.Error("写 ui.json 壁纸设置", ex);
        }
    }

    private static Item? Find(List<Item> items, string? file)
    {
        var rel = Normalize(file);
        if (rel.Length == 0) return null;
        var name = BaseName(rel);
        foreach (var it in items)
        {
            if (string.Equals(it.File, rel, StringComparison.OrdinalIgnoreCase)) return it;
        }
        foreach (var it in items)
        {
            if (string.Equals(it.Name, name, StringComparison.OrdinalIgnoreCase)) return it;
        }
        return null;
    }

    private static string NormPath(string? p)
    {
        var n = (p ?? "").Trim().Replace('\\', '/');
        while (n.StartsWith("./", StringComparison.Ordinal)) n = n[2..];
        if (n.StartsWith("img/", StringComparison.OrdinalIgnoreCase)) n = n[4..];
        return n.TrimStart('/');
    }

    private static string NormSafe(string? s)
    {
        var v = (s ?? "").Trim().ToLowerInvariant();
        return v == "left" || v == "none" ? v : "right";
    }
}

/// <summary>界面侧持久状态（等价于原登录器 UiState，字段对齐，主题/记住项同名）。</summary>
internal sealed class WebUiState
{
    public string Host = CoreHostInfo.DefaultHost;
    public int ChannelPort = CoreHostInfo.DefaultChannelPort;
    public int GamePort = CoreHostInfo.DefaultGamePort;
    public int GmPort = CoreHostInfo.DefaultGmPort;
    public int WebPort = CoreHostInfo.DefaultWebPort;
    public string ClientDir = CoreHostInfo.DefaultClientDir;
    public string RegisterToken = CoreHostInfo.DefaultRegisterToken;
    public string Theme = "dark";
    public bool FooterOn = true;
    public string Account = "";
    public string Password = "";
    public bool RememberAccount = true;
    public bool RememberPassword = false;
    public bool WallpaperOn = true;
    public string WallpaperName = "";

    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>brand.json 里的默认值（生成器写进包里的那一份）覆盖内置默认值。</summary>
    public void ApplyBrandDefaults(JsonNode? brand)
    {
        if (brand is not JsonObject b) return;
        static string? Str(JsonObject o, string k) => o[k]?.ToString();
        static int Int(JsonObject o, string k, int fallback) =>
            int.TryParse(o[k]?.ToString(), out var v) && v > 0 && v <= 65535 ? v : fallback;

        if (Str(b, "host") is { Length: > 0 } h) Host = h;
        ChannelPort = Int(b, "channelPort", ChannelPort);
        GamePort = Int(b, "gamePort", GamePort);
        GmPort = Int(b, "gmPort", GmPort);
        WebPort = Int(b, "webPort", WebPort);
        if (Str(b, "clientDir") is { Length: > 0 } c) ClientDir = c;
        if (Str(b, "registerToken") is { Length: > 0 } t) RegisterToken = t;
        if (Str(b, "theme") is { Length: > 0 } th) Theme = th == "light" ? "light" : "dark";
        if (b["footerOn"] is JsonValue fv && bool.TryParse(fv.ToString(), out var f)) FooterOn = f;
    }

    public static WebUiState Load(JsonNode? brand)
    {
        var st = new WebUiState();
        st.ApplyBrandDefaults(brand);
        try
        {
            var path = AppPaths.StateFile;
            // 注意：没有状态文件时不能提前 return —— 壁纸偏好放在 ui.json，要接着往下读
            if (!File.Exists(path)) path = "";
            if (path.Length > 0 && JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is JsonObject r)
            {

            static string? S(JsonObject o, string k) => o[k]?.ToString();
            static int I(JsonObject o, string k, int fb) =>
                int.TryParse(o[k]?.ToString(), out var v) && v > 0 && v <= 65535 ? v : fb;
            static bool B(JsonObject o, string k, bool fb) =>
                bool.TryParse(o[k]?.ToString(), out var v) ? v : fb;

            if (S(r, "host") is { Length: > 0 } h) st.Host = h;
            st.ChannelPort = I(r, "channelPort", st.ChannelPort);
            st.GamePort = I(r, "gamePort", st.GamePort);
            st.GmPort = I(r, "gmPort", st.GmPort);
            st.WebPort = I(r, "webPort", st.WebPort);
            if (S(r, "clientDir") is { Length: > 0 } c) st.ClientDir = c;
            if (S(r, "registerToken") is { Length: > 0 } t) st.RegisterToken = t;
            st.Theme = S(r, "theme") == "light" ? "light" : "dark";
            st.FooterOn = B(r, "footerOn", st.FooterOn);
            st.Account = S(r, "account") ?? "";
            st.RememberAccount = B(r, "rememberAccount", st.RememberAccount);
            st.RememberPassword = B(r, "rememberPassword", st.RememberPassword);
            // 与原登录器一致：只有勾了「记住密码」才落盘密码；没勾就整个文件不含 password 键
            st.Password = st.RememberPassword ? (S(r, "password") ?? "") : "";
            }
        }
        catch (Exception ex)
        {
            Log.Error("读取状态文件", ex);
        }

        // 壁纸偏好单独放在 ui.json（与原生登录器同键名，可共用）；ui.json 没有才看 brand.json
        var (wallOn, wallName) = WallpaperStore.Read(brand);
        st.WallpaperOn = wallOn;
        st.WallpaperName = wallName;
        return st;
    }

    public void Save()
    {
        try
        {
            var root = new JsonObject
            {
                ["host"] = Host,
                ["channelPort"] = ChannelPort,
                ["gamePort"] = GamePort,
                ["gmPort"] = GmPort,
                ["webPort"] = WebPort,
                ["clientDir"] = ClientDir,
                ["registerToken"] = RegisterToken,
                ["theme"] = Theme,
                ["footerOn"] = FooterOn,
                ["account"] = RememberAccount ? Account : "",
                ["rememberAccount"] = RememberAccount,
                ["rememberPassword"] = RememberPassword,
            };
            if (RememberPassword) root["password"] = Password;
            AtomicFile.WriteAllText(AppPaths.StateFile, root.ToJsonString(Pretty));
        }
        catch (Exception ex)
        {
            Log.Error("写状态文件", ex);
        }
    }
}
