// S5A9Gen 主窗口 —— 左边填参数，右边看日志；点「生成登录器」产出 exe+ui+兜底+README+zip 并自检。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace S5A9Gen;

internal sealed partial class GenForm : Form
{
    private readonly BrandModel _m = new();
    private readonly List<(string Label, Control Input)> _binders = new();

    private TextBox _txtTitle = null!, _txtCapsule = null!, _txtLogoText = null!, _txtLogoSub = null!;
    private TextBox _txtLogoImage = null!, _txtBackground = null!;
    private TextBox _txtCardTitle = null!, _txtCardSubtitle = null!, _txtCardTagline = null!;
    private TextBox _txtNotices = null!;
    private TextBox _txtHost = null!, _txtChannel = null!, _txtGame = null!, _txtGm = null!, _txtWeb = null!;
    private ComboBox _cbTheme = null!;
    private TextBox _txtClientDir = null!, _txtFooter = null!, _txtVersion = null!, _txtCopyright = null!;
    private TextBox _txtToken = null!, _txtOutputDir = null!, _txtPreviewDir = null!;
    private CheckBox _chkRegister = null!;
    private TextBox _txtRegMinAcc = null!, _txtRegMaxAcc = null!, _txtRegMinPwd = null!, _txtRegMaxPwd = null!, _txtRegHint = null!;
    private CheckBox _chkFooter = null!;
    private TextBox _logBox = null!;
    private Label _lblState = null!;
    private Button _btnGenerate = null!, _btnOpen = null!, _btnSavePreset = null!, _btnLoadPreset = null!, _btnOpenPreview = null!;
    private CheckBox _chkNoPatch = null!;
    private bool _busy;

    public GenForm()
    {
        Text = "S5A9 登录器生成器";
        Font = new Font("Microsoft YaHei UI", 9F);
        BackColor = Color.FromArgb(23, 22, 27);
        ForeColor = Color.FromArgb(232, 230, 226);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1560, 900);
        MinimumSize = new Size(1280, 760);
        try { Icon = Icon.ExtractAssociatedIcon(Path.Combine(AppContext.BaseDirectory, "app.ico")); } catch { /* 没图标也能跑 */ }

