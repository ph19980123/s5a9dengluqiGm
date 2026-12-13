using System.Drawing.Drawing2D;

namespace S5A9LauncherUI.Controls;

/// <summary>圆角输入框：内嵌原生 TextBox（保证输入法/选区/密码行为不变），外壳自绘。</summary>
public sealed class SkinField : Panel, IThemed
{
    private readonly TextBox _inner = new();
    private bool _hover, _revealHover;
    private bool _revealed;

    public TextBox Inner => _inner;
    public string Placeholder { get; set; } = "";
    public bool Revealable { get; set; }
    public float Radius { get; set; } = 8f;
    public int GlyphSize => 16;

    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string Text
    {
        get => _inner.Text;
        set
        {
            if (_inner.Text == value) return;
            _inner.Text = value;
            Invalidate();
        }
    }

    public bool UseSystemPasswordChar
    {
        get => _inner.UseSystemPasswordChar;
        set { _inner.UseSystemPasswordChar = value; _revealed = !value; Invalidate(); }
    }

    public bool ReadOnly
    {
        get => _inner.ReadOnly;
        set => _inner.ReadOnly = value;
    }

    public int MaxLength
    {
        get => _inner.MaxLength;
        set => _inner.MaxLength = value;
    }

    public SkinField()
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
        _inner.BackColor = Theme.P.FieldBg;
        _inner.ForeColor = Theme.P.TextPrimary;
        _inner.GotFocus += (_, _) => Invalidate();
        _inner.LostFocus += (_, _) => { Invalidate(); OnTextChanged(EventArgs.Empty); };
        _inner.TextChanged += (_, _) => { Invalidate(); OnTextChanged(EventArgs.Empty); };
        _inner.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape) { _inner.Parent?.Focus(); e.Handled = true; }
        };
        Controls.Add(_inner);

        MouseEnter += (_, _) => { _hover = true; Invalidate(); };
        MouseLeave += (_, _) => { _hover = false; _revealHover = false; Invalidate(); };
        MouseMove += (_, e) =>
        {
            bool over = Revealable && RevealRect().Contains(e.Location);
            if (over != _revealHover) { _revealHover = over; Cursor = over ? Cursors.Hand : Cursors.IBeam; Invalidate(); }
        };
        MouseDown += (_, e) =>
        {
            if (Revealable && RevealRect().Contains(e.Location))
            {
                _revealed = !_revealed;
                _inner.UseSystemPasswordChar = !_revealed;
                Invalidate();
                return;
            }
            _inner.Focus();
        };
        Cursor = Cursors.IBeam;
    }

    private Rectangle RevealRect()
    {
        if (!Revealable) return Rectangle.Empty;
        int size = 22;
        return new Rectangle(Width - size - 6, (Height - size) / 2, size, size);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        int padL = 11, padR = Revealable ? 32 : 11;
        int h = _inner.PreferredHeight;
        _inner.SetBounds(padL, Math.Max(2, (Height - h) / 2), Math.Max(10, Width - padL - padR), h);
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
        bool focused = _inner.Focused;
        var r = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        float rad = Math.Min(Radius, Height / 2f - 0.5f);

        if (focused)
        {
            for (int i = 3; i >= 1; i--)
            {
                using var gp = Draw.Round(new RectangleF(-i + 0.5f, -i + 0.5f, Width + i * 2f - 1f, Height + i * 2f - 1f), rad + i);
                using var pen = new Pen(Palette.A(p.FieldFocus, 18 * (4 - i)), 2f);
                g.DrawPath(pen, gp);
            }
        }

        Draw.FillRound(g, r, rad, p.FieldBg);

        // 顶边内阴影，让输入框“凹”进去
        using (var sh = new LinearGradientBrush(new RectangleF(0, 0, 1, 8), Color.FromArgb(p.Dark ? 60 : 26, 0, 0, 0), Color.Transparent, 90f))
        {
            using var clip = Draw.Round(r, rad);
            var old = g.Clip;
            g.SetClip(clip);
            g.FillRectangle(sh, new RectangleF(0, 0, Width, 8));
            g.Clip = old;
        }

        var border = focused ? p.FieldFocus : (_hover ? Palette.Mix(p.FieldBorder, p.GoldLine, 0.35f) : p.FieldBorder);
        Draw.StrokeRound(g, r, rad, border, focused ? 1.4f : 1f);

        if (string.IsNullOrEmpty(_inner.Text) && !string.IsNullOrEmpty(Placeholder))
        {
            Draw.Text(g, Placeholder, Fonts.Body, Palette.A(p.TextMuted, p.Dark ? 190 : 210),
                new RectangleF(12, 0, Width - 24, Height));
        }

        if (Revealable)
        {
            var rr = RevealRect();
            var c = _revealHover ? p.GoldBright : Palette.A(p.TextMuted, 210);
            using var pen = new Pen(c, 1.3f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            var eye = new RectangleF(rr.X + 5, rr.Y + 8, 12, 7);
            using var path = new GraphicsPath();
            path.AddArc(eye.X, eye.Y - 2.4f, eye.Width, eye.Height + 1.2f, 200, 140);
            path.AddArc(eye.X, eye.Y - 2.4f, eye.Width, eye.Height + 1.2f, 20, 140);
            g.DrawPath(pen, path);
            g.DrawEllipse(pen, eye.X + 4.6f, eye.Y + 2.2f, 2.8f, 2.8f);
            if (!_revealed)
            {
                g.DrawLine(pen, rr.X + 4, rr.Bottom - 5, rr.Right - 4, rr.Y + 5);
            }
        }
    }
}
