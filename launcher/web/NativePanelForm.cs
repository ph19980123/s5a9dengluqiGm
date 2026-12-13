// S5A9Launcher.Web —— 原生降级面板（WebView2 不可用时的同一功能视图）
//
// 硬约束：WebView2 缺失不许白屏、不许崩，也不许把功能砍掉——只换视图。
// 所以本面板吃的是与 Web 视图完全相同的 LauncherService（同一份 WebUiState / 同一套探测 / 同一套登录注册），
// 只是把 HTML 换成了 WinForms 控件：四端口探测、登录并启动、注册、客户端校验、GM 网页、设置都在。
//
// 何时进入本面板：
//   · 启动时 Fallback.CheckRuntime() 判定 WebView2 运行时不存在（含测试开关 WEBVIEW2_MISSING=1）
//   · WebView2 初始化过程中抛异常（SwitchToNative）

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Forms;
using S5A9Launcher.Core;

namespace S5A9Launcher.Web;

internal sealed class NativePanelForm : Form
{
    private readonly LauncherService _svc;
    private bool Light => _svc.State.Theme == "light";

    // 主题色
    private static readonly Color DarkBg = Color.FromArgb(11, 13, 18);
    private static readonly Color DarkCard = Color.FromArgb(20, 24, 33);
    private static readonly Color DarkText = Color.FromArgb(232, 234, 240);
    private static readonly Color DarkSub = Color.FromArgb(138, 144, 160);
    private static readonly Color LightBg = Color.FromArgb(242, 243, 247);
    private static readonly Color LightCard = Color.White;
    private static readonly Color LightText = Color.FromArgb(26, 29, 36);
    private static readonly Color LightSub = Color.FromArgb(94, 100, 114);
    private static readonly Color Gold = Color.FromArgb(232, 196, 106);
    private static readonly Color GoldDark = Color.FromArgb(185, 138, 42);
    private static readonly Color Ok = Color.FromArgb(96, 200, 130);
    private static readonly Color Bad = Color.FromArgb(226, 108, 108);

    private Color Bg => Light ? LightBg : DarkBg;
    private Color Card => Light ? LightCard : DarkCard;
    private Color Fg => Light ? LightText : DarkText;
    private Color Sub => Light ? LightSub : DarkSub;
    private Color Accent => Light ? GoldDark : Gold;

    private readonly Panel _left = new();
    private readonly Panel _card = new();

    private readonly Label _banner = new();
    private readonly Label _logo = new();
    private readonly Label _title = new();
    private readonly Label _subtitle = new();
    private readonly Label _capsule = new();
    private readonly Label _noticeHead = new();
    private readonly Label _notice = new();
    private readonly Label _srvLine = new();

    private readonly TextBox _account = new();
    private readonly TextBox _password = new();
    private readonly CheckBox _rememberAccount = new();
    private readonly CheckBox _rememberPassword = new();
    private readonly Label _status = new();

    private readonly Button _btnTest = new();
    private readonly Button _btnLogin = new();
    private readonly Button _btnRegister = new();
    private readonly Button _btnCheck = new();
    private readonly Button _btnGm = new();
    private readonly Button _btnDir = new();
    private readonly Button _btnSettings = new();
    private readonly Button _btnTheme = new();
    private readonly Button _btnClose = new();

    // 端口指示灯（频道 / 游戏 / GM / 本地Web），必须在这里就 new 出来：
    // 原来写 new Label[4] 全是 null，BuildUi 里一设 Text 就 NullReference。
    private readonly Label[] _lamps = { new(), new(), new(), new() };
    private readonly TextBox _log = new();
    private readonly System.Windows.Forms.Timer _gameTimer = new() { Interval = 2500 };

