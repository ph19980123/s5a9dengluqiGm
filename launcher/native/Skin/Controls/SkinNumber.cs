using System.Drawing.Drawing2D;
using System.Globalization;

namespace S5A9LauncherUI.Controls;

/// <summary>圆角数字框：内嵌原生 TextBox + 自绘上下步进按钮（等价 NumericUpDown 的行为）。</summary>
public sealed class SkinNumber : Panel, IThemed
{
    private readonly TextBox _inner = new();
    private bool _hover, _hoverUp, _hoverDown, _focus;

    public int Minimum { get; set; } = 1;
    public int Maximum { get; set; } = 65535;
    public TextBox Inner => _inner;
    public float Radius { get; set; } = 8f;
    public event EventHandler? ValueChanged;

    private int _value = 1;
    public int Value
    {
        get => _value;
        set
        {
            int v = Math.Clamp(value, Minimum, Maximum);
            if (v == _value && _inner.Text == v.ToString(CultureInfo.InvariantCulture)) return;
            _value = v;
            _inner.Text = v.ToString(CultureInfo.InvariantCulture);
            ValueChanged?.Invoke(this, EventArgs.Empty);
            Invalidate();
        }
    }

    public SkinNumber()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint
               | ControlStyles.UserPaint
               | ControlStyles.OptimizedDoubleBuffer
               | ControlStyles.ResizeRedraw
               | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        DoubleBuffered = true;

        _inner.BorderStyle = BorderStyle.None;
        _inner.Font = Fonts.Body;
        _inner.TextAlign = HorizontalAlignment.Left;
        _inner.BackColor = Theme.P.FieldBg;
        _inner.ForeColor = Theme.P.TextPrimary;
        _inner.Text = _value.ToString(CultureInfo.InvariantCulture);
        _inner.GotFocus += (_, _) => { _focus = true; Invalidate(); };
        _inner.LostFocus += (_, _) => { _focus = false; Commit(); Invalidate(); };
        _inner.TextChanged += (_, _) => Invalidate();
        _inner.KeyDown += Inner_KeyDown;
        _inner.MouseWheel += (_, e) => { Value += Math.Sign(e.Delta); };
        Controls.Add(_inner);

        MouseEnter += (_, _) => { _hover = true; Invalidate(); };
        MouseLeave += (_, _) => { _hover = _hoverUp = _hoverDown = false; Invalidate(); };
        MouseMove += (_, e) =>
        {
            var (up, down) = StepRects();
            bool u = up.Contains(e.Location), d = down.Contains(e.Location);
            if (u != _hoverUp || d != _hoverDown) { _hoverUp = u; _hoverDown = d; Cursor = (u || d) ? Cursors.Hand : Cursors.IBeam; Invalidate(); }
        };
        MouseDown += (_, e) =>
        {
            var (up, down) = StepRects();
            if (up.Contains(e.Location)) { Value++; return; }
            if (down.Contains(e.Location)) { Value--; return; }
            _inner.Focus();
            _inner.SelectAll();
        };
    }

    private (Rectangle up, Rectangle down) StepRects()
    {
        int w = 22;
        int h = Height / 2;
        return (new Rectangle(Width - w, 0, w, h), new Rectangle(Width - w, h, w, Height - h));
    }

    private void Inner_KeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.KeyCode)
        {
            case Keys.Up: Value++; e.Handled = true; break;
            case Keys.Down: Value--; e.Handled = true; break;
            case Keys.Enter: Commit(); e.Handled = true; break;
            case Keys.Escape: _inner.Text = _value.ToString(CultureInfo.InvariantCulture); e.Handled = true; break;
        }
    }

    private void Commit()
    {
        if (int.TryParse(_inner.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            Value = v;
        else
            _inner.Text = _value.ToString(CultureInfo.InvariantCulture);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        int h = _inner.PreferredHeight;
        _inner.SetBounds(11, Math.Max(2, (Height - h) / 2), Math.Max(10, Width - 11 - 26), h);
    }

    public void ApplyTheme()
    {
        var p = Theme.P;
        _inner.BackColor = p.FieldBg;
        _inner.ForeColor = p.TextPrimary;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var p = Theme.P;
        var r = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        float rad = Math.Min(Radius, Height / 2f - 0.5f);

        if (_focus)
        {
            for (int i = 3; i >= 1; i--)
            {
                using var gp = Draw.Round(new RectangleF(-i + 0.5f, -i + 0.5f, Width + i * 2f - 1f, Height + i * 2f - 1f), rad + i);
                using var pen = new Pen(Palette.A(p.FieldFocus, 18 * (4 - i)), 2f);
                g.DrawPath(pen, gp);
            }
        }

        Draw.FillRound(g, r, rad, p.FieldBg);

        var (up, down) = StepRects();
        var col = Palette.A(p.TextMuted, 220);
        if (_hoverUp) Draw.FillRound(g, new RectangleF(up.X + 3, up.Y + 2, up.Width - 5, up.Height - 3), 4f, Palette.A(p.Gold, 28));
        if (_hoverDown) Draw.FillRound(g, new RectangleF(down.X + 3, down.Y + 1, down.Width - 5, down.Height - 3), 4f, Palette.A(p.Gold, 28));
        using (var pen = new Pen(_hoverUp ? p.GoldBright : col, 1.3f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        {
            float cx = up.X + up.Width / 2f, cy = up.Y + up.Height / 2f;
            g.DrawLines(pen, new[] { new PointF(cx - 3.4f, cy + 1.8f), new PointF(cx, cy - 2.2f), new PointF(cx + 3.4f, cy + 1.8f) });
            cx = down.X + down.Width / 2f; cy = down.Y + down.Height / 2f;
            g.DrawLines(pen, new[] { new PointF(cx - 3.4f, cy - 1.8f), new PointF(cx, cy + 2.2f), new PointF(cx + 3.4f, cy - 1.8f) });
        }

        var border = _focus ? p.FieldFocus : (_hover ? Palette.Mix(p.FieldBorder, p.GoldLine, 0.35f) : p.FieldBorder);
        Draw.StrokeRound(g, r, rad, border, _focus ? 1.4f : 1f);
    }
}
