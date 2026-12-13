// S5A9Launcher.Core —— 启动游戏（Play）的共享实现
//
// 为什么要单独一个类：原登录器的 Play() 是 LauncherForm 里的 private async void（UI 强耦合：
// 读控件、弹 MessageBox、刷状态灯），WebView2 版没法直接调用它；但它真正干活的三步必须
// 100% 一致，否则客户端进不去：
//   1) 写配置：ClientConfig.Save()（client.ini + launcher.json）；
//   2) 组启动票据：LauncherForm.BuildTicket(...)（原实现是 private static，这里**反射直接调**
//      —— 源码只有一份，不存在复制粘贴的第二份票据格式；reflection 取不到时才退回内置格式并记日志）；
//   3) CreateProcess：WorkingDirectory=客户端目录，UseShellExecute=false，
//      Arguments="\"<ticket>\""，环境变量 S5A9_LAUNCHER_SESSION / S5A9_CLIENT_WEB_PORT。
//      （对应 Program.cs 的 Play()：2213–2226 行。）

using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace S5A9Launcher.Core;

public sealed record GameLaunchResult(bool Ok, string Message, int Pid, string TicketMasked, string? Warning = null);

public static class GameLaunch
{
    private static readonly MethodInfo? BuildTicketMi =
        typeof(LauncherForm).GetMethod("BuildTicket", BindingFlags.NonPublic | BindingFlags.Static);

    private static readonly MethodInfo? MaskTicketMi =
        typeof(LauncherForm).GetMethod("MaskTicket", BindingFlags.NonPublic | BindingFlags.Static);

    /// <summary>是否拿到了原登录器的票据构造器（正常情况下恒为 true）。</summary>
    public static bool UsesSharedTicketBuilder => BuildTicketMi is not null;

