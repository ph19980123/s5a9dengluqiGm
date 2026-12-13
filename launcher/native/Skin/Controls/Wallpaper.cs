using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace S5A9LauncherUI.Controls;

/// <summary>整屏壁纸/底色绘制：壁纸模式读 wallpaper 目录，否则用 token 渐变 + 装饰纹样。</summary>
public static class Wallpaper
{
    private static Bitmap? _cache;
    private static string _cacheKey = "";

    public static bool Enabled { get; private set; }
    public static bool SolidCards => !Enabled;
    public static int Index { get; private set; }
    public static List<string> Files { get; } = new();
    public static string CurrentName => Files.Count == 0 ? "无" : Path.GetFileNameWithoutExtension(Files[Index]);

    public static string Dir
    {
        get
        {
            string d = string.IsNullOrEmpty(_root)
                ? Path.Combine(AppContext.BaseDirectory, "wallpaper")
                : Path.Combine(_root, "wallpaper");
            try { Directory.CreateDirectory(d); } catch { /* 只读目录时忽略 */ }
            return d;
        }
    }

    public static void Reload()
    {
        Files.Clear();
        try
        {
            if (Directory.Exists(Dir))
            {
                foreach (var f in Directory.GetFiles(Dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp") Files.Add(f);
                }
            }
        }
        catch { /* ignore */ }
        if (Index >= Files.Count) Index = 0;
        Invalidate();
    }

    public static void Toggle()
    {
        if (Files.Count == 0) { Enabled = false; return; }
        Enabled = !Enabled;
        Invalidate();
    }

    public static void Next()
    {
        if (Files.Count == 0) { Enabled = false; Invalidate(); return; }
        Index = (Index + 1) % Files.Count;
        Enabled = true;
        Invalidate();
    }

    public static void Set(bool on)
    {
        Enabled = on && Files.Count > 0;
        Invalidate();
    }

    /// <summary>按文件名（不含扩展名）恢复上次选中的壁纸；找不到就保持当前下标。</summary>
    public static void SelectByName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || Files.Count == 0) return;
        for (int i = 0; i < Files.Count; i++)
        {
            if (string.Equals(Path.GetFileNameWithoutExtension(Files[i]), name, StringComparison.OrdinalIgnoreCase))
            {
                Index = i;
                Invalidate();
                return;
            }
        }
    }

    /// <summary>把壁纸目录指到指定根目录（缺省为 exe 同级），供 UI 状态加载前调用。</summary>
    public static void Init(string baseDir)
    {
        _root = baseDir;
        Reload();
    }

    private static string _root = "";

    public static void Invalidate()
    {
        _cache?.Dispose();
        _cache = null;
        _cacheKey = "";
    }

    public static void Paint(Graphics g, Rectangle bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        string key = $"{bounds.Width}x{bounds.Height}:{Theme.IsDark}:{Enabled}:{Index}:{Files.Count}";
        if (_cache is null || _cacheKey != key)
        {
            _cache?.Dispose();
            _cache = Render(bounds.Width, bounds.Height);
            _cacheKey = key;
        }
        g.DrawImageUnscaled(_cache, bounds.Location);
    }

    private static Bitmap Render(int w, int h)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        var p = Theme.P;
        var rect = new Rectangle(0, 0, w, h);

        Image? img = null;
        if (Enabled && Files.Count > 0)
        {
            try { img = Image.FromFile(Files[Index]); } catch { img = null; }
        }

        if (img is not null)
        {
            // cover：等比铺满并居中裁切
            float s = Math.Max((float)w / img.Width, (float)h / img.Height);
            float dw = img.Width * s, dh = img.Height * s;
            g.DrawImage(img, new RectangleF((w - dw) / 2f, (h - dh) / 2f, dw, dh));
            using (var scrim = new LinearGradientBrush(rect,
                Palette.A(p.Dark ? Color.Black : Color.FromArgb(60, 50, 40), p.Dark ? 118 : 60),
                Palette.A(p.Dark ? Color.Black : Color.FromArgb(60, 50, 40), p.Dark ? 64 : 30), 90f))
            {
                g.FillRectangle(scrim, rect);
            }
            img.Dispose();
        }
        else
        {
            using (var bg = new LinearGradientBrush(rect, p.BgTop, p.BgBottom, 115f))
                g.FillRectangle(bg, rect);

            // 左上暖光
            using (var glow = new GraphicsPath())
            {
                glow.AddEllipse(-w * 0.25f, -h * 0.35f, w * 1.1f, h * 0.95f);
                using var pgb = new PathGradientBrush(glow)
                {
                    CenterColor = Palette.A(p.Gold, p.Dark ? 34 : 26),
                    SurroundColors = new[] { Color.Transparent },
                };
                g.FillPath(pgb, glow);
            }

            // 右下深红魔气
            using (var glow2 = new GraphicsPath())
            {
                glow2.AddEllipse(w * 0.35f, h * 0.45f, w * 0.95f, h * 0.85f);
                using var pgb2 = new PathGradientBrush(glow2)
                {
                    CenterColor = Palette.A(p.Crimson, p.Dark ? 40 : 18),
                    SurroundColors = new[] { Color.Transparent },
                };
                g.FillPath(pgb2, glow2);
            }

            // 菱形暗纹（DNF 装备格质感）
            using (var pen = new Pen(Palette.A(p.GoldLine, p.Dark ? 13 : 20), 1f))
            {
                int step = 34;
                for (int y = -step; y < h + step; y += step)
                {
                    for (int x = -step; x < w + step; x += step)
                    {
                        int ox = ((y / step) % 2 == 0) ? 0 : step / 2;
                        var c = new PointF(x + ox + step / 2f, y);
                        g.DrawPolygon(pen, new[]
                        {
                            new PointF(c.X, c.Y - 8), new PointF(c.X + 8, c.Y),
                            new PointF(c.X, c.Y + 8), new PointF(c.X - 8, c.Y),
                        });
                    }
                }
            }

            // 顶部/底部暗角
            using (var v1 = new LinearGradientBrush(new Rectangle(0, 0, w, Math.Max(1, h / 4)), Palette.A(Color.Black, p.Dark ? 90 : 26), Color.Transparent, 90f))
                g.FillRectangle(v1, new Rectangle(0, 0, w, h / 4));
            using (var v2 = new LinearGradientBrush(new Rectangle(0, h - h / 4, w, Math.Max(1, h / 4)), Color.Transparent, Palette.A(Color.Black, p.Dark ? 120 : 40), 90f))
                g.FillRectangle(v2, new Rectangle(0, h - h / 4, w, h / 4));
        }

        // 顶部一条金色细线，压住画面顶端
        using (var rule = new LinearGradientBrush(new Rectangle(0, 0, 1, 3), Color.FromArgb(0, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 0f))
        {
            rule.InterpolationColors = new ColorBlend(3)
            {
                Colors = new[] { Color.Transparent, Palette.A(p.Gold, p.Dark ? 120 : 90), Color.Transparent },
                Positions = new[] { 0f, 0.5f, 1f },
            };
            g.FillRectangle(rule, new Rectangle(0, 0, w, 3));
        }

        return bmp;
    }
}
