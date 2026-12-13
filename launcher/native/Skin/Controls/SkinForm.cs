using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace S5A9LauncherUI.Controls;

/// <summary>无边框圆角窗体：整屏壁纸 + 自绘标题栏（可拖动）+ 跟随主题的窗口按钮。</summary>
public class SkinForm : Form
{
    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 0x2;

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public int TitleBarHeight { get; set; } = 38;
    public string TitleText { get; set; } = "";

    public SkinForm()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint
               | ControlStyles.UserPaint
               | ControlStyles.OptimizedDoubleBuffer
               | ControlStyles.ResizeRedraw, true);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        Font = Fonts.Body;
        KeyPreview = true;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= 0x20000; // CS_DROPSHADOW
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            int pref = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(Handle, 33, ref pref, sizeof(int));
        }
        catch { /* Win10 无此属性 */ }
    }

    protected bool InTitleBar(Point p) => p.Y >= 0 && p.Y < TitleBarHeight * Dpi.S(this);

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && InTitleBar(e.Location))
        {
            ReleaseCapture();
            SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var p = Theme.P;
        Wallpaper.Paint(g, ClientRectangle);

        var st = Dpi.Begin(g, this);
        float s = Dpi.S(this);
        float W = Width / s;

        // 标题栏：浅压暗 / 壁纸模式下透明
        var bar = new Rectangle(0, 0, (int)Math.Ceiling(W), TitleBarHeight);
        if (Wallpaper.SolidCards)
        {
            using var bg = new LinearGradientBrush(new Rectangle(0, 0, 1, Math.Max(2, TitleBarHeight)), p.WindowBar, p.BgTop, 90f);
            g.FillRectangle(bg, bar);
        }
        else
        {
            using var scrim = new SolidBrush(Palette.A(p.Dark ? Color.Black : Color.White, p.Dark ? 90 : 46));
            g.FillRectangle(scrim, bar);
        }

        // 标题栏下沿：金色渐隐分界线
        using (var rule = new LinearGradientBrush(new Rectangle(0, 0, 1, 2), Color.FromArgb(0, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 0f))
        {
            rule.InterpolationColors = new ColorBlend(3)
            {
                Colors = new[] { Color.Transparent, Palette.A(p.Gold, p.Dark ? 150 : 130), Color.Transparent },
                Positions = new[] { 0f, 0.25f, 1f },
            };
            g.FillRectangle(rule, new Rectangle(0, TitleBarHeight - 1, (int)Math.Ceiling(W), 1));
        }

        // 左上角角标
        var gem = new RectangleF(16, (TitleBarHeight - 12) / 2f, 12, 12);
        using (var gp = new GraphicsPath())
        {
            gp.AddPolygon(new[]
            {
                new PointF(gem.X + 6, gem.Y), new PointF(gem.X + 12, gem.Y + 6),
                new PointF(gem.X + 6, gem.Y + 12), new PointF(gem.X, gem.Y + 6),
            });
            using var fill = new LinearGradientBrush(gem, Palette.Mix(p.Gold, Color.White, 0.18f), p.GoldDeep, 45f);
            g.FillPath(fill, gp);
            using var pen = new Pen(Palette.A(p.GoldBright, 220), 1f);
            g.DrawPath(pen, gp);
        }
        Draw.Text(g, TitleText, Fonts.Small, Palette.A(p.TextSecondary, 240),
            new RectangleF(35, 0, W - 420, TitleBarHeight), StringAlignment.Near, StringAlignment.Center);

        g.Restore(st);

        // 整窗 1px 描边（设备像素，压在最外圈）
        using (var pen = new Pen(Palette.A(p.Hairline, Wallpaper.SolidCards ? 255 : 170), 1f))
            g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Wallpaper.Invalidate();
        Invalidate();
    }

    /// <summary>主题或壁纸切换后，整窗重绘 + 子控件刷色。</summary>
    public virtual void RefreshTheme()
    {
        Wallpaper.Invalidate();
        ApplyThemeRecursive(this);
        Invalidate(true);
    }

    private static void ApplyThemeRecursive(Control root)
    {
        foreach (Control c in root.Controls)
        {
            if (c is IThemed t) t.ApplyTheme();
            if (c is Control child && child.HasChildren) ApplyThemeRecursive(child);
        }
    }
}
