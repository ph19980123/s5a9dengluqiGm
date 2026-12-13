using System.Drawing.Drawing2D;

namespace S5A9LauncherUI.Controls;

/// <summary>自绘复选框（替代原生 CheckBox，去掉系统样式）。</summary>
public sealed class SkinCheck : Control
{
    private bool _checked;
    private bool _hover;

    public bool Checked
    {
        get => _checked;
        set { if (_checked == value) return; _checked = value; Invalidate(); OnCheckedChanged(EventArgs.Empty); }
    }

    public event EventHandler? CheckedChanged;
    private void OnCheckedChanged(EventArgs e) => CheckedChanged?.Invoke(this, e);

    public SkinCheck()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint
               | ControlStyles.UserPaint
               | ControlStyles.OptimizedDoubleBuffer
               | ControlStyles.ResizeRedraw
               | ControlStyles.SupportsTransparentBackColor
               | ControlStyles.Selectable, true);
        BackColor = Color.Transparent;
        DoubleBuffered = true;
        Cursor = Cursors.Hand;
        Font = Fonts.Body;
        TabStop = true;
        Height = 24;
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnClick(EventArgs e) { Checked = !Checked; base.OnClick(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space) { Checked = !Checked; e.Handled = true; }
        base.OnKeyDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var p = Theme.P;
        int box = 17;
        float y = (Height - box) / 2f;
        var r = new RectangleF(0.5f, y + 0.5f, box, box);

        if (_checked)
        {
            Draw.FillRoundV(g, r, 5f, Palette.Mix(p.Gold, Color.White, 0.1f), p.GoldDeep);
            Draw.StrokeRound(g, r, 5f, Palette.A(p.GoldBright, 220), 1f);
            using var pen = new Pen(p.OnGold, 1.9f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            g.DrawLines(pen, new[]
            {
                new PointF(r.X + 4f, r.Y + 8.6f),
                new PointF(r.X + 7.2f, r.Y + 11.8f),
                new PointF(r.X + 13.2f, r.Y + 5.2f),
            });
        }
        else
        {
            Draw.FillRound(g, r, 5f, p.Dark ? Palette.Mix(p.FieldBg, Color.Black, 0.05f) : Color.White);
            var bd = _hover ? Palette.Mix(p.FieldBorder, p.GoldLine, 0.5f) : p.FieldBorder;
            Draw.StrokeRound(g, r, 5f, bd, 1f);
        }

        if (Focused)
        {
            using var fp = Draw.Round(new RectangleF(r.X - 2f, r.Y - 2f, r.Width + 4f, r.Height + 4f), 7f);
            using var pen = new Pen(Palette.A(p.GoldBright, 130), 1f) { DashStyle = DashStyle.Dot };
            g.DrawPath(pen, fp);
        }

        Draw.Text(g, Text ?? "", Font, _hover || _checked ? p.TextPrimary : p.TextSecondary,
            new RectangleF(box + 8, 0, Math.Max(10, Width - box - 8), Height));
    }
}
