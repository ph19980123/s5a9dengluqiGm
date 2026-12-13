// S5A9Launcher.Web —— GM 工作台（WebView2 内嵌）
//
// 服务端 GM 23103 已切 HTTPS + 自签证书，所以这个窗口的核心不是“显示网页”，而是**证书处理**：
//   · ServerCertificateErrorDetected 里取服务器证书 DER 的 SHA-256；
//   · 等于白名单指纹（S5A9Trust.ExpectedLeafSha256，可由 brand.json / 环境变量覆盖）→ AlwaysAllow，
//     并在页面顶部压一条黄条「已按证书指纹放行自签 CA（S5A9 Dev CA）」；
//   · 不等于 → Cancel，页面换成一张本地错误页，红字写「证书指纹不匹配，已阻止连接」+ 实际指纹。
// 一律不全放行：证书换了、或者中间人插进来，指纹对不上就进不去。

using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace S5A9Launcher.Web;

internal sealed class GmWebForm : Form
{
    private readonly string _url;
    private readonly WebView2 _web = new();
    private bool _certAllowed;
    private string _blockedReason = "";
    private string _actualSha256 = "";

    public GmWebForm(string url)
    {
        _url = url;

        Text = LauncherService.BrandWindowTitle() + " · GM 工作台";
        Name = "S5A9GmWindow";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(1120, 780);
        MinimumSize = new Size(720, 520);
        BackColor = Color.FromArgb(12, 12, 16);
        try
        {
            var icon = BrandIcon.Load();
            if (icon is not null) Icon = icon;
        }
        catch
        {
            // 图标只是外观，取不到不影响
        }
    }

