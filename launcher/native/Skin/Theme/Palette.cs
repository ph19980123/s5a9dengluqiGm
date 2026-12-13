using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace S5A9LauncherUI;

/// <summary>
/// 设计 token 的唯一真源。深色/浅色两套取值一一对应同名字段，
/// 换肤只是换一张表，控件绘制代码里不出现任何写死的颜色。
/// </summary>
public sealed class Palette
{
    public string Name = "";
    public bool Dark;

    // ---- 背景 / 层次
    public Color BgBase;
    public Color BgTop;
    public Color BgBottom;
    public Color Surface;
    public Color SurfaceAlt;
    public Color SurfaceRaised;
    public Color Hairline;
    public Color Border;
    public Color BorderStrong;
    public Color WindowBar;

    // ---- 品牌金 / 深红
    public Color Gold;
    public Color GoldBright;
    public Color GoldDeep;
    public Color GoldLine;
    public Color Crimson;
    public Color CrimsonBright;
    public Color CrimsonDeep;
    public Color OnGold;

    // ---- 文字
    public Color TextPrimary;
    public Color TextSecondary;
    public Color TextMuted;
    public Color TextDisabled;

    // ---- 语义
    public Color Success;
    public Color Warn;
    public Color Error;
    public Color Info;

    // ---- 输入框
    public Color FieldBg;
    public Color FieldBorder;
    public Color FieldFocus;

    // ---- 日志
    public Color LogBg;
    public Color LogFg;
    public Color LogMuted;
    public Color LogAccent;

    // ---- 按钮
    public Color BtnBg;
    public Color BtnHover;
    public Color BtnPressed;
    public Color GhostHover;

    // ---- 效果
    public Color Shadow;
    public Color Selection;
    public int GlassAlpha;      // 壁纸模式下卡片不透明度
    public int ScrimAlpha;      // 壁纸压暗层不透明度

    public static Color A(Color c, int alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);

    public static Color Mix(Color a, Color b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return Color.FromArgb(
            (int)(a.R + (b.R - a.R) * t),
            (int)(a.G + (b.G - a.G) * t),
            (int)(a.B + (b.B - a.B) * t));
    }

    /// <summary>深色·暗夜赤金（DNF 暗金 + 深红）</summary>
    public static readonly Palette DarkTheme = new()
    {
        Name = "暗夜赤金",
        Dark = true,
        BgBase = Color.FromArgb(0x0B, 0x09, 0x0A),
        BgTop = Color.FromArgb(0x17, 0x10, 0x11),
        BgBottom = Color.FromArgb(0x0C, 0x09, 0x09),
        Surface = Color.FromArgb(0x17, 0x12, 0x14),
        SurfaceAlt = Color.FromArgb(0x1D, 0x17, 0x19),
        SurfaceRaised = Color.FromArgb(0x24, 0x1C, 0x1E),
        Hairline = Color.FromArgb(0x2A, 0x20, 0x20),
        Border = Color.FromArgb(0x3B, 0x2C, 0x26),
        BorderStrong = Color.FromArgb(0x6E, 0x52, 0x31),
        WindowBar = Color.FromArgb(0x12, 0x0E, 0x0F),

        Gold = Color.FromArgb(0xD4, 0xA9, 0x4A),
        GoldBright = Color.FromArgb(0xF3, 0xDC, 0x9C),
        GoldDeep = Color.FromArgb(0x8E, 0x6E, 0x22),
        GoldLine = Color.FromArgb(0xC9, 0xA2, 0x4A),
        Crimson = Color.FromArgb(0x6E, 0x1D, 0x1D),
        CrimsonBright = Color.FromArgb(0xA6, 0x3A, 0x2E),
        CrimsonDeep = Color.FromArgb(0x3A, 0x0F, 0x10),
        OnGold = Color.FromArgb(0x1B, 0x12, 0x06),

        TextPrimary = Color.FromArgb(0xF2, 0xE8, 0xD8),
        TextSecondary = Color.FromArgb(0xC3, 0xB1, 0x95),
        TextMuted = Color.FromArgb(0x9E, 0x8B, 0x70),
        TextDisabled = Color.FromArgb(0x6C, 0x5D, 0x4B),

        Success = Color.FromArgb(0x7F, 0xD7, 0x9A),
        Warn = Color.FromArgb(0xF0, 0xC1, 0x60),
        Error = Color.FromArgb(0xEF, 0x7A, 0x6C),
        Info = Color.FromArgb(0x7F, 0xB8, 0xE8),

        FieldBg = Color.FromArgb(0x10, 0x0C, 0x0D),
        FieldBorder = Color.FromArgb(0x4A, 0x38, 0x2C),
        FieldFocus = Color.FromArgb(0xE3, 0xC2, 0x7A),

        LogBg = Color.FromArgb(0x09, 0x07, 0x08),
        LogFg = Color.FromArgb(0xC6, 0xB9, 0x94),
        LogMuted = Color.FromArgb(0x6E, 0x62, 0x50),
        LogAccent = Color.FromArgb(0xE0, 0xBE, 0x6E),

        BtnBg = Color.FromArgb(0x22, 0x1A, 0x1B),
        BtnHover = Color.FromArgb(0x2D, 0x23, 0x24),
        BtnPressed = Color.FromArgb(0x18, 0x12, 0x13),
        GhostHover = Color.FromArgb(0x2A, 0x20, 0x21),

        Shadow = Color.Black,
        Selection = Color.FromArgb(0x7A, 0x5A, 0x22),
        GlassAlpha = 228,
        ScrimAlpha = 150,
    };

