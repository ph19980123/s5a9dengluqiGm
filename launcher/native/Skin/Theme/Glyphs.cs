using System.Drawing.Drawing2D;

namespace S5A9LauncherUI;

public enum Glyph
{
    None = 0,
    Folder, FolderOpen, Server, Play, UserPlus, Key, Globe, Gear,
    Check, Sun, Moon, Image, LayoutLeft, LayoutCenter, ChevronDown, ChevronUp,
    Refresh, Shield, Terminal, Close, Minimize, Link, Copy, Search, Power, Diamond,
}

/// <summary>全部图标手绘（16×16 网格 → 任意尺寸），不引入图片资源与第三方图标库。</summary>
public static class Glyphs
{
    public static void Paint(Graphics g, Glyph kind, RectangleF box, Color color, float weight = 1.5f)
    {
        if (kind == Glyph.None) return;
        var old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        float s = Math.Min(box.Width, box.Height) / 16f;
        float ox = box.X + (box.Width - 16f * s) / 2f;
        float oy = box.Y + (box.Height - 16f * s) / 2f;
        PointF P(float x, float y) => new(ox + x * s, oy + y * s);
        RectangleF R(float x, float y, float w, float h) => new(ox + x * s, oy + y * s, w * s, h * s);

        using var pen = new Pen(color, MathF.Max(1f, weight * s))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round,
        };
        using var fill = new SolidBrush(color);

