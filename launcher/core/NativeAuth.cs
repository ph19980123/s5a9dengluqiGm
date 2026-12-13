// 再战魔界登录器 · 游戏端口（15101）原生协议口令探针（v2.1.0）
//
// 这一段原样从原生登录器 S5A9Launcher\Program.cs 的 NativeAuth 迁出，行为、帧格式、
// 判据与返回说明一字未改（迁出只是为了让原生与 Web 两端共用同一份实现）：
//   帧格式来自 DfoServer GameFrame / NativeLoginRequest —— 13 字节头
//   （kind=1、opcode、总长、CRC32(POLY 0x4DB89129)、seq）+ body；
//   流程：连上后先收 CHANNELINFO → 发 0x061A 预检 → 发 0x0001 LOGIN（body 带 md5 小写 hex 摘要）
//   → 有回包即视为登录被接受（账号或密码错时服务端直接断链，读不到回包）。
//
// 用途：Web 登录器在拉起 ARAD 之前用它校验口令，避免"密码错了照样进游戏"。

using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace S5A9Launcher.Core;

public static class NativeAuth
{
    private const uint Poly = 0x4DB89129;
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var t = new uint[256];
        for (uint v = 0; v < 256; v++)
        {
            uint x = v;
            for (int i = 0; i < 8; i++) x = (x >> 1) ^ (((x & 1) != 0) ? Poly : 0);
            t[v] = x;
        }
        return t;
    }

    private static uint Crc(byte[] data)
    {
        uint x = 0xFFFFFFFF;
        foreach (var b in data) x = (x >> 8) ^ Table[(x ^ b) & 0xFF];
        return ~x;
    }

    private static byte[] Frame(ushort opcode, ushort seq, byte[] body)
    {
        var f = new byte[13 + body.Length];
        f[0] = 1;
        BitConverter.TryWriteBytes(f.AsSpan(1, 2), opcode);
        BitConverter.TryWriteBytes(f.AsSpan(3, 4), f.Length);
        BitConverter.TryWriteBytes(f.AsSpan(11, 2), seq);
        Buffer.BlockCopy(body, 0, f, 13, body.Length);
        BitConverter.TryWriteBytes(f.AsSpan(7, 4), Crc(f.AsSpan(11).ToArray()));
        return f;
    }

    private static byte[] AccountField(string account)
    {
        var a = Encoding.ASCII.GetBytes(account);
        var buf = new byte[4 + a.Length];
        BitConverter.TryWriteBytes(buf.AsSpan(0, 4), a.Length);
        Buffer.BlockCopy(a, 0, buf, 4, a.Length);
        return buf;
    }

    private static byte[] PrecheckBody(string account) =>
        AccountField(account).Concat(new byte[] { 0 }).ToArray();

    private static byte[] LoginBody(string account, string digest)
    {
        var d = Encoding.ASCII.GetBytes(digest);
        using var ms = new MemoryStream();
        void W(byte[] bytes) => ms.Write(bytes, 0, bytes.Length);
        void I32(int v) { var b = new byte[4]; BitConverter.TryWriteBytes(b, v); ms.Write(b, 0, 4); }

        W(AccountField(account));
        ms.WriteByte(0);
        I32(d.Length);
        W(d);
        ms.WriteByte(0);
        I32(0);          // 128 以内长度前缀数据（空）
        I32(512);        // 512 校验块
        W(new byte[512 + 4 + 4 + 2]);
        ms.WriteByte(0); // count = 0
        ms.WriteByte(0); // count*4 + 1
        return ms.ToArray();
    }

    private static bool ReadExact(Stream s, byte[] buf, int offset, int count)
    {
        int got = 0;
        while (got < count)
        {
            int n = s.Read(buf, offset + got, count - got);
            if (n <= 0) return false;
            got += n;
        }
        return true;
    }

    private static byte[]? ReadFrame(Stream s, out ushort opcode, out int len)
    {
        opcode = 0;
        len = 0;
        var head = new byte[13];
        if (!ReadExact(s, head, 0, 13)) return null;
        len = BitConverter.ToInt32(head, 3);
        if (len < 13 || len > 65536) return null;
        opcode = BitConverter.ToUInt16(head, 1);
        var body = new byte[len - 13];
        if (body.Length > 0 && !ReadExact(s, body, 0, body.Length)) return null;
        return body;
    }

    /// <summary>返回 (是否登录成功, 说明)。成功判据：发出 LOGIN 后服务端有回包（账号密码错会直接断链）。</summary>
    public static (bool Ok, string Detail) Check(string host, int port, string account, string password, int timeoutMs)
    {
        var digest = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(password ?? "")));
        TcpClient? tcp = null;
        try
        {
            tcp = new TcpClient { NoDelay = true };
            var task = tcp.ConnectAsync(host, port);
            if (!task.Wait(timeoutMs)) return (false, "连接 " + host + ":" + port + " 超时");
            if (task.IsFaulted) return (false, DescribeNet(task.Exception));

            tcp.ReceiveTimeout = timeoutMs;
            using var ns = tcp.GetStream();

            if (ReadFrame(ns, out _, out _) is null) return (false, "服务端未下发 CHANNELINFO");

            var pre = Frame(0x061A, 1, PrecheckBody(account));
            ns.Write(pre, 0, pre.Length);
            ns.Flush();
            if (ReadFrame(ns, out _, out _) is null) return (false, "预检(precheck)无回包");

            var login = Frame(0x0001, 2, LoginBody(account, digest));
            ns.Write(login, 0, login.Length);
            ns.Flush();

            var reply = ReadFrame(ns, out var opcode, out var len);
            if (reply is null) return (false, "账号或密码不正确（服务端断开连接）");
            return (true, "登录被接受（回包 opcode=" + opcode + "，len=" + len + "）");
        }
        catch (Exception ex)
        {
            return (false, DescribeNet(ex));
        }
        finally
        {
            try { tcp?.Close(); } catch { }
        }
    }

    private static string DescribeNet(Exception? ex)
    {
        ex = ex is AggregateException ae ? ae.InnerException ?? ex : ex;
        return ex switch
        {
            null => "未知错误",
            SocketException se when se.SocketErrorCode == SocketError.ConnectionRefused => "连接被拒绝（服务端未启动或端口未开）",
            SocketException se when se.SocketErrorCode == SocketError.TimedOut => "连接超时（安全组未放通）",
            SocketException se => se.SocketErrorCode.ToString(),
            IOException io when io.InnerException is SocketException se2 => DescribeNet(se2),
            _ => ex.Message,
        };
    }
}