    public NativePanelForm(LauncherService service, string reason)
    {
        _svc = service;
        Text = LauncherService.BrandWindowTitle("S5A9 登录器") + "（原生面板）";
        Name = "S5A9LauncherNative";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1000, 660);
        MinimumSize = new Size(860, 600);
        DoubleBuffered = true;
        KeyPreview = true;
        Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular, GraphicsUnit.Point);

        _banner.Text = "WebView2 运行时不可用（" + reason + "）· 已切换到原生面板，功能与网页版一致";
        BuildUi();
        ApplyTheme();
        LoadFromState();
        LayoutAll();

        _svc.Push += OnServicePush;
        _gameTimer.Tick += (_, _) => _svc.PollGameState();
        _gameTimer.Start();
        LauncherService.Log("原生面板已接管：WebView2 不可用（" + reason + "）");
    }

    // ------------------------------------------------------------------ 界面搭建

    private void BuildUi()
    {
        Controls.Add(_banner);
        Controls.Add(_left);
        Controls.Add(_card);

        // 左：品牌 + 公告
        _left.Controls.AddRange(new Control[] { _logo, _title, _subtitle, _capsule, _noticeHead, _notice });

        // 右：登录卡
        _card.Controls.AddRange(new Control[]
        {
            _account, _password, _rememberAccount, _rememberPassword, _status,
            _btnTest, _btnLogin, _btnRegister, _btnCheck, _btnGm, _btnDir, _btnSettings, _btnTheme,
            _srvLine, _log,
        });

        foreach (var l in _lamps)
        {
            l.Text = "● —";
            l.AutoSize = false;
            l.TextAlign = ContentAlignment.MiddleLeft;
            _card.Controls.Add(l);
        }

        _banner.Dock = DockStyle.Top;
        _banner.Height = 34;
        _banner.TextAlign = ContentAlignment.MiddleCenter;
        _banner.Font = new Font(Font.FontFamily, 9f, FontStyle.Regular);

        _logo.AutoSize = false;
        _logo.TextAlign = ContentAlignment.MiddleCenter;
        _title.AutoSize = false;
        _title.Font = new Font(Font.FontFamily, 22f, FontStyle.Bold);
        _subtitle.AutoSize = false;
        _subtitle.Font = new Font(Font.FontFamily, 11f, FontStyle.Regular);
        _capsule.AutoSize = false;
        _capsule.Font = new Font(Font.FontFamily, 9f, FontStyle.Regular);
        _noticeHead.AutoSize = false;
        _noticeHead.Font = new Font(Font.FontFamily, 10f, FontStyle.Bold);
        _noticeHead.Text = "综合公告";
        _notice.AutoSize = false;

        _account.BorderStyle = BorderStyle.FixedSingle;
        _password.BorderStyle = BorderStyle.FixedSingle;
        _password.UseSystemPasswordChar = true;
        _rememberAccount.Text = "记住账号";
        _rememberAccount.AutoSize = true;
        _rememberPassword.Text = "记住密码";
        _rememberPassword.AutoSize = true;

        Style(_btnTest, "测试连接", false);
        Style(_btnLogin, "登录并启动", true);
        Style(_btnRegister, "注册账号", false);
        Style(_btnCheck, "检查客户端", false);
        Style(_btnGm, "GM 网页", false);
        Style(_btnDir, "客户端目录", false);
        Style(_btnSettings, "设置", false);
        Style(_btnTheme, "浅色", false);
        Style(_btnClose, "关闭", false);

        _btnTest.Click += async (_, _) => await DoTestConnections();
        _btnLogin.Click += async (_, _) => await DoLogin();
        _btnRegister.Click += (_, _) => DoRegister();
        _btnCheck.Click += async (_, _) => await DoCheckClient();
        _btnGm.Click += (_, _) =>
        {
            // GM 23103 是 HTTPS 自签：能开内嵌 WebView2 就走它（那里有指纹钩子 + 黄条），
            // 原生面板本身没有 WebView2 时退回系统浏览器（地址同样是 https）。
            var url = _svc.GmUrl;
            try
            {
                if (Fallback.CheckRuntime() is null)
                {
                    GmWebForm.ShowWindow(this, url);
                    SetStatus("已打开 GM 工作台（内嵌 HTTPS）：" + url, true);
                    return;
                }
            }
            catch (Exception ex)
            {
                Log.Error("原生面板打开内嵌 GM 窗口失败", ex);
            }
            var (ok, detail) = _svc.OpenGm();
            SetStatus(ok ? "已用浏览器打开 GM 网页：" + detail : "打开失败：" + detail, ok);
        };
        _btnDir.Click += (_, _) =>
        {
            var (ok, detail) = _svc.OpenClientDir();
            SetStatus(ok ? "已打开：" + detail : detail, ok);
        };
        _btnSettings.Click += (_, _) => DoSettings();
        _btnTheme.Click += (_, _) =>
        {
            _svc.SetTheme(Light ? "dark" : "light");
            ApplyTheme();
            LayoutAll();
        };
        _btnClose.Click += (_, _) => Close();

        _status.AutoSize = false;
        _status.Font = new Font(Font.FontFamily, 9f, FontStyle.Regular);
        _srvLine.AutoSize = false;
        _srvLine.Font = new Font(Font.FontFamily, 8f, FontStyle.Regular);

        _log.Multiline = true;
        _log.ReadOnly = true;
        _log.ScrollBars = ScrollBars.Vertical;
        _log.BorderStyle = BorderStyle.None;
        _log.Font = new Font("Consolas", 8.5f, FontStyle.Regular, GraphicsUnit.Point);
        _log.BackColor = Light ? Color.FromArgb(248, 249, 251) : Color.FromArgb(15, 18, 24);

        // 无边框：拖动标题区移动
        _left.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) DragMove(); };
        _title.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) DragMove(); };
        _logo.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) DragMove(); };
    }

    private void Style(Button b, string text, bool primary)
    {
        b.Text = text;
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 1;
        b.UseVisualStyleBackColor = false;
        b.Font = new Font(Font.FontFamily, 9f, primary ? FontStyle.Bold : FontStyle.Regular);
        b.Tag = primary ? "primary" : "ghost";
    }

    private void ApplyTheme()
    {
        BackColor = Bg;
        _banner.BackColor = Light ? Color.FromArgb(255, 244, 222) : Color.FromArgb(60, 44, 18);
        _banner.ForeColor = Light ? Color.FromArgb(120, 82, 14) : Color.FromArgb(246, 214, 148);
        _left.BackColor = Bg;
        _card.BackColor = Card;

        _logo.BackColor = Accent;
        _logo.ForeColor = Light ? Color.White : Color.FromArgb(20, 24, 33);
        _title.ForeColor = Fg;
        _subtitle.ForeColor = Sub;
        _capsule.ForeColor = Accent;
        _noticeHead.ForeColor = Fg;
        _notice.ForeColor = Sub;
        _srvLine.ForeColor = Sub;

        foreach (var c in new Control[] { _account, _password })
        {
            c.BackColor = Light ? Color.White : Color.FromArgb(16, 19, 26);
            c.ForeColor = Fg;
        }
        _rememberAccount.ForeColor = Sub;
        _rememberPassword.ForeColor = Sub;
        _log.ForeColor = Sub;

        foreach (var b in new[] { _btnTest, _btnRegister, _btnCheck, _btnGm, _btnDir, _btnSettings, _btnTheme, _btnClose })
        {
            b.BackColor = Light ? Color.FromArgb(238, 240, 246) : Color.FromArgb(26, 31, 42);
            b.ForeColor = Fg;
            b.FlatAppearance.BorderColor = Light ? Color.FromArgb(212, 216, 226) : Color.FromArgb(44, 51, 66);
        }
        _btnLogin.BackColor = Accent;
        _btnLogin.ForeColor = Light ? Color.White : Color.FromArgb(20, 24, 33);
        _btnLogin.FlatAppearance.BorderColor = Accent;

        _btnTheme.Text = Light ? "浅色" : "深色";
        foreach (var l in _lamps) l.ForeColor = Sub;
        Invalidate();
    }

    private void LoadFromState()
    {
        var st = _svc.State;
        var brand = _svc.Brand as JsonObject;

        _logo.Text = brand?["logoText"]?.ToString() is { Length: > 0 } lt ? lt : "S5A9";
        _title.Text = brand?["cardTitle"]?.ToString() is { Length: > 0 } ct ? ct : "95 级版本";
        _subtitle.Text = brand?["cardSubtitle"]?.ToString() is { Length: > 0 } cs ? cs : "阿拉德再启程";
        _capsule.Text = "● " + (brand?["capsule"]?.ToString() is { Length: > 0 } cap ? cap : "本地联机");

        var lines = new List<string>();
        if (brand?["announcements"] is JsonArray arr)
        {
            foreach (var n in arr)
            {
                var t = n?["type"]?.ToString() ?? "公告";
                var title = n?["title"]?.ToString() ?? "";
                var date = n?["date"]?.ToString() ?? "";
                if (title.Length > 0) lines.Add("[" + t + "] " + title + (date.Length > 0 ? "   " + date : ""));
            }
        }
        if (lines.Count == 0)
        {
            lines.Add("[公告] 95 级版本 · 阿拉德再启程 正式开放");
            lines.Add("[更新] 客户端三件套完整性校验已启用");
            lines.Add("[指南] 首次进入请先在【快捷工具】里检查客户端");
        }
        _notice.Text = string.Join(Environment.NewLine + Environment.NewLine, lines);

        _account.Text = st.RememberAccount ? st.Account : "";
        _password.Text = st.RememberPassword ? st.Password : "";
        _rememberAccount.Checked = st.RememberAccount;
        _rememberPassword.Checked = st.RememberPassword;
        _srvLine.Text = $"服务器 {st.Host} · 频道 {st.ChannelPort} / 游戏 {st.GamePort} / GM {st.GmPort}(https) / Web {st.WebPort}";
        SetStatus("原生面板就绪（WebView2 不可用）", null);
        _log.Text = "日志：" + AppPaths.LogFile + Environment.NewLine;
    }

    // ------------------------------------------------------------------ 布局

    private void LayoutAll()
    {
        const int pad = 26;
        var w = ClientSize.Width;
        var h = ClientSize.Height - _banner.Height;
        var top = _banner.Height + pad;
        var cardW = (int)(w * 0.42);
        var leftW = w - cardW - pad * 3;

        _left.SetBounds(pad, top, leftW, h - pad);
        _card.SetBounds(pad * 2 + leftW, top, cardW, h - pad);

        // 左侧
        var y = 24;
        _logo.SetBounds(0, y, 88, 88);
        _title.SetBounds(104, y + 6, leftW - 110, 42);
        _subtitle.SetBounds(108, y + 50, leftW - 114, 26);
        y += 104;
        _capsule.SetBounds(2, y, leftW - 4, 24);
        y += 40;
        _noticeHead.SetBounds(2, y, leftW - 4, 24);
        y += 30;
        _notice.SetBounds(2, y, leftW - 6, _left.Height - y - 12);

        // 右侧（卡片内相对坐标）
        var cw = _card.Width;
        var ix = 22;
        var iw = cw - 44;
        var cy = 20;
        _account.SetBounds(ix, cy + 22, iw, 28);
        cy += 22 + 28 + 12;
        _password.SetBounds(ix, cy + 22, iw, 28);
        cy += 22 + 28 + 10;
        _rememberAccount.SetBounds(ix, cy, 100, 22);
        _rememberPassword.SetBounds(ix + 108, cy, 100, 22);
        cy += 30;

        for (var i = 0; i < _lamps.Length; i++)
        {
            _lamps[i].SetBounds(ix, cy, iw, 20);
            cy += 21;
        }
        cy += 4;
        _status.SetBounds(ix, cy, iw, 20);
        cy += 26;

        _btnLogin.SetBounds(ix, cy, iw, 42);
        cy += 50;
        var bw = (iw - 8) / 2;
        _btnTest.SetBounds(ix, cy, bw, 30);
        _btnRegister.SetBounds(ix + bw + 8, cy, bw, 30);
        cy += 36;
        _btnCheck.SetBounds(ix, cy, bw, 30);
        _btnGm.SetBounds(ix + bw + 8, cy, bw, 30);
        cy += 36;
        _btnDir.SetBounds(ix, cy, bw, 30);
        _btnSettings.SetBounds(ix + bw + 8, cy, bw, 30);
        cy += 36;
        _btnTheme.SetBounds(ix, cy, bw, 30);
        _btnClose.SetBounds(ix + bw + 8, cy, bw, 30);
        cy += 38;

        _srvLine.SetBounds(ix, cy, iw, 18);
        cy += 22;
        _log.SetBounds(ix, cy, iw, Math.Max(60, _card.Height - cy - 14));
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutAll();
    }

    // ------------------------------------------------------------------ 动作

    private async Task DoTestConnections()
    {
        _btnTest.Enabled = false;
        SetStatus("正在探测四个端口…", null);
        try
        {
            var (items, ok) = await _svc.TestConnectionsAsync();
            for (var i = 0; i < _lamps.Length && i < items.Count; i++)
            {
                var it = items[i];
                var proto = it.Name == "GM" ? " HTTPS" : "";
                _lamps[i].Text = $"● {it.Name}{proto} {it.Host}:{it.Port} — " + (it.Ok ? $"通 {it.Ms}ms" : "不通（" + it.Detail + "）");
                _lamps[i].ForeColor = it.Ok ? Ok : Bad;
            }
            SetStatus(ok ? "服务端在线（频道 / GM 至少一项可达）" : "服务端未就绪：频道与 GM 都不通", ok);
            AppendLog("四端口探测：" + string.Join(" | ", items.ConvertAll(x => $"{x.Name}={(x.Ok ? "通" : "不通")}")));
        }
        catch (Exception ex)
        {
            SetStatus("探测失败：" + ex.Message, false);
        }
        finally
        {
            _btnTest.Enabled = true;
        }
    }

    private async Task DoLogin()
    {
        var acc = _account.Text.Trim();
        var pw = _password.Text;
        if (acc.Length == 0) { SetStatus("请先填写账号（开发账号 100000 / 123456）", false); _account.Focus(); return; }
        if (pw.Length == 0) { SetStatus("密码不能为空", false); _password.Focus(); return; }

        _btnLogin.Enabled = false;
        SetStatus("正在登录并拉起客户端…", null);
        try
        {
            var r = await _svc.LoginAsync(acc, pw, _rememberAccount.Checked, _rememberPassword.Checked);
            var ok = r["ok"] is JsonValue v && bool.TryParse(v.ToString(), out var b) && b;
            SetStatus(r["message"]?.ToString() ?? "", ok);
            AppendLog("登录：" + (r["message"]?.ToString() ?? ""));
            if (ok) AppendLog("票据（打码）：" + (r["ticketMasked"]?.ToString() ?? ""));
        }
        catch (Exception ex)
        {
            SetStatus("登录失败：" + ex.Message, false);
        }
        finally
        {
            _btnLogin.Enabled = true;
        }
    }

    private void DoRegister()
    {
        using var dlg = new NativeRegisterDialog(_svc);
        dlg.ShowDialog(this);
        if (dlg.RegisteredAccount is { Length: > 0 } acc)
        {
            _account.Text = acc;
            SetStatus("注册成功：" + acc + "，现在可以登录了", true);
        }
    }

    private async Task DoCheckClient()
    {
        _btnCheck.Enabled = false;
        SetStatus("正在校验客户端（sha256）…", null);
        try
        {
            var (ok, message, lines) = await _svc.CheckClientAsync();
            SetStatus(message, ok);
            foreach (var l in lines) AppendLog(l);
        }
        catch (Exception ex)
        {
            SetStatus("客户端校验失败：" + ex.Message, false);
        }
        finally
        {
            _btnCheck.Enabled = true;
        }
    }

    private void DoSettings()
    {
        using var dlg = new NativeSettingsDialog(_svc);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        ApplyTheme();
        LayoutAll();
        _srvLine.Text = $"服务器 {_svc.State.Host} · 频道 {_svc.State.ChannelPort} / 游戏 {_svc.State.GamePort} / GM {_svc.State.GmPort}(https) / Web {_svc.State.WebPort}";
        SetStatus("配置已保存（client.ini / launcher.json 已同步）", true);
    }

    private void SetStatus(string text, bool? ok)
    {
        if (InvokeRequired) { BeginInvoke((MethodInvoker)(() => SetStatus(text, ok))); return; }
        _status.Text = text;
        _status.ForeColor = ok is null ? Sub : ok.Value ? Ok : Bad;
    }

    private void AppendLog(string line)
    {
        if (InvokeRequired) { BeginInvoke((MethodInvoker)(() => AppendLog(line))); return; }
        _log.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " + line + Environment.NewLine);
    }

    private void OnServicePush(JsonObject evt)
    {
        var name = evt["event"]?.ToString();
        if (name == "status")
        {
            SetStatus(evt["text"]?.ToString() ?? "", true);
        }
        else if (name == "probe")
        {
            SetStatus(evt["text"]?.ToString() ?? "", evt["ok"] is JsonValue v && bool.TryParse(v.ToString(), out var b) && b);
        }
        else if (name == "game")
        {
            var running = evt["running"]?.ToString() == "true";
            AppendLog(running ? "客户端已启动" : "客户端已退出");
        }
    }

    private void DragMove()
    {
        ReleaseCapture();
        SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _gameTimer.Stop();
        _svc.Push -= OnServicePush;
        try { _svc.StopLocalWeb(); } catch { /* 本地 web 停止失败不影响退出 */ }
        try { _svc.State.Save(); } catch { /* 关窗保存失败不影响退出 */ }
        base.OnFormClosing(e);
    }
}

