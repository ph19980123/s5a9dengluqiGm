// v1.7 启动自愈 + 全局兜底（只做“让程序起得来、崩了有记录”，不碰任何业务逻辑）
//
// 背景（真机复现）：绕过 Shell 启动时进程直接死在 ApplicationConfiguration.Initialize()：
//   System.UnauthorizedAccessException: Access to the path 'C:\Users\...\Temp\xxxx.ivu' is denied.
//     at Microsoft.Win32.SafeHandles.SafeFileHandle.CreateFile(...)
//     at System.Windows.Forms.ThemingScope.CreateActivationContext(Stream manifest)
//     at System.Windows.Forms.Application.EnableVisualStyles()
//     at ApplicationConfiguration.Initialize()
//     at Program.Main(String[] args)
// EnableVisualStyles() 要往 %TEMP% 写激活上下文清单（*.ivu），该机器这一步被拦。
//
// 对策：
//   1) 初始化之前先探测 TEMP 是否真的可写（写一个临时文件再删），不可写就把 TEMP/TMP
//      兜底到 %LOCALAPPDATA%\S5A9Launcher\temp（自动创建），并把结论写进 startup.log + 界面日志；
//   2) Initialize()/EnableVisualStyles() 包 try/catch，任何异常都只记录、不退出；
//   3) 全局兜底：SetUnhandledExceptionMode(CatchException) + Application.ThreadException +
//      AppDomain.CurrentDomain.UnhandledException → 写 %LOCALAPPDATA%\S5A9Launcher\crash.log
//      （时间/版本/OS/异常全文/内部异常）并弹一个可复制的错误框。
//
// 说明：本文件只新增静态工具类，不改 Program.cs 里任何业务方法。

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

/// <summary>v1.7 启动期自检与崩溃兜底。所有方法都保证不抛异常（兜底逻辑自己崩了就失去意义）。</summary>
internal static class StartupHooks
{
    /// <summary>启动期结论（TEMP 回退、初始化失败等），由 LauncherForm 在 Shown 时写进日志面板。</summary>
    internal static readonly List<string> PendingNotes = new List<string>();

    /// <summary>是否发生了 TEMP 回退（自测/排障用）。</summary>
    internal static bool TempFallbackUsed { get; private set; }

    /// <summary>最终实际使用的临时目录。</summary>
    internal static string TempDirUsed { get; private set; } = "";

    /// <summary>探测失败时记录的原始 TEMP 与失败原因。</summary>
    internal static string TempOriginal { get; private set; } = "";
    internal static string TempError { get; private set; } = "";

    private static readonly object FileLock = new object();
    private static int _dialogGuard;

    // ---------------------------------------------------------------- 路径

