// v1.8 弹窗：注册账号 / 修改密码（皮肤版，覆盖原 AccountDialog）
//   注册：失焦 300ms 防抖 → 单账号查询预检（GET /api/accounts?account=）
//   改密：多一个「旧密码」字段（先过 15101 原生握手，再带 oldPassword 提交）
// 注意：Program.cs 全在全局命名空间，这里也保持全局，避免 CS0246。
using System.Text.RegularExpressions;

/// <summary>单账号预检结果：Exists=null 表示查询失败（网络/令牌问题），Error 里放原因。</summary>
internal readonly record struct AccountPrecheck(bool? Exists, int Revision, string? Error);

internal sealed class AccountDialog : S5A9LauncherUI.Controls.SkinForm
{
    private readonly bool _change;
    private readonly S5A9LauncherUI.Controls.SkinField _acc = new();
    private readonly S5A9LauncherUI.Controls.SkinField _old = new();
    private readonly S5A9LauncherUI.Controls.SkinField _new = new();
    private readonly S5A9LauncherUI.Controls.SkinField _confirm = new();
    private readonly Label _err = new();
    private readonly Label _hint = new();
    private readonly System.Windows.Forms.Timer _debounce = new() { Interval = 300 };
    private int _checkSeq;

    public string Account => _acc.Text.Trim();
    public string OldPassword => _old.Text;
    public string NewPassword => _new.Text;

    /// <summary>v1.8：注册模式的失焦预检回调（返回 null 表示不预检）。改密模式不用。</summary>
    public Func<string, Task<AccountPrecheck>>? Precheck { get; set; }

