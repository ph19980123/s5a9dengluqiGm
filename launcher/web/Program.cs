// S5A9Launcher.Web —— 程序入口
// 1) 复用原登录器的 StartupHooks（TEMP 自检 / 全局异常 / 崩溃报告）
// 2) WebView2 运行时检测 → 不可用时提示并自动回退到同目录的 S5A9Launcher.exe（绝不允许白屏或崩溃）
// 3) 起无边框 WebView2 窗口

using System;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

namespace S5A9Launcher.Web;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        StartupHooks.PrepareTemp();
        StartupHooks.InstallGlobalHandlers();
        try
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
        }
        catch (Exception ex)
        {
            // 单文件自解压与主题激活上下文都要写 %TEMP%；AV 锁 TEMP、TEMP 只读时会抛
            // UnauthorizedAccessException（SafeFileHandle.CreateFile → ThemingScope.CreateActivationContext）。
            // 吞掉继续跑：最坏情况是控件没主题（丑一点），绝不能让玩家看到「双击没反应」。
            Log.Error("EnableVisualStyles 失败，跳过视觉样式继续启动（TEMP 可能不可写）", ex);
        }
        try { Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); }
        catch (Exception ex) { Log.Error("SetHighDpiMode 失败，按系统 DPI 继续", ex); }

        double scale = 1.0;
        string? theme = null;
        var cdpPort = 0;
        var selfCheck = false;
        foreach (var arg in args)
        {
            if (arg.StartsWith("--scale=", StringComparison.OrdinalIgnoreCase) &&
                double.TryParse(arg[8..], out var s) && s > 0.1 && s <= 4) scale = s;
            else if (arg.StartsWith("--theme=", StringComparison.OrdinalIgnoreCase)) theme = arg[8..].Trim().ToLowerInvariant();
            else if (arg.StartsWith("--cdp=", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(arg[6..], out var p) && p > 0 && p < 65536) cdpPort = p;
            else if (arg.Equals("--debug", StringComparison.OrdinalIgnoreCase) && cdpPort == 0) cdpPort = 9333;
            else if (arg.Equals("--ui-selfcheck", StringComparison.OrdinalIgnoreCase)) selfCheck = true;
        }
        if (Environment.GetEnvironmentVariable("S5A9_WEB_CDP") is { Length: > 0 } cdpEnv &&
            int.TryParse(cdpEnv, out var cdpFromEnv) && cdpFromEnv > 0) cdpPort = cdpFromEnv;

        Log.Write("=== 启动 S5A9Launcher.Web === args=[" + string.Join(" ", args) + "] scale=" + scale
                  + " cdp=" + cdpPort + " ui=" + AppPaths.UiDir);

        var missing = Fallback.CheckRuntime();
        if (missing is not null)
        {
            Log.Write("WebView2 不可用：" + missing);

#if PUBLIC_BUILD
            // 对外发行版（PUBLIC_BUILD）：不带 47MB 原生兜底 exe，改为明确提示 + 引导安装 WebView2 运行时。
            MessageBox.Show(
                "本登录器需要「Microsoft Edge WebView2 运行时」才能显示界面。\n\n"
                + "缺失组件：" + missing + "\n\n"
                + "请安装 WebView2 Runtime（常青版）后重新打开登录器：\n"
                + "https://developer.microsoft.com/microsoft-edge/webview2/\n\n"
                + "Windows 10/11 多数系统已自带；若装完仍提示，请运行包内「安装.cmd」修复。",
                "S5A9 登录器 · 缺少 WebView2 运行时", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
#else
            // S5A9_WEB_FALLBACK=exe：老行为（拉起同目录的原版 WinForms 登录器），只留给兼容场景。
            // 默认改为"同进程原生面板"——同一份 State / LauncherService，只换视图，功能不缩水。
            var mode = Environment.GetEnvironmentVariable("S5A9_WEB_FALLBACK") ?? "";
            if (string.Equals(mode, "exe", StringComparison.OrdinalIgnoreCase))
            {
                ShowFallbackNotice(missing);
                if (!Fallback.TryLaunch())
                {
                    MessageBox.Show(
                        "WebView2 运行时不可用，且同目录未找到 " + Fallback.CoreExeName + "。",
                        "S5A9 登录器", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                return;
            }

            try
            {
                var brand = LauncherService.LoadBrand();
                var state = WebUiState.Load(brand);
                if (theme is { Length: > 0 }) state.Theme = theme;
                var svc = new LauncherService(state, brand);
                svc.StartLocalWeb();   // 原生面板下第四项「本地 Web」也要能探通
                var native = new NativePanelForm(svc, missing);
                var nativeIcon = BrandIcon.Load();
                if (nativeIcon is not null) native.Icon = nativeIcon;
                Application.Run(native);
            }
            catch (Exception ex)
            {
                Log.Error("原生面板崩溃", ex);
                StartupHooks.ReportFatal(ex, "S5A9Launcher.Web/NativePanel");
            }
            return;
#endif
        }

        try
        {
            var main = new WebLauncherForm(scale, theme, cdpPort);
            var mainIcon = BrandIcon.Load();
            if (mainIcon is not null) main.Icon = mainIcon;

            if (selfCheck)
            {
                // 自检模式：页面就绪后跑六档尺寸的两两相交/溢出检测，截图落 shots\，然后退出。
                var exitCode = 1;
                main.Ready += async () =>
                {
                    try { exitCode = await UiSelfCheck.RunAsync(main); }
                    catch (Exception ex) { Log.Error("UI 自检异常", ex); exitCode = 1; }
                    finally { try { main.BeginInvoke(new Action(Application.Exit)); } catch { Application.Exit(); } }
                };
                Application.Run(main);
                Environment.Exit(exitCode);
                return;
            }

            Application.Run(main);
        }
        catch (Exception ex)
        {
            Log.Error("主窗口崩溃", ex);
            StartupHooks.ReportFatal(ex, "S5A9Launcher.Web/Main");
        }
    }

    /// <summary>
    /// 提示"正在回退"，2.5 秒后自动继续（不阻塞自动化：没有按钮，不需要人点）。
    /// </summary>
    private static void ShowFallbackNotice(string reason)
    {
        try
        {
            using var tip = new Form
            {
                Text = LauncherService.BrandWindowTitle(),
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterScreen,
                ClientSize = new System.Drawing.Size(520, 150),
                BackColor = System.Drawing.Color.FromArgb(18, 15, 12),
                ForeColor = System.Drawing.Color.FromArgb(238, 226, 203),
                ShowIcon = false,
                MinimizeBox = false,
                MaximizeBox = false,
                ControlBox = false,
                TopMost = true,
            };
            var label = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = System.Drawing.ContentAlignment.MiddleCenter,
                Font = new System.Drawing.Font("Microsoft YaHei UI", 10F),
                Text = "未检测到 WebView2 运行时，正在回退到原版登录器…" + Environment.NewLine + Environment.NewLine + reason,
            };
            tip.Controls.Add(label);
            var timer = new System.Windows.Forms.Timer { Interval = 2500 };
            timer.Tick += (_, _) => { timer.Stop(); tip.Close(); };
            timer.Start();
            tip.Show();
            var until = DateTime.UtcNow.AddMilliseconds(2600);
            while (DateTime.UtcNow < until)
            {
                Application.DoEvents();
                Thread.Sleep(30);
            }
            tip.Close();
        }
        catch (Exception ex)
        {
            Log.Error("回退提示窗口", ex);
        }
    }
}
