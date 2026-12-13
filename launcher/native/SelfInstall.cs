// v1.7 追加：自安装落点（把登录器复制到 %LOCALAPPDATA%\S5A9\ + 桌面快捷方式）
//
// 背景（lead 实测结论，2026-12-10）：「打开文件 - 安全警告 / 你想运行此文件吗？」
// 既不是签名问题、也不是安全软件、也不是 Zone.Identifier，而是**卷/路径**触发的外壳确认：
//   同一份签名 exe（CN=S5A9 Studio / 指纹 4687364C…6B0D6）双击 3 次/组
//     D:\deepseek work\launcher\S5A9Launcher\publish\S5A9Launcher.exe   启动 1/3，弹窗 3/3
//     C:\Users\Public\S5A9Launcher_c.exe                                启动 3/3，弹窗 0/3
//     桌面快捷方式 → %LOCALAPPDATA%\S5A9\S5A9Launcher.exe               启动 3/3，弹窗 0/3
// 弹窗宿主是 explorer.exe（三个弹窗 owner 全是它），所以只能靠“换个落点 + 快捷方式”绕开。
//
// 本类只做三件事，不碰任何业务逻辑（ClientConfig / LoadManifest / GmClient / Native / Play 都不经过这里）：
//   1) 判断当前 exe 是否已在“安全落点”（%LOCALAPPDATA% 或用户目录下）；
//   2) 不在安全落点时，首启问一次（结果记进 ui.json 的 relocateAsked，之后不再打扰）；
//   3) 复制 exe（大小 + sha256 一致就跳过，不会每次启动都复制）、顺带搬 ui.json、建桌面 lnk。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows.Forms;

/// <summary>v1.7：自安装落点与桌面快捷方式（只解决外壳确认弹窗，不参与启动票据/客户端配置）。</summary>
internal static class SelfInstall
{
    internal const string InstallDirName = "S5A9";
    internal const string ShortcutName = "再战魔界 S5A9 登录器.lnk";
    internal const string UiFileName = "s5a9-launcher-ui.json";