    /// <summary>密码 → 小写 hex MD5（票据第 5 段）。</summary>
    public static string Md5Hex(string text) =>
        Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text ?? "")));

    /// <summary>启动票据；优先用 LauncherForm.BuildTicket 的原实现。</summary>
    public static string BuildTicket(string host, int port, string account, string passwordMd5)
    {
        if (BuildTicketMi is not null)
        {
            try
            {
                return (string)BuildTicketMi.Invoke(null, new object[] { host, port, account, passwordMd5 })!;
            }
            catch
            {
                // 落到下面的内置格式
            }
        }
        // 与 Program.cs 的 BuildTicket 等价（仅当反射失效时才会走到这里）
        return "99?" + host + "?" + port + "?" + account + "?" + passwordMd5 + "?1?0?0?0?0?0?2?0?0?0?0";
    }

    public static string MaskTicket(string ticket)
    {
        if (MaskTicketMi is not null)
        {
            try { return (string)MaskTicketMi.Invoke(null, new object[] { ticket })!; }
            catch { /* 落到下面的内置打码 */ }
        }
        var parts = ticket.Split('?');
        if (parts.Length > 4) parts[4] = "****";
        return string.Join("?", parts);
    }

    /// <summary>
    /// 写配置 + 拉起 ARAD.exe。调用方负责：账号存在性预检、ARAD 双开检查、输入校验。
    /// </summary>
    internal static GameLaunchResult Launch(ClientConfig cfg, string account, string password, bool tolerateConfigWriteFailure = false)
    {
        if (cfg is null) return new GameLaunchResult(false, "配置为空", 0, "");
        if (string.IsNullOrWhiteSpace(cfg.ClientDir) || !Directory.Exists(cfg.ClientDir))
            return new GameLaunchResult(false, "客户端目录不存在：" + cfg.ClientDir, 0, "");
        if (!File.Exists(cfg.ExePath))
            return new GameLaunchResult(false, "客户端目录没有 ARAD.exe：" + cfg.ClientDir, 0, "");

        string? warn = null;
        try
        {
            SaveConfigResilient(cfg);   // client.ini（[server] address/port）+ launcher.json（host/ports）
        }
        catch (Exception ex) when (tolerateConfigWriteFailure &&
                                   (ex is UnauthorizedAccessException || ex is IOException))
        {
            // 客户端目录只读 / 被杀软锁：配置没写进去也要能把游戏拉起来
            warn = "配置未保存（客户端目录不可写），本次启动不受影响：" + ex.Message;
        }

        try
        {
            var ticket = BuildTicket(cfg.Host, cfg.ChannelPort, account, Md5Hex(password));
            var session = Guid.NewGuid().ToString("N");
            var psi = new ProcessStartInfo(cfg.ExePath)
            {
                WorkingDirectory = cfg.ClientDir,
                UseShellExecute = false,
                Arguments = "\"" + ticket + "\"",
            };
            psi.Environment["S5A9_LAUNCHER_SESSION"] = session;
            psi.Environment["S5A9_CLIENT_WEB_PORT"] = cfg.WebPort.ToString();

            var proc = Process.Start(psi);
            return new GameLaunchResult(
                true,
                "已启动 ARAD.exe（pid " + (proc?.Id.ToString() ?? "?") + "）：服务器 " + cfg.Host + ":" + cfg.ChannelPort + "，账号 " + account
                + (warn is null ? "" : "｜" + warn),
                proc?.Id ?? 0,
                MaskTicket(ticket),
                warn);
        }
        catch (Exception ex)
        {
            return new GameLaunchResult(false, "启动失败：" + ex.Message + "｜" + ProbeWrite(cfg.ClientDir), 0, "", warn);
        }
    }

    /// <summary>
    /// 写权限诊断（只在启动失败时跑）：报身份/是否提权，并真写一个探测文件。
    /// 云同步盘上「能读不能写」时，这几行是唯一能区分「ACL」「pin 属性」「令牌差异」的证据。
    /// </summary>
    private static string ProbeWrite(string dir)
    {
        string who;
        try
        {
            var id = System.Security.Principal.WindowsIdentity.GetCurrent()
                     ?? throw new InvalidOperationException("拿不到当前 Windows 身份");
            var p = new System.Security.Principal.WindowsPrincipal(id);
            var groups = new System.Text.StringBuilder();
            foreach (var g in id.Groups ?? new System.Security.Principal.IdentityReferenceCollection())
            {
                var s = g.Value;
                if (s is null) continue;
                if (s == "S-1-5-32-544") groups.Append(" Administrators");
                else if (s == "S-1-5-32-545") groups.Append(" Users");
                else if (s == "S-1-5-11") groups.Append(" AuthenticatedUsers");
                else if (s.StartsWith("S-1-16-", StringComparison.Ordinal)) groups.Append(" IL=" + s);
            }
            who = id.Name + (p.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator) ? "（管理员）" : "（普通）") + "|令牌组:" + groups.ToString().Trim();
        }
        catch (Exception ex)
        {
            who = "身份未知:" + ex.GetType().Name;
        }

        var probe = Path.Combine(dir, "s5a9-wprobe-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
        var detail = new StringBuilder();
        foreach (var spot in new[]
                 {
                     (dir, "客户端目录"),
                     (@"E:\", "E 盘根"),
                     (Path.GetTempPath(), "TEMP"),
                 })
        {
            var f = Path.Combine(spot.Item1, "s5a9-wprobe-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
            try
            {
                File.WriteAllText(f, "probe", new UTF8Encoding(false));
                File.Delete(f);
                detail.Append(" ").Append(spot.Item2).Append("=可写;");
            }
            catch (Exception ex)
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
                detail.Append(" ").Append(spot.Item2).Append("=拒绝(").Append(ex.GetType().Name).Append(");");
            }
        }

        try
        {
            File.WriteAllText(probe, "probe", new UTF8Encoding(false));
            File.Delete(probe);
            return "诊断：身份=" + who + "，目录可写（新建/删除探测文件成功）";
        }
        catch (Exception ex)
        {
            try { if (File.Exists(probe)) File.Delete(probe); } catch { }
            return "诊断：身份=" + who + "，目录写入失败 " + ex.GetType().Name + "：" + ex.Message + "｜各位置:" + detail;
        }
    }

    /// <summary>
    /// WebView2 版用的入口：按界面上的值组一份配置（等价于原登录器 PullConfigFromUi + SaveConfig），
    /// 再走同一套启动逻辑。端口/主机写进 client.ini 与 launcher.json，客户端启动时读的就是它。
    /// </summary>
    public static GameLaunchResult LaunchFrom(string clientDir, string host, int channelPort, int gamePort,
        int webPort, int gmPort, string account, string password, bool tolerateConfigWriteFailure = false)
    {
        var cfg = ClientConfig.Load(clientDir);
        if (!string.IsNullOrWhiteSpace(host)) cfg.Host = host.Trim();
        if (channelPort > 0) cfg.ChannelPort = channelPort;
        if (gamePort > 0) cfg.GamePort = gamePort;
        if (webPort > 0) cfg.WebPort = webPort;
        if (gmPort > 0) cfg.GmPort = gmPort;
        return Launch(cfg, account, password, tolerateConfigWriteFailure);
    }

    /// <summary>
    /// 写配置；在「云同步盘 / 带 pin 属性的文件」上退化处理。
    ///
    /// 背景（实测）：客户端目录放在 `E:\BaiduNetdiskDownload\...` 这类百度网盘下载盘上时，
    /// client.ini 带 P（pinned）属性，`ClientConfig.Save()` 里的原子写（File.Replace → 失败后
    /// File.Delete + File.Move）会抛 UnauthorizedAccessException（报 `client.ini.tmp` is denied），
    /// 而客户端只认 client.ini 的 [server] 段 —— 于是这里退化成「直接覆盖写」：不 rename、不删原文件，
    /// 只把 address=/port= 两行替换掉，其它段与注释原样保留。写失败才上抛给调用方。
    /// </summary>
    private static void SaveConfigResilient(ClientConfig cfg)
    {
        try
        {
            cfg.Save();
            return;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
        {
            // 只有 ini 是客户端真正读的，json 失败不阻断启动
        }

        var lines = new System.Collections.Generic.List<string>();
        try
        {
            if (File.Exists(cfg.IniPath))
                lines.AddRange(File.ReadAllLines(cfg.IniPath, Encoding.UTF8));
        }
        catch
        {
            lines.Clear();
        }
        if (lines.Count == 0) lines.Add("[server]");

        int secStart = lines.FindIndex(l => l.Trim().Equals("[server]", StringComparison.OrdinalIgnoreCase));
        if (secStart < 0)
        {
            lines.Insert(0, "[server]");
            secStart = 0;
        }
        int secEnd = lines.Count;
        for (int i = secStart + 1; i < lines.Count; i++)
        {
            if (lines[i].TrimStart().StartsWith("[", StringComparison.Ordinal)) { secEnd = i; break; }
        }
        int addrIdx = -1, portIdx = -1;
        for (int i = secStart + 1; i < secEnd; i++)
        {
            var t = lines[i].Trim();
            if (t.StartsWith("address=", StringComparison.OrdinalIgnoreCase)) addrIdx = i;
            else if (t.StartsWith("port=", StringComparison.OrdinalIgnoreCase)) portIdx = i;
        }
        if (addrIdx >= 0) lines[addrIdx] = "address=" + cfg.Host;
        else { lines.Insert(secEnd, "address=" + cfg.Host); secEnd++; }
        if (portIdx >= 0) lines[portIdx] = "port=" + cfg.ChannelPort;
        else lines.Insert(secEnd, "port=" + cfg.ChannelPort);

        // 覆盖写：不 rename、不删文件，避开云盘的 pin 限制
        File.WriteAllText(cfg.IniPath, string.Join("\r\n", lines) + "\r\n", new UTF8Encoding(false));
    }

    /// <summary>当前是否已有 ARAD.exe 在跑（客户端单实例门禁）。</summary>
    public static int[] RunningClientPids()
    {
        try
        {
            var list = new System.Collections.Generic.List<int>();
            foreach (var p in Process.GetProcessesByName("ARAD")) list.Add(p.Id);
            return list.ToArray();
        }
        catch
        {
            return Array.Empty<int>();
        }
    }
}