    /// <summary>%LOCALAPPDATA%\S5A9Launcher（拿不到就退到 exe 同级 .\data）。</summary>
    internal static string AppDataDir
    {
        get
        {
            try
            {
                var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrWhiteSpace(root)) return Path.Combine(root, "S5A9Launcher");
            }
            catch { }
            try
            {
                var exeDir = Path.GetDirectoryName(Environment.ProcessPath ?? "");
                if (!string.IsNullOrWhiteSpace(exeDir)) return Path.Combine(exeDir!, "data");
            }
            catch { }
            return Path.Combine(Directory.GetCurrentDirectory(), "data");
        }
    }

    internal static string CrashLogPath => Path.Combine(AppDataDir, "crash.log");
    internal static string StartupLogPath => Path.Combine(AppDataDir, "startup.log");

    // ---------------------------------------------------------------- 1) TEMP 自愈

    /// <summary>
    /// 探测 TEMP 可写性；不可写则把 TEMP/TMP 切到 %LOCALAPPDATA%\S5A9Launcher\temp。
    /// 必须在 ApplicationConfiguration.Initialize()（内部会调 EnableVisualStyles 写 .ivu）之前调用。
    /// </summary>
    internal static void PrepareTemp()
    {
        string current = "";
        try { current = Path.GetTempPath(); } catch (Exception ex) { TempError = OneLine(ex); }
        TempOriginal = string.IsNullOrWhiteSpace(current) ? "(取不到)" : Trim(current);

        var err = "";
        if (!string.IsNullOrWhiteSpace(current) && Probe(current, out err))
        {
            TempDirUsed = TempOriginal;
            Note("[启动自检] TEMP 可写：" + TempOriginal);
            return;
        }

        if (string.IsNullOrWhiteSpace(TempError)) TempError = err;
        TempFallbackUsed = true;

        foreach (var candidate in FallbackCandidates())
        {
            try
            {
                if (!Probe(candidate, out _)) continue;
            }
            catch { continue; }

            try
            {
                Environment.SetEnvironmentVariable("TEMP", candidate, EnvironmentVariableTarget.Process);
                Environment.SetEnvironmentVariable("TMP", candidate, EnvironmentVariableTarget.Process);
            }
            catch (Exception ex)
            {
                Note("[启动自检] 设置 TEMP 环境变量失败（忽略）：" + OneLine(ex));
            }

            // 设完再用 Path.GetTempPath() 复核一次：.NET 的 .ivu 写盘走的就是它
            var effective = candidate;
            try { effective = Path.GetTempPath(); } catch { }
            TempDirUsed = Trim(effective);

            Note("[启动自检] TEMP 不可用，已回退到 " + TempDirUsed + "（原 TEMP：" + TempOriginal + "，原因：" +
                 (string.IsNullOrWhiteSpace(TempError) ? "写入探测失败" : TempError) + "）");
            WriteStartupLog("TEMP 回退：原始=" + TempOriginal + " → 现在=" + TempDirUsed);
            return;
        }

        // 全都不行：不退出，继续用系统原值启动（Initialize 会被 try/catch 兜住）
        TempDirUsed = TempOriginal;
        Note("[启动自检] TEMP 不可用，且所有兜底目录都不可写（原 TEMP：" + TempOriginal +
             "，原因：" + (string.IsNullOrWhiteSpace(TempError) ? "写入探测失败" : TempError) + "），继续启动（Initialize 异常由兜底吞掉）");
        WriteStartupLog("TEMP 回退失败：无可用候选目录");
    }

    /// <summary>候选兜底目录（按优先级）。</summary>
    private static IEnumerable<string> FallbackCandidates()
    {
        var list = new List<string>();
        void Add(string? p)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(p) && !list.Contains(p!)) list.Add(p!);
            }
            catch { }
        }

        Add(Path.Combine(AppDataDir, "temp"));
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            Add(Path.Combine(local, "S5A9Launcher", "temp"));
        }
        catch { }
        try
        {
            var up = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Add(Path.Combine(up, "AppData", "Local", "S5A9Launcher", "temp"));
        }
        catch { }
        try
        {
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            Add(Path.Combine(roaming, "S5A9Launcher", "temp"));
        }
        catch { }
        try
        {
            var exeDir = Path.GetDirectoryName(Environment.ProcessPath ?? "");
            Add(Path.Combine(exeDir!, "temp"));
        }
        catch { }
        try { Add(Path.Combine(Directory.GetCurrentDirectory(), "temp")); } catch { }
        return list;
    }

    /// <summary>真写一次再删（目录会自动创建）。</summary>
    private static bool Probe(string dir, out string error)
    {
        error = "";
        try
        {
            if (string.IsNullOrWhiteSpace(dir)) { error = "路径为空"; return false; }
            dir = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (dir.Length == 0) { error = "路径为空"; return false; }

            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "s5a9_probe_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp");
            using (var fs = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.WriteByte((byte)'S');
                fs.Flush();
            }
            File.Delete(file);
            return true;
        }
        catch (Exception ex)
        {
            error = OneLine(ex);
            return false;
        }
    }

    private static string Trim(string p) => (p ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    // ---------------------------------------------------------------- 2) 全局兜底

    /// <summary>注册全局异常兜底；必须在创建任何窗口之前调用。</summary>
    internal static void InstallGlobalHandlers()
    {
        try
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        }
        catch (Exception ex)
        {
            Note("[启动自检] SetUnhandledExceptionMode 失败（忽略）：" + OneLine(ex));
        }

        Application.ThreadException += (_, e) => ReportCrash(e.Exception, "UI 线程");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ReportCrash(e.ExceptionObject as Exception, "非 UI 线程");
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            ReportCrash(e.Exception, "未观察的任务异常");
            try { e.SetObserved(); } catch { }
        };
    }

    /// <summary>记录一条启动期结论（写内存 + 追加 startup.log）。</summary>
    internal static void Note(string line)
    {
        try
        {
            var text = line ?? "";
            lock (PendingNotes) PendingNotes.Add(text);
            try { Console.Error.WriteLine("[S5A9] " + text); } catch { }
            AppendLog(StartupLogPath, text);
        }
        catch { }
    }

    /// <summary>把启动期结论写进界面日志（LauncherForm 在 Shown 时调用）。</summary>
    internal static List<string> TakeNotes()
    {
        lock (PendingNotes)
        {
            var copy = new List<string>(PendingNotes);
            PendingNotes.Clear();
            return copy;
        }
    }

    /// <summary>Main 里兜住的致命异常：记录 + 弹可复制错误框（不静默退出）。</summary>
    internal static void ReportFatal(Exception? ex, string where)
    {
        // ReportCrash 内部已经会弹「可复制的错误框」并写明 crash.log 路径，这里不再叠第二个 MessageBox
        ReportCrash(ex, where);
    }

    /// <summary>崩溃处理主流程：写 crash.log → 弹可复制错误框。绝不抛异常。</summary>
    internal static void ReportCrash(Exception? ex, string where)
    {
        string text;
        string path = "";
        try
        {
            text = Describe(ex, where);
            path = WriteCrashLog(text);
        }
        catch
        {
            return;
        }

        // 同时往 startup.log 留一行指纹，方便只看一个文件时也能定位
        try { AppendLog(StartupLogPath, "崩溃：" + OneLine(ex) + "（详见 " + CrashLogPath + "）"); } catch { }

        if (Interlocked.CompareExchange(ref _dialogGuard, 1, 0) != 0) return;
        try
        {
            ShowCopyableBox("程序遇到错误（已记录到 crash.log）", text + Environment.NewLine + Environment.NewLine +
                            "日志文件：" + path);
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _dialogGuard, 0);
        }
    }

    /// <summary>可复制的错误框：多行只读文本 + [复制] / [关闭]。</summary>
    private static void ShowCopyableBox(string title, string text)
    {
        void ShowCore()
        {
            using var dlg = new Form();
            dlg.Text = Program.AppTitle + " Ver" + Program.AppVersion + " · " + title;
            dlg.StartPosition = FormStartPosition.CenterScreen;
            dlg.MinimizeBox = false;
            dlg.MaximizeBox = false;
            dlg.ShowInTaskbar = false;
            dlg.ClientSize = new System.Drawing.Size(760, 470);
            try { dlg.Icon = System.Drawing.SystemIcons.Error; } catch { }

            var box = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Dock = DockStyle.Fill,
                BackColor = System.Drawing.Color.FromArgb(28, 30, 34),
                ForeColor = System.Drawing.Color.FromArgb(228, 230, 235),
                Font = new System.Drawing.Font("Consolas", 9f),
                Text = text ?? ""
            };

            var bar = new Panel { Dock = DockStyle.Bottom, Height = 52 };
            var copy = new Button { Text = "复制全部", Width = 110, Height = 32, Left = 16, Top = 10 };
            var close = new Button { Text = "关闭", Width = 90, Height = 32, Left = 138, Top = 10 };
            copy.Click += (_, __) =>
            {
                try { Clipboard.SetText(box.Text); copy.Text = "已复制"; } catch { copy.Text = "复制失败"; }
            };
            close.Click += (_, __) => dlg.Close();
            bar.Controls.Add(copy);
            bar.Controls.Add(close);

            dlg.Controls.Add(bar);
            dlg.Controls.Add(box);
            dlg.AcceptButton = close;
            dlg.Shown += (_, __) =>
            {
                try { box.SelectionStart = 0; box.SelectionLength = 0; } catch { }
            };
            dlg.ShowDialog();
        }

        // 非 UI 线程：尽力切到主窗体线程；切不过去就只落盘（错误框自己不抛）
        try
        {
            var form = Application.OpenForms.Count > 0 ? Application.OpenForms[0] : null;
            if (form != null && form.IsHandleCreated)
            {
                if (form.InvokeRequired) form.Invoke((Action)ShowCore);
                else ShowCore();
                return;
            }
            if (Application.MessageLoop) { ShowCore(); return; }
        }
        catch { }

        // 没有主窗体（例如 Main 里初始化就崩了）：直接在当前线程 ShowDialog（它自带消息循环）
        try { ShowCore(); } catch { }
    }

    // ---------------------------------------------------------------- 3) 日志落盘

    /// <summary>异常 → 给人看的全文（时间/版本/OS/来源/异常全文/内部异常）。</summary>
    internal static string Describe(Exception? ex, string where)
    {
        var sb = new StringBuilder();
        sb.AppendLine("===== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " =====");
        sb.AppendLine("版本：" + Program.AppTitle + " Ver" + Program.AppVersion + "（文件版本 1.7.0.0）");
        sb.AppendLine("来源：" + (where ?? "(未标注)"));
        sb.AppendLine("系统：" + SafeOsText());
        sb.AppendLine("进程：pid=" + SafePid() + "，64 位=" + SafeIs64() + "，CLR=" + SafeClr());
        sb.AppendLine("TEMP：" + (TempDirUsed.Length > 0 ? TempDirUsed : "(未探测)") +
                      (TempFallbackUsed ? "（已回退，原值 " + TempOriginal + "：" + TempError + "）" : ""));
        sb.AppendLine();
        if (ex == null)
        {
            sb.AppendLine("异常：(无托管异常对象)");
        }
        else
        {
            sb.AppendLine("异常：" + ex.GetType().FullName + ": " + ex.Message);
            sb.AppendLine();
            sb.AppendLine("---- 异常全文 ----");
            sb.AppendLine(SafeToString(ex));
            var inner = ex.InnerException;
            var depth = 0;
            while (inner != null && depth < 8)
            {
                sb.AppendLine("---- 内部异常 #" + (++depth) + "：" + inner.GetType().FullName + ": " + inner.Message + " ----");
                sb.AppendLine(SafeToString(inner));
                inner = inner.InnerException;
            }
        }
        return sb.ToString();
    }

    private static string SafeOsText()
    {
        try { return Environment.OSVersion.VersionString + "（" + Environment.MachineName + "，" + Environment.UserName + "）"; }
        catch { return "(未知)"; }
    }
    private static string SafePid()
    {
        try { return Environment.ProcessId.ToString(CultureInfo.InvariantCulture); } catch { return "?"; }
    }
    private static string SafeIs64()
    {
        try { return Environment.Is64BitProcess ? "是" : "否"; } catch { return "?"; }
    }
    private static string SafeClr()
    {
        try { return Environment.Version.ToString(); } catch { return "?"; }
    }
    private static string SafeToString(Exception ex)
    {
        try { return ex.ToString(); } catch { return ex.GetType().FullName + ": " + ex.Message; }
    }

    /// <summary>写 crash.log（超 512KB 先滚到 crash.log.1，避免无限长大）；返回真正写入的文件路径。</summary>
    private static string WriteCrashLog(string text)
    {
        return WriteWithFallback(CrashLogPath, text, 512 * 1024) ?? CrashLogPath;
    }

    private static void WriteStartupLog(string line)
    {
        try { AppendLog(StartupLogPath, "[启动自检] " + line); } catch { }
    }

    private static void AppendLog(string path, string line)
    {
        var stamped = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "] " + line;
        WriteWithFallback(path, stamped, 256 * 1024);
    }

    /// <summary>
    /// 按「首选路径 → exe 同级 → 工作目录」顺序尝试写入，返回真正写成功的路径（全失败返回 null）。
    /// 首选路径通常是 %LOCALAPPDATA%\S5A9Launcher\*；该目录被安全软件/受限环境下拦掉时自动降级，
    /// 保证“崩溃了一定有记录”，同时不把首选路径的失败刷到 stderr（只在全失败时才报一次）。
    /// </summary>
    private static string? WriteWithFallback(string primary, string text, int maxBytes)
    {
        Exception? last = null;
        var first = true;
        foreach (var path in LogPathCandidates(primary))
        {
            try
            {
                lock (FileLock) AppendLogCore(path, text, maxBytes);
                if (!first) MarkFallbackUsed(path);
                return path;
            }
            catch (Exception ex)
            {
                last = ex;
                first = false;
            }
        }

        try { Console.Error.WriteLine("[S5A9] 日志写入失败 " + primary + " → " + OneLine(last)); } catch { }
        return null;
    }

    /// <summary>降级写入时在正文里注一句“为什么在这个位置”，避免排障时误以为路径配错了。</summary>
    private static void MarkFallbackUsed(string usedPath)
    {
        try
        {
            lock (FileLock)
                File.AppendAllText(usedPath,
                    "[提示] 首选日志目录不可写，本文件是降级位置：首选 = " + CrashLogPath + Environment.NewLine,
                    new UTF8Encoding(false));
        }
        catch { }
    }

    private static IEnumerable<string> LogPathCandidates(string primary)
    {
        var list = new List<string>();
        void Add(string? p)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(p)) return;
                if (!list.Contains(p!, StringComparer.OrdinalIgnoreCase)) list.Add(p!);
            }
            catch { }
        }
        Add(primary);
        var name = "log";
        try { name = Path.GetFileName(primary); } catch { }
        try { Add(Path.Combine(AppContext.BaseDirectory, name)); } catch { }
        try { Add(Path.Combine(Directory.GetCurrentDirectory(), name)); } catch { }
        return list;
    }

    private static void AppendLogCore(string path, string text, int maxBytes)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir!);

        try
        {
            var fi = new FileInfo(path);
            if (fi.Exists && fi.Length > maxBytes)
            {
                var bak = path + ".1";
                try { if (File.Exists(bak)) File.Delete(bak); } catch { }
                try { File.Move(path, bak); } catch { }
            }
        }
        catch { }

        var payload = text.EndsWith("\n", StringComparison.Ordinal) ? text : text + Environment.NewLine;
        File.AppendAllText(path, payload + Environment.NewLine, new UTF8Encoding(false));
    }

    /// <summary>单行化（日志用）。</summary>
    internal static string OneLine(Exception? ex)
    {
        if (ex == null) return "(无异常)";
        var msg = (ex.GetType().Name + ": " + ex.Message).Replace("\r", " ").Replace("\n", " ");
        return msg.Length > 400 ? msg.Substring(0, 400) + "…" : msg;
    }
}
