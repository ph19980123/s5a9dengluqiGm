// S5A9Gen —— PE 资源修补：改图标（RT_ICON / RT_GROUP_ICON）与版本信息（RT_VERSION）
// 只用 kernel32 的 BeginUpdateResource / UpdateResource / EndUpdateResource，
// 不依赖 rcedit 或 Windows SDK。改完由调用方重新签名（改资源会让既有签名失效）。

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace S5A9Gen;

internal static class ResourcePatcher
{
    private static readonly IntPtr RT_GROUP_ICON = (IntPtr)14;
    private static readonly IntPtr RT_ICON = (IntPtr)3;
    private static readonly IntPtr RT_VERSION = (IntPtr)16;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr BeginUpdateResourceW(string fileName, bool deleteExistingResources);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateResourceW(IntPtr hUpdate, IntPtr type, IntPtr name, ushort language, byte[] data, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool EndUpdateResourceW(IntPtr hUpdate, bool discard);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryExW(string fileName, IntPtr file, uint flags);

    [DllImport("kernel32.dll")]
    private static extern bool FreeLibrary(IntPtr module);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool EnumResourceNamesW(IntPtr module, IntPtr type, EnumResNameProc callback, IntPtr param);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr FindResourceW(IntPtr module, IntPtr name, IntPtr type);

    private delegate bool EnumResNameProc(IntPtr module, IntPtr type, IntPtr name, IntPtr param);

    private const uint LOAD_LIBRARY_AS_DATAFILE = 0x00000002;
    private const uint LOAD_LIBRARY_AS_IMAGE_RESOURCE = 0x00000020;

    /// <summary>枚举 exe 里某类资源的所有 id（RT_GROUP_ICON / RT_VERSION 用）。</summary>
    private static List<int> EnumIds(string exePath, IntPtr type)
    {
        var ids = new List<int>();
        var h = LoadLibraryExW(exePath, IntPtr.Zero, LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_IMAGE_RESOURCE);
        if (h == IntPtr.Zero) return ids;
        try
        {
            EnumResourceNamesW(h, type, (m, t, name, p) =>
            {
                var id = name.ToInt64();
                if (id > 0 && id < int.MaxValue) ids.Add((int)id);
                return true;
            }, IntPtr.Zero);
        }
        finally
        {
            FreeLibrary(h);
        }
        return ids;
    }

    private static bool HasResource(string exePath, IntPtr type, int id)
    {
        var h = LoadLibraryExW(exePath, IntPtr.Zero, LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_IMAGE_RESOURCE);
        if (h == IntPtr.Zero) return false;
        try { return FindResourceW(h, (IntPtr)id, type) != IntPtr.Zero; }
        finally { FreeLibrary(h); }
    }

    /// <summary>exe 里是否有图标组（自检用）。</summary>
    public static bool HasIconGroup(string exePath)
    {
        var groups = EnumIds(exePath, RT_GROUP_ICON);
        foreach (var g in groups)
            if (HasResource(exePath, RT_GROUP_ICON, g)) return true;
        return false;
    }

    // ---------------------------------------------------------------- 图标

    private sealed class IcoEntry
    {
        public byte Width;
        public byte Height;
        public byte ColorCount;
        public byte Reserved;
        public ushort Planes;
        public ushort BitCount;
        public byte[] Data = Array.Empty<byte>();
    }

    private static List<IcoEntry> ParseIco(string icoPath)
    {
        var bytes = File.ReadAllBytes(icoPath);
        var list = new List<IcoEntry>();
        if (bytes.Length < 6) throw new InvalidDataException("ico 文件过短");
        var count = BitConverter.ToUInt16(bytes, 4);
        if (count == 0) throw new InvalidDataException("ico 里没有图像");
        for (var i = 0; i < count; i++)
        {
            var p = 6 + i * 16;
            if (p + 16 > bytes.Length) throw new InvalidDataException("ico 目录越界");
            var size = BitConverter.ToInt32(bytes, p + 8);
            var offset = BitConverter.ToInt32(bytes, p + 12);
            if (size <= 0 || offset < 0 || offset + size > bytes.Length) throw new InvalidDataException("ico 图像块越界");
            var data = new byte[size];
            Buffer.BlockCopy(bytes, offset, data, 0, size);
            list.Add(new IcoEntry
            {
                Width = bytes[p],
                Height = bytes[p + 1],
                ColorCount = bytes[p + 2],
                Reserved = bytes[p + 3],
                Planes = BitConverter.ToUInt16(bytes, p + 4),
                BitCount = BitConverter.ToUInt16(bytes, p + 6),
                Data = data,
            });
        }
        return list;
    }

    /// <summary>把 ico 写进 exe：新增 RT_ICON（id 从 1000 起）+ 覆盖现有 RT_GROUP_ICON。
    /// 单文件自包含 exe 的 bundle 是附在 PE 镜像尾部的，EndUpdateResource 会把它截掉，
    /// 所以外面统一套一层 <see cref="KeepBundleTail"/> 兜底。</summary>
    public static string ApplyIcon(string exePath, string icoPath)
        => Finish(KeepBundleTail(exePath, () => ApplyIconCore(exePath, icoPath)), exePath);

    private static string ApplyIconCore(string exePath, string icoPath)
    {
        var entries = ParseIco(icoPath);
        var groups = EnumIds(exePath, RT_GROUP_ICON);
        var groupId = groups.Count > 0 ? groups[0] : 1;

        var h = BeginUpdateResourceW(exePath, false);
        if (h == IntPtr.Zero)
            return "BeginUpdateResource 失败：" + Marshal.GetLastWin32Error();

        var wrote = 0;
        var firstId = 1000;
        var endFailed = 0;
        try
        {
            for (var i = 0; i < entries.Count; i++)
            {
                var id = firstId + i;
                if (!UpdateResourceW(h, RT_ICON, (IntPtr)id, 0, entries[i].Data, (uint)entries[i].Data.Length))
                {
                    EndUpdateResourceW(h, true);
                    return "写 RT_ICON " + id + " 失败：" + Marshal.GetLastWin32Error();
                }
                wrote++;
            }

            // ICONDIR + ICONDIRENTRY[]，图像 id 指向刚写的那些
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)entries.Count);
            for (var i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                bw.Write(e.Width);
                bw.Write(e.Height);
                bw.Write(e.ColorCount);
                bw.Write(e.Reserved);
                bw.Write(e.Planes);
                bw.Write(e.BitCount);
                bw.Write((uint)e.Data.Length);
                bw.Write((ushort)(firstId + i));
            }
            bw.Flush();
            var group = ms.ToArray();
            if (!UpdateResourceW(h, RT_GROUP_ICON, (IntPtr)groupId, 0, group, (uint)group.Length))
            {
                EndUpdateResourceW(h, true);
                return "写 RT_GROUP_ICON 失败：" + Marshal.GetLastWin32Error();
            }
        }
        finally
        {
            if (!EndUpdateResourceW(h, false))
                endFailed = Marshal.GetLastWin32Error();
        }
        if (endFailed != 0)
            return "EndUpdateResource 失败：" + endFailed;