        switch (kind)
        {
            case Glyph.Folder:
            {
                using var p = new GraphicsPath();
                p.AddLines(new[]
                {
                    P(2, 12.5f), P(2, 5f), P(6.2f, 5f), P(7.8f, 7f), P(14, 7f), P(14, 12.5f),
                });
                p.CloseFigure();
                g.DrawPath(pen, p);
                g.DrawLine(pen, P(2, 12.5f), P(14, 12.5f));
                break;
            }
            case Glyph.FolderOpen:
            {
                using var p = new GraphicsPath();
                p.AddLines(new[] { P(2, 12.5f), P(3.6f, 6.6f), P(13.2f, 6.6f), P(11.6f, 12.5f) });
                p.CloseFigure();
                g.DrawPath(pen, p);
                g.DrawLines(pen, new[] { P(2, 12.5f), P(2, 5f), P(6.2f, 5f), P(7.8f, 6.6f), P(11f, 6.6f) });
                break;
            }
            case Glyph.Server:
                g.DrawPath(pen, Round(R(2, 2.8f, 12, 4.6f), 1.2f * s));
                g.DrawPath(pen, Round(R(2, 8.6f, 12, 4.6f), 1.2f * s));
                g.FillEllipse(fill, R(4, 4.6f, 1.2f, 1.2f));
                g.FillEllipse(fill, R(4, 10.4f, 1.2f, 1.2f));
                g.DrawLine(pen, P(10.5f, 5.1f), P(12.4f, 5.1f));
                g.DrawLine(pen, P(10.5f, 10.9f), P(12.4f, 10.9f));
                break;
            case Glyph.Play:
            {
                using var p = new GraphicsPath();
                p.AddPolygon(new[] { P(5.2f, 3.2f), P(13f, 8f), P(5.2f, 12.8f) });
                g.FillPath(fill, p);
                break;
            }
            case Glyph.UserPlus:
                g.DrawEllipse(pen, R(2.6f, 2.6f, 5.6f, 5.6f));
                g.DrawArc(pen, R(1.4f, 9f, 8f, 7f), 200, 140);
                g.DrawLine(pen, P(12.2f, 7.4f), P(12.2f, 12.2f));
                g.DrawLine(pen, P(9.8f, 9.8f), P(14.6f, 9.8f));
                break;
            case Glyph.Key:
                g.DrawEllipse(pen, R(2.2f, 4.4f, 5.2f, 5.2f));
                g.DrawLine(pen, P(6.6f, 8.4f), P(13.6f, 8.4f));
                g.DrawLine(pen, P(11.2f, 8.4f), P(11.2f, 11f));
                g.DrawLine(pen, P(13.4f, 8.4f), P(13.4f, 10.4f));
                break;
            case Glyph.Globe:
                g.DrawEllipse(pen, R(2, 2, 12, 12));
                g.DrawEllipse(pen, R(6.4f, 2, 3.2f, 12));
                g.DrawLine(pen, P(2.2f, 8f), P(13.8f, 8f));
                g.DrawArc(pen, R(2.6f, 4.4f, 10.8f, 7.2f), 200, 140);
                break;
            case Glyph.Gear:
            {
                var c = P(8, 8);
                for (int i = 0; i < 8; i++)
                {
                    double a = i * Math.PI / 4;
                    g.DrawLine(pen, new PointF(c.X + (float)Math.Cos(a) * 3.4f * s, c.Y + (float)Math.Sin(a) * 3.4f * s),
                        new PointF(c.X + (float)Math.Cos(a) * 5.6f * s, c.Y + (float)Math.Sin(a) * 5.6f * s));
                }
                g.DrawEllipse(pen, R(4.6f, 4.6f, 6.8f, 6.8f));
                break;
            }
            case Glyph.Check:
                g.DrawLines(pen, new[] { P(3.2f, 8.4f), P(6.8f, 12f), P(13f, 4.2f) });
                break;
            case Glyph.Sun:
                g.DrawEllipse(pen, R(5.2f, 5.2f, 5.6f, 5.6f));
                for (int i = 0; i < 8; i++)
                {
                    double a = i * Math.PI / 4;
                    g.DrawLine(pen, new PointF(8 + (float)Math.Cos(a) * 6f, 8 + (float)Math.Sin(a) * 6f),
                        new PointF(8 + (float)Math.Cos(a) * 7.4f, 8 + (float)Math.Sin(a) * 7.4f));
                }
                break;
            case Glyph.Moon:
            {
                using var p = new GraphicsPath();
                p.AddArc(R(2.4f, 2f, 11.2f, 12f), 60, 240);
                p.AddArc(R(6.6f, 1.4f, 10f, 13.2f), 250, -120);
                p.CloseFigure();
                g.DrawPath(pen, p);
                break;
            }
            case Glyph.Image:
                g.DrawPath(pen, Round(R(2, 3, 12, 10), 1.4f * s));
                g.DrawEllipse(pen, R(4.4f, 5.2f, 2f, 2f));
                g.DrawLines(pen, new[] { P(3.4f, 11.6f), P(7f, 8f), P(9.6f, 10.6f), P(11.4f, 8.8f), P(12.8f, 10.2f) });
                break;
            case Glyph.LayoutLeft:
                g.DrawPath(pen, Round(R(2, 3, 12, 10), 1.4f * s));
                g.DrawLine(pen, P(6.4f, 3.4f), P(6.4f, 12.6f));
                break;
            case Glyph.LayoutCenter:
                g.DrawPath(pen, Round(R(2, 3, 12, 10), 1.4f * s));
                g.DrawPath(pen, Round(R(5.6f, 5.4f, 4.8f, 5.2f), 0.9f * s));
                break;
            case Glyph.ChevronDown:
                g.DrawLines(pen, new[] { P(4.2f, 6.4f), P(8f, 10.2f), P(11.8f, 6.4f) });
                break;
            case Glyph.ChevronUp:
                g.DrawLines(pen, new[] { P(4.2f, 9.6f), P(8f, 5.8f), P(11.8f, 9.6f) });
                break;
            case Glyph.Refresh:
                g.DrawArc(pen, R(2.6f, 2.6f, 10.8f, 10.8f), 40, 280);
                g.DrawLines(pen, new[] { P(12.6f, 2.2f), P(13.4f, 5.6f), P(10f, 4.8f) });
                break;
            case Glyph.Shield:
                using (var p = new GraphicsPath())
                {
                    p.AddLines(new[] { P(8, 1.8f), P(13.2f, 4f), P(13.2f, 8.2f), P(8, 14.2f), P(2.8f, 8.2f), P(2.8f, 4f) });
                    p.CloseFigure();
                    g.DrawPath(pen, p);
                }
                g.DrawLines(pen, new[] { P(5.4f, 8.2f), P(7.2f, 10f), P(10.8f, 6.2f) });
                break;
            case Glyph.Terminal:
                g.DrawPath(pen, Round(R(2, 3, 12, 10), 1.4f * s));
                g.DrawLines(pen, new[] { P(4.8f, 6.4f), P(6.8f, 8.2f), P(4.8f, 10f) });
                g.DrawLine(pen, P(8.6f, 10.2f), P(11.4f, 10.2f));
                break;
            case Glyph.Close:
                g.DrawLine(pen, P(4.4f, 4.4f), P(11.6f, 11.6f));
                g.DrawLine(pen, P(11.6f, 4.4f), P(4.4f, 11.6f));
                break;
            case Glyph.Minimize:
                g.DrawLine(pen, P(4f, 8.6f), P(12f, 8.6f));
                break;
            case Glyph.Link:
                g.DrawArc(pen, R(1.6f, 5.2f, 7.6f, 6.4f), 40, 220);
                g.DrawArc(pen, R(6.8f, 5.2f, 7.6f, 6.4f), 220, 220);
                break;
            case Glyph.Copy:
                g.DrawPath(pen, Round(R(5.2f, 5.2f, 8.4f, 9f), 1.2f * s));
                g.DrawPath(pen, Round(R(2.4f, 2.4f, 8.4f, 9f), 1.2f * s));
                break;
            case Glyph.Search:
                g.DrawEllipse(pen, R(3f, 3f, 7.6f, 7.6f));
                g.DrawLine(pen, P(10.2f, 10.2f), P(13.4f, 13.4f));
                break;
            case Glyph.Power:
                g.DrawArc(pen, R(2.6f, 3.2f, 10.8f, 10.8f), -60, 300);
                g.DrawLine(pen, P(8f, 2f), P(8f, 7.4f));
                break;
            case Glyph.Diamond:
            {
                using var p = new GraphicsPath();
                p.AddPolygon(new[] { P(8, 1.6f), P(13.6f, 8f), P(8, 14.4f), P(2.4f, 8f) });
                g.DrawPath(pen, p);
                break;
            }
        }

        g.SmoothingMode = old;
    }

    private static GraphicsPath Round(RectangleF r, float rad) => Draw.Round(r, rad);
}
