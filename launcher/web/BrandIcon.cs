// 品牌图标：产品的 exe 资源图标是发布时固定的（单文件 bundle 不能在生成器里安全改写资源），
// 所以运行期从包根目录的 app.ico / ui\img\logo-mark.png 取图标，任务栏与 Alt-Tab 上看到的就是品牌图标。

using System;
using System.Drawing;
using System.IO;

namespace S5A9Launcher.Web;

internal static class BrandIcon
{
    private static Icon? _cached;

    /// <summary>按「包根 app.ico → ui\img\logo-mark.png → 无」的顺序找一个能用的图标；找不到返回 null。</summary>
    public static Icon? Load()
    {
        if (_cached is not null) return _cached;

        var baseDir = AppContext.BaseDirectory;
        var ico = Path.Combine(baseDir, "app.ico");
        try
        {
            if (File.Exists(ico))
            {
                _cached = new Icon(ico);
                return _cached;
            }
        }
        catch (Exception)
        {
            // ico 坏了就继续找 png
        }

        var png = Path.Combine(baseDir, "ui", "img", "logo-mark.png");
        try
        {
            if (File.Exists(png))
            {
                using var bmp = new Bitmap(png);
                using var sized = new Bitmap(bmp, new Size(32, 32));
                _cached = Icon.FromHandle(sized.GetHicon());
                return _cached;
            }
        }
        catch (Exception)
        {
            // 拿不到图标不影响启动
        }

        return null;
    }
}
