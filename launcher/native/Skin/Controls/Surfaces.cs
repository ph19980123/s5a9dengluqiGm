using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace S5A9LauncherUI.Controls;

public enum PillState { Idle, Running, Ok, Warn, Error, Info }

/// <summary>圆角玻璃卡片：标题行（金色菱形 + 标题 + 右侧信息胶囊）+ 内容区。</summary>
public sealed class Card : Panel
{
    private string _title = "";
    private string _chip = "";

    public string Title { get => _title; set { _title = value; Invalidate(); } }
    public string Chip { get => _chip; set { _chip = value; Invalidate(); } }
    /// <summary>设计值（96dpi），子控件按同一设计坐标摆放。</summary>
    public float Radius { get; set; } = 14f;
    public int HeaderHeight { get; set; } = 34;

    public Card()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint
               | ControlStyles.UserPaint
               | ControlStyles.OptimizedDoubleBuffer
               | ControlStyles.ResizeRedraw
               | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        DoubleBuffered = true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var p = Theme.P;
        var st = Dpi.Begin(g, this);
        float s = Dpi.S(this);
        float W = Width / s, H = Height / s;
        var r = new RectangleF(0.5f, 0.5f, W - 1f, H - 1f);

        Draw.Shadow(g, new RectangleF(0, 2, W, H - 2), Radius, 8, p.Dark ? 90 : 34, 3f);
        int alpha = Wallpaper.SolidCards ? 255 : p.GlassAlpha;
        Draw.FillRoundV(g, r, Radius, Palette.A(p.SurfaceRaised, alpha), Palette.A(p.Surface, alpha));

        using (var hl = new LinearGradientBrush(new RectangleF(0, 0, 1, 2), Color.FromArgb(0, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 0f))
        {
            hl.InterpolationColors = new ColorBlend(3)
            {
                Colors = new[] { Color.FromArgb(0, 255, 255, 255), Color.FromArgb(p.Dark ? 46 : 150, 255, 255, 255), Color.FromArgb(0, 255, 255, 255) },
                Positions = new[] { 0f, 0.5f, 1f },
            };
            using var clip = Draw.Round(r, Radius);
            var old = g.Clip;
            g.SetClip(clip);
            g.FillRectangle(hl, new RectangleF(Radius * 0.5f, 0, W - Radius, 1.5f));
            g.Clip = old;
        }
        Draw.StrokeRound(g, r, Radius, p.Hairline, 1f);

        if (HeaderHeight > 0)
        {
            float ty = 9f, dx = 16f;
            var dia = new PointF[]
            {
                new(dx + 4f, ty + 1.5f), new(dx + 7.5f, ty + 7.5f),
                new(dx + 4f, ty + 13.5f), new(dx + 0.5f, ty + 7.5f),
            };
            using (var pen = new Pen(Palette.A(p.Gold, 235), 1.4f) { LineJoin = LineJoin.Round })
                g.DrawPolygon(pen, dia);
            using (var br = new SolidBrush(Palette.A(p.Gold, 60)))
                g.FillPolygon(br, dia);

            Draw.Text(g, Title, Fonts.CardTitle, p.TextPrimary, new RectangleF(dx + 14, 2, W - dx - 130, 22),
                StringAlignment.Near, StringAlignment.Center);

            if (!string.IsNullOrEmpty(Chip))
            {
                var size = Draw.Measure(g, Chip, Fonts.Tiny);
                float cw = size.Width + 18, ch = 18;
                var cr = new RectangleF(W - 16 - cw, (HeaderHeight - ch) / 2f - 2, cw, ch);
                Draw.FillRound(g, cr, 9f, Palette.A(p.Gold, p.Dark ? 26 : 34));
                Draw.StrokeRound(g, cr, 9f, Palette.A(p.GoldLine, 90), 1f);
                Draw.Text(g, Chip, Fonts.Tiny, Palette.A(p.GoldBright, p.Dark ? 235 : 200), cr,
                    StringAlignment.Center, StringAlignment.Center);
            }

            using var rule = new Pen(Palette.A(p.Hairline, 200), 1f);
            g.DrawLine(rule, 16, HeaderHeight - 0.5f, W - 16, HeaderHeight - 0.5f);
        }

        g.Restore(st);
    }
}

/// <summary>状态胶囊：圆点 + 文本，颜色按语义。</summary>
public sealed class StatusPill : Control
{
    private PillState _state = PillState.Idle;
    private bool _hover;
    private readonly System.Windows.Forms.Timer _pulse = new() { Interval = 60 };
    private float _phase;

    public PillState State
    {
        get => _state;
        set
        {
            if (_state == value) return;
            _state = value;
            if (_state == PillState.Running) _pulse.Start(); else { _pulse.Stop(); _phase = 0; }
            Invalidate();
        }
    }

    public StatusPill()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint
               | ControlStyles.UserPaint
               | ControlStyles.OptimizedDoubleBuffer
               | ControlStyles.ResizeRedraw
               | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        DoubleBuffered = true;
        Font = Fonts.Small;
        Height = 24;
        _pulse.Tick += (_, _) => { _phase += 0.12f; if (_phase > MathF.PI * 2) _phase -= MathF.PI * 2; Invalidate(); };
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void Dispose(bool disposing) { if (disposing) _pulse.Dispose(); base.Dispose(disposing); }

    public (Color fg, Color dot) Colors()
    {
        var p = Theme.P;
        return _state switch
        {
            PillState.Ok => (p.Success, p.Success),
            PillState.Running => (Palette.Mix(p.Gold, p.TextPrimary, 0.35f), p.GoldBright),
            PillState.Warn => (p.Warn, p.Warn),
            PillState.Error => (p.Error, p.Error),
            PillState.Info => (p.Info, p.Info),
            _ => (p.TextSecondary, Palette.A(p.TextMuted, 220)),
        };
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var p = Theme.P;
        var st = Dpi.Begin(g, this);
        float s = Dpi.S(this);
        float W = Width / s, H = Height / s;
        var (fg, dot) = Colors();
        var size = Draw.Measure(g, Text ?? "", Font);
        float w = Math.Min(W, size.Width + 34);
        var r = new RectangleF(0.5f, 0.5f, w, H - 1f);

        Draw.FillRound(g, r, (H - 1f) / 2f, Palette.A(p.SurfaceRaised, p.Dark ? 120 : 180));
        Draw.StrokeRound(g, r, (H - 1f) / 2f, Palette.A(dot, _hover ? 130 : 74), 1f);

        float cx = 15f, cy = H / 2f;
        if (_state == PillState.Running)
        {
            float k = (MathF.Sin(_phase) + 1f) / 2f;
            using var halo = new SolidBrush(Palette.A(dot, (int)(40 + k * 70)));
            g.FillEllipse(halo, cx - 5.5f - k * 2f, cy - 5.5f - k * 2f, 11f + k * 4f, 11f + k * 4f);
        }
        using (var b = new SolidBrush(dot)) g.FillEllipse(b, cx - 3f, cy - 3f, 6f, 6f);

        Draw.Text(g, Text ?? "", Font, fg, new RectangleF(24, 0, w - 28, H));

        g.Restore(st);
    }
}