    internal static string CurrentExe
    {
        get
        {
            try
            {
                var p = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(p)) return p!;
            }
            catch { }
            return Application.ExecutablePath;
        }
    }

    internal static string InstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), InstallDirName);

    internal static string InstallExe => Path.Combine(InstallDir, "S5A9Launcher.exe");

    private static string DesktopDir
    {
        get
        {
            var d = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(d)) d = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            return d;
        }
    }

    private static string DesktopLnk => Path.Combine(DesktopDir, ShortcutName);

    /// <summary>%LOCALAPPDATA% 或 用户目录 之下就算安全落点（实测这两处经快捷方式启动不再被外壳问）。</summary>
    internal static bool IsSafePlace(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        try
        {
            var full = Path.GetFullPath(exePath);
            foreach (var special in new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.UserProfile })
            {
                var root = Environment.GetFolderPath(special);
                if (string.IsNullOrWhiteSpace(root)) continue;
                root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch { }
        return false;
    }

    private static string Sha256(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(fs));
    }

    /// <summary>大小 + sha256 都一致才算同一份（避免每次启动重复复制）。</summary>
    internal static bool SameFile(string a, string b)
    {
        try
        {
            if (!File.Exists(a) || !File.Exists(b)) return false;
            var fa = new FileInfo(a);
            var fb = new FileInfo(b);
            if (fa.Length != fb.Length) return false;
            return string.Equals(Sha256(a), Sha256(b), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>用 WScript.Shell COM 建桌面快捷方式（不引第三方库）。</summary>
    internal static bool CreateShortcut(string lnkPath, string target, string workDir, out string error)
    {
        error = "";
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type is null) { error = "WScript.Shell 不可用"; return false; }
            dynamic shell = Activator.CreateInstance(type)!;
            dynamic lnk = shell.CreateShortcut(lnkPath);
            lnk.TargetPath = target;
            lnk.WorkingDirectory = workDir;
            lnk.IconLocation = target + ",0";
            lnk.Description = "再战魔界 · S5A9 自建服登录器";
            lnk.WindowStyle = 1;
            lnk.Save();
            return File.Exists(lnkPath);
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 首启检查：不在安全落点就问一次、复制到 %LOCALAPPDATA%\S5A9\ 并建桌面快捷方式。
    /// 返回要写进界面日志的行；返回空列表表示“无需提示、也无需记录”。
    /// </summary>
    internal static List<string> OfferIfNeeded(IWin32Window owner, bool alreadyAsked)
    {
        var lines = new List<string>();
        var exe = CurrentExe;
        if (IsSafePlace(exe))
        {
            // 已经在安全落点：只在装了但快捷方式丢了的时候静默补一个
            try
            {
                if (SameFile(exe, InstallExe) && !File.Exists(DesktopLnk) &&
                    CreateShortcut(DesktopLnk, InstallExe, Path.GetDirectoryName(exe) ?? InstallDir, out _))
                {
                    lines.Add("[启动] 桌面快捷方式已补建：" + DesktopLnk);
                }
            }
            catch { }
            return lines;
        }

        if (alreadyAsked)
        {
            // 问过一次就不再打扰；只在装了副本且哈希过期/快捷方式缺失时静默处理
            try
            {
                if (File.Exists(InstallExe) && !SameFile(exe, InstallExe))
                {
                    var dir = InstallDir;
                    Directory.CreateDirectory(dir);
                    File.Copy(exe, InstallExe, true);
                    lines.Add("[启动] 已更新 %LOCALAPPDATA% 下的登录器副本：" + InstallExe);
                }
                if (File.Exists(InstallExe) && !File.Exists(DesktopLnk))
                {
                    var work = Path.GetDirectoryName(exe) ?? InstallDir;
                    if (CreateShortcut(DesktopLnk, InstallExe, work, out var err))
                        lines.Add("[启动] 桌面快捷方式已补建：" + DesktopLnk);
                    else
                        lines.Add("[启动] 桌面快捷方式创建失败：" + err);
                }
            }
            catch { }
            return lines;
        }

        var workDir = Path.GetDirectoryName(exe) ?? InstallDir;
        var answer = MessageBox.Show(owner,
            "检测到登录器是从数据盘直接启动的：\r\n  " + exe + "\r\n\r\n" +
            "这种位置双击时，Windows 外壳（explorer.exe）可能弹一次「打开文件 - 安全警告 / 你想运行此文件吗？」" +
            "——实测与签名无关（签名有效、发行商 CN=S5A9 Studio），只跟 exe 所在的位置有关；" +
            "放在 %LOCALAPPDATA% 下、用桌面快捷方式启动则 3/3 不再弹。\r\n\r\n" +
            "是否现在把登录器复制到：\r\n  " + InstallExe + "\r\n" +
            "并在桌面创建快捷方式「" + ShortcutName + "」？\r\n" +
            "（复制后工作目录仍指向客户端目录，账号/主题等配置会一起搬过去；以后请用桌面快捷方式启动。）",
            Program.AppTitle + " Ver" + Program.AppVersion + " · 换个启动位置，避免每次都被问一次",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1) == DialogResult.Yes;

        if (!answer)
        {
            lines.Add("[启动] 已跳过“复制到 %LOCALAPPDATA%”：从数据盘直接双击时，外壳可能问一次「你想运行此文件吗」，点「运行」即可；" +
                      "也可以右键 exe → 属性 → 解除锁定，或用 tools\\Fix-ShellAsk.ps1 修 exefile 关联。");
            return lines;
        }

        try
        {
            Directory.CreateDirectory(InstallDir);
            if (SameFile(exe, InstallExe))
            {
                lines.Add("[启动] %LOCALAPPDATA% 下已有同一份登录器（大小+sha256 一致），跳过复制：" + InstallExe);
            }
            else
            {
                File.Copy(exe, InstallExe, true);
                lines.Add("[启动] 已复制登录器到：" + InstallExe);
            }

            // 配置一起搬：新落点没有 ui.json 时，把旧 exe 同级的配置复制过去（账号/主题/令牌不丢）
            try
            {
                var srcUi = Path.Combine(workDir, UiFileName);
                var dstUi = Path.Combine(InstallDir, UiFileName);
                if (File.Exists(srcUi) && !File.Exists(dstUi))
                {
                    File.Copy(srcUi, dstUi);
                    lines.Add("[启动] 已一并复制配置：" + dstUi);
                }
            }
            catch (Exception ex) { lines.Add("[启动] 配置复制失败（不影响启动）：" + StartupHooks.OneLine(ex)); }

            if (CreateShortcut(DesktopLnk, InstallExe, workDir, out var err))
                lines.Add("[启动] 已创建桌面快捷方式：" + DesktopLnk + "（目标 " + InstallExe + "，工作目录 " + workDir + "）");
            else
                lines.Add("[启动] 桌面快捷方式创建失败：" + err + "（可手动把 " + InstallExe + " 发到桌面）");
        }
        catch (Exception ex)
        {
            lines.Add("[启动] 自安装失败（不影响本次启动）：" + StartupHooks.OneLine(ex));
        }
        return lines;
    }
}
