// S5A9Launcher.Web —— 无边框窗口 + WebView2 宿主
// UI 全部由 ui\ 下的本地 HTML/CSS/JS 渲染（app.local 虚拟主机映射，禁止外部导航）。
// 本文件只负责：窗口外观（无边框 / 拖动 / 四边缩放 / Win11 圆角阴影）、WebView2 初始化、
// 消息桥接（WebMessageReceived ↔ PostWebMessageAsJson）、ARAD 运行状态推送。

using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace S5A9Launcher.Web;

internal sealed class WebLauncherForm : Form
{
    private const string VirtualHost = "app.local";
    private const string StartUrl = "https://app.local/index.html";

    private readonly double _scale;
    private readonly string? _themeOverride;
    private readonly int _cdpPort;

    private readonly WebView2 _web = new();
    private Bridge _bridge = null!;
    private LauncherService _svc = null!;
    private WebUiState _state = null!;
    private JsonNode? _brand;
    private System.Windows.Forms.Timer? _gameTimer;

    private string _resizeEdge = "";
    private Rectangle _resizeStart;
    private Point _resizeStartScreen;
    private System.Windows.Forms.Timer? _resizeTimer;
    private System.Windows.Forms.Timer? _sizeGuard;
    private Size _lastClient = Size.Empty;

    /// <summary>v1.17：把当前视口尺寸推给页面（含 --vh 变量与一次 resize 事件），保证窗口变化后立刻重排。</summary>
    private void PushViewport()
    {
        try
        {
            _ = _web.CoreWebView2?.ExecuteScriptAsync(
                "try{document.documentElement.style.setProperty('--vh', innerHeight+'px');" +
                "window.dispatchEvent(new Event('resize'));}catch(e){}");
        }
        catch (Exception ex) { Log.Write("推送视口尺寸失败：" + ex.Message); }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        _resizeTimer?.Stop();
        _resizeTimer?.Start();
    }

    public WebLauncherForm(double scale, string? themeOverride, int cdpPort)
    {
        _scale = scale <= 0.1 ? 1.0 : scale;
        _themeOverride = themeOverride;
        _cdpPort = cdpPort;

        Text = LauncherService.BrandWindowTitle();
        Name = "S5A9LauncherWeb";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(7, 7, 10);
        DoubleBuffered = true;
        KeyPreview = true;
        ShowIcon = false;
        // v1.17：最小尺寸与设计断点对齐（960×680 起仍不重叠），默认 1440×900 居中
        MinimumSize = new Size((int)(960 * _scale), (int)(680 * _scale));
        Size = new Size((int)(1440 * _scale), (int)(900 * _scale));

        // 尺寸变化去抖：60ms 内多次 resize 只向 web 侧推一次
        _resizeTimer = new System.Windows.Forms.Timer { Interval = 60 };
        _resizeTimer.Tick += (_, _) => { _resizeTimer!.Stop(); PushViewport(); };
        // 无边框窗口最大化时不要压住任务栏
        MaximizedBounds = Screen.FromPoint(Cursor.Position).WorkingArea;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= 0x00020000;   // CS_DROPSHADOW：无边框也有一点投影
            return cp;
        }
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        _brand = LauncherService.LoadBrand();
        _state = WebUiState.Load(_brand);
        if (_themeOverride is { Length: > 0 }) _state.Theme = _themeOverride;
        // 业务层只建一份：Web 视图（本窗体 + Bridge）与原生降级面板（NativePanelForm）共用同一个实现
        _svc = new LauncherService(_state, _brand) { BrowserVersionProvider = GetBrowserVersion };
        _bridge = new Bridge(this, _svc);

        _web.Dock = DockStyle.Fill;
        _web.DefaultBackgroundColor = Color.FromArgb(7, 7, 10);
        Controls.Add(_web);
        ApplyRoundedCorners();