    /// <summary>浅色·羊皮白昼（羊皮纸 + 暗金 + 赭红）</summary>
    public static readonly Palette LightTheme = new()
    {
        Name = "羊皮白昼",
        Dark = false,
        BgBase = Color.FromArgb(0xF1, 0xE7, 0xD6),
        BgTop = Color.FromArgb(0xFC, 0xF6, 0xEA),
        BgBottom = Color.FromArgb(0xEB, 0xDF, 0xC9),
        Surface = Color.FromArgb(0xFD, 0xF9, 0xF1),
        SurfaceAlt = Color.FromArgb(0xF7, 0xEF, 0xE1),
        SurfaceRaised = Color.FromArgb(0xFF, 0xFC, 0xF6),
        Hairline = Color.FromArgb(0xE3, 0xD3, 0xB7),
        Border = Color.FromArgb(0xD9, 0xC5, 0xA2),
        BorderStrong = Color.FromArgb(0xB0, 0x8D, 0x4E),
        WindowBar = Color.FromArgb(0xF7, 0xEE, 0xDF),

        Gold = Color.FromArgb(0x8A, 0x6A, 0x16),
        GoldBright = Color.FromArgb(0xA9, 0x85, 0x2A),
        GoldDeep = Color.FromArgb(0x6B, 0x4F, 0x0E),
        GoldLine = Color.FromArgb(0xB0, 0x8A, 0x3A),
        Crimson = Color.FromArgb(0x8B, 0x2A, 0x20),
        CrimsonBright = Color.FromArgb(0xA9, 0x3A, 0x2C),
        CrimsonDeep = Color.FromArgb(0x5E, 0x19, 0x13),
        OnGold = Color.FromArgb(0xFF, 0xF8, 0xE6),

        TextPrimary = Color.FromArgb(0x24, 0x1C, 0x14),
        TextSecondary = Color.FromArgb(0x57, 0x47, 0x34),
        TextMuted = Color.FromArgb(0x7C, 0x6B, 0x54),
        TextDisabled = Color.FromArgb(0xA9, 0x9B, 0x85),

        Success = Color.FromArgb(0x1C, 0x6E, 0x3C),
        Warn = Color.FromArgb(0x7E, 0x56, 0x06),
        Error = Color.FromArgb(0x9E, 0x2C, 0x22),
        Info = Color.FromArgb(0x1F, 0x5E, 0x8C),

        FieldBg = Color.FromArgb(0xFF, 0xFC, 0xF5),
        FieldBorder = Color.FromArgb(0xCD, 0xB6, 0x8C),
        FieldFocus = Color.FromArgb(0x8A, 0x6A, 0x16),

        LogBg = Color.FromArgb(0xFF, 0xFD, 0xF7),
        LogFg = Color.FromArgb(0x33, 0x40, 0x2F),
        LogMuted = Color.FromArgb(0x8A, 0x80, 0x60),
        LogAccent = Color.FromArgb(0x8A, 0x6A, 0x16),

        BtnBg = Color.FromArgb(0xF5, 0xEC, 0xDC),
        BtnHover = Color.FromArgb(0xFF, 0xF7, 0xE8),
        BtnPressed = Color.FromArgb(0xE9, 0xDC, 0xC4),
        GhostHover = Color.FromArgb(0xF0, 0xE3, 0xCB),

        Shadow = Color.FromArgb(0x3A, 0x2A, 0x14),
        Selection = Color.FromArgb(0xE8, 0xD3, 0xA6),
        GlassAlpha = 236,
        ScrimAlpha = 120,
    };
}

/// <summary>全局当前主题（原型里唯一的可变全局状态）。</summary>
public static class Theme
{
    public static Palette P { get; private set; } = Palette.DarkTheme;
    public static bool IsDark => P.Dark;
    public static event Action? Changed;

    public static void Set(bool dark)
    {
        var next = dark ? Palette.DarkTheme : Palette.LightTheme;
        if (ReferenceEquals(next, P)) return;
        P = next;
        Changed?.Invoke();
    }

    public static void Toggle() => Set(!P.Dark);
}

/// <summary>字体阶梯（96dpi 设计值，单位为 pt）。</summary>
public static class Fonts
{
    private static readonly Dictionary<(string, float, FontStyle), Font> Cache = new();

    public static Font Ui(float pt, FontStyle style = FontStyle.Regular) => Get("Microsoft YaHei UI", pt, style);
    public static Font Mono(float pt, FontStyle style = FontStyle.Regular) => Get("Consolas", pt, style);

    private static Font Get(string family, float pt, FontStyle style)
    {
        var key = (family, pt, style);
        if (Cache.TryGetValue(key, out var f)) return f;
        f = new Font(family, pt, style, GraphicsUnit.Point);
        Cache[key] = f;
        return f;
    }

    // 语义别名，避免各处记字号
    public static Font Wordmark => Ui(26f, FontStyle.Bold);
    public static Font Title => Ui(15.5f, FontStyle.Bold);
    public static Font CardTitle => Ui(10.5f, FontStyle.Bold);
    public static Font Body => Ui(9.5f);
    public static Font BodyStrong => Ui(9.5f, FontStyle.Bold);
    public static Font Small => Ui(8.75f);
    public static Font Tiny => Ui(8.25f);
    public static Font Eyebrow => Ui(8.25f, FontStyle.Bold);
    public static Font Button => Ui(9.5f);
    public static Font ButtonPrimary => Ui(10.5f, FontStyle.Bold);
}