        if (!HasResource(exePath, RT_GROUP_ICON, groupId))
            return "图标写入后读取校验失败（RT_GROUP_ICON " + groupId + "）";

        return "OK:" + wrote + " 张图标 → group " + groupId;
    }

    // ---------------------------------------------------------------- 版本信息

    public sealed class VersionInfo
    {
        public string FileDescription = "S5A9 登录器";
        public string ProductName = "S5A9 登录器";
        public string CompanyName = "S5A9 Studio";
        public string LegalCopyright = "© S5A9 Studio";
        public string OriginalFilename = "S5A9Launcher.Web.exe";
        public string InternalName = "S5A9Launcher.Web";
        public string FileVersion = "1.7.0.0";
        public string ProductVersion = "1.7.0.0";
    }

    private static void Align4(MemoryStream ms)
    {
        while (ms.Length % 4 != 0) ms.WriteByte(0);
    }

    private static void WriteBlockHeader(BinaryWriter bw, ushort valueLength, ushort type, string key)
    {
        // 先占位 wLength，最后回填
        bw.Write((ushort)0);
        bw.Write(valueLength);
        bw.Write(type);
        foreach (var ch in key) bw.Write((char)ch);
        bw.Write('\0');
    }

    private static byte[] BuildVersionBlob(VersionInfo vi)
    {
        static uint Pack0(string v) { var p = v.Split('.'); return uint.Parse(p.Length > 0 && p[0].Length > 0 ? p[0] : "0"); }
        static uint Pack1(string v) { var p = v.Split('.'); return uint.Parse(p.Length > 1 ? p[1] : "0"); }
        static uint Pack2(string v) { var p = v.Split('.'); return uint.Parse(p.Length > 2 ? p[2] : "0"); }
        static uint Pack3(string v) { var p = v.Split('.'); return uint.Parse(p.Length > 3 ? p[3] : "0"); }

        var fvMs = (Pack0(vi.FileVersion) << 16) | Pack1(vi.FileVersion);
        var fvLs = (Pack2(vi.FileVersion) << 16) | Pack3(vi.FileVersion);
        var pvMs = (Pack0(vi.ProductVersion) << 16) | Pack1(vi.ProductVersion);
        var pvLs = (Pack2(vi.ProductVersion) << 16) | Pack3(vi.ProductVersion);

        var strings = new (string Key, string Value)[]
        {
            ("CompanyName", vi.CompanyName),
            ("FileDescription", vi.FileDescription),
            ("FileVersion", vi.FileVersion),
            ("InternalName", vi.InternalName),
            ("LegalCopyright", vi.LegalCopyright),
            ("OriginalFilename", vi.OriginalFilename),
            ("ProductName", vi.ProductName),
            ("ProductVersion", vi.ProductVersion),
        };

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.Unicode);

        // ---- VS_VERSIONINFO ----
        var rootStart = ms.Position;
        WriteBlockHeader(bw, 52, 0, "VS_VERSION_INFO");
        Align4(ms);
        bw.Write(0xFEEF04BDu);      // dwSignature
        bw.Write(0x00010000u);      // dwStrucVersion
        bw.Write(fvMs); bw.Write(fvLs); bw.Write(pvMs); bw.Write(pvLs);
        bw.Write(0x3Fu);            // dwFileFlagsMask
        bw.Write(0u);               // dwFileFlags
        bw.Write(0x40004u);         // dwFileOS = VOS_NT_WINDOWS32
        bw.Write(1u);               // dwFileType = VFT_APP
        bw.Write(0u);               // dwFileSubtype
        bw.Write(0u);               // dwFileDateMS
        bw.Write(0u);               // dwFileDateLS
        Align4(ms);

        // ---- StringFileInfo ----
        var sfiStart = ms.Position;
        WriteBlockHeader(bw, 0, 1, "StringFileInfo");
        Align4(ms);

        var stStart = ms.Position;
        WriteBlockHeader(bw, 0, 1, "040904B0");
        Align4(ms);

        foreach (var (key, value) in strings)
        {
            var sStart = ms.Position;
            var valueChars = (ushort)value.Length;
            WriteBlockHeader(bw, valueChars, 1, key);
            Align4(ms);
            foreach (var ch in value) bw.Write((char)ch);
            bw.Write('\0');
            Align4(ms);
            var sLen = (int)(ms.Position - sStart);
            ms.Position = sStart;
            bw.Write((ushort)sLen);
            ms.Position = sStart + sLen;
        }
        bw.Flush();
        var stLen = ms.Position - stStart;
        ms.Position = stStart; bw.Write((ushort)stLen); ms.Position = stStart + stLen;

        var sfiLen = ms.Position - sfiStart;
        ms.Position = sfiStart; bw.Write((ushort)sfiLen); ms.Position = sfiStart + sfiLen;

        // ---- VarFileInfo / Translation ----
        var vfiStart = ms.Position;
        WriteBlockHeader(bw, 0, 1, "VarFileInfo");
        Align4(ms);

        var varStart = ms.Position;
        WriteBlockHeader(bw, 4, 0, "Translation");
        Align4(ms);
        bw.Write(0x0409u);   // en-US
        bw.Write(1200u);     // Unicode
        var varLen = (int)(ms.Position - varStart);
        ms.Position = varStart; bw.Write((ushort)varLen); ms.Position = varStart + varLen;

        var vfiLen = ms.Position - vfiStart;
        ms.Position = vfiStart; bw.Write((ushort)vfiLen); ms.Position = vfiStart + vfiLen;

        Align4(ms);
        var total = (int)(ms.Position - rootStart);
        ms.Position = rootStart; bw.Write((ushort)total); ms.Position = rootStart + total;
        bw.Flush();
        return ms.ToArray();
    }

    /// <summary>替换 RT_VERSION（优先 id=1，找不到就用现有的第一个 id）。
    /// 同 ApplyIcon：单文件 bundle 尾巴要保住。</summary>
    public static string ApplyVersion(string exePath, VersionInfo vi)
        => Finish(KeepBundleTail(exePath, () => ApplyVersionCore(exePath, vi)), exePath);

    private static string ApplyVersionCore(string exePath, VersionInfo vi)
    {
        var blob = BuildVersionBlob(vi);
        var ids = EnumIds(exePath, RT_VERSION);
        var id = ids.Count > 0 ? ids[0] : 1;

        var h = BeginUpdateResourceW(exePath, false);
        if (h == IntPtr.Zero) return "BeginUpdateResource 失败：" + Marshal.GetLastWin32Error();
        var ok = UpdateResourceW(h, RT_VERSION, (IntPtr)id, 0, blob, (uint)blob.Length);
        var err = ok ? 0 : Marshal.GetLastWin32Error();
        if (!EndUpdateResourceW(h, false))
            return "EndUpdateResource 失败：" + Marshal.GetLastWin32Error();
        if (!ok) return "写 RT_VERSION 失败：" + err;

        var fi = System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath);
        if (!string.Equals(fi.ProductName, vi.ProductName, StringComparison.Ordinal))
            return "版本信息读取校验失败：ProductName=" + fi.ProductName;

        return "OK:RT_VERSION " + id + " → " + vi.ProductVersion + "（" + vi.ProductName + "）";
    }

    // ---------------------------------------------------------------- 单文件 bundle 保全
    //
    // .NET 的 PublishSingleFile 产物 = PE 镜像 + 附在文件尾部的 bundle（里面才是真正的 dll/运行时）。
    // Win32 的 EndUpdateResource 只认 PE 镜像，写回时会把镜像之后的数据整段丢掉 ——
    // 109 MB 的自包含 exe 打完资源会缩成 10 MB，双击直接起不来。
    // 所以在改资源之前先把尾巴切下来，改完按新的镜像结尾重新接回去。

    /// <summary>是不是"镜像后面还挂着东西"的单文件 bundle（按 PE 头算真实镜像结尾）。</summary>
    public static bool HasBundleTail(string exePath)
    {
        try
        {
            var data = File.ReadAllBytes(exePath);
            return PeImageEnd(data) < data.LongLength;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>跑一次会改写 exe 的操作，并把被 EndUpdateResource 截掉的 bundle 尾巴接回去。</summary>
    private static string KeepBundleTail(string exePath, Func<string> patch)
    {
        byte[] original;
        try { original = File.ReadAllBytes(exePath); }
        catch (Exception ex) { return "读取 exe 失败：" + ex.Message; }

        var tail = Array.Empty<byte>();
        var imageEnd = PeImageEnd(original);
        if (imageEnd < original.LongLength) tail = original[(int)imageEnd..];

        var result = patch();
        // 失败（返回值不以 OK 开头）就原样返回，别动文件；成功才需要把尾巴接回去
        if (!result.StartsWith("OK", StringComparison.Ordinal)) return result;
        if (tail.Length == 0) return result;        // 普通 PE，没有尾巴要保

        try
        {
            var patched = File.ReadAllBytes(exePath);
            var newEnd = PeImageEnd(patched);
            using var fs = new FileStream(exePath, FileMode.Create, FileAccess.Write, FileShare.None);
            fs.Write(patched, 0, (int)newEnd);      // 只保留镜像（可能比原来大：资源段长了）
            fs.Write(tail, 0, tail.Length);         // 原封不动接回去
            fs.Flush();
        }
        catch (Exception ex)
        {
            return "恢复单文件 bundle 失败：" + ex.Message;
        }
        return result;
    }

    /// <summary>按 PE 头算"镜像真实结尾"（节表 raw 数据与 SizeOfHeaders 的最大值）。</summary>
    private static long PeImageEnd(byte[] data)
    {
        if (data.Length < 0x40) return data.LongLength;
        var lfanew = BitConverter.ToInt32(data, 0x3C);
        if (lfanew <= 0 || lfanew + 24 > data.Length) return data.LongLength;
        var sectionCount = BitConverter.ToInt16(data, lfanew + 6);
        var optSize = BitConverter.ToInt16(data, lfanew + 20);
        var opt = lfanew + 24;
        if (sectionCount <= 0 || opt + optSize > data.Length) return data.LongLength;

        long end = BitConverter.ToInt32(data, opt + 60); // SizeOfHeaders
        var sectionStart = opt + optSize;
        for (var i = 0; i < sectionCount; i++)
        {
            var p = sectionStart + i * 40;
            if (p + 24 > data.Length) break;
            var rawSize = BitConverter.ToInt32(data, p + 16);
            var rawPtr = BitConverter.ToInt32(data, p + 20);
            if (rawPtr <= 0 || rawSize <= 0) continue;
            end = Math.Max(end, (long)rawPtr + rawSize);
        }

        // Authenticode 签名（Certificate Table）挂在镜像末尾之后，它**不是**单文件 bundle 的尾巴：
        // 不算进镜像结尾的话，KeepBundleTail 会把签名当成 tail 原样贴回去 ——
        // 而 EndUpdateResource 已经把签名删掉、Security 目录清零了，旧签名的字节被硬接在
        // 新镜像后面，目录项却还指向旧偏移，加载器直接报 "is not a valid Win32 application"。
        var magic = BitConverter.ToUInt16(data, opt);
        var ddStart = magic == 0x20B ? opt + 112 : opt + 96; // PE32+ / PE32
        var secDir = ddStart + 4 * 8;                         // IMAGE_DIRECTORY_ENTRY_SECURITY
        if (secDir + 8 <= opt + optSize)
        {
            var certOffset = BitConverter.ToInt32(data, secDir);
            var certSize = BitConverter.ToInt32(data, secDir + 4);
            if (certOffset > 0 && certSize > 0) end = Math.Max(end, (long)certOffset + certSize);
        }
        return Math.Clamp(end, 0, data.LongLength);
    }

    /// <summary>改完资源后的收尾：清掉 Certificate Table 与校验和。</summary>
    private static string Finish(string result, string exePath)
    {
        if (!result.StartsWith("OK", StringComparison.Ordinal)) return result;
        var warn = StripCertificateTable(exePath);
        return warn == null ? result : result + "；" + warn;
    }

    /// <summary>
    /// 改资源之后必须清掉 PE 的 Certificate Table（DataDirectory[4]）：
    /// <c>UpdateResource</c> 会把签名数据从文件里去掉，却**不**把目录项清零，
    /// 旧的文件偏移留在头里、指向别的内容 —— 加载器读证书表对不上，直接报
    /// "is not a valid Win32 application"，连带 <c>Set-AuthenticodeSignature</c> 也签不上。
    /// 顺便把 CheckSum 置 0（置 0 = 不校验），避免工具抱怨校验和不符。
    /// </summary>
    private static string StripCertificateTable(string exePath)
    {
        try
        {
            var data = File.ReadAllBytes(exePath);
            if (data.Length < 0x40) return null;
            var lfanew = BitConverter.ToInt32(data, 0x3C);
            if (lfanew <= 0 || lfanew + 24 > data.Length) return null;
            var optSize = BitConverter.ToInt16(data, lfanew + 20);
            var opt = lfanew + 24;
            if (optSize < 68 || opt + optSize > data.Length) return null;

            var magic = BitConverter.ToUInt16(data, opt);
            var ddStart = magic == 0x20B ? opt + 112 : opt + 96; // PE32+ / PE32
            var secDir = ddStart + 4 * 8;                         // IMAGE_DIRECTORY_ENTRY_SECURITY
            if (secDir + 8 > opt + optSize) return null;

            var changed = false;
            var certOffset = BitConverter.ToInt32(data, secDir);
            var certSize = BitConverter.ToInt32(data, secDir + 4);
            if (certOffset != 0 || certSize != 0)
            {
                Array.Clear(data, secDir, 8);
                changed = true;
            }
            if (BitConverter.ToInt32(data, opt + 64) != 0)
            {
                Array.Clear(data, opt + 64, 4);
                changed = true;
            }
            if (!changed) return null;

            File.WriteAllBytes(exePath, data);
            return null;
        }
        catch (Exception ex)
        {
            return "清理签名目录失败：" + ex.Message;
        }
    }

    // ---------------------------------------------------------------- ico 生成

    /// <summary>把任意图片转成多尺寸 ico（PNG 压缩块，Vista+ 通用）。</summary>
    public static string ImageToIco(string imagePath, string icoPath, int[] sizes)
    {
        using var src = System.Drawing.Image.FromFile(imagePath);
        var pngs = new List<(int Size, byte[] Data)>();
        foreach (var size in sizes)
        {
            using var bmp = new System.Drawing.Bitmap(size, size);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                // 等比缩放后居中，四周留透明
                var scale = Math.Min((float)size / src.Width, (float)size / src.Height);
                var w = Math.Max(1, (int)Math.Round(src.Width * scale));
                var h = Math.Max(1, (int)Math.Round(src.Height * scale));
                g.DrawImage(src, new System.Drawing.Rectangle((size - w) / 2, (size - h) / 2, w, h));
            }
            using var ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            pngs.Add((size, ms.ToArray()));
        }

        using var fs = new FileStream(icoPath, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);
        bw.Write((ushort)0);
        bw.Write((ushort)1);
        bw.Write((ushort)pngs.Count);
        var offset = 6 + 16 * pngs.Count;
        foreach (var (size, data) in pngs)
        {
            bw.Write((byte)(size >= 256 ? 0 : size));
            bw.Write((byte)(size >= 256 ? 0 : size));
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write((uint)data.Length);
            bw.Write((uint)offset);
            offset += data.Length;
        }
        foreach (var (_, data) in pngs) bw.Write(data);
        bw.Flush();
        return icoPath;
    }
}
