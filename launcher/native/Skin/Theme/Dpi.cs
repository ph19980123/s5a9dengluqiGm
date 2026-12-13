using System.Drawing.Drawing2D;

namespace S5A9LauncherUI;

/// <summary>DPI 换算：设计值按 96dpi 给出，绘制时统一乘 DeviceDpi/96。
/// <para>`DevScale` 是开发用 `--scale=` 开关的额外倍数：它只影响"设计坐标 → 物理像素"这一层，
/// 与 Form.Scale() 已经把子控件几何放大过的效果一致，所以 1x / 1.25x / 1.5x 布局走同一套代码。</para></summary>
public static class Dpi
{
    /// <summary>开发用缩放倍数（`--scale=`），正常运行时恒为 1。</summary>
    public static float DevScale = 1f;

    public static float S(Control c)
    {
        int d = 96;
        try { d = c.DeviceDpi; } catch { /* 句柄未创建时用 96 */ }
        if (d <= 0) d = 96;
        float s = (d / 96f) * (DevScale <= 0f ? 1f : DevScale);
        return s <= 0f ? 1f : s;
    }

    /// <summary>进入设计坐标系绘制；返回值传给 g.Restore 还原。</summary>
    public static GraphicsState Begin(Graphics g, Control c)
    {
        var st = g.Save();
        float s = S(c);
        if (s != 1f) g.ScaleTransform(s, s);
        return st;
    }
}
