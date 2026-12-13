// S5A9Gen 品牌实时预览 —— 和产物用完全同一套 ui\（index.html / app.js / app.css）在 WebView2 里渲染：
//   · app.local 虚拟主机映射到临时目录，临时 brand.json 注入品牌字段（与打包写出的 brand.json 同源）
//   · 外网请求一律 403（预览禁 CDN）；DevTools/右键菜单关闭
//   · 左栏任一字段改动 → 150ms 防抖 → ExecuteScript 调页面自己的 renderBrand/applyState/switchMode，
//     不重载文档所以不闪；「刷新预览」才走真实 Reload（重新 fetch brand.json）
// 生成流程（PackageBuilder / GenerateAsync）不依赖本文件：没有 WebView2 运行时只影响右侧预览区。

using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace S5A9Gen;

internal sealed partial class GenForm
{
    private const string PreviewHostName = "app.local";
    private const string PreviewNoRuntime = "未安装 WebView2 运行时，预览不可用；生成功能不受影响";

    private static readonly Size PreviewDesignSize = new(1280, 800);
    private static readonly JsonSerializerOptions PreviewJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private static readonly JsonSerializerOptions PreviewJsonCompact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private WebView2? _preview;
    private Panel _previewHost = null!;
    private Label _lblPreview = null!;
    private Button _btnPreviewLogin = null!, _btnPreviewRegister = null!;
    private Button _btnPreviewDark = null!, _btnPreviewLight = null!;
    private readonly System.Windows.Forms.Timer _previewDebounce = new() { Interval = 150 };
    private string? _previewRoot;
    /// <summary>预览加载的真实 ui 目录（资源文件\ui）：直接做虚拟主机映射，不复制到缓存目录。</summary>
    private string? _previewUiDir;
    /// <summary>内存覆盖表：brand.json 与自定义图（背景大图 / Logo）不落盘，请求到了直接回内存字节。</summary>
    private readonly Dictionary<string, PreviewOverlayFile> _previewOverlay = new(StringComparer.OrdinalIgnoreCase);
    private string? _stubScriptId;
    private string _previewMode = "login";
    private bool _previewReady, _previewBuilding, _previewDisposed;
    private bool _suppressPreview;
    private bool _previewIntercepted;

    /// <summary>现场诊断：设了 S5A9GEN_PREVIEW_LOG=文件路径 才写，正常使用零开销、不落盘。</summary>
    private static readonly string PreviewDebugLog = Environment.GetEnvironmentVariable("S5A9GEN_PREVIEW_LOG") ?? "";

    private static void Dbg(string message)
    {
        if (PreviewDebugLog.Length == 0) return;
        try
        {
            File.AppendAllText(PreviewDebugLog,
                DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + message + Environment.NewLine,
                new UTF8Encoding(false));
        }
        catch (Exception)
        {
            // 诊断日志写不进去不影响预览
        }
    }

    public static bool PreviewRuntimeAvailable
    {
        get
        {
            try
            {
                return !string.IsNullOrWhiteSpace(CoreWebView2Environment.GetAvailableBrowserVersionString());
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    // ------------------------------------------------------------------ 右栏（预览 + 日志）

    private Control BuildRightPane()
    {
        var right = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(0, 12, 18, 12),
            BackColor = Color.FromArgb(23, 22, 27),
        };

        _previewHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(12, 12, 15),
            BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(0),
        };

        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.FromArgb(23, 22, 27),
            Padding = new Padding(0, 4, 0, 4),
            Margin = new Padding(0),
        };
        var head = new Label
        {
            Text = "品牌实时预览",
            AutoSize = true,
            ForeColor = Color.FromArgb(240, 206, 138),
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold),
            Margin = new Padding(0, 10, 12, 0),
        };
        _btnPreviewLogin = SmallBtn("登录页", async (_, _) => await SetPreviewMode("login"));
        _btnPreviewRegister = SmallBtn("注册页", async (_, _) => await SetPreviewMode("register"));
        _btnPreviewDark = SmallBtn("深色", async (_, _) => await SetPreviewTheme("dark"));
        _btnPreviewLight = SmallBtn("浅色", async (_, _) => await SetPreviewTheme("light"));
        var btnRefresh = SmallBtn("刷新预览", async (_, _) => await ReloadPreviewAsync(), 88);
        _lblPreview = new Label
        {
            Text = "预览尚未启动…",
            AutoSize = true,
            ForeColor = Color.FromArgb(176, 172, 164),
            Margin = new Padding(14, 10, 0, 0),
        };
        bar.Controls.AddRange(new Control[]
        {
            head, _btnPreviewLogin, _btnPreviewRegister, _btnPreviewDark, _btnPreviewLight, btnRefresh, _lblPreview,
        });