        try
        {
            var options = new CoreWebView2EnvironmentOptions();
            if (_cdpPort > 0)
            {
                // 仅供 E2E 自动化使用；正式运行不设该环境变量，DevTools 与调试端口都不开
                options.AdditionalBrowserArguments = "--remote-debugging-port=" + _cdpPort;
            }
            var env = await CoreWebView2Environment.CreateAsync(null,
                AppPaths.WebViewDataDir(useSeparate: _cdpPort > 0), options);
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex)
        {
            Log.Error("WebView2 初始化", ex);
            SwitchToNative("WebView2 初始化失败：" + ex.Message);
            return;
        }

        var core = _web.CoreWebView2;
        var settings = core.Settings;
        settings.AreDevToolsEnabled = _cdpPort > 0;      // 正式运行时为 false
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsSwipeNavigationEnabled = false;
        settings.IsPinchZoomEnabled = false;

        core.SetVirtualHostNameToFolderMapping(VirtualHost, AppPaths.UiDir,
            CoreWebView2HostResourceAccessKind.DenyCors);

        core.NavigationStarting += (_, ev) =>
        {
            if (!ev.Uri.StartsWith("https://" + VirtualHost + "/", StringComparison.OrdinalIgnoreCase))
            {
                Log.Write("已拦截外部导航：" + ev.Uri);
                ev.Cancel = true;
            }
        };
        core.NewWindowRequested += (_, ev) => ev.Handled = true;
        core.PermissionRequested += (_, ev) => ev.Handled = true;
        // 本壳只导航 app.local（虚拟主机映射，不走网络、没有证书），所以这里出现证书错误=有人试图把壳
        // 导到外部 HTTPS。仍然按同一套指纹白名单判：对得上才放，对不上直接取消。
        core.ServerCertificateErrorDetected += (_, ev) =>
        {
            var actual = S5A9Trust.Sha256Hex(ev.ServerCertificate.ToX509Certificate2());
            var ok = string.Equals(actual, S5A9Trust.ExpectedLeafSha256, StringComparison.OrdinalIgnoreCase);
            ev.Action = ok
                ? CoreWebView2ServerCertificateErrorAction.AlwaysAllow
                : CoreWebView2ServerCertificateErrorAction.Cancel;
            Log.Write((ok ? "主窗口证书按指纹放行：" : "主窗口证书被拒：") + actual + " ← " + ev.RequestUri);
        };
        core.WebMessageReceived += async (_, ev) => await _bridge.HandleAsync(ev.WebMessageAsJson);

        core.NavigationCompleted += (_, ev) =>
        {
            if (!ev.IsSuccess) { Log.Write("导航失败：" + ev.WebErrorStatus); return; }
            PushViewport();
            Ready?.Invoke();
        };

        // v1.17：窗口尺寸变化 → 让 web 侧跟手重排（WebView2 有时不触发 reflow）。
        // 主路径是窗口 OnResize；这里再加一个低频看门狗，客户端尺寸真变了就补一次 resize 事件，
        // 覆盖"控制器改了 WebView 尺寸但窗口没收到 WM_SIZE"的情况（本 SDK 没有 BoundsChanged）。
        _sizeGuard = new System.Windows.Forms.Timer { Interval = 400 };
        _sizeGuard.Tick += (_, _) =>
        {
            var cs = ClientSize;
            if (cs.Width == _lastClient.Width && cs.Height == _lastClient.Height) return;
            _lastClient = cs;
            PushViewport();
        };
        _sizeGuard.Start();

        _web.ZoomFactor = _scale;
        core.Navigate(StartUrl);

        _gameTimer = new System.Windows.Forms.Timer { Interval = 2500 };
        _gameTimer.Tick += (_, _) => PushGameState();
        _gameTimer.Start();

        _svc.StartLocalWeb();

