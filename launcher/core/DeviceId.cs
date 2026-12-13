// S5A9Launcher.Core —— 设备软指纹（v2.1.1）
//
// 服务端要按「ip + device」分桶限制注册。MAC / CPU 序列号服务端读不到，只能由客户端自报，
// 所以这里算一个软指纹：**只上报哈希**，原始值一律不出本机。
//
// 计算：sha256( MachineGuid | 第一块物理网卡 MAC | 系统盘卷序列号 | ProcessorId(若可得) )
//       → 取前 32 位小写 hex
//
// 口径：
//   · 任一来源取不到 → 跳过该项（不抛异常、不影响注册）；
//   · 一个来源都没有 → 返回空串，调用方**不要发 deviceId 字段**（不发空串）；
//   · 进程内只算一次（缓存），同一台机器两次启动得到同一个值；
//   · 不读用户隐私目录、不联网校验。
//   · 测试：环境变量 S5A9_DEVICEID_FAIL=1 时强制返回空串（模拟全部来源失效）。

using System;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace S5A9Launcher.Core;

public static class DeviceId
{
    private static string? _cached;
    private static bool _computed;

    /// <summary>取不到任何来源时的「故障模式」开关（仅用于验收：模拟设备识别失败）。</summary>
    public static bool FailMode
    {
        get
        {
            var v = Environment.GetEnvironmentVariable("S5A9_DEVICEID_FAIL");
            return v is "1" or "true" or "TRUE";
        }
    }

    /// <summary>32 位小写 hex；全来源都取不到时返回空串。</summary>
    public static string Current()
    {
        if (_computed) return _cached ?? "";
        _computed = true;
        _cached = Compute();
        return _cached;
    }

    /// <summary>诊断用：列出这次参与哈希的来源名（不含原始值），写日志便于排查。</summary>
    public static string SourceSummary
    {
        get
        {
            if (FailMode) return "（模拟失败：S5A9_DEVICEID_FAIL=1）";
            var parts = new System.Collections.Generic.List<string>(4);
            if (!string.IsNullOrEmpty(MachineGuid())) parts.Add("machineGuid");
            if (!string.IsNullOrEmpty(FirstMac())) parts.Add("mac");
            if (!string.IsNullOrEmpty(SystemVolumeSerial())) parts.Add("volume");
            if (!string.IsNullOrEmpty(ProcessorId())) parts.Add("cpu");
            return parts.Count == 0 ? "（无来源）" : string.Join("+", parts);
        }
    }

    private static string Compute()
    {
        if (FailMode) return "";
        var sb = new StringBuilder();
        void Take(string? v)
        {
            var s = (v ?? "").Trim();
            if (s.Length > 0) sb.Append(s.ToLowerInvariant()).Append('|');
        }

        Take(MachineGuid());
        Take(FirstMac());
        Take(SystemVolumeSerial());
        Take(ProcessorId());

        if (sb.Length == 0) return "";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexStringLower(hash)[..32];
    }

    /// <summary>注册表 MachineGuid（最稳定的机器标识）。</summary>
    public static string? MachineGuid()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            return k?.GetValue("MachineGuid") as string;
        }
        catch { return null; }
    }

    /// <summary>第一块物理网卡（以太网 / 无线，跳过回环与隧道）的 MAC。</summary>
    public static string? FirstMac()
    {
        try
        {
            var nic = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                            or NetworkInterfaceType.GigabitEthernet
                            or NetworkInterfaceType.Wireless80211
                            or NetworkInterfaceType.FastEthernetT
                            or NetworkInterfaceType.FastEthernetFx)
                .Where(n => n.GetPhysicalAddress().GetAddressBytes().Length == 6)
                .OrderBy(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 1 : 0)
                .ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            var mac = nic?.GetPhysicalAddress()?.ToString();
            return string.IsNullOrWhiteSpace(mac) || mac == "000000000000" ? null : mac;
        }
        catch { return null; }
    }

    /// <summary>系统盘卷序列号（Win32 GetVolumeInformation）。</summary>
    public static string? SystemVolumeSerial()
    {
        try
        {
            var root = System.IO.Path.GetPathRoot(Environment.SystemDirectory);
            if (string.IsNullOrWhiteSpace(root)) return null;
            var vol = new StringBuilder(64);
            var fs = new StringBuilder(64);
            if (!GetVolumeInformationW(root, vol, vol.Capacity, out var serial, out _, out _, fs, fs.Capacity)) return null;
            return serial == 0 ? null : serial.ToString("X8");
        }
        catch { return null; }
    }

    /// <summary>CPU ProcessorId：没有 System.Management 依赖，改读注册表里的处理器标识（取不到返回 null）。</summary>
    public static string? ProcessorId()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var id = k?.GetValue("Identifier") as string;      // 形如 "Intel64 Family 6 Model 154 Stepping 3"
            var name = k?.GetValue("ProcessorNameString") as string;
            return string.IsNullOrWhiteSpace(id) ? name : id;
        }
        catch { return null; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(
        string lpRootPathName,
        StringBuilder? lpVolumeNameBuffer,
        int nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        StringBuilder? lpFileSystemNameBuffer,
        int nFileSystemNameSize);
}