// ---------------------------------------------------------------------- 设置弹窗

internal sealed class NativeSettingsDialog : Form
{
    private readonly LauncherService _svc;
    private readonly TextBox _host = new();
    private readonly NumericUpDown _chan = new(), _game = new(), _gm = new(), _web = new();
    private readonly TextBox _dir = new(), _token = new();
    private readonly ComboBox _theme = new();

    public NativeSettingsDialog(LauncherService svc)
    {
        _svc = svc;
        var st = svc.State;
        Text = "设置 · " + CoreHostInfo.AppTitle;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new Size(520, 330);
        Font = new Font("Microsoft YaHei UI", 9f);
        BackColor = Color.FromArgb(20, 24, 33);
        ForeColor = Color.FromArgb(232, 234, 240);

        var y = 16;
        Add("服务器地址", _host, ref y);
        _host.Text = st.Host;

        var portRow = new Panel { Location = new Point(110, y), Size = new Size(380, 26) };
        _chan.SetBounds(0, 0, 88, 24); _chan.Maximum = 65535; _chan.Minimum = 1; _chan.Value = st.ChannelPort;
        _game.SetBounds(94, 0, 88, 24); _game.Maximum = 65535; _game.Minimum = 1; _game.Value = st.GamePort;
        _gm.SetBounds(188, 0, 88, 24); _gm.Maximum = 65535; _gm.Minimum = 1; _gm.Value = st.GmPort;
        _web.SetBounds(282, 0, 88, 24); _web.Maximum = 65535; _web.Minimum = 1; _web.Value = st.WebPort;
        portRow.Controls.AddRange(new Control[] { _chan, _game, _gm, _web });
        Controls.Add(portRow);
        AddLabel("端口(频道/游戏/GM/Web)", 16, y);
        y += 36;

        Add("客户端目录", _dir, ref y);
        _dir.Text = st.ClientDir;
        var pick = new Button { Text = "浏览…", Location = new Point(410, y - 32), Size = new Size(80, 26), FlatStyle = FlatStyle.Flat };
        pick.FlatAppearance.BorderColor = Color.FromArgb(60, 68, 86);
        pick.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { Description = "选择客户端目录（内含 ARAD.exe）", UseDescriptionForTitle = true };
            if (dlg.ShowDialog(this) == DialogResult.OK) _dir.Text = dlg.SelectedPath;
        };
        Controls.Add(pick);
        _dir.Width = 290;