        Log.Write("WebView2 已启动：runtime " + CoreWebView2Environment.GetAvailableBrowserVersionString()
                  + "，ui=" + AppPaths.UiDir + "，scale=" + _scale.ToString("0.##"));
    }

    /// <summary>供 Bridge 回传消息 / 读运行时版本。</summary>
    public CoreWebView2? GetCore() => _web.CoreWebView2;

    /// <summary>当前 CoreWebView2（自检用；页面还没起来时为 null）。</summary>
    public CoreWebView2? Core => _web.CoreWebView2;

    /// <summary>v2.1.1：自检要临时替换注册策略做断言（不对外暴露，仅程序集内使用）。</summary>
    internal LauncherService Svc => _svc;

    /// <summary>页面首次导航成功（--ui-selfcheck 用它当起跑信号）。</summary>
    public event Action? Ready;

    /// <summary>
    /// 打开 GM 工作台：优先用内嵌 WebView2（能挂证书指纹钩子、能压黄条），
    /// 打不开内嵌窗口时退回系统默认浏览器（同样的 https 地址）。
    /// </summary>
    public void OpenGmWindow()
    {
        var url = _svc.GmUrl;
        try
        {
            GmWebForm.ShowWindow(this, url);
            Log.Write("GM 工作台（内嵌 WebView2）：" + url);
        }
        catch (Exception ex)
        {
            Log.Error("内嵌 GM 窗口打开失败，改走系统浏览器", ex);
            var (ok, detail) = _svc.OpenGm();
            if (!ok) throw new InvalidOperationException("打开 GM 工作台页面失败：" + detail);
        }
    }

    public string? GetBrowserVersion()
    {
        try { return _web.CoreWebView2?.Environment?.BrowserVersionString; }
        catch { return null; }
    }

    private void PushGameState() => _svc.PollGameState();

    /// <summary>
    /// WebView2 初始化失败时在同一进程里换成原生面板（同一个 _svc，功能不缩水），
    /// 而不是弹窗或直接退出——白屏/崩溃都不允许。
    /// </summary>
    private void SwitchToNative(string reason)
    {
#if PUBLIC_BUILD
        // 对外发行版不带原生兜底面板：给明确提示 + 引导装 WebView2 运行时，而不是静默降级。
        Log.Write("WebView2 初始化失败（发行版不降级）：" + reason);
        MessageBox.Show(
            "登录器界面组件（Microsoft Edge WebView2）初始化失败：\n" + reason
            + "\n\n请安装 WebView2 Runtime（常青版）后重开登录器：\n"
            + "https://developer.microsoft.com/microsoft-edge/webview2/",
            "S5A9 登录器 · 界面组件不可用", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        try { Close(); } catch { /* 已经关了 */ }
#else
        try
        {
            Log.Write("切换到原生面板：" + reason);
            var native = new NativePanelForm(_svc, reason);
            native.FormClosed += (_, _) => { try { Close(); } catch { /* 已经关了 */ } };
            native.Show();
            Hide();
        }
        catch (Exception ex)
        {
            Log.Error("切换原生面板", ex);
            Fallback.LaunchWinForms(this);
        }
#endif
    }

    // ---------------------------------------------------------------- 窗口操作（给 JS 桥用）

    public void DoMinimize() => WindowState = FormWindowState.Minimized;

    public void DoToggleMaximize()
    {
        if (WindowState == FormWindowState.Maximized)
        {
            WindowState = FormWindowState.Normal;
        }
        else
        {
            MaximizedBounds = Screen.FromControl(this).WorkingArea;
            WindowState = FormWindowState.Maximized;
        }
        PushMaximizedClass();
    }

    public void PushMaximizedClass()
    {
        var isMax = WindowState == FormWindowState.Maximized;
        _ = _web.CoreWebView2?.ExecuteScriptAsync(
            "document.getElementById('app').classList.toggle('maximized'," + (isMax ? "true" : "false") + ")");
    }

    public void DoDrag()
    {
        ReleaseCapture();
        SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
    }

    public void BeginResize(string edge, int screenX, int screenY)
    {
        if (WindowState == FormWindowState.Maximized) return;
        _resizeEdge = edge;
        _resizeStart = Bounds;
        _resizeStartScreen = new Point(screenX, screenY);
    }

    public void MoveResize(int screenX, int screenY)
    {
        if (_resizeEdge.Length == 0) return;
        var dx = (int)Math.Round((screenX - _resizeStartScreen.X) * _scale);
        var dy = (int)Math.Round((screenY - _resizeStartScreen.Y) * _scale);
        var b = _resizeStart;
        if (_resizeEdge.Contains('w')) { b.X += dx; b.Width -= dx; }
        if (_resizeEdge.Contains('e')) { b.Width += dx; }
        if (_resizeEdge.Contains('n')) { b.Y += dy; b.Height -= dy; }
        if (_resizeEdge.Contains('s')) { b.Height += dy; }
        if (b.Width < MinimumSize.Width) b.Width = MinimumSize.Width;
        if (b.Height < MinimumSize.Height) b.Height = MinimumSize.Height;
        Bounds = b;
    }

    public void EndResize() => _resizeEdge = "";

    // ---------------------------------------------------------------- Win32

    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 2;

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private void ApplyRoundedCorners()
    {
        try
        {
            // DWMWA_WINDOW_CORNER_PREFERENCE = 33，DWMWCP_ROUND = 2（Win11 生效，Win10 返回错误码不影响）
            var pref = 2;
            _ = DwmSetWindowAttribute(Handle, 33, ref pref, sizeof(int));
        }
        catch
        {
            // 老系统没有这个属性，忽略
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _gameTimer?.Stop();
        try { _svc.StopLocalWeb(); } catch { /* 本地 web 停止失败不影响退出 */ }
        try { _state?.Save(); } catch { /* 关窗时的状态保存失败不影响退出 */ }
        base.OnFormClosing(e);
    }

    /// <summary>本地 web 状态页用的快照（与 getState 同一份数据，由 LauncherService 生成）。</summary>
    private JsonObject BuildStatusSnapshot() => _svc.BuildStatusSnapshot();
}

/// <summary>WebView2 运行时不存在的兜底：拉起同目录的原版 WinForms 登录器。</summary>
internal static class Fallback
{
    public static string CoreExeName => "S5A9Launcher.exe";

    /// <summary>返回 null 表示 WebView2 可用；否则返回"为什么不可用"。</summary>
    public static string? CheckRuntime()
    {
        if (Environment.GetEnvironmentVariable("WEBVIEW2_MISSING") == "1")
            return "WEBVIEW2_MISSING=1 测试开关已置位（模拟 WebView2 运行时缺失）";
        try
        {
            var v = CoreWebView2Environment.GetAvailableBrowserVersionString();
            return string.IsNullOrWhiteSpace(v) ? "未检测到 WebView2 运行时（GetAvailableBrowserVersionString 为空）" : null;
        }
        catch (Exception ex)
        {
            return "未检测到 WebView2 运行时：" + ex.Message;
        }
    }

    public static bool TryLaunch(string? uiDirHint = null, IWin32Window? owner = null)
    {
        var candidates = new[]
        {
            Path.Combine(AppPaths.BaseDir, CoreExeName),
            Path.Combine(AppPaths.BaseDir, "..", CoreExeName),
        };
        foreach (var path in candidates)
        {
            try
            {
                var full = Path.GetFullPath(path);
                if (!File.Exists(full)) continue;
                Log.Write("回退到原版登录器：" + full);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(full)
                {
                    WorkingDirectory = Path.GetDirectoryName(full)!,
                    UseShellExecute = true,
                });
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("回退启动失败", ex);
            }
        }
        Log.Write("回退失败：同目录找不到 " + CoreExeName);
        return false;
    }

    public static void LaunchWinForms(IWin32Window? owner)
    {
        if (TryLaunch(owner: owner)) return;
        MessageBox.Show(owner,
            "WebView2 运行时不可用，且同目录未找到 " + CoreExeName + "。" + Environment.NewLine +
            "请把 " + CoreExeName + " 与本程序放在同一目录，或安装 WebView2 运行时。",
            "S5A9 登录器", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}