        BuildUi();
        var defErr = GenDefaults.EnsureFile();   // 首次启动补一份 默认值.json，方便用户直接手改令牌
        LoadDefaults();
        if (defErr is not null) Log("· " + GenDefaults.FileName + " 不可写（" + defErr + "）：令牌默认值只能用界面里的值");
        BindPreviewInputs();
        Shown += (_, _) => _logBox.Text = "";
        // 品牌实时预览：首帧在窗口出来后异步初始化；缺 WebView2 运行时只影响右侧预览区
        Shown += async (_, _) => await InitPreviewAsync();
        FormClosed += (_, _) => CleanupPreview();
    }

    // ------------------------------------------------------------------ 界面

    private static Label Caption(string text) => new()
    {
        Text = text,
        AutoSize = true,
        ForeColor = Color.FromArgb(198, 194, 186),
        Margin = new Padding(0, 9, 10, 3),
        TextAlign = ContentAlignment.MiddleLeft,
    };

    private static TextBox Box(string text, bool multiline = false, int lines = 1)
    {
        var t = new TextBox
        {
            Text = text,
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.FixedSingle,
            Multiline = multiline,
            Height = multiline ? 22 * lines : 24,
            ScrollBars = multiline ? ScrollBars.Vertical : ScrollBars.None,
            BackColor = Color.FromArgb(34, 33, 40),
            ForeColor = Color.FromArgb(238, 236, 230),
            Margin = new Padding(0, 6, 0, 3),
        };
        return t;
    }

    private static Button Btn(string text, Color back, Color fore)
    {
        return new Button
        {
            Text = text,
            FlatStyle = FlatStyle.Flat,
            BackColor = back,
            ForeColor = fore,
            Height = 34,
            Width = 132,
            Margin = new Padding(0, 0, 10, 0),
            Cursor = Cursors.Hand,
        };
    }

    private void AddRow(TableLayoutPanel grid, string label, Control input)
    {
        var i = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var cap = Caption(label);
        grid.Controls.Add(cap, 0, i);
        grid.Controls.Add(input, 1, i);
        _binders.Add((label, input));
    }

    /// <summary>输入框下方的一行灰色小字（不参与预览绑定，只是说明）。</summary>
    private void AddHint(TableLayoutPanel grid, string text)
    {
        var i = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var lbl = new Label
        {
            Text = text,
            AutoSize = true,
            ForeColor = Color.FromArgb(140, 136, 128),
            Margin = new Padding(0, 0, 0, 4),
            TextAlign = ContentAlignment.MiddleLeft,
        };
        grid.Controls.Add(lbl, 1, i);
    }

    private void AddFileRow(TableLayoutPanel grid, string label, out TextBox box, string filter)
    {
        var inner = Box("");
        box = inner;
        var wrap = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, AutoSize = true, Margin = new Padding(0) };
        wrap.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        wrap.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 74));
        wrap.Controls.Add(inner, 0, 0);
        var b = Btn("浏览…", Color.FromArgb(48, 46, 55), Color.FromArgb(236, 232, 224));
        b.Width = 68; b.Height = 24; b.Margin = new Padding(6, 6, 0, 3);
        b.Click += (_, _) =>
        {
            using var dlg = new OpenFileDialog { Filter = filter, CheckFileExists = true };
            if (dlg.ShowDialog(this) == DialogResult.OK) inner.Text = dlg.FileName;
        };
        wrap.Controls.Add(b, 1, 0);
        AddRow(grid, label, wrap);
    }

    /// <summary>目录选择行（选文件夹，不是选文件）。</summary>
    private void AddDirRow(TableLayoutPanel grid, string label, out TextBox box)
    {
        var inner = Box("");
        box = inner;
        var wrap = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, AutoSize = true, Margin = new Padding(0) };
        wrap.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        wrap.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 74));
        wrap.Controls.Add(inner, 0, 0);
        var b = Btn("浏览…", Color.FromArgb(48, 46, 55), Color.FromArgb(236, 232, 224));
        b.Width = 68; b.Height = 24; b.Margin = new Padding(6, 6, 0, 3);
        b.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { UseDescriptionForTitle = true, Description = label, ShowNewFolderButton = true };
            if (Directory.Exists(inner.Text)) dlg.SelectedPath = inner.Text;
            if (dlg.ShowDialog(this) == DialogResult.OK) inner.Text = dlg.SelectedPath;
        };
        wrap.Controls.Add(b, 1, 0);
        AddRow(grid, label, wrap);
    }

    private void BuildUi()
    {
        var left = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            Padding = new Padding(18, 12, 12, 12),
            BackColor = Color.FromArgb(23, 22, 27),
        };

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 2,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(0),
            BackColor = Color.FromArgb(23, 22, 27),
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 132));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        var head = new Label
        {
            Text = "生成器参数 —— 照着参考图填，生成的登录器就长这样",
            AutoSize = true,
            Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold),
            ForeColor = Color.FromArgb(240, 206, 138),
            Margin = new Padding(0, 0, 0, 10),
        };
        grid.Controls.Add(head, 0, 0);
        grid.SetColumnSpan(head, 2);
        grid.RowCount = 1;

        AddRow(grid, "登录器标题", _txtTitle = Box(""));
        AddRow(grid, "左上角胶囊", _txtCapsule = Box("95 级 · 本地联机"));
        AddRow(grid, "Logo 大字", _txtLogoText = Box("S5A9"));
        AddRow(grid, "Logo 副标", _txtLogoSub = Box("再战魔界"));
        AddFileRow(grid, "Logo 图片", out _txtLogoImage, "图片|*.png;*.jpg;*.jpeg;*.webp|所有文件|*.*");
        AddFileRow(grid, "背景大图", out _txtBackground, "图片|*.png;*.jpg;*.jpeg;*.webp|所有文件|*.*");
        AddRow(grid, "信息卡大标题", _txtCardTitle = Box("95 级版本"));
        AddRow(grid, "信息卡副标题", _txtCardSubtitle = Box("阿拉德再启程"));
        AddRow(grid, "信息卡宣传语", _txtCardTagline = Box("巴卡尔 · 攻坚战 · 本地联机"));
        AddRow(grid, "公告列表", _txtNotices = Box("", true, 5));
        AddRow(grid, "服务器地址", _txtHost = Box("<YOUR_HOST>"));
        AddRow(grid, "频道端口", _txtChannel = Box("15100"));
        AddRow(grid, "游戏端口", _txtGame = Box("15101"));
        AddRow(grid, "GM 网页端口", _txtGm = Box("23103"));
        AddRow(grid, "本地 Web 端口", _txtWeb = Box("15104"));

        _cbTheme = new ComboBox
        {
            Dock = DockStyle.Fill,
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = Color.FromArgb(34, 33, 40),
            ForeColor = Color.FromArgb(238, 236, 230),
            Margin = new Padding(0, 6, 0, 3),
        };
        _cbTheme.Items.AddRange(new object[] { "dark 深色", "light 浅色" });
        _cbTheme.SelectedIndex = 0;
        AddRow(grid, "主题", _cbTheme);

        AddRow(grid, "客户端目录", _txtClientDir = Box(@"E:\BaiduNetdiskDownload\再战魔界-正式服客户端-20261203"));

        _chkFooter = new CheckBox
        {
            Text = "显示底部一行小字",
            Checked = true,
            AutoSize = true,
            ForeColor = Color.FromArgb(220, 216, 208),
            Margin = new Padding(0, 8, 0, 3),
        };
        AddRow(grid, "底部小字", _chkFooter);
        AddRow(grid, "底部文案", _txtFooter = Box("本地服务端 · 打开登录器自动起服 · 关闭登录器自动关服"));

        AddRow(grid, "版本号", _txtVersion = Box("1.7.0"));
        AddRow(grid, "版权年", _txtCopyright = Box("2026"));
        AddRow(grid, "注册令牌", _txtToken = Box(""));
        AddHint(grid, "默认：来自 " + GenDefaults.FileName + "，可修改（保存时写回该文件）");

        // ---- v1.22.1 注册设置（schema 与产物 launcher.json 的 register 块一致）
        _chkRegister = new CheckBox
        {
            Text = "开放自助注册",
            AutoSize = true,
            Checked = true,
            ForeColor = Color.FromArgb(232, 230, 226),
            Margin = new Padding(0, 7, 0, 3),
        };
        _chkRegister.CheckedChanged += (_, _) => SyncRegisterInputs();
        AddRow(grid, "注册开关", _chkRegister);
        AddPairRow(grid, "账号长度", out _txtRegMinAcc, out _txtRegMaxAcc);
        AddPairRow(grid, "口令长度", out _txtRegMinPwd, out _txtRegMaxPwd);
        AddRow(grid, "注册页提示", _txtRegHint = Box("", multiline: true, lines: 2));
        AddHint(grid, "同 IP 24 小时内最多 3 个账号由服务端强制（--gm-compat-register + 注册限流），改动需在服务器 unit 里调");
        AddHint(grid, "账号 1–30、口令 6–64（与服务端 AccountPasswordPolicy 对齐）；关闭开关后数值保留");

        AddDirRow(grid, "输出目录", out _txtOutputDir);
        AddHint(grid, "正式成品（zip）默认落这里；与下面的预览目录互不联动");
        AddDirRow(grid, "预览目录", out _txtPreviewDir);
        AddHint(grid, "预览/临时产物落这里（预览加载的始终是 " + PackageBuilder.PayloadDirName + "\\ui）");

        left.Controls.Add(grid);

        var right = BuildRightPane();

        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 62, Padding = new Padding(18, 12, 18, 12), BackColor = Color.FromArgb(18, 18, 22) };
        _btnGenerate = Btn("生成登录器", Color.FromArgb(226, 186, 108), Color.FromArgb(30, 26, 18));
        _btnGenerate.Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold);
        _btnGenerate.Width = 156;
        _btnGenerate.Location = new Point(0, 12);
        _btnGenerate.Click += async (_, _) => await GenerateAsync();

        // v1.22：产物默认落在 <生成器目录>\预览目录，给一个直达按钮（复用 OpenDir）
        _btnOpenPreview = Btn("打开预览目录", Color.FromArgb(48, 46, 55), Color.FromArgb(236, 232, 224));
        _btnOpenPreview.Width = 128;
        _btnOpenPreview.Location = new Point(166, 12);
        _btnOpenPreview.Click += (_, _) => OpenDir(ResolvePreviewDir());

        _btnOpen = Btn("打开输出目录", Color.FromArgb(48, 46, 55), Color.FromArgb(236, 232, 224));
        _btnOpen.Location = new Point(304, 12);
        _btnOpen.Click += (_, _) => OpenDir(_txtOutputDir.Text);

        _btnSavePreset = Btn("保存参数", Color.FromArgb(48, 46, 55), Color.FromArgb(236, 232, 224));
        _btnSavePreset.Width = 108;
        _btnSavePreset.Location = new Point(446, 12);
        _btnSavePreset.Click += (_, _) => SavePreset();

        _btnLoadPreset = Btn("载入参数", Color.FromArgb(48, 46, 55), Color.FromArgb(236, 232, 224));
        _btnLoadPreset.Width = 108;
        _btnLoadPreset.Location = new Point(564, 12);
        _btnLoadPreset.Click += (_, _) => LoadPreset();

        _chkNoPatch = new CheckBox
        {
            Text = "保留原签名（不打图标/版本，换机器也能出包）",
            AutoSize = true,
            ForeColor = Color.FromArgb(196, 190, 178),
            Location = new Point(682, 14),
            Checked = true,
        };
        var tip = new ToolTip();
        tip.SetToolTip(_chkNoPatch,
            "勾选：exe 原样进包，不重签，包内 exe 与 payload 逐字节一致（适合没有代码签名证书的机器）。\r\n"
            + "取消：改图标/版本后重新签名，需要本机有 CN=S5A9 Studio 证书或设 S5A9_SIGN_PFX + S5A9_SIGN_PWD；\r\n"
            + "签名失败会直接报错、不产出 zip。");

        _lblState = new Label
        {
            AutoSize = true,
            ForeColor = Color.FromArgb(198, 194, 186),
            Location = new Point(1030, 20),
            Text = "待生成",
        };

        bottom.Controls.Add(_btnGenerate);
        bottom.Controls.Add(_btnOpenPreview);
        bottom.Controls.Add(_btnOpen);
        bottom.Controls.Add(_btnSavePreset);
        bottom.Controls.Add(_btnLoadPreset);
        bottom.Controls.Add(_chkNoPatch);
        bottom.Controls.Add(_lblState);

        // 左表单固定 566，右预览吃掉剩余宽度：预览要够宽才看得出「和产物一致」
        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.FromArgb(23, 22, 27),
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 566));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.Margin = new Padding(0);
        right.Margin = new Padding(0);
        body.Controls.Add(left, 0, 0);
        body.Controls.Add(right, 1, 0);
        left.Resize += (_, _) => grid.Width = Math.Max(320, left.ClientSize.Width - left.Padding.Horizontal);
        left.HandleCreated += (_, _) => grid.Width = Math.Max(320, left.ClientSize.Width - left.Padding.Horizontal);

        Controls.Add(body);
        Controls.Add(bottom);
    }

    /// <summary>公告列表的出厂默认值（init 与 ApplyModelToUi 共用一份，避免两处漂移）。</summary>
    private static string DefaultNoticesText() => string.Join(Environment.NewLine, new[]
    {
        "公告|95 级版本 · 阿拉德再启程 正式开放|12-10",
        "更新|客户端三件套完整性校验已启用|12-09",
        "指南|首次进入请先在【快捷工具】里检查客户端|12-08",
        "说明|启动前请关闭其它登录器，避免端口占用|12-07",
    });

    /// <summary>v1.22.1：一行放「最小 至 最大」两个数字框（账号/口令长度用）。</summary>
    private void AddPairRow(TableLayoutPanel grid, string label, out TextBox min, out TextBox max)
    {
        min = Box("");
        max = Box("");
        foreach (var t in new[] { min, max })
        {
            t.Width = 68;
            t.TextAlign = HorizontalAlignment.Center;
            t.Margin = new Padding(0);
        }
        var flow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            Margin = new Padding(0),
            WrapContents = false,
        };
        flow.Controls.Add(min);
        flow.Controls.Add(new Label
        {
            Text = "至",
            AutoSize = true,
            ForeColor = Color.FromArgb(150, 146, 138),
            Margin = new Padding(8, 9, 8, 0),
        });
        flow.Controls.Add(max);
        flow.Controls.Add(new Label
        {
            Text = "位",
            AutoSize = true,
            ForeColor = Color.FromArgb(150, 146, 138),
            Margin = new Padding(6, 9, 0, 0),
        });
        AddRow(grid, label, flow);
    }

    /// <summary>v1.22.1：注册开关关闭时四个数字框与提示框置灰（值保留，不清零）。</summary>
    private void SyncRegisterInputs()
    {
        var on = _chkRegister.Checked;
        foreach (var t in new[] { _txtRegMinAcc, _txtRegMaxAcc, _txtRegMinPwd, _txtRegMaxPwd, _txtRegHint })
            if (t is not null) t.Enabled = on;
    }

    private void LoadDefaults()
    {
        _m.ClientDir = _txtClientDir.Text;

        // v1.22.1：正式成品默认落 <生成器目录>\输出目录，预览/临时产物落 <生成器目录>\预览目录，
        // 两者职责分开、互不联动。默认值.json 里 outputDir 存相对路径，GenDefaults 负责解析成绝对路径
        // （并把老版本写错的「预览目录」绝对路径就地迁移成「输出目录」）。
        var previewDir = Path.Combine(AppContext.BaseDirectory, GenDefaults.PreviewDirName);
        try { Directory.CreateDirectory(previewDir); } catch { /* 建不出来下面再兜 */ }
        var output = GenDefaults.LoadOutputDir();
        if (!TryCreate(output)) output = Path.Combine(AppContext.BaseDirectory, "build");
        if (!Directory.Exists(output)) TryCreate(output);
        _m.OutputDir = output;
        _txtPreviewDir.Text = previewDir;

        // 注册令牌默认值：运行时从 默认值.json 读（不编进 exe 常量，改令牌不用重编译）。
        // 最终优先级由 ApplyPresetAndMaybeGenerate 落实：preset 非空 > 默认值.json > 空。
        _m.RegisterToken = GenDefaults.LoadToken();
        // v1.22.1 注册设置：默认值.json 的 register 块（优先级：预设文件 > 默认值.json > 内置默认值）
        _m.ApplyRegisterJson(GenDefaults.LoadRegister());

        _txtOutputDir.Text = _m.OutputDir;
        _m.NoticesText = DefaultNoticesText();
        _txtNotices.Text = _m.NoticesText;
        ApplyModelToUi();
    }

    private static bool TryCreate(string dir)
    {
        try { Directory.CreateDirectory(dir); return true; }
        catch { return false; }
    }

    /// <summary>「打开预览目录」按钮的目标：固定 &lt;生成器目录&gt;\预览目录（与输出目录互不联动）。</summary>
    private string ResolvePreviewDir()
    {
        var cur = _txtPreviewDir.Text.Trim();
        if (cur.Length > 0 && Directory.Exists(cur)) return cur;
        var def = Path.Combine(AppContext.BaseDirectory, GenDefaults.PreviewDirName);
        TryCreate(def);
        return def;
    }

    /// <summary>把绝对路径缩成「相对生成器根目录」的形式（.\\预览目录\\xxx.zip），
    /// 便于用户一眼确认产物确实落在生成器文件夹内、没有写到外面去。</summary>
    internal static string RelToBase(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        try
        {
            var b = AppContext.BaseDirectory.TrimEnd('\\', '/');
            if (path.Length >= b.Length && path.StartsWith(b, StringComparison.OrdinalIgnoreCase))
            {
                var rel = path.Substring(b.Length).TrimStart('\\', '/');
                return rel.Length == 0 ? ".\\" : ".\\" + rel;
            }
        }
        catch (Exception) { }
        return path;
    }

    private void ApplyModelToUi()
    {
        _suppressPreview = true;
        _txtTitle.Text = string.IsNullOrWhiteSpace(_m.Title) ? "S5A9 登录器" : _m.Title;
        _txtCapsule.Text = _m.Capsule;
        _txtLogoText.Text = _m.LogoText;
        _txtLogoSub.Text = _m.LogoSub;
        _txtLogoImage.Text = _m.LogoImage;
        _txtBackground.Text = _m.BackgroundImage;
        _txtCardTitle.Text = _m.CardTitle;
        _txtCardSubtitle.Text = _m.CardSubtitle;
        _txtCardTagline.Text = _m.CardTagline;
        // 公告列表：预设/参数文件里的 notices 必须回填到界面，否则 ReadFromUi 会拿界面旧值把它冲掉
        _txtNotices.Text = string.IsNullOrWhiteSpace(_m.NoticesText) ? DefaultNoticesText() : _m.NoticesText;
        _txtHost.Text = _m.Host;
        _txtChannel.Text = _m.ChannelPort.ToString();
        _txtGame.Text = _m.GamePort.ToString();
        _txtGm.Text = _m.GmPort.ToString();
        _txtWeb.Text = _m.WebPort.ToString();
        _cbTheme.SelectedIndex = _m.Theme == "light" ? 1 : 0;
        _txtClientDir.Text = _m.ClientDir;
        _chkFooter.Checked = _m.FooterOn;
        _txtFooter.Text = _m.FooterText;
        _txtVersion.Text = _m.Version;
        _txtCopyright.Text = _m.Copyright;
        _txtToken.Text = _m.RegisterToken;
        _chkRegister.Checked = _m.RegisterEnabled;
        _txtRegMinAcc.Text = _m.RegMinAccount.ToString();
        _txtRegMaxAcc.Text = _m.RegMaxAccount.ToString();
        _txtRegMinPwd.Text = _m.RegMinPassword.ToString();
        _txtRegMaxPwd.Text = _m.RegMaxPassword.ToString();
        _txtRegHint.Text = _m.RegisterHint;
        SyncRegisterInputs();
        _txtOutputDir.Text = _m.OutputDir;
        _chkNoPatch.Checked = _m.NoPatch;
        _suppressPreview = false;
        QueuePreview();
    }

    private void UiToModel()
    {
        _m.Title = _txtTitle.Text.Trim();
        _m.Capsule = _txtCapsule.Text.Trim();
        _m.LogoText = _txtLogoText.Text.Trim();
        _m.LogoSub = _txtLogoSub.Text.Trim();
        _m.LogoImage = _txtLogoImage.Text.Trim();
        _m.BackgroundImage = _txtBackground.Text.Trim();
        _m.CardTitle = _txtCardTitle.Text.Trim();
        _m.CardSubtitle = _txtCardSubtitle.Text.Trim();
        _m.CardTagline = _txtCardTagline.Text.Trim();
        _m.NoticesText = _txtNotices.Text;
        _m.Host = _txtHost.Text.Trim();
        _m.ChannelPort = ParseInt(_txtChannel.Text, 15100);
        _m.GamePort = ParseInt(_txtGame.Text, 15101);
        _m.GmPort = ParseInt(_txtGm.Text, 23103);
        _m.WebPort = ParseInt(_txtWeb.Text, 15104);
        _m.Theme = _cbTheme.SelectedIndex == 1 ? "light" : "dark";
        _m.ClientDir = _txtClientDir.Text.Trim();
        _m.FooterOn = _chkFooter.Checked;
        _m.FooterText = _txtFooter.Text.Trim();
        _m.Version = _txtVersion.Text.Trim();
        _m.Copyright = _txtCopyright.Text.Trim();
        _m.RegisterToken = _txtToken.Text.Trim();
        _m.RegisterEnabled = _chkRegister.Checked;
        _m.RegMinAccount = ParseIntLoose(_txtRegMinAcc);
        _m.RegMaxAccount = ParseIntLoose(_txtRegMaxAcc);
        _m.RegMinPassword = ParseIntLoose(_txtRegMinPwd);
        _m.RegMaxPassword = ParseIntLoose(_txtRegMaxPwd);
        _m.RegisterHint = _txtRegHint.Text.Trim();
        _m.OutputDir = _txtOutputDir.Text.Trim();
        _m.NoPatch = _chkNoPatch.Checked;
    }

    private static int ParseInt(string text, int fallback) => int.TryParse(text, out var v) && v > 0 && v < 65536 ? v : fallback;

    /// <summary>v1.22.1 注册长度用：非法输入给 int.MinValue，交给 BrandModel.Validate 拦下（不静默回退）。</summary>
    private static int ParseIntLoose(TextBox? t) => int.TryParse((t?.Text ?? "").Trim(), out var v) ? v : int.MinValue;

    // ------------------------------------------------------------------ 动作

    private void Log(string line)
    {
        if (InvokeRequired)
        {
            BeginInvoke(new Action<string>(Log), line);
            return;
        }
        var text = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + line + Environment.NewLine;
        _logBox.AppendText(text);
        if (!string.IsNullOrWhiteSpace(LogFile))
        {
            try { File.AppendAllText(LogFile!, text, new UTF8Encoding(false)); } catch { /* 日志落盘失败不影响生成 */ }
        }
    }

    /// <summary>命令行模式把同一份日志落盘（验收要留证据）。</summary>
    public string? LogFile { get; set; }

    public async Task GenerateAsync()
    {
        if (_busy) return;
        UiToModel();
        var errs = _m.Validate();
        if (errs.Count > 0)
        {
            _logBox.Clear();
            foreach (var e in errs) Log("✘ " + e);
            _lblState.Text = "参数有 " + errs.Count + " 处问题，未生成";
            _lblState.ForeColor = Color.FromArgb(240, 140, 120);
            return;
        }

        _busy = true;
        _btnGenerate.Enabled = false;
        _logBox.Clear();
        _lblState.Text = "打包中…";
        _lblState.ForeColor = Color.FromArgb(240, 206, 138);
        Log("开始生成：" + _m.Title + " v" + _m.NormalizedVersion);
        Log("输出目录：" + RelToBase(_m.OutputDir) + (RelToBase(_m.OutputDir) == _m.OutputDir ? "（生成器文件夹外，由用户指定）" : "（生成器文件夹内）"));
        // 顺手把当前令牌、注册设置与输出目录写回 默认值.json（下次打开还是这次填的值；只动这三个键）
        var wTok = GenDefaults.SaveToken(_m.RegisterToken);
        if (!wTok.Ok) Log("· 写回令牌失败：" + wTok.Error);
        var wReg = GenDefaults.SaveRegister(_m.ToRegisterJson());
        if (!wReg.Ok) Log("· 写回注册设置失败：" + wReg.Error);
        var wOut = GenDefaults.SaveOutputDir(_m.OutputDir);
        if (!wOut.Ok) Log("· 写回输出目录失败：" + wOut.Error);

        var result = await Task.Run(() => PackageBuilder.Build(_m, Log));

        _busy = false;
        _btnGenerate.Enabled = true;
        LastBuildOk = result.Ok;
        if (result.Ok)
        {
            // v1.22.1：明确打出实际写入的绝对路径；实际落点 ≠ 输出目录框里的值 → 视为失败（红字）
            var actual = Path.GetFullPath(result.ZipPath);
            var actualDir = Path.GetDirectoryName(actual) ?? "";
            var wanted = Path.GetFullPath(_m.OutputDir);
            var sameDir = string.Equals(
                actualDir.TrimEnd(Path.DirectorySeparatorChar),
                wanted.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
            Log("");
            Log("已写入：" + actual);
            if (!sameDir)
            {
                _lblState.Text = "✘ 产物落点与输出目录不一致：" + actual;
                _lblState.ForeColor = Color.FromArgb(240, 140, 120);
                Log("✘ 期望目录：" + wanted + "  实际目录：" + actualDir + "（按失败处理，请检查输出目录设置）");
                LastBuildOk = false;
                return;
            }
            _lblState.Text = "✔ 生成成功：" + Path.GetFileName(actual) + "（自检 " + result.Checks.Count + " 项全过）· 已写入 " + RelToBase(actual);
            _lblState.ForeColor = Color.FromArgb(140, 214, 150);
            Log("");
            Log("自检明细：");
            foreach (var c in result.Checks) Log("  " + c);
            Log("");
            Log("包内文件与 sha256：");
            foreach (var f in result.Files) Log("  " + f.RelativePath + "  " + f.Size + " B  " + f.Sha256);
        }
        else
        {
            _lblState.Text = "✘ 生成失败（自检 " + result.Errors.Count + " 项没过）";
            _lblState.ForeColor = Color.FromArgb(240, 140, 120);
            Log("");
            Log("失败项：");
            foreach (var e in result.Errors) Log("  ✘ " + e);
            if (result.Checks.Count > 0)
            {
                Log("自检明细：");
                foreach (var c in result.Checks) Log("  " + c);
            }
        }
    }

    public bool LastBuildOk { get; private set; }

    private void SavePreset()
    {
        UiToModel();
        using var dlg = new SaveFileDialog { Filter = "参数|*.json", FileName = "s5a9-preset.json" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        File.WriteAllText(dlg.FileName, BrandModel.ToPresetJson(_m).ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        Log("已保存参数：" + dlg.FileName);
        var tokenWrite = GenDefaults.SaveToken(_m.RegisterToken);
        if (tokenWrite.Ok) Log("已写回默认令牌：" + GenDefaults.FileName);
        else Log("· 写回 " + GenDefaults.FileName + " 失败：" + tokenWrite.Error);
        var regWrite = GenDefaults.SaveRegister(_m.ToRegisterJson());
        if (regWrite.Ok) Log("已写回注册设置：" + GenDefaults.FileName);
        else Log("· 写回注册设置失败：" + regWrite.Error);
    }

    private void LoadPreset()
    {
        using var dlg = new OpenFileDialog { Filter = "参数|*.json" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            BrandModel.ApplyPresetJson(_m, File.ReadAllText(dlg.FileName, Encoding.UTF8));
            ApplyModelToUi();
            Log("已载入参数：" + dlg.FileName);
        }
        catch (Exception ex)
        {
            Log("✘ 载入参数失败：" + ex.Message);
        }
    }

    /// <summary>命令行：S5A9Gen.exe --preset x.json [--generate] [--out dir] [--shot file.png]</summary>
    public void ApplyPresetAndMaybeGenerate(string presetPath, bool generate, string? outDir)
    {
        BrandModel.ApplyPresetJson(_m, File.ReadAllText(presetPath, Encoding.UTF8));
        // 令牌优先级：preset 里写了非空值就用它，没写 / 写成空串都回落到 默认值.json
        if (string.IsNullOrWhiteSpace(_m.RegisterToken)) _m.RegisterToken = GenDefaults.LoadToken();
        if (!string.IsNullOrWhiteSpace(outDir)) _m.OutputDir = outDir!;
        if (CliNoPatch) _m.NoPatch = true;
        ApplyModelToUi();
        Log("已载入预设：" + presetPath);
        if (!generate) return;
        var t = GenerateAsync();
        t.ContinueWith(_ =>
        {
            BeginInvoke(new Action(() =>
            {
                LastBuildOk = _lblState.Text.StartsWith("✔", StringComparison.Ordinal);
                DialogResultForCli = LastBuildOk ? 0 : 1;
                Close();
            }));
        });
    }

    public int DialogResultForCli { get; private set; } = 2;

    /// <summary>命令行 --no-patch：预设载入后强制打开「保留原签名」，避免被参数文件里的 noPatch=false 覆盖。</summary>
    public bool CliNoPatch { get; set; }

    /// <summary>打开目录：v1.22.1 起**不再调 explorer/shell**（本机 explorer 外部拉起会 0xc0000142），
    /// 改为弹自己的只读目录窗口（列名称/大小/修改时间，双击文件用 shell 打开文件，双击子目录就地进入）。</summary>
    private void OpenDir(string path)
    {
        try
        {
            var target = (path ?? "").Trim().Trim('"');
            if (target.Length == 0)
            {
                _lblState.Text = "目录为空，先在对应输入框里选一个目录";
                return;
            }
            target = Path.GetFullPath(target);
            if (!Directory.Exists(target))
            {
                _lblState.Text = "目录不存在：" + RelToBase(target) + "（可先点「生成登录器」，或手动新建）";
                return;
            }
            DirBrowserForm.ShowDir(this, target, "目录内容 — " + target);
        }
        catch (Exception ex)
        {
            _lblState.Text = "打开目录失败：" + ex.Message;
        }
    }
}