    public static void ShowWindow(IWin32Window? owner, string url)
    {
        var form = new GmWebForm(url);
        if (owner is Form f && !f.IsDisposed) form.Show(f);
        else form.Show();
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        _web.Dock = DockStyle.Fill;
        _web.DefaultBackgroundColor = Color.FromArgb(12, 12, 16);
        Controls.Add(_web);

        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, AppPaths.WebViewDataDir(useSeparate: false));
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex)
        {
            Log.Error("GM 窗口 WebView2 初始化", ex);
            ShowLocalPage("GM 工作台打不开", "WebView2 初始化失败：" + ex.Message, "#c0392b");
            return;
        }

        var core = _web.CoreWebView2;
        var settings = core.Settings;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;

        // 证书错误：只按指纹放行，别的一律拦
        core.ServerCertificateErrorDetected += (_, ev) =>
        {
            _actualSha256 = S5A9Trust.Sha256Hex(ev.ServerCertificate.ToX509Certificate2());
            var ok = string.Equals(_actualSha256, S5A9Trust.ExpectedLeafSha256, StringComparison.OrdinalIgnoreCase);
            if (ok)
            {
                ev.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
                _certAllowed = true;
                _blockedReason = "";
                Log.Write("GM 证书按指纹放行：" + _actualSha256 + "（期望来源 " + S5A9Trust.ExpectedSource + "）");
            }
            else
            {
                ev.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
                _certAllowed = false;
                _blockedReason = "证书指纹不匹配，已阻止连接";
                Log.Write("GM 证书被拒：实际 " + _actualSha256 + "，期望 " + S5A9Trust.ExpectedLeafSha256);
            }
        };

        // 只允许停在 GM 站点，其它链接一律拦（GM 页里的外链不接管）
        core.NavigationStarting += (_, ev) =>
        {
            // 本地兜底页走 NavigateToString → data: URI，必须放行，否则阻止页会被自己拦成黑屏
            if (ev.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return;
            if (!SameSite(ev.Uri))
            {
                Log.Write("GM 窗口已拦截外部导航：" + Clip(ev.Uri));
                ev.Cancel = true;
            }
        };
        core.NewWindowRequested += (_, ev) => ev.Handled = true;
        core.PermissionRequested += (_, ev) => ev.Handled = true;

        core.NavigationCompleted += async (_, ev) =>
        {
            if (!_certAllowed && _blockedReason.Length > 0)
            {
                ShowBlockedPage();
                return;
            }
            if (!ev.IsSuccess)
            {
                await InjectBannerAsync("加载失败：" + ev.WebErrorStatus + "（" + _url + "）", Tone.Error);
                return;
            }
            await InjectBannerAsync(
                "已按证书指纹放行自签 CA（S5A9 Dev CA）：" + S5A9Trust.Short(_actualSha256.Length > 0 ? _actualSha256 : S5A9Trust.ExpectedLeafSha256),
                Tone.Warn);        };

        if (!await PreflightAsync()) return;
        core.Navigate(_url);
    }

    /// <summary>
    /// 导航前自己先用 SslStream + 随包 CA 探一次（关键）：
    /// WebView2 只在“它自己信不过证书”时才抛 ServerCertificateErrorDetected；
    /// 若这台机器把 S5A9 Dev CA 装进了系统根存储，它根本不报错，指纹校验就形同虚设。
    /// 所以这里先独立验一遍指纹：对不上就压根不加载页面，直接红字拦下。
    /// </summary>
    private async Task<bool> PreflightAsync()
    {
        if (!Uri.TryCreate(_url, UriKind.Absolute, out var u))
        {
            _blockedReason = "GM 地址不合法：" + _url;
            ShowBlockedPage();
            return false;
        }
        var (ok, ms, detail, sha) = await S5A9Trust.ProbeTlsAsync(u.Host, u.Port, 6000);
        if (!ok)
        {
            _certAllowed = false;
            _actualSha256 = sha;
            _blockedReason = detail;
            Log.Write("GM 窗口导航前 TLS 预检失败（" + ms + "ms）：" + detail + "；实际 " + S5A9Trust.Short(sha)
                      + " 期望 " + S5A9Trust.Short(S5A9Trust.ExpectedLeafSha256));
            ShowBlockedPage();
            return false;
        }
        _certAllowed = true;
        _actualSha256 = sha;
        _blockedReason = "";
        Log.Write("GM 窗口导航前 TLS 预检通过：" + sha + "（" + ms + "ms，期望来源 " + S5A9Trust.ExpectedSource + "）");
        return true;
    }

    private bool SameSite(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u)) return false;
        if (!Uri.TryCreate(_url, UriKind.Absolute, out var baseUri)) return false;
        return u.Scheme == baseUri.Scheme && u.Host == baseUri.Host && u.Port == baseUri.Port;
    }

    // ------------------------------------------------------------------ 页面内的提示条

    private enum Tone { Warn, Error }

    private static string BannerJs(string text, Tone tone)
    {
        var bg = tone == Tone.Error ? "#7f1d1d" : "#f5d36b";
        var fg = tone == Tone.Error ? "#ffe4e4" : "#3a2b00";
        var payload = System.Text.Json.JsonSerializer.Serialize(text);
        return
            "(() => {" +
            "const id='s5a9-https-banner';" +
            "let el=document.getElementById(id);" +
            "if(!el){el=document.createElement('div');el.id=id;document.documentElement.appendChild(el);}" +
            "el.style.cssText='position:fixed;left:0;right:0;top:0;z-index:2147483647;" +
            "padding:7px 12px;font:13px/1.5 \"Microsoft YaHei UI\",sans-serif;text-align:center;" +
            "box-shadow:0 2px 8px rgba(0,0,0,.35)';" +
            "el.style.background='" + bg + "';el.style.color='" + fg + "';" +
            "el.textContent=" + payload + ";" +
            "document.documentElement.style.scrollPaddingTop='40px';" +
            "return el.textContent;" +
            "})()";
    }

    private async Task InjectBannerAsync(string text, Tone tone)
    {
        try
        {
            var core = _web.CoreWebView2;
            if (core is null) return;
            await core.ExecuteScriptAsync(BannerJs(text, tone));
        }
        catch (Exception ex)
        {
            Log.Error("GM 提示条注入", ex);
        }
    }

    // ------------------------------------------------------------------ 本地兜底页（证书被拒 / 窗口打不开）

    private void ShowBlockedPage()
    {
        var html =
            "<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">" +
            "<style>html,body{margin:0;height:100%;background:#12121a;color:#e8e4dc;" +
            "font:14px/1.7 'Microsoft YaHei UI',sans-serif}" +
            ".bar{background:#7f1d1d;color:#ffe4e4;padding:9px 14px;text-align:center;font-size:13px}" +
            ".box{max-width:760px;margin:60px auto;padding:0 24px}" +
            "h1{font-size:20px;margin:0 0 16px;color:#ff8f8f}" +
            "code{background:#1d1d28;padding:2px 6px;border-radius:4px;color:#ffd479;word-break:break-all}" +
            "table{border-collapse:collapse;margin-top:14px;font-size:13px}" +
            "td{padding:5px 12px 5px 0;vertical-align:top;color:#b9b3a7}" +
            "</style></head><body>" +
            "<div class=\"bar\">" + Html(_blockedReason) + "</div>" +
            "<div class=\"box\"><h1>已阻止连接到 GM 工作台</h1>" +
            "<table>" +
            "<tr><td>目标</td><td><code>" + Html(_url) + "</code></td></tr>" +
            "<tr><td>实际指纹</td><td><code>" + Html(_actualSha256) + "</code></td></tr>" +
            "<tr><td>期望指纹</td><td><code>" + Html(S5A9Trust.ExpectedLeafSha256) + "</code></td></tr>" +
            "<tr><td>期望来源</td><td>" + Html(S5A9Trust.ExpectedSource) + "</td></tr>" +
            "</table>" +
            "<p style=\"margin-top:22px;color:#8f897d\">证书换了就把新指纹填到 brand.json 的 " +
            "<code>gmCertSha256</code>，或改 S5A9Trust.DefaultLeafSha256 重新发布。" +
            "指纹对不上说明不是这套自签证书（也可能是中间人），不连接是对的。</p>" +
            "</div></body></html>";
        try
        {
            _web.CoreWebView2?.NavigateToString(html);
        }
        catch (Exception ex)
        {
            Log.Error("GM 阻止页渲染", ex);
        }
    }

    private void ShowLocalPage(string title, string detail, string color)
    {
        var html =
            "<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"></head>" +
            "<body style=\"background:#12121a;color:#e8e4dc;font:14px/1.7 'Microsoft YaHei UI',sans-serif;padding:40px\">" +
            "<h1 style=\"color:" + color + ";font-size:18px\">" + Html(title) + "</h1><p>" + Html(detail) + "</p></body></html>";
        try { _web.CoreWebView2?.NavigateToString(html); }
        catch { /* 窗口都要关了就算了 */ }
    }

    private static string Html(string s) => System.Net.WebUtility.HtmlEncode(s);

    /// <summary>日志里别把 data:base64 整页 HTML 打出来（一条就几十 KB）。</summary>
    private static string Clip(string s) => s.Length <= 120 ? s : s[..120] + "…（共 " + s.Length + " 字符）";

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        try { _web.Dispose(); } catch { /* 关闭阶段忽略 */ }
        base.OnFormClosed(e);
    }
}