using System.Drawing.Drawing2D;

namespace S5A9LauncherUI.Controls;

/// <summary>细进度条：忙时跑一段金色流光（等价 Marquee），闲时隐藏或显示进度。</summary>
public sealed class SkinProgress : Control
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 16 };
    private float _pos;
    private bool _active;
    private double _value;

    public bool Active
    {
        get => _active;
        set
        {
            if (_active == value) return;
            _active = value;
            if (_active) _timer.Start(); else _timer.Stop();
            Invalidate();
        }
    }

    /// <summary>0-100；&lt;0 表示不确定进度（Marquee）。</summary>
    public double Value
    {
        get => _value;
        set { _value = value; Invalidate(); }
    }

    public SkinProgress()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint
               | ControlStyles.UserPaint
               | ControlStyles.OptimizedDoubleBuffer
               | ControlStyles.ResizeRedraw
               | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        DoubleBuffered = true;
        Height = 4;
        _timer.Tick += (_, _) =>
        {
            _pos += 0.018f;
            if (_pos > 1.6f) _pos = -0.6f;
            Invalidate();
        };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var p = Theme.P;
        var r = new RectangleF(0, 0.5f, Width, Math.Max(2f, Height - 1f));
        Draw.FillRound(g, r, r.Height / 2f, Palette.A(p.FieldBorder, p.Dark ? 120 : 90));

        if (_value >= 0 && !_active)
        {
            float w = (float)(r.Width * Math.Clamp(_value / 100.0, 0, 1));
            if (w > 1)
                Draw.FillRoundV(g, new RectangleF(r.X, r.Y, w, r.Height), r.Height / 2f,
                    Palette.Mix(p.Gold, Color.White, 0.2f), p.GoldDeep);
            return;
        }

        float seg = Math.Max(28f, r.Width * 0.32f);
        float x = _pos * (r.Width + seg) - seg;
        var track = new RectangleF(Math.Max(r.X, x), r.Y, Math.Min(seg, r.Right - Math.Max(r.X, x)), r.Height);
        if (track.Width <= 1) return;
        var old = g.Clip;
        using (var clip = Draw.Round(r, r.Height / 2f)) g.SetClip(clip);
        using (var lg = new LinearGradientBrush(track, Color.Transparent, Color.Transparent, 0f))
        {
            lg.InterpolationColors = new ColorBlend(3)
            {
                Colors = new[] { Color.Transparent, Palette.A(p.GoldBright, 235), Color.Transparent },
                Positions = new[] { 0f, 0.5f, 1f },
            };
            g.FillRectangle(lg, track);
        }
        g.Clip = old;
    }
}
