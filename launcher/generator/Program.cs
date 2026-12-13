// S5A9Gen 入口。GUI 直接用；也支持命令行批量生成（验收与自动化用）：
//   S5A9Gen.exe --preset s.json [--generate] [--out <dir>]
// 退出码：0 生成成功 / 1 生成失败（自检没过）/ 0 手动关闭窗口

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace S5A9Gen;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try { Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); }
        catch (Exception ex) { Console.Error.WriteLine("SetHighDpiMode 失败，按系统 DPI 继续：" + ex.Message); }
        try
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
        }
        catch (Exception ex)
        {
            // 单文件自解压与主题激活上下文都要写 %TEMP%；AV 锁 TEMP、TEMP 只读时会抛
            // UnauthorizedAccessException（SafeFileHandle.CreateFile → ThemingScope.CreateActivationContext）。
            // 吞掉继续跑：最坏情况是控件没主题，绝不能让用户看到「双击没反应 / 闪退」。
            Console.Error.WriteLine("EnableVisualStyles 失败，跳过视觉样式继续启动（TEMP 可能不可写）：" + ex);
        }
        Console.OutputEncoding = Encoding.UTF8;

        // v1.22.1：先把工作目录钉在生成器自己文件夹，减少第三方程序（如输入法）把日志写进包目录的概率
        try { Directory.SetCurrentDirectory(AppContext.BaseDirectory); }
        catch (Exception ex) { Console.Error.WriteLine("切换工作目录失败，按当前目录继续：" + ex.Message); }

        string? preset = null;
        string? outDir = null;
        var generate = false;
        var noPatch = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--preset" or "-p" && i + 1 < args.Length) preset = args[++i];
            else if (args[i] is "--out" or "-o" && i + 1 < args.Length) outDir = args[++i];
            else if (args[i] is "--generate" or "-g") generate = true;
            else if (args[i] is "--no-patch") noPatch = true;
            else if (args[i] is "--patch") noPatch = false;
            else if (args[i] is "--help" or "-h")
            {
                Console.WriteLine("用法：S5A9Gen.exe [--preset 参数.json] [--generate] [--out 输出目录] [--no-patch]");
                Console.WriteLine("  --no-patch  保留原签名：不改图标/版本、不重签，包内 exe 与 资源文件\\ 里的原件逐字节一致");
                Console.WriteLine("             （没有 CN=S5A9 Studio 证书 / S5A9_SIGN_PFX 时必须用这个，否则会报错不出包）");
                Console.WriteLine("  生成器只看自己文件夹内的 资源文件\\，不读取文件夹外的任何素材；日志写在本文件夹的 logs\\ 下。");
                return 0;
            }
        }

        if (preset is not null && !File.Exists(preset))
        {
            Console.Error.WriteLine("找不到参数文件：" + preset);
            return 1;
        }

        var form = new GenForm();
        if (noPatch) form.CliNoPatch = true;
        var code = 2;
        form.FormClosed += (_, _) => code = form.DialogResultForCli;
        // v1.22.1：日志固定写 logs\generator-<日期>.log（GUI 与命令行都写；同一天追加，不覆盖）
        try { Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "logs")); } catch { /* 建不出来就让日志落盘失败，不影响主流程 */ }
        form.LogFile = Path.Combine(AppContext.BaseDirectory, "logs",
            "generator-" + DateTime.Now.ToString("yyyyMMdd") + ".log");
        if (preset is not null)
        {
            var p = Path.GetFullPath(preset);
            var o = outDir;
            var g = generate;
            form.Shown += (_, _) => form.ApplyPresetAndMaybeGenerate(p, g, o);
        }
        Application.Run(form);
        return code == 1 ? 1 : 0;
    }
}