        var logPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0), BackColor = Color.FromArgb(23, 22, 27) };
        var logHead = new Label
        {
            Dock = DockStyle.Top,
            Text = "生成日志",
            Height = 20,
            ForeColor = Color.FromArgb(198, 194, 186),
        };
        _logBox = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(14, 14, 17),
            ForeColor = Color.FromArgb(176, 220, 180),
            Font = new Font("Consolas", 9F),
            BorderStyle = BorderStyle.FixedSingle,
        };
        logPanel.Controls.Add(_logBox);
        logPanel.Controls.Add(logHead);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Color.FromArgb(23, 22, 27),
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 206));
        layout.Controls.Add(bar, 0, 0);
        layout.Controls.Add(_previewHost, 0, 1);
        layout.Controls.Add(logPanel, 0, 2);

        right.Controls.Add(layout);
        UpdatePreviewButtons();
        return right;
    }

    private static Button SmallBtn(string text, EventHandler onClick, int width = 68)
    {
        var b = new Button
        {
            Text = text,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(48, 46, 55),
            ForeColor = Color.FromArgb(236, 232, 224),
            Height = 26,
            Width = width,
            Margin = new Padding(0, 6, 6, 0),
            Cursor = Cursors.Hand,
        };
        b.Click += onClick;
        return b;
    }

    private void UpdatePreviewButtons()
    {
        if (_btnPreviewLogin is null) return;
        var on = Color.FromArgb(226, 186, 108);
        var onText = Color.FromArgb(30, 26, 18);
        var off = Color.FromArgb(48, 46, 55);
        var offText = Color.FromArgb(236, 232, 224);
        void Paint(Button b, bool active)
        {
            b.BackColor = active ? on : off;
            b.ForeColor = active ? onText : offText;
        }
        Paint(_btnPreviewLogin, _previewMode == "login");
        Paint(_btnPreviewRegister, _previewMode == "register");
        var light = _cbTheme is not null && _cbTheme.SelectedIndex == 1;
        Paint(_btnPreviewDark, !light);
        Paint(_btnPreviewLight, light);
    }

    /// <summary>把左侧所有会影响产物的控件挂上「改了就刷预览」。</summary>
    private void BindPreviewInputs()
    {
        var boxes = new[]
        {
            _txtTitle, _txtCapsule, _txtLogoText, _txtLogoSub, _txtLogoImage, _txtBackground,
            _txtCardTitle, _txtCardSubtitle, _txtCardTagline, _txtNotices,
            _txtHost, _txtChannel, _txtGame, _txtGm, _txtWeb,
            _txtClientDir, _txtFooter, _txtVersion, _txtCopyright, _txtToken,
        };
        foreach (var box in boxes) box.TextChanged += (_, _) => QueuePreview();
        _cbTheme.SelectedIndexChanged += (_, _) =>
        {
            UpdatePreviewButtons();
            QueuePreview();
        };
        _chkFooter.CheckedChanged += (_, _) => QueuePreview();
        _previewDebounce.Tick += async (_, _) =>
        {
            _previewDebounce.Stop();
            await RefreshPreviewAsync();
        };
    }

    /// <summary>150ms 防抖：连续敲键盘只在停手后刷新一次，避免每字符重排。</summary>
    private void QueuePreview()
    {
        if (_suppressPreview || _previewDisposed) return;
        if (!_previewReady) return; // 首帧 / 缺运行时由 InitPreviewAsync 处理
        _previewDebounce.Stop();
        _previewDebounce.Start();
    }

    // ------------------------------------------------------------------ 初始化

    private async Task InitPreviewAsync()
    {
        if (_previewBuilding || _previewDisposed || _previewReady) return;
        _previewBuilding = true;
        try
        {
            var uiDir = PackageBuilder.ResolvePreviewUiDir();
            Dbg("init uiDir=" + (uiDir ?? "<null>") + " runtime=" + PreviewRuntimeAvailable
                + " user=" + SafeUser() + " base=" + AppContext.BaseDirectory);
            if (uiDir is null)
            {
                ShowPreviewNotice("找不到 " + PackageBuilder.PayloadDirName + "\\ui（预览不可用；生成时会提示同样的问题）");
                return;
            }
            if (!PreviewRuntimeAvailable)
            {
                ShowPreviewNotice(PreviewNoRuntime);
                return;
            }

            _previewUiDir = uiDir;
            _previewRoot = PreparePreviewRoot(uiDir);
            if (_previewRoot is null)
            {
                ShowPreviewNotice("预览缓存不可写（" + _previewRootError + "），预览不可用；生成功能不受影响");
                return;
            }
            WritePreviewBrandJson();

            var view = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(12, 12, 15) };
            _previewHost.Controls.Add(view);
            view.BringToFront();

            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(_previewRoot, "wv2"));
            await view.EnsureCoreWebView2Async(env);
            if (_previewDisposed)
            {
                try { view.Dispose(); } catch { /* 已释放 */ }
                return;
            }

            var core = view.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsPinchZoomEnabled = false;
            core.SetVirtualHostNameToFolderMapping(PreviewHostName, _previewUiDir!, CoreWebView2HostResourceAccessKind.Allow);
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnPreviewResourceRequested;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.NavigationStarting += (_, e) =>
            {
                if (!e.Uri.StartsWith("https://" + PreviewHostName + "/", StringComparison.OrdinalIgnoreCase)) e.Cancel = true;
            };
            core.NavigationCompleted += async (_, e) =>
            {
                Dbg("nav done success=" + e.IsSuccess + " status=" + e.WebErrorStatus);
                if (e.IsSuccess)
                {
                    await RefreshPreviewAsync();
                    await ProbePreviewAsync();
                    if (!_selfTestDone && Environment.GetEnvironmentVariable("S5A9GEN_PREVIEW_SELFTEST") is { Length: > 0 })
                    {
                        _selfTestDone = true;
                        await RunPreviewSelfTestAsync();
                    }
                    var preset = Environment.GetEnvironmentVariable("S5A9GEN_PREVIEW_PRESET") ?? "";
                    if (preset.Length > 0) await ApplyPreviewPresetAsync(preset);
                }
            };
            _stubScriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(BuildPreviewStubScript());
            Dbg("stub injected id=" + (_stubScriptId ?? "<null>"));

            _preview = view;
            _previewReady = true;
            view.SizeChanged += (_, _) => ApplyPreviewZoom();
            core.Navigate("https://" + PreviewHostName + "/index.html");
            Dbg("navigate https://" + PreviewHostName + "/index.html root=" + _previewRoot);
            ApplyPreviewZoom();
            _lblPreview.ForeColor = Color.FromArgb(176, 172, 164);
            _lblPreview.Text = "预览源：" + PackageBuilder.PayloadDirName + "\\ui（与产物同一套）";
        }
        catch (Exception ex)
        {
            Dbg("init failed: " + ex);
            ShowPreviewNotice("预览初始化失败：" + ex.Message + "（生成功能不受影响）");
        }
        finally
        {
            _previewBuilding = false;
        }
    }

    /// <summary>预览区不可用时给出明确提示（生成照旧，不改任何生成路径）。</summary>
    private void ShowPreviewNotice(string text)
    {
        _previewReady = false;
        _lblPreview.Text = text;
        _lblPreview.ForeColor = Color.FromArgb(240, 170, 120);
        var notice = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            Text = text,
            ForeColor = Color.FromArgb(226, 214, 196),
            Font = new Font("Microsoft YaHei UI", 10F),
            Padding = new Padding(28),
        };
        _previewHost.Controls.Add(notice);
        notice.BringToFront();
    }

    /// <summary>预览请求：品牌覆盖文件（brand.json / 自定义图）直接回内存字节；
    /// app.local 之外的任何请求一律 403（预览绝不联网）。</summary>
    private void OnPreviewResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var uri = e.Request.Uri ?? "";
        var prefix = "https://" + PreviewHostName + "/";
        if (uri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var rel = uri.Substring(prefix.Length);
            var cut = rel.IndexOfAny(new[] { '?', '#' });
            if (cut >= 0) rel = rel.Substring(0, cut);
            try { rel = Uri.UnescapeDataString(rel); } catch (Exception) { }
            if (_previewOverlay.TryGetValue(rel, out var ov))
            {
                try
                {
                    e.Response = _preview!.CoreWebView2.Environment.CreateWebResourceResponse(
                        new MemoryStream(ov.Bytes), 200, "OK",
                        "Content-Type: " + ov.ContentType + "\r\nCache-Control: no-store");
                }
                catch (Exception)
                {
                    // 回不了内存响应就让请求落到虚拟主机（预览仍能跑，只是这张图缺失）
                }
            }
            return;
        }
        if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            e.Response = _preview!.CoreWebView2.Environment.CreateWebResourceResponse(
                new MemoryStream(Array.Empty<byte>()), 403, "Blocked", "Content-Type: text/plain");
            if (!_previewIntercepted)
            {
                _previewIntercepted = true;
                Log("预览已拦截外网请求（预览禁 CDN）：" + uri);
            }
        }
        catch (Exception)
        {
            // 拦不住也不影响已渲染的页面
        }
    }

    private void ApplyPreviewZoom()
    {
        if (_preview is null || !_previewReady) return;
        var w = _previewHost.ClientSize.Width - 4;
        var h = _previewHost.ClientSize.Height - 4;
        if (w <= 40 || h <= 40) return;
        var zoom = Math.Min(w / (double)PreviewDesignSize.Width, h / (double)PreviewDesignSize.Height);
        zoom = Math.Max(0.30, Math.Min(1.0, zoom));
        try { _preview.ZoomFactor = zoom; } catch { /* 缩放失败不影响渲染 */ }
        _lblPreview.Text = "预览源：" + PackageBuilder.PayloadDirName + "\\ui（与产物同一套） · 缩放 " + Math.Round(zoom * 100).ToString("0", CultureInfo.InvariantCulture) + "% · 版本 " + _m.Version;
    }

    // ------------------------------------------------------------------ 刷新

    /// <summary>生成这次预览用的 brand 对象，并把 brand.json / 自定义图放进内存覆盖表
    /// （既不写进 资源文件\ui，也不把 ui 复制到缓存目录）。</summary>
    private JsonObject WritePreviewBrandJson()
    {
        UiToModel();
        _previewOverlay.Clear();
        var bgRel = "img/bg-dark.png";
        var wallpaperRel = "";
        if (!string.IsNullOrWhiteSpace(_m.BackgroundImage) && File.Exists(_m.BackgroundImage))
        {
            try
            {
                _previewOverlay["img/wallpaper/brand.png"] = new PreviewOverlayFile(BuildBrandPngBytes(_m.BackgroundImage), "image/png");
                wallpaperRel = "img/wallpaper/brand.png";
            }
            catch (Exception)
            {
                // 图读不了就继续用内置背景
            }
        }

        var logoRel = "";
        if (!string.IsNullOrWhiteSpace(_m.LogoImage) && File.Exists(_m.LogoImage))
        {
            var ext = Path.GetExtension(_m.LogoImage).ToLowerInvariant();
            if (ext is not (".png" or ".jpg" or ".jpeg" or ".webp")) ext = ".png";
            var name = "logo-custom" + ext;
            try
            {
                var mime = ext switch
                {
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".webp" => "image/webp",
                    _ => "image/png",
                };
                _previewOverlay["img/" + name] = new PreviewOverlayFile(File.ReadAllBytes(_m.LogoImage), mime);
                logoRel = "img/" + name;
            }
            catch (Exception)
            {
                // 同上
            }
        }

        var brand = _m.ToBrandJson(_m.ParseNotices(out _), bgRel, logoRel, wallpaperRel);
        _previewOverlay["brand.json"] = new PreviewOverlayFile(
            new UTF8Encoding(false).GetBytes(brand.ToJsonString(PreviewJson)), "application/json; charset=utf-8");
        return brand;
    }

    private JsonObject BuildPreviewState()
    {
        var (wallOn, wallName, wallList) = PreviewWallpaper();
        var state = new JsonObject
        {
            ["account"] = "",
            ["password"] = "",
            ["rememberAccount"] = false,
            ["rememberPassword"] = false,
            ["theme"] = _m.Theme == "light" ? "light" : "dark",
            ["host"] = _m.Host,
            ["channelPort"] = _m.ChannelPort,
            ["gamePort"] = _m.GamePort,
            ["gmPort"] = _m.GmPort,
            ["webPort"] = _m.WebPort,
            ["clientDir"] = _m.ClientDir,
            ["registerToken"] = _m.RegisterToken,
            ["footerOn"] = _m.FooterOn,
            ["clientOk"] = true,
            ["gameRunning"] = false,
            ["serverOk"] = true,
            ["wallpaperOn"] = wallOn,
            ["wallpaperName"] = wallName,
            ["wallpapers"] = wallList,
        };
        return state;
    }

    /// <summary>预览用的壁纸清单：读临时预览目录里的 wallpaper.json（v1.17 清单驱动），brand.png 排最前。</summary>
    private (bool On, string Name, JsonArray List) PreviewWallpaper()
    {
        var list = new JsonArray();
        var files = new List<string>();
        var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var dir = _previewUiDir is null ? null : Path.Combine(_previewUiDir, "img", "wallpaper");
        if (dir is not null && Directory.Exists(dir))
        {
            var manifest = Path.Combine(dir, "wallpaper.json");
            if (File.Exists(manifest))
            {
                try
                {
                    var items = JsonNode.Parse(File.ReadAllText(manifest))?["items"]?.AsArray();
                    if (items is not null)
                    {
                        foreach (var it in items)
                        {
                            var rel = it?["file"]?.ToString();
                            if (string.IsNullOrWhiteSpace(rel)) continue;
                            var itemName = Path.GetFileName(rel.Replace('\\', '/'));
                            if (labels.ContainsKey(itemName)) continue;
                            labels[itemName] = it?["title"]?.ToString() ?? Path.GetFileNameWithoutExtension(itemName);
                            files.Add(itemName);
                        }
                    }
                }
                catch { /* 清单坏了就当没有，下面按目录兜底 */ }
            }
            if (files.Count == 0)
            {
                foreach (var f in Directory.GetFiles(dir, "*.jpg").Concat(Directory.GetFiles(dir, "*.png")).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    var n = Path.GetFileName(f);
                    if (n.Equals("brand.png", StringComparison.OrdinalIgnoreCase)) continue;
                    if (labels.ContainsKey(n) || n.StartsWith("thumb")) continue;
                    files.Add(n);
                }
            }
            // 品牌壁纸排最前（填了背景图时预览与产物首屏一致）
            if (File.Exists(Path.Combine(dir, "brand.png")))
            {
                files.RemoveAll(n => n.Equals("brand.png", StringComparison.OrdinalIgnoreCase));
                files.Insert(0, "brand.png");
                labels["brand.png"] = "自定义背景";
            }
        }
        foreach (var f in files)
        {
            list.Add(new JsonObject
            {
                ["file"] = f,
                ["label"] = labels.TryGetValue(f, out var l) ? l : Path.GetFileNameWithoutExtension(f),
            });
        }

        var wantBrand = files.Contains("brand.png");
        var name = wantBrand ? "brand.png" : (files.Count > 0 ? files[0] : "");
        return (files.Count > 0, name, list);
    }

    /// <summary>即时刷新：不重载文档，直接调 app.js 自己的渲染函数（视觉上与真实产物一致）。</summary>
    private async Task RefreshPreviewAsync()
    {
        if (!_previewReady || _preview?.CoreWebView2 is null) return;
        try
        {
            var brand = WritePreviewBrandJson();
            var brandJson = brand.ToJsonString(PreviewJsonCompact);
            var stateJson = BuildPreviewState().ToJsonString(PreviewJsonCompact);
            var js = "(function(){try{window.__s5a9PreviewUpdate(JSON.parse("
                     + JsonSerializer.Serialize(brandJson) + "),JSON.parse(" + JsonSerializer.Serialize(stateJson)
                     + ")," + JsonSerializer.Serialize(_previewMode) + ");}catch(e){console.error('preview update',e);}})();";
            await _preview.ExecuteScriptAsync(js);
            ApplyPreviewZoom(); // 顺带刷新「缩放 xx% · 版本 x.y.z」标签
        }
        catch (Exception)
        {
            // 预览刷新失败不影响生成
        }
    }

    /// <summary>预览缓存目录：**只在生成器文件夹内**（.preview-cache\pid），只放 WebView2 的用户数据；
    /// ui 本体不复制（虚拟主机直接映射 资源文件\ui，brand.json 与自定义图走内存）。
    /// v1.22.1：启动时清掉别的 pid 的历史目录，退出时删自己这个，避免留空壳。</summary>
    private static string? PreparePreviewRoot(string uiDir)
    {
        _ = uiDir;
        var pid = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        var cache = Path.Combine(AppContext.BaseDirectory, ".preview-cache");
        var root = Path.Combine(cache, pid);
        try
        {
            Directory.CreateDirectory(cache);
            var removed = 0;
            foreach (var dir in Directory.GetDirectories(cache))
            {
                if (string.Equals(Path.GetFileName(dir), pid, StringComparison.Ordinal)) continue;
                try { Directory.Delete(dir, true); removed++; }
                catch (Exception) { /* 另一个实例还在用就留着 */ }
            }
            Directory.CreateDirectory(root);
            Dbg("preview cache ok=" + root + " cleaned=" + removed);
            return root;
        }
        catch (Exception ex)
        {
            Dbg("preview cache failed=" + root + " :: " + ex.GetType().Name + " " + ex.Message);
            _previewRootError = ex.Message;
            return null;
        }
    }

    private static string SafeUser()
    {
        try { return System.Security.Principal.WindowsIdentity.GetCurrent().Name; }
        catch (Exception) { return "?"; }
    }

    private static string _previewRootError = "";

    private bool _selfTestDone;

    /// <summary>改左侧字段 → 量出右侧预览实际更新时间；再把主题/页签切一遍。只在设了 S5A9GEN_PREVIEW_SELFTEST 时跑。</summary>
    private async Task RunPreviewSelfTestAsync()
    {
        try
        {
            var stamp = DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture);
            var oldTitle = _txtTitle.Text;
            var marker = "自检" + stamp;
            var sw = Stopwatch.StartNew();
            _txtTitle.Text = marker;
            var okTitle = await WaitForDomAsync("(document.querySelector('#tb-title')||{}).textContent", marker, 2000);
            Dbg("selftest title marker=" + marker + " seen=" + okTitle + " ms=" + sw.ElapsedMilliseconds);

            var oldCard = _txtCardTitle.Text;
            var card = "卡片" + stamp;
            sw.Restart();
            _txtCardTitle.Text = card;
            var okCard = await WaitForDomAsync("(document.querySelector('#card-title')||{}).textContent", card, 2000);
            Dbg("selftest card seen=" + okCard + " ms=" + sw.ElapsedMilliseconds);

            var oldPort = _txtGm.Text;
            sw.Restart();
            _txtGm.Text = "23199";
            var okPort = await WaitForDomAsync("(document.querySelector('#srv-line')||{}).textContent", "23199", 2000);
            Dbg("selftest port seen=" + okPort + " ms=" + sw.ElapsedMilliseconds);

            var oldFooter = _txtFooter.Text;
            var footer = "底部" + stamp;
            sw.Restart();
            _txtFooter.Text = footer;
            var okFooter = await WaitForDomAsync("(document.querySelector('#lc-foot')||{}).textContent", footer, 2000);
            Dbg("selftest footer seen=" + okFooter + " ms=" + sw.ElapsedMilliseconds);

            await SetPreviewTheme("light");
            var okLight = await WaitForDomAsync("(document.getElementById('app')||{}).className", "theme-light", 2000);
            Dbg("selftest theme-light seen=" + okLight);

            var oldVer = _txtVersion.Text;
            sw.Restart();
            _txtVersion.Text = "9.9.9";
            var okVer = false;
            while (sw.ElapsedMilliseconds < 2000)
            {
                if (_lblPreview.Text.Contains("9.9.9", StringComparison.Ordinal)) { okVer = true; break; }
                await Task.Delay(20);
            }
            Dbg("selftest version-label seen=" + okVer + " ms=" + sw.ElapsedMilliseconds + " label=" + _lblPreview.Text);

            await SetPreviewMode("register");
            var okReg = await WaitForDomAsync("(document.querySelector('#in-confirm')?String(document.querySelector('#in-confirm').classList.contains('hidden')):'')", "false", 2000);
            Dbg("selftest mode-register seen=" + okReg);
            await SetPreviewMode("login");
            await SetPreviewTheme("dark");

            _txtTitle.Text = oldTitle;
            _txtCardTitle.Text = oldCard;
            _txtGm.Text = oldPort;
            _txtFooter.Text = oldFooter;
            _txtVersion.Text = oldVer;
            Dbg("selftest done restored");
        }
        catch (Exception ex)
        {
            Dbg("selftest failed: " + ex);
        }
    }

    /// <summary>截图/验收用：S5A9GEN_PREVIEW_PRESET="register" / "light" / "register:light" 直接切到指定预览状态。</summary>
    private async Task ApplyPreviewPresetAsync(string preset)
    {
        foreach (var part in preset.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Equals("register", StringComparison.OrdinalIgnoreCase)) await SetPreviewMode("register");
            else if (part.Equals("login", StringComparison.OrdinalIgnoreCase)) await SetPreviewMode("login");
            else if (part.Equals("light", StringComparison.OrdinalIgnoreCase)) await SetPreviewTheme("light");
            else if (part.Equals("dark", StringComparison.OrdinalIgnoreCase)) await SetPreviewTheme("dark");
        }
        Dbg("preset applied=" + preset);
    }

    private async Task<string> ExecutePreviewAsync(string expression)
    {
        try { return await _preview!.ExecuteScriptAsync(expression); }
        catch (Exception ex) { return "<exec failed: " + ex.Message + ">"; }
    }

    /// <summary>轮询 DOM 直到出现期望值，返回是否命中（同时给出真实延迟）。</summary>
    private async Task<bool> WaitForDomAsync(string expression, string expect, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var raw = await ExecutePreviewAsync("String(" + expression + ")");
            if (raw.Contains(expect, StringComparison.Ordinal)) return true;
            await Task.Delay(20);
        }
        return false;
    }

    /// <summary>现场自检：把预览内的实际 DOM 状态与 JS 报错回读出来（只在设了诊断日志时记录）。</summary>
    private async Task ProbePreviewAsync()
    {
        if (!_previewReady || _preview?.CoreWebView2 is null) return;
        try
        {
            const string probe = "JSON.stringify({ready:document.readyState,"
                + "stub:typeof window.__s5a9PreviewUpdate,calls:window.__s5a9PreviewCalls||0,"
                + "errs:(window.__s5a9PreviewErrors||[]).slice(0,5),"
                + "title:((document.querySelector('#tb-title')||{}).textContent||''),"
                + "card:((document.querySelector('#card-title')||{}).textContent||''),"
                + "srv:((document.querySelector('#srv-line')||{}).textContent||''),"
                + "accountInput:((document.querySelector('#in-account')||{}).placeholder||''),"
                + "confirmHidden:(document.querySelector('#in-confirm')?document.querySelector('#in-confirm').classList.contains('hidden'):null),"
                + "bodyLen:(document.body&&document.body.innerHTML.length)||0,"
                + "bg:(document.body&&getComputedStyle(document.body).backgroundColor)||''})";
            var raw = await _preview.ExecuteScriptAsync(probe);
            Dbg("probe " + raw);
        }
        catch (Exception ex)
        {
            Dbg("probe failed: " + ex.Message);
        }
    }

    private async Task SetPreviewMode(string mode)
    {
        _previewMode = mode == "register" ? "register" : "login";
        UpdatePreviewButtons();
        if (!_previewReady || _preview?.CoreWebView2 is null) return;
        try
        {
            await _preview.ExecuteScriptAsync("switchMode(" + JsonSerializer.Serialize(_previewMode) + ")");
        }
        catch (Exception)
        {
            // 页面还没就绪时忽略
        }
    }

    private async Task SetPreviewTheme(string theme)
    {
        _cbTheme.SelectedIndex = theme == "light" ? 1 : 0; // 同步左侧表单，防抖会再刷一次
        UpdatePreviewButtons();
        if (!_previewReady || _preview?.CoreWebView2 is null) return;
        try
        {
            await _preview.ExecuteScriptAsync("applyTheme(" + JsonSerializer.Serialize(theme == "light" ? "light" : "dark") + ", false)");
        }
        catch (Exception)
        {
            // 页面还没就绪时忽略
        }
    }

    /// <summary>「刷新预览」：重新注入带最新状态的宿主桩 + 真实 Reload（页面会重新 fetch brand.json）。</summary>
    private async Task ReloadPreviewAsync()
    {
        if (!_previewReady || _preview?.CoreWebView2 is null)
        {
            await InitPreviewAsync();
            return;
        }
        try
        {
            WritePreviewBrandJson();
            var core = _preview.CoreWebView2;
            if (_stubScriptId is not null)
            {
                try { core.RemoveScriptToExecuteOnDocumentCreated(_stubScriptId); } catch { /* 旧脚本可能已随文档消失 */ }
            }
            _stubScriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(BuildPreviewStubScript());
            core.Reload();
        }
        catch (Exception)
        {
            // 刷新失败保留当前画面
        }
    }

    // ------------------------------------------------------------------ 宿主桩（预览不连服务器）

    private string BuildPreviewStubScript()
    {
        UiToModel();
        var stateJson = BuildPreviewState().ToJsonString(PreviewJsonCompact);
        return PreviewStubTemplate.Replace("__STATE__", stateJson, StringComparison.Ordinal);
    }

    /// <summary>
    /// 注入到每个文档的宿主桩：把 app.js 的 `window.call` 换成预览实现（不碰 chrome.webview）。
    /// 放在 DOMContentLoaded 的首个监听里，确保早于 app.js 的 boot 生效。
    /// </summary>
    private const string PreviewStubTemplate = """
(function () {
  var S = __STATE__;
  window.__s5a9PreviewErrors = [];
  window.__s5a9PreviewCalls = 0;
  window.addEventListener('error', function (e) {
    try {
      var t = e && e.target;
      var where = (t && (t.src || t.href || t.tagName)) || '';
      window.__s5a9PreviewErrors.push('error:' + String((e && (e.message || e.type)) || '?') + '@' + where);
    } catch (_) { }
  }, true);
  window.addEventListener('unhandledrejection', function (e) {
    try { window.__s5a9PreviewErrors.push('reject:' + String((e && e.reason) || '?')); } catch (_) { }
  }, true);
  function stateOut() {
    return {
      account: '', password: '',
      rememberAccount: false, rememberPassword: false,
      theme: S.theme || 'dark',
      host: S.host, channelPort: S.channelPort, gamePort: S.gamePort, gmPort: S.gmPort, webPort: S.webPort,
      clientDir: S.clientDir, registerToken: S.registerToken, footerOn: S.footerOn,
      clientOk: true, gameRunning: false, serverOk: true,
      wallpaperOn: S.wallpaperOn !== false, wallpaperName: S.wallpaperName || '',
      wallpapers: S.wallpapers || []
    };
  }
  function handle(cmd, a) {
    a = a || {};
    switch (cmd) {
      case 'getState': return stateOut();
      case 'probeServer': return { ok: true };
      case 'setTheme': S.theme = (a.theme === 'light') ? 'light' : 'dark'; return stateOut();
      case 'setWallpaper':
        S.wallpaperOn = a.on !== false;
        S.wallpaperName = a.name || '';
        return { wallpaperOn: S.wallpaperOn, wallpaperName: S.wallpaperName, wallpapers: S.wallpapers || [] };
      case 'remember': return {};
      case 'window': return {};
      case 'saveConfig':
        ['host', 'clientDir', 'registerToken'].forEach(function (k) { if (a[k] !== undefined) S[k] = a[k]; });
        ['channelPort', 'gamePort', 'gmPort', 'webPort'].forEach(function (k) { if (a[k]) S[k] = a[k]; });
        if (a.footerOn !== undefined) S.footerOn = a.footerOn;
        return stateOut();
      case 'testConnections':
        return { items: [
          { name: '频道', host: S.host, port: S.channelPort, ok: true, ms: 11 },
          { name: '游戏', host: S.host, port: S.gamePort, ok: true, ms: 13 },
          { name: 'GM', host: S.host, port: S.gmPort, ok: true, ms: 24 },
          { name: 'Web', host: S.host, port: S.webPort, ok: true, ms: 9 }
        ] };
      case 'checkClient':
        return { ok: true, message: '预览模式：客户端校验未执行（生成后由登录器按 sha256 校验）', lines: [] };
      case 'login':
        return { ok: false, message: '预览模式不连接服务器，请在生成后的登录器里登录' };
      case 'register':
        return { ok: false, message: '预览模式不提交注册，请用生成后的登录器注册' };
      case 'changePassword':
        throw new Error('预览模式不提交改密');
      default:
        return {};
    }
  }
  window.addEventListener('DOMContentLoaded', function () {
    try {
      window.call = function (cmd, args) { window.__s5a9PreviewCalls++; return Promise.resolve(handle(cmd, args)); };
      window.__s5a9PreviewUpdate = function (brandObj, stateObj, mode) {
        try {
          S = stateObj || S;
          if (typeof renderBrand === 'function') renderBrand(brandObj);
          // 1.13 的 app.js 只吃 footerOn、不吃 footerText（产品侧待补），预览按品牌字段补上底部文案
          if (brandObj && typeof brandObj.footerText === 'string' && brandObj.footerText) {
            var foot = document.getElementById('lc-foot');
            if (foot) foot.textContent = brandObj.footerText;
          }
          if (typeof applyState === 'function') applyState(stateOut());
          if (typeof switchMode === 'function') switchMode(mode || 'login');
          if (typeof setStatus === 'function') setStatus('预览模式 · 不连接服务器（按钮在生成后的登录器里才生效）', '');
        } catch (err) {
          window.__s5a9PreviewErrors.push('update:' + err);
        }
      };
    } catch (e) {
      console.error('preview stub', e);
    }
  }, true);
})();
""";

    // ------------------------------------------------------------------ 收尾

    /// <summary>品牌壁纸 → PNG 字节（与 PackageBuilder 同一套口径：PNG 直拷、其它格式转 PNG）。
    /// v1.22.1：不再写进 ui 目录，直接进内存覆盖表。</summary>
    private static byte[] BuildBrandPngBytes(string src)
    {
        if (string.Equals(Path.GetExtension(src), ".png", StringComparison.OrdinalIgnoreCase))
            return File.ReadAllBytes(src);
        using var img = System.Drawing.Image.FromFile(src);
        using var ms = new MemoryStream();
        img.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        return ms.ToArray();
    }

    /// <summary>预览用内存覆盖文件（品牌 brand.json 与自定义图）。</summary>
    private readonly record struct PreviewOverlayFile(byte[] Bytes, string ContentType);

    private static void CopyTree(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var dir in Directory.GetDirectories(src, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(dst, Path.GetRelativePath(src, dir)));
        foreach (var file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(dst, Path.GetRelativePath(src, file)), true);
    }

    private void CleanupPreview()
    {
        _previewDisposed = true;
        _previewDebounce.Stop();
        _previewReady = false;
        try { _preview?.Dispose(); } catch { /* 关窗时 WebView2 可能已释放 */ }
        _preview = null;
        try
        {
            if (_previewRoot is not null && Directory.Exists(_previewRoot)) Directory.Delete(_previewRoot, true);
        }
        catch (Exception)
        {
            // WebView2 进程还占着 user data folder，留着由系统清理
        }
    }
}
