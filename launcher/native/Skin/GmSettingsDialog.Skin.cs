using System.Drawing.Drawing2D;
using S5A9LauncherUI.Controls;

namespace S5A9LauncherUI;

/// <summary>GM 设置对话框（皮肤版）：演示弹窗也走同一套 token / DPI / 自绘按钮。</summary>
public sealed class GmSettingsDialog : SkinForm
{
    private const int W = 520, H = 344;
    private readonly List<(Label lbl, SkinField box)> _rows = new();

    public GmSettingsDialog(string host, string port, string token, string registerToken)
    {
        Text = "GM 设置";
        TitleText = "GM 工作台 23103 · 连接与令牌";
        ClientSize = new Size(W, H);
        ShowInTaskbar = false;
        MaximizeBox = false;
        MinimizeBox = false;

        int y = 92;
        AddRow("服务器地址", host, ref y, false);
        AddRow("GM 端口", port, ref y, false);
        AddRow("GM 令牌", token, ref y, true);
        AddRow("注册令牌", registerToken, ref y, true);

        var save = new SkinButton { Text = "保存", Role = BtnRole.Primary, Glyph = Glyph.Check };
        save.SetBounds(W - 24 - 96, H - 24 - 34, 96, 34);
        save.Click += (_, _) => { DialogResult = DialogResult.OK; Close(); };

        var cancel = new SkinButton { Text = "取消", Role = BtnRole.Secondary, Glyph = Glyph.Close };
        cancel.SetBounds(W - 24 - 96 - 10 - 90, H - 24 - 34, 90, 34);
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        Controls.Add(save);
        Controls.Add(cancel);
        CancelButton = null;
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); } };
    }

    private void AddRow(string label, string value, ref int y, bool secret)
    {
        var lbl = new Label
        {
            Text = label, AutoSize = false, BackColor = Color.Transparent, Font = Fonts.Small,
            TextAlign = ContentAlignment.MiddleLeft, ForeColor = Theme.P.TextSecondary,
        };
        lbl.SetBounds(24, y + 4, 90, 22);
        var box = new SkinField { Text = value, Revealable = secret };
        if (secret) box.UseSystemPasswordChar = true;
        box.SetBounds(120, y, 376, 30);
        Controls.Add(lbl);
        Controls.Add(box);
        _rows.Add((lbl, box));
        y += 44;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        var p = Theme.P;
        var st = Dpi.Begin(g, this);
        float s = Dpi.S(this);
        float w = W, hh = H;

        Draw.Text(g, "GM 工作台连接参数", Fonts.Title, p.TextPrimary, new RectangleF(24, 46, 400, 26));
        Draw.Text(g, "令牌 = 23103 管理端口的钥匙，勿外传；保存后立即生效。", Fonts.Tiny,
            Palette.A(p.TextMuted, 235), new RectangleF(24, 68, 460, 16));
        Draw.GoldRule(g, new RectangleF(24, 86, w - 48, 1f), p.Gold, p.Dark ? 90 : 70);

        Draw.Text(g, "提示：仅在本机保存，原型不写盘。", Fonts.Tiny, Palette.A(p.TextMuted, 220),
            new RectangleF(24, hh - 24 - 34 + 8, 300, 20));

        g.Restore(st);
    }
}