    public AccountDialog(bool changeMode, string account, bool dark)
    {
        _change = changeMode;
        S5A9LauncherUI.Theme.Set(dark);
        Text = changeMode ? "修改密码 · " + Program.AppTitle : "注册账号 · " + Program.AppTitle;
        TitleText = changeMode ? "修改密码" : "注册账号";
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        // 改密模式多一行「旧密码」，窗口跟着长高 40（520×340），避免按钮被裁
        ClientSize = new Size(520, changeMode ? 340 : 300);
        AutoScaleMode = AutoScaleMode.None;
        BackColor = S5A9LauncherUI.Theme.P.BgBase;

        Shown += (_, _) =>
        {
            Activate();
            BringToFront();
            var old = TopMost;
            TopMost = true;
            TopMost = old;
            Activate();
            _acc.Inner.Focus();
            _acc.Inner.SelectAll();
        };

        int y = 52;
        AddRow("账　号", _acc, ref y, "accInput");
        if (changeMode) AddRow("旧密码", _old, ref y, "oldPwInput");
        AddRow(changeMode ? "新密码" : "密　码", _new, ref y, "newPwInput");
        AddRow("确认密码", _confirm, ref y, "confirmPwInput");
        _acc.Text = account;

        _hint.Text = changeMode
            ? "先校验旧密码（15101 原生握手）→ 读 revision → 提交；只改登录口令，不动存档"
            : "账号 1–30 位字母/数字/下划线/减号；密码 6–64 个字符";
        _hint.AutoSize = false;
        _hint.BackColor = Color.Transparent;
        _hint.Font = S5A9LauncherUI.Fonts.Tiny;
        _hint.ForeColor = S5A9LauncherUI.Theme.P.TextMuted;
        _hint.Name = "hintLabel";
        _hint.AccessibleName = "hintLabel";
        _hint.SetBounds(28, y, 464, 18);
        Controls.Add(_hint);
        y += 26;

        _err.AutoSize = false;
        _err.BackColor = Color.Transparent;
        _err.Font = S5A9LauncherUI.Fonts.Small;
        _err.ForeColor = S5A9LauncherUI.Theme.P.Error;
        _err.Name = "errorLabel";
        _err.AccessibleName = "errorLabel";
        _err.SetBounds(28, y, 464, 18);
        Controls.Add(_err);
        y += 30;

        var ok = new S5A9LauncherUI.Controls.SkinButton
        {
            Text = changeMode ? "确认改密" : "注 册",
            Role = S5A9LauncherUI.Controls.BtnRole.Primary,
            Glyph = changeMode ? S5A9LauncherUI.Glyph.Key : S5A9LauncherUI.Glyph.UserPlus,
            Name = "okButton",
            AccessibleName = "okButton",
        };
        ok.SetBounds(268, y, 110, 34);
        ok.Click += (_, _) => OnOk();
        Controls.Add(ok);

        var cancel = new S5A9LauncherUI.Controls.SkinButton
        {
            Text = "取消",
            Role = S5A9LauncherUI.Controls.BtnRole.Secondary,
            Glyph = S5A9LauncherUI.Glyph.Close,
            Name = "cancelButton",
            AccessibleName = "cancelButton",
        };
        cancel.SetBounds(386, y, 106, 34);
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        Controls.Add(cancel);

        // v1.8 失焦预检：改密模式不做（改密本来就要读 revision，没必要提前查）
        if (!changeMode)
        {
            _acc.Inner.Leave += (_, _) =>
            {
                if (Precheck is null) return;
                _debounce.Stop();
                _debounce.Start();
            };
            _debounce.Tick += async (_, _) =>
            {
                _debounce.Stop();
                await RunPrecheckAsync();
            };
        }

        // 皮肤按钮不是 IButtonControl，回车/ESC 自己接（UIA 点 okButton 仍然走 OnOk）
        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); }
            else if (e.KeyCode == Keys.Enter) { OnOk(); }
        };
        RefreshTheme();
        _err.ForeColor = S5A9LauncherUI.Theme.P.Error;
    }

    /// <summary>失焦 300ms 防抖后做一次单账号查询；结果写状态行（输入变了就丢弃旧结果）。</summary>
    private async Task RunPrecheckAsync()
    {
        if (Precheck is null) return;
        var acc = Account;
        if (!Regex.IsMatch(acc, @"^[A-Za-z0-9_\-]{1,30}$")) return;   // 格式都不对就不打扰服务端
        var seq = ++_checkSeq;
        _hint.ForeColor = S5A9LauncherUI.Theme.P.TextMuted;
        _hint.Text = "正在检查账号 " + acc + " 是否已被注册…";
        try
        {
            var r = await Precheck(acc);
            if (seq != _checkSeq) return;                            // 用户又改了账号，这轮结果作废
            if (!r.Exists.HasValue)
            {
                _hint.Text = "预检没成功：" + (r.Error ?? "未知原因") + "（点 [注册] 时服务端还会再判一次）";
                return;
            }
            if (r.Exists.Value)
            {
                _err.Text = "账号 " + acc + " 已存在（revision=" + r.Revision + "），请换一个或直接登录";
                _hint.Text = "已存在：服务端不会覆盖原密码，点 [注册] 也不会提交";
            }
            else
            {
                _err.Text = "";
                _hint.Text = "账号 " + acc + " 可用（服务端返回 404）";
            }
        }
        catch (Exception ex)
        {
            if (seq == _checkSeq) _hint.Text = "预检失败：" + ex.Message;
        }
    }

    private void AddRow(string label, S5A9LauncherUI.Controls.SkinField field, ref int y, string name)
    {
        var l = new Label
        {
            Text = label,
            AutoSize = false,
            BackColor = Color.Transparent,
            Font = S5A9LauncherUI.Fonts.Small,
            ForeColor = S5A9LauncherUI.Theme.P.TextSecondary,
            Name = name + "Label",
            AccessibleName = name + "Label",
        };
        l.SetBounds(28, y + 6, 80, 20);
        Controls.Add(l);
        field.SetBounds(112, y, 380, 32);
        field.Inner.Name = name;
        field.AccessibleName = name;
        field.Inner.AccessibleName = name;
        field.Inner.UseSystemPasswordChar = !name.StartsWith("acc", StringComparison.Ordinal);
        field.Revealable = true;
        Controls.Add(field);
        y += 40;
    }

    private void OnOk()
    {
        var acc = Account;
        if (acc.Length == 0) { _err.Text = "请填写账号"; return; }
        if (!Regex.IsMatch(acc, @"^[A-Za-z0-9_\-]{1,30}$")) { _err.Text = "账号只能 1–30 位字母/数字/下划线/减号"; return; }
        if (_change && OldPassword.Length == 0) { _err.Text = "请填写旧密码（只用于本地校验旧口令，不写日志）"; return; }
        if (NewPassword.Length < 6 || NewPassword.Length > 64) { _err.Text = "密码需 6–64 个字符"; return; }
        if (NewPassword != _confirm.Text) { _err.Text = "两次输入的密码不一致"; return; }
        if (_change && string.Equals(OldPassword, NewPassword, StringComparison.Ordinal))
        {
            _err.Text = "新密码和旧密码一样，改密没有意义"; return;
        }
        DialogResult = DialogResult.OK;
        Close();
    }
}