        Add("注册令牌", _token, ref y);
        _token.Text = st.RegisterToken;

        AddLabel("主题", 16, y);
        _theme.Items.AddRange(new object[] { "深色", "浅色" });
        _theme.DropDownStyle = ComboBoxStyle.DropDownList;
        _theme.SetBounds(110, y, 120, 24);
        _theme.SelectedIndex = st.Theme == "light" ? 1 : 0;
        Controls.Add(_theme);
        y += 44;

        var save = new Button { Text = "保存", Location = new Point(300, y), Size = new Size(90, 30), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(232, 196, 106), ForeColor = Color.FromArgb(20, 24, 33) };
        var cancel = new Button { Text = "取消", Location = new Point(400, y), Size = new Size(90, 30), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(26, 31, 42), ForeColor = Color.FromArgb(232, 234, 240) };
        cancel.FlatAppearance.BorderColor = Color.FromArgb(60, 68, 86);
        save.Click += (_, _) => SaveAndClose();
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        Controls.Add(save);
        Controls.Add(cancel);
        AcceptButton = save;
        CancelButton = cancel;
    }

    private void AddLabel(string text, int x, int y) =>
        Controls.Add(new Label { Text = text, Location = new Point(x, y + 3), Size = new Size(90, 22), ForeColor = Color.FromArgb(180, 186, 200) });

    private void Add(string caption, TextBox box, ref int y)
    {
        AddLabel(caption, 16, y);
        box.SetBounds(110, y, 380, 26);
        box.BackColor = Color.FromArgb(16, 19, 26);
        box.ForeColor = Color.FromArgb(232, 234, 240);
        box.BorderStyle = BorderStyle.FixedSingle;
        Controls.Add(box);
        y += 36;
    }

    private void SaveAndClose()
    {
        var patch = new JsonObject
        {
            ["host"] = _host.Text.Trim(),
            ["channelPort"] = (int)_chan.Value,
            ["gamePort"] = (int)_game.Value,
            ["gmPort"] = (int)_gm.Value,
            ["webPort"] = (int)_web.Value,
            ["clientDir"] = _dir.Text.Trim(),
            ["registerToken"] = _token.Text.Trim(),
        };
        // 服务器地址先过 CoreRules（与主登录器同一套校验与文案）
        if (CoreRules.ValidateHost(patch["host"]!.ToString()) is { } bad)
        {
            MessageBox.Show(this, bad, "设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _svc.SaveConfig(patch);
        _svc.SetTheme(_theme.SelectedIndex == 1 ? "light" : "dark");
        DialogResult = DialogResult.OK;
        Close();
    }
}

// ---------------------------------------------------------------------- 注册弹窗

internal sealed class NativeRegisterDialog : Form
{
    private readonly LauncherService _svc;
    private readonly TextBox _account = new(), _password = new(), _confirm = new();
    private readonly Label _hint = new();
    private readonly Button _ok = new();

    public string? RegisteredAccount { get; private set; }

    public NativeRegisterDialog(LauncherService svc)
    {
        _svc = svc;
        Text = "注册账号 · " + CoreHostInfo.AppTitle;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new Size(440, 250);
        Font = new Font("Microsoft YaHei UI", 9f);
        BackColor = Color.FromArgb(20, 24, 33);
        ForeColor = Color.FromArgb(232, 234, 240);

        var y = 18;
        Add("账号", _account, ref y);
        Add("密码", _password, ref y);
        _password.UseSystemPasswordChar = true;
        Add("确认密码", _confirm, ref y);
        _confirm.UseSystemPasswordChar = true;

        _hint.SetBounds(16, y, 400, 34);
        _hint.ForeColor = Color.FromArgb(138, 144, 160);
        _hint.Text = "账号 1–30 位字母/数字/下划线/减号；密码 1–256 字符";
        Controls.Add(_hint);

        _ok.Text = "注册";
        _ok.SetBounds(250, y + 40, 90, 30);
        _ok.FlatStyle = FlatStyle.Flat;
        _ok.BackColor = Color.FromArgb(232, 196, 106);
        _ok.ForeColor = Color.FromArgb(20, 24, 33);
        _ok.Click += async (_, _) => await DoRegister();
        var cancel = new Button { Text = "取消", FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(26, 31, 42), ForeColor = Color.FromArgb(232, 234, 240) };
        cancel.SetBounds(346, y + 40, 78, 30);
        cancel.FlatAppearance.BorderColor = Color.FromArgb(60, 68, 86);
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        Controls.Add(_ok);
        Controls.Add(cancel);
        AcceptButton = _ok;
        CancelButton = cancel;
    }

    private void Add(string caption, TextBox box, ref int y)
    {
        Controls.Add(new Label { Text = caption, Location = new Point(16, y + 3), Size = new Size(80, 22), ForeColor = Color.FromArgb(180, 186, 200) });
        box.SetBounds(100, y, 320, 26);
        box.BackColor = Color.FromArgb(16, 19, 26);
        box.ForeColor = Color.FromArgb(232, 234, 240);
        box.BorderStyle = BorderStyle.FixedSingle;
        Controls.Add(box);
        y += 36;
    }

    private async Task DoRegister()
    {
        _ok.Enabled = false;
        _hint.ForeColor = Color.FromArgb(180, 186, 200);
        _hint.Text = "正在提交注册…";
        try
        {
            var r = await _svc.RegisterAsync(_account.Text.Trim(), _password.Text, _confirm.Text);
            var ok = r["ok"] is JsonValue v && bool.TryParse(v.ToString(), out var b) && b;
            _hint.Text = r["message"]?.ToString() ?? "";
            _hint.ForeColor = ok ? Color.FromArgb(96, 200, 130) : Color.FromArgb(226, 108, 108);
            if (ok)
            {
                RegisteredAccount = _account.Text.Trim();
                DialogResult = DialogResult.OK;
            }
        }
        catch (Exception ex)
        {
            _hint.Text = "注册失败：" + ex.Message;
            _hint.ForeColor = Color.FromArgb(226, 108, 108);
        }
        finally
        {
            _ok.Enabled = true;
        }
    }
}
