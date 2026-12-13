using System.Drawing.Drawing2D;

namespace S5A9LauncherUI.Controls;

public enum BtnRole
{
    Primary,     // 金色渐变，主行动（开始游戏）
    Secondary,   // 深色底 + 描边，常规操作
    Accent,      // 深红底 + 金边，GM / 账号类操作
    Ghost,       // 无底线框，悬停才出现底色
    Chip,        // 标题栏小胶囊
    Window,      // 窗口按钮（最小化）
    WindowClose, // 关闭按钮（悬停红）
}

/// <summary>全自绘按钮：normal / hover / pressed / disabled / focus 五态。</summary>
public sealed class SkinButton : Control
{
    private bool _hover, _down, _focus;

    public BtnRole Role { get; set; } = BtnRole.Secondary;
    public Glyph Glyph { get; set; } = Glyph.None;
    public bool IconOnly { get; set; }
    public float Radius { get; set; } = 9f;
    public bool Emphasized { get; set; }

    public SkinButton()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint
               | ControlStyles.UserPaint
               | ControlStyles.OptimizedDoubleBuffer
               | ControlStyles.ResizeRedraw
               | ControlStyles.SupportsTransparentBackColor
               | ControlStyles.Selectable, true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        TabStop = true;
        Font = Fonts.Button;
        DoubleBuffered = true;
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _down = true; Focus(); Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { _focus = true; Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { _focus = false; Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

    /// <summary>v1.8：自绘按钮默认在 UIA 里只是一个 Pane，脚本点不到。这里把它暴露成真正的
    /// PushButton（带 DefaultAction），UIA 的 InvokePattern 会落到 DoDefaultAction → PerformClick。</summary>
    protected override AccessibleObject CreateAccessibilityInstance() => new SkinButtonAccessibleObject(this);

    private sealed class SkinButtonAccessibleObject : ControlAccessibleObject
    {
        private readonly SkinButton _owner;

        public SkinButtonAccessibleObject(SkinButton owner) : base(owner) => _owner = owner;

        public override string? Name
        {
            get => string.IsNullOrEmpty(_owner.AccessibleName) ? (_owner.Text ?? "") : _owner.AccessibleName;
            set => base.Name = value;
        }

        public override AccessibleRole Role => AccessibleRole.PushButton;

        public override string? DefaultAction => "按下";

        public override AccessibleStates State
        {
            get
            {
                var s = base.State | AccessibleStates.Focusable;
                if (!_owner.Enabled) s |= AccessibleStates.Unavailable;
                return s;
            }
        }

        public override void DoDefaultAction()
        {
            if (!_owner.Enabled || !_owner.IsHandleCreated) return;
            try { _owner.BeginInvoke(new Action(_owner.PerformClick)); } catch { }
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Space or Keys.Enter)
        {
            _down = true;
            Invalidate();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Space or Keys.Enter)
        {
            _down = false;
            Invalidate();
            OnClick(EventArgs.Empty);
            e.Handled = true;
        }
        base.OnKeyUp(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var p = Theme.P;
        bool on = Enabled;
        var r = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        float rad = Math.Min(Radius, Height / 2f - 0.5f);
        bool pressed = _down && on;
        bool hover = _hover && on;

        // 主色/语义按角色分区
        Color bgTop, bgBottom, border, fg;
        switch (Role)
        {
            case BtnRole.Primary:
                bgTop = p.Dark ? Palette.Mix(p.GoldBright, p.Gold, 0.15f) : Palette.Mix(p.Gold, p.GoldBright, 0.25f);
                bgBottom = p.Dark ? p.Gold : p.GoldDeep;
                border = Palette.A(p.GoldBright, p.Dark ? 200 : 160);
                fg = p.OnGold;
                if (hover) { bgTop = Palette.Mix(bgTop, Color.White, 0.12f); bgBottom = Palette.Mix(bgBottom, Color.White, 0.08f); }
                if (pressed) { bgTop = Palette.Mix(bgTop, Color.Black, 0.14f); bgBottom = Palette.Mix(bgBottom, Color.Black, 0.10f); }
                break;
            case BtnRole.Accent:
                // 浅色：羊皮纸上用极淡深红底（Mix 0.72/0.66）+ #6E1D1D 字色，实测 6.55:1 / 5.73:1（AA 合格）
                bgTop = p.Dark ? Palette.Mix(p.Crimson, Color.Black, 0.15f) : Palette.Mix(p.Crimson, Color.White, 0.72f);
                bgBottom = p.Dark ? Palette.Mix(p.CrimsonDeep, Color.Black, 0.1f) : Palette.Mix(p.Crimson, Color.White, 0.66f);
                border = p.Dark ? Palette.A(p.GoldLine, 120) : Palette.A(p.Crimson, 170);
                // 浅色主题：字色/描边用 #6E1D1D 系深红（设计稿 CrimsonBright 对比度仅 2.88，禁止作小字）
                fg = p.Dark ? p.TextPrimary : p.Crimson;
                if (hover) { bgTop = Palette.Mix(bgTop, p.Gold, 0.10f); border = Palette.A(p.GoldLine, 200); }
                if (pressed) { bgTop = Palette.Mix(bgTop, Color.Black, 0.15f); bgBottom = Palette.Mix(bgBottom, Color.Black, 0.12f); }
                break;
            case BtnRole.Ghost:
                bgTop = bgBottom = hover ? Palette.A(p.Gold, p.Dark ? 26 : 34) : Color.Transparent;
                border = Color.Transparent;
                fg = hover ? p.GoldBright : p.TextSecondary;
                break;
            case BtnRole.Chip:
                bgTop = bgBottom = hover ? Palette.A(p.Gold, p.Dark ? 34 : 40) : Palette.A(p.SurfaceRaised, p.Dark ? 150 : 190);
                border = Palette.A(p.GoldLine, hover ? 130 : 70);
                fg = hover ? p.GoldBright : p.TextSecondary;
                break;
            case BtnRole.Window:
                bgTop = bgBottom = hover ? Palette.A(p.Gold, p.Dark ? 30 : 34) : Color.Transparent;
                border = Color.Transparent;
                fg = hover ? p.TextPrimary : p.TextMuted;
                break;
            case BtnRole.WindowClose:
                bgTop = bgBottom = hover ? Palette.A(p.Error, p.Dark ? 210 : 230) : Color.Transparent;
                border = Color.Transparent;
                fg = hover ? (p.Dark ? Color.White : Color.White) : p.TextMuted;
                break;
            default: // Secondary
                bgTop = p.Dark ? Palette.Mix(p.BtnBg, Color.White, 0.03f) : p.BtnBg;
                bgBottom = p.Dark ? Palette.Mix(p.BtnBg, Color.Black, 0.10f) : Palette.Mix(p.BtnBg, Color.Black, 0.03f);
                border = Palette.A(p.Border, p.Dark ? 210 : 200);
                fg = p.TextPrimary;
                if (hover) { bgTop = p.BtnHover; bgBottom = Palette.Mix(p.BtnHover, Color.Black, 0.06f); border = Palette.A(p.GoldLine, 150); }
                if (pressed) { bgTop = p.BtnPressed; bgBottom = p.BtnPressed; }
                break;
        }

        if (!on)
        {
            bgTop = p.Dark ? Palette.Mix(p.SurfaceAlt, Color.Black, 0.05f) : Palette.Mix(p.SurfaceAlt, Color.Black, 0.02f);
            bgBottom = bgTop;
            border = Palette.A(p.Border, 120);
            fg = p.TextDisabled;
        }

        // 底：主按钮带一点点外发光，其余按钮落地投影
        if (on && Role is BtnRole.Primary)
        {
            for (int i = 3; i >= 1; i--)
            {
                using var gp = Draw.Round(new RectangleF(-i + 0.5f, -i + 1f, Width + i * 2f - 1f, Height + i * 2f - 1f), rad + i);
                using var pen = new Pen(Palette.A(p.Gold, 16 * (4 - i)), 2f);
                g.DrawPath(pen, gp);
            }
        }

        if (bgTop.A > 0 || bgBottom.A > 0)
        {
            if (bgTop == bgBottom) Draw.FillRound(g, r, rad, bgTop);
            else Draw.FillRoundV(g, r, rad, bgTop, bgBottom);

            // 顶部 1px 高光，做出金属边缘
            if (on && Role is BtnRole.Primary or BtnRole.Secondary or BtnRole.Accent)
            {
                var hl = new RectangleF(r.X + rad * 0.6f, r.Y + 1f, r.Width - rad * 1.2f, 1.2f);
                using var b = new LinearGradientBrush(new RectangleF(hl.X - 1, hl.Y, hl.Width + 2, 2),
                    Color.FromArgb(0, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 0f);
                b.InterpolationColors = new ColorBlend(3)
                {
                    Colors = new[] { Color.FromArgb(0, 255, 255, 255), Color.FromArgb(p.Dark ? 60 : 150, 255, 255, 255), Color.FromArgb(0, 255, 255, 255) },
                    Positions = new[] { 0f, 0.5f, 1f },
                };
                g.FillRectangle(b, hl);
            }
        }

        if (border.A > 0) Draw.StrokeRound(g, r, rad, border, 1f);

        if (_focus && ShowFocusCue)
        {
            using var fp = Draw.Round(new RectangleF(1.5f, 1.5f, Width - 3f, Height - 3f), Math.Max(1f, rad - 1));
            using var pen = new Pen(Palette.A(p.GoldBright, 150), 1f) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dot };
            g.DrawPath(pen, fp);
        }

        // 内容
        float dy = pressed ? 1f : 0f;
        var textRect = new RectangleF(0, dy, Width, Height);
        string text = Text ?? "";

        if (IconOnly || (Glyph != Glyph.None && string.IsNullOrEmpty(text)))
        {
            float gs = Math.Min(Width, Height) * (Role == BtnRole.Window || Role == BtnRole.WindowClose ? 0.46f : 0.44f);
            gs = Math.Max(10f, gs);
            var gb = new RectangleF((Width - gs) / 2f, (Height - gs) / 2f + dy, gs, gs);
            Glyphs.Paint(g, Glyph, gb, fg, Role is BtnRole.Window or BtnRole.WindowClose ? 1.35f : 1.55f);
        }
        else if (Glyph != Glyph.None)
        {
            var size = Draw.Measure(g, text, Font);
            float icon = Math.Min(16f, Height * 0.5f);
            float gap = 7f;
            float total = icon + gap + size.Width;
            float x = (Width - total) / 2f;
            if (Role is BtnRole.Primary) x = Math.Max(12f, x);
            Glyphs.Paint(g, Glyph, new RectangleF(x, (Height - icon) / 2f + dy, icon, icon), fg, 1.5f);
            Draw.Text(g, text, Font, fg, new RectangleF(x + icon + gap, dy, size.Width + 4, Height));
        }
        else
        {
            Draw.Text(g, text, Font, fg, textRect, StringAlignment.Center, StringAlignment.Center);
        }
    }

    public bool ShowFocusCue { get; set; } = true;

    /// <summary>等价 Button.PerformClick()（Control 本身不提供）。</summary>
    public void PerformClick()
    {
        if (Enabled) OnClick(EventArgs.Empty);
    }
}
