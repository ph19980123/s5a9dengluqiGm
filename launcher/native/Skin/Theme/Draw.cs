using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace S5A9LauncherUI;

/// <summary>GDI+ 绘制原语：圆角、渐变、投影、分割线、描边字。</summary>
public static class Draw
{
    public static GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        if (r.Width <= 0 || r.Height <= 0) return p;
        if (rad <= 0.1f)
        {
            p.AddRectangle(r);
            return p;
        }
        float d = Math.Min(rad * 2f, Math.Min(r.Width, r.Height));
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static GraphicsPath Round(Rectangle r, float rad) => Round((RectangleF)r, rad);

    public static void FillRound(Graphics g, RectangleF r, float rad, Color c)
    {
        using var b = new SolidBrush(c);
        FillRound(g, r, rad, b);
    }

    public static void FillRound(Graphics g, RectangleF r, float rad, Brush b)
    {
        var old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var p = Round(r, rad);
        g.FillPath(b, p);
        g.SmoothingMode = old;
    }

    public static void FillRoundV(Graphics g, RectangleF r, float rad, Color top, Color bottom)
    {
        if (r.Height <= 0) return;
        using var b = new LinearGradientBrush(new RectangleF(r.X, r.Y - 0.5f, r.Width, r.Height + 1f), top, bottom, 90f);
        FillRound(g, r, rad, b);
    }

    public static void StrokeRound(Graphics g, RectangleF r, float rad, Color c, float width = 1f)
    {
        var old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var p = Round(r, rad);
        using var pen = new Pen(c, width);
        g.DrawPath(pen, p);
        g.SmoothingMode = old;
    }

    /// <summary>用若干圈递减 alpha 的描边模拟柔和投影（纯 GDI+，无第三方库）。</summary>
    public static void Shadow(Graphics g, RectangleF r, float rad, int spread, int alpha, float yOffset = 3f)
    {
        var old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        for (int i = spread; i >= 1; i--)
        {
            float t = i / (float)spread;
            int a = (int)(alpha * (1f - t) * 0.42f) + 2;
            if (a <= 2) continue;
            var rr = new RectangleF(r.X - i, r.Y - i + yOffset, r.Width + i * 2f, r.Height + i * 2f);
            using var p = Round(rr, rad + i);
            using var pen = new Pen(Color.FromArgb(Math.Min(255, a), 0, 0, 0), 2.2f);
            g.DrawPath(pen, p);
        }
        g.SmoothingMode = old;
    }

    /// <summary>两端淡出的金色分割线。</summary>
    public static void GoldRule(Graphics g, RectangleF r, Color c, int alphaMid = 120)
    {
        using var b = new LinearGradientBrush(
            new RectangleF(r.X - 1, r.Y, r.Width + 2, Math.Max(1f, r.Height)),
            Color.FromArgb(0, c),
            Color.FromArgb(0, c),
            0f);
        var blend = new ColorBlend(3)
        {
            Colors = new[] { Color.FromArgb(0, c), Color.FromArgb(alphaMid, c), Color.FromArgb(0, c) },
            Positions = new[] { 0f, 0.5f, 1f },
        };
        b.InterpolationColors = blend;
        g.FillRectangle(b, r);
    }

    public static void Text(Graphics g, string text, Font font, Color color, RectangleF r,
        StringAlignment h = StringAlignment.Near, StringAlignment v = StringAlignment.Center, bool wrap = false)
    {
        using var sf = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = h,
            LineAlignment = v,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = wrap ? 0 : StringFormatFlags.NoWrap,
        };
        using var b = new SolidBrush(color);
        g.DrawString(text, font, b, r, sf);
    }

    public static SizeF Measure(Graphics g, string text, Font font)
    {
        using var sf = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap };
        return g.MeasureString(text, font, int.MaxValue, sf);
    }

    /// <summary>描边字：先按 path 填充渐变，再描一圈暗红边，DNF 标题的质感来源。</summary>
    public static void StrokedText(Graphics g, string text, Font font, RectangleF box,
        Color fillTop, Color fillBottom, Color stroke, float strokeWidth)
    {
        var oldMode = g.SmoothingMode;
        var oldHint = g.TextRenderingHint;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        using var path = new GraphicsPath();
        path.AddString(text, font.FontFamily, (int)font.Style, font.SizeInPoints * g.DpiY / 72f,
            new PointF(box.X, box.Y), StringFormat.GenericTypographic);

        var bounds = path.GetBounds();
        using (var shadowPath = (GraphicsPath)path.Clone())
        using (var m = new Matrix())
        {
            m.Translate(0, 2.5f);
            shadowPath.Transform(m);
            using var sb = new SolidBrush(Color.FromArgb(90, 0, 0, 0));
            g.FillPath(sb, shadowPath);
        }

        using (var lg = new LinearGradientBrush(
                   new RectangleF(bounds.X, bounds.Y - 2, Math.Max(1f, bounds.Width), Math.Max(1f, bounds.Height + 4)),
                   fillTop, fillBottom, 90f))
        {
            g.FillPath(lg, path);
        }

        if (strokeWidth > 0)
        {
            using var pen = new Pen(stroke, strokeWidth) { LineJoin = LineJoin.Round };
            g.DrawPath(pen, path);
        }

        g.SmoothingMode = oldMode;
        g.TextRenderingHint = oldHint;
    }

    /// <summary>测量描边字的像素宽度（用于横向排版）。</summary>
    public static float MeasureStroked(Graphics g, string text, Font font)
    {
        using var path = new GraphicsPath();
        path.AddString(text, font.FontFamily, (int)font.Style, font.SizeInPoints * g.DpiY / 72f,
            PointF.Empty, StringFormat.GenericTypographic);
        return path.GetBounds().Width;
    }

    /// <summary>从中心向外的柔光（用径向渐变画一个椭圆光斑）。</summary>
    public static void Glow(Graphics g, RectangleF r, Color c, int alphaCenter)
    {
        if (r.Width <= 0 || r.Height <= 0) return;
        var old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var p = new GraphicsPath();
        p.AddEllipse(r);
        using var b = new PathGradientBrush(p)
        {
            CenterColor = Color.FromArgb(alphaCenter, c.R, c.G, c.B),
            SurroundColors = new[] { Color.FromArgb(0, c.R, c.G, c.B) },
        };
        g.FillPath(b, p);
        g.SmoothingMode = old;
    }

    public static Color Alpha(Color c, int a) => Color.FromArgb(Math.Clamp(a, 0, 255), c.R, c.G, c.B);
}
