using System.Buffers.Binary;
using System.Text;

namespace DfoServer.Network.Management.ImagePack;

// 一帧解码结果：Rgba 为 Width×Height 的 RGBA8888；KeyX/KeyY 是帧在 CanvasWidth×CanvasHeight 画布上的左上角。
internal sealed record ImgFrame(int Width, int Height, int KeyX, int KeyY, int CanvasWidth, int CanvasHeight, byte[] Rgba);

// 本仓库自写的 IMG 帧读取（不属于移植代码）：支持 v2 直接色、v4/v6 调色板、v5 DDS 纹理。
// 布局按本机客户端 ImagePacks2 样本核对（见 Docs/开发/GM.md“纸娃娃”一节）：
// 头 32 字节后，v4 = [颜色数][RGBA×n]；v6 = [调色板数][每个：颜色数 + RGBA×n]；其后是 indexLength 字节的帧表。
// v4/v6 的 0x0E 帧解压后长度恰为 w×h 时是 1 字节调色板下标；否则按 v2 的 16/32 位直接色解释（样本中 1×1 未压缩占位帧即此情形）。
// v5（光环粒子等）：32..44 是 [帧数][文件长度][0]；44 起 count×28 帧表 [类型=1][压缩=20][序号][压缩长][展开长][宽][高]；
// 其后 indexLength = count×64 的纹理表，每项 [.. w][h][0][keyX][keyY][画布宽][画布高]…；再后是逐帧 zlib(DDS 文件)。
// DDS 里四字符码为 DXT1/DXT3/DXT5，或未压缩 32 位按 pixel format 掩码取通道。
internal static class ImgFrameReader
{
    const int TypeArgb1555 = 0x0E, TypeArgb4444 = 0x0F, TypeArgb8888 = 0x10, TypeLink = 0x11;
    const int MaxColors = 4096, MaxPalettes = 256, MaxSide = ImgBudget.MaxSide;

    readonly record struct Entry(bool Link, int Target, int Type, int Compression, int Width, int Height, int Offset, int Size, int KeyX, int KeyY, int MaxWidth, int MaxHeight);

    public static int Version(byte[] blob) =>
        blob is { Length: >= 32 } && Encoding.ASCII.GetString(blob, 0, 15) == "Neople Img File" ? BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(24)) : -1;

    public static int PaletteCount(byte[] blob) => Version(blob) switch
    {
        4 => 1,
        6 => blob.Length >= 36 ? BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(32)) : 0,
        _ => 0
    };

    public static bool TryRead(byte[] blob, int frameIndex, out ImgFrame? frame, int palette = 0)
    {
        frame = null;
        try { return TryReadCore(blob, frameIndex, palette, out frame); }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException) { return false; }
    }

    static bool TryReadCore(byte[] blob, int frameIndex, int palette, out ImgFrame? frame)
    {
        frame = null;
        int version = Version(blob);
        if (frameIndex < 0) return false;
        if (version == 5) return TryReadV5(blob, frameIndex, out frame);
        if (version is not (2 or 4 or 6)) return false;
        var span = blob.AsSpan();
        int indexLength = I32(span, 16), count = I32(span, 28);
        if (!ImgBudget.FrameTableFits(count, indexLength) || frameIndex >= count) return false;
        int pos = 32;
        byte[][] palettes = [];
        if (version == 4) palettes = [ReadPalette(span, ref pos)];
        else if (version == 6)
        {
            int groups = I32(span, pos); pos += 4;
            if (groups is < 0 or > MaxPalettes) return false;
            palettes = new byte[groups][];
            for (int i = 0; i < groups; i++) palettes[i] = ReadPalette(span, ref pos);
        }
        if ((long)pos + indexLength > blob.Length) return false;
        var entries = new Entry[count];
        int end = pos + indexLength;
        long data = end;
        for (int i = 0; i < count; i++)
        {
            if (pos + 8 > end) return false;
            int type = I32(span, pos);
            if (type == TypeLink) { entries[i] = new(true, I32(span, pos + 4), 0, 0, 0, 0, 0, 0, 0, 0, 0, 0); pos += 8; continue; }
            if (pos + 36 > end) return false;
            // 未压缩帧实际占 w×h×每像素字节（0x10 为 4，其余 2），头里的 size 不可信：
            // 样本 gn_coat0000c.img（v2）的 165 个 1×1 未压缩帧都声明 4 字节，按 2 字节累计才与文件长度一致。
            int size = I32(span, pos + 16);
            if (I32(span, pos + 4) != 6)
                size = checked(I32(span, pos + 8) * I32(span, pos + 12) * (type == TypeArgb8888 ? 4 : 2));
            if (size < 0 || data + size > blob.Length) return false;
            entries[i] = new(false, 0, type, I32(span, pos + 4), I32(span, pos + 8), I32(span, pos + 12), (int)data, size,
                I32(span, pos + 20), I32(span, pos + 24), I32(span, pos + 28), I32(span, pos + 32));
            pos += 36;
            data += size;
        }
        // 链接帧最多跟随 count 次，防止环。
        var entry = entries[frameIndex];
        for (int hops = 0; entry.Link; hops++)
        {
            if (hops >= count || entry.Target < 0 || entry.Target >= count) return false;
            entry = entries[entry.Target];
        }
        if (entry.Width is <= 0 or > MaxSide || entry.Height is <= 0 or > MaxSide || entry.Size <= 0) return false;
        int pixels = entry.Width * entry.Height;
        // #959：压缩帧最多展开 w×h×4 字节（调色板/16 位/32 位都不超过），zlib 损坏直接失败。
        byte[]? payload = entry.Compression == 6
            ? ImgBudget.Inflate(blob, entry.Offset, entry.Size, pixels * 4)
            : blob.AsSpan(entry.Offset, entry.Size).ToArray();
        if (payload is null) return false;
        byte[]? rgba;
        if (version != 2 && entry.Type == TypeArgb1555 && payload.Length == pixels && palettes.Length > 0)
            rgba = FromPalette(payload, palettes[palette >= 0 && palette < palettes.Length ? palette : 0]);
        else rgba = Direct(entry.Type, payload, pixels);
        if (rgba is null) return false;
        frame = new(entry.Width, entry.Height, entry.KeyX, entry.KeyY,
            entry.MaxWidth > 0 ? entry.MaxWidth : entry.Width, entry.MaxHeight > 0 ? entry.MaxHeight : entry.Height, rgba);
        return true;
    }

    static int I32(ReadOnlySpan<byte> span, int at) => BinaryPrimitives.ReadInt32LittleEndian(span.Slice(at, 4));

    // zlib 头：CMF 低 4 位=8（deflate），(CMF*256+FLG) % 31 == 0。
    static bool LooksZlib(ReadOnlySpan<byte> span, int at)
    {
        if (at < 0 || at + 1 >= span.Length) return false;
        int cmf = span[at], flg = span[at + 1];
        return (cmf & 0x0F) == 8 && ((cmf << 8) + flg) % 31 == 0;
    }

    // ==== v5：帧表(28B) + 纹理表(64B) + 逐帧 zlib(DDS) ====
    const int V5FrameRecord = 28, V5TextureRecord = 64, V5Preamble = 12;

    static bool TryReadV5(byte[] blob, int frameIndex, out ImgFrame? frame)
    {
        frame = null;
        if (blob.Length < 32 + V5Preamble) return false;
        var span = blob.AsSpan();
        int count = I32(span, 28), indexLength = I32(span, 16);
        if (count <= 0 || count > ImgBudget.MaxFrames || indexLength < count * V5TextureRecord) return false;
        if (frameIndex >= count) return false;
        // 32..44 是 12 字节前导（样本里是 [未知][文件长度][0]），帧表固定从 44 起。
        int table = 32 + V5Preamble;
        int texture = table + count * V5FrameRecord;
        int data = texture + indexLength;
        if ((long)data > blob.Length) return false;

        // 纹理表长度在不同打包器里可能比 indexLength 短（样本 aura_fail1：表面 indexLength=704，实际只有 620 字节），
        // 因此首帧起点以「能 inflate 出首帧展开长度」为准，必要时在表尾后 8KB 内找 zlib 头。
        int firstCompressed = I32(span, table + 12), firstExpanded = I32(span, table + 16);
        if (!LooksZlib(span, data) || ImgBudget.Inflate(blob, data, firstCompressed, firstExpanded) is null)
        {
            int scanEnd = Math.Min(blob.Length, texture + 8192);
            int found = -1;
            for (int probe = texture; probe < scanEnd; probe++)
            {
                if (!LooksZlib(span, probe)) continue;
                if (ImgBudget.Inflate(blob, probe, Math.Min(firstCompressed, blob.Length - probe), firstExpanded) is null) continue;
                found = probe;
                break;
            }
            if (found < 0) return false;
            data = found;
        }

        // 帧表顺序即数据顺序，逐帧累加得到目标帧的压缩块起点。
        int offset = data;
        for (int i = 0; i < frameIndex; i++)
        {
            int step = I32(span, table + i * V5FrameRecord + 12);
            if (step <= 0) return false;
            offset += step;
            if (offset > blob.Length) return false;
        }
        int record = table + frameIndex * V5FrameRecord;
        int compressed = I32(span, record + 12), expanded = I32(span, record + 16);
        int width = I32(span, record + 20), height = I32(span, record + 24);
        if (width is <= 0 or > MaxSide || height is <= 0 or > MaxSide) return false;
        if (compressed <= 0 || expanded <= 0 || (long)offset + compressed > blob.Length) return false;
        if (expanded > ImgBudget.MaxImgBytes) return false;
        byte[]? dds = ImgBudget.Inflate(blob, offset, compressed, expanded);
        if (dds is null || dds.Length < 128) return false;
        if (!TryDecodeDds(dds, out int ddsWidth, out int ddsHeight, out byte[]? rgba)) return false;
        int tex = texture + frameIndex * V5TextureRecord;
        int keyX = I32(span, tex + 20), keyY = I32(span, tex + 24);
        int canvasWidth = I32(span, tex + 28), canvasHeight = I32(span, tex + 32);
        if (ddsWidth != width || ddsHeight != height)
        {
            width = ddsWidth;
            height = ddsHeight;
        }
        frame = new(width, height, keyX, keyY,
            canvasWidth > 0 && canvasWidth <= MaxSide * 4 ? canvasWidth : width,
            canvasHeight > 0 && canvasHeight <= MaxSide * 4 ? canvasHeight : height, rgba!);
        return true;
    }

    // DDS：12 字节魔数区（"DDS " + 124 字节头），之后是 DXT1/3/5 块或未压缩 32 位像素。
    static bool TryDecodeDds(byte[] dds, out int width, out int height, out byte[]? rgba)
    {
        width = 0;
        height = 0;
        rgba = null;
        if (dds.Length < 128 || Encoding.ASCII.GetString(dds, 0, 4) != "DDS ") return false;
        height = I32(dds, 12);
        width = I32(dds, 16);
        if (width is <= 0 or > MaxSide || height is <= 0 or > MaxSide) return false;
        string fourCc = Encoding.ASCII.GetString(dds, 84, 4);
        int blockWidth = (width + 3) / 4, blockHeight = (height + 3) / 4;
        switch (fourCc)
        {
            case "DXT1":
                return TryDecodeBlocks(dds, 128, blockWidth * blockHeight * 8, width, height, dxt5: false, alphaBlock: false, out rgba);
            case "DXT3":
                return TryDecodeBlocks(dds, 128, blockWidth * blockHeight * 16, width, height, dxt5: false, alphaBlock: true, out rgba);
            case "DXT5":
                return TryDecodeBlocks(dds, 128, blockWidth * blockHeight * 16, width, height, dxt5: true, alphaBlock: true, out rgba);
            default:
                return TryDecodeUncompressed(dds, width, height, out rgba);
        }
    }

    // 未压缩 DDS：按 pixel format 的通道掩码取值（常见 A8R8G8B8，也有 B8G8R8A8）。
    static bool TryDecodeUncompressed(byte[] dds, int width, int height, out byte[]? rgba)
    {
        rgba = null;
        int pixels = width * height;
        if (dds.Length < 128 + pixels * 4) return false;
        uint maskR = (uint)I32(dds, 92), maskG = (uint)I32(dds, 96), maskB = (uint)I32(dds, 100), maskA = (uint)I32(dds, 104);
        if (maskR == 0 || maskG == 0 || maskB == 0) return false;
        var dest = new byte[pixels * 4];
        for (int i = 0; i < pixels; i++)
        {
            uint value = (uint)I32(dds, 128 + i * 4);
            dest[i * 4] = Channel(value, maskR);
            dest[i * 4 + 1] = Channel(value, maskG);
            dest[i * 4 + 2] = Channel(value, maskB);
            dest[i * 4 + 3] = maskA == 0 ? (byte)255 : Channel(value, maskA);
        }
        rgba = dest;
        return true;
    }

    static byte Channel(uint value, uint mask)    {
        int shift = System.Numerics.BitOperations.TrailingZeroCount(mask);
        uint max = mask >> shift;
        if (max == 0) return 0;
        uint raw = (value & mask) >> shift;
        return (byte)(raw * 255 / max);
    }

    // DXT1/3/5：逐 4×4 块；DXT5 的 alpha 用 8 字节块首两字节做端点插值，DXT3 是 4 位显式 alpha。
    static bool TryDecodeBlocks(byte[] dds, int start, int need, int width, int height, bool dxt5, bool alphaBlock, out byte[]? rgba)
    {
        rgba = null;
        if (dds.Length < start + need) return false;
        var dest = new byte[width * height * 4];
        int blockWidth = (width + 3) / 4;
        int p = start;
        for (int by = 0; by < (height + 3) / 4; by++)
            for (int bx = 0; bx < blockWidth; bx++)
            {
                byte[] alpha = dxt5 || alphaBlock ? new byte[16] : null!;
                if (dxt5)
                {
                    int a0 = dds[p], a1 = dds[p + 1];
                    ulong bits = 0;
                    for (int k = 0; k < 6; k++) bits |= (ulong)dds[p + 2 + k] << (8 * k);
                    for (int k = 0; k < 16; k++)
                    {
                        int index = (int)((bits >> (3 * k)) & 7);
                        alpha[k] = index switch
                        {
                            0 => (byte)a0,
                            1 => (byte)a1,
                            _ when a0 > a1 => (byte)(((7 - index) * a0 + (index - 1) * a1) / 7),
                            6 => (byte)0,
                            7 => (byte)255,
                            _ => (byte)(((5 - index) * a0 + (index - 1) * a1) / 5)
                        };
                    }
                    p += 8;
                }
                else if (alphaBlock)
                {
                    ulong bits = 0;
                    for (int k = 0; k < 8; k++) bits |= (ulong)dds[p + k] << (8 * k);
                    for (int k = 0; k < 16; k++) alpha[k] = (byte)(((bits >> (4 * k)) & 15) * 17);
                    p += 8;
                }
                int c0 = dds[p] | dds[p + 1] << 8, c1 = dds[p + 2] | dds[p + 3] << 8;
                uint indices = (uint)(dds[p + 5] << 8 | dds[p + 4] | dds[p + 7] << 24 | dds[p + 6] << 16);
                p += 8;
                var palette = new byte[4][];
                palette[0] = Rgb565(c0);
                palette[1] = Rgb565(c1);
                bool four = dxt5 || alphaBlock || c0 > c1;
                if (four)
                {
                    palette[2] = Mix(palette[0], palette[1], 2, 1, 3);
                    palette[3] = Mix(palette[0], palette[1], 1, 2, 3);
                }
                else
                {
                    palette[2] = Mix(palette[0], palette[1], 1, 1, 2);
                    palette[3] = [0, 0, 0, 0];
                }
                for (int k = 0; k < 16; k++)
                {
                    int x = bx * 4 + (k & 3), y = by * 4 + (k >> 2);
                    if (x >= width || y >= height) continue;
                    byte[] color = palette[(indices >> (2 * k)) & 3];
                    int at = (y * width + x) * 4;
                    dest[at] = color[0];
                    dest[at + 1] = color[1];
                    dest[at + 2] = color[2];
                    dest[at + 3] = alpha is null ? color[3] : color[3] == 0 ? (byte)0 : alpha[k];
                }
            }
        rgba = dest;
        return true;
    }

    static byte[] Rgb565(int value) =>
        [(byte)(((value >> 11) & 31) * 255 / 31), (byte)(((value >> 5) & 63) * 255 / 63), (byte)((value & 31) * 255 / 31), 255];

    static byte[] Mix(byte[] a, byte[] b, int weightA, int weightB, int total) =>
        [(byte)((a[0] * weightA + b[0] * weightB) / total), (byte)((a[1] * weightA + b[1] * weightB) / total),
         (byte)((a[2] * weightA + b[2] * weightB) / total), 255];


    // 调色板颜色按 R、G、B、A 字节顺序存放（样本 sm_body0000.img 第 90 帧以此顺序还原为正常肤色）。
    static byte[] ReadPalette(ReadOnlySpan<byte> span, ref int pos)
    {
        int colors = I32(span, pos); pos += 4;
        if (colors is < 0 or > MaxColors) throw new InvalidDataException("IMG 调色板颜色数无效");
        byte[] table = span.Slice(pos, colors * 4).ToArray();
        pos += colors * 4;
        return table;
    }

    static byte[] FromPalette(byte[] indexes, byte[] palette)
    {
        var rgba = new byte[indexes.Length * 4];
        for (int i = 0; i < indexes.Length; i++)
        {
            int at = indexes[i] * 4;
            if (at + 4 > palette.Length) continue; // 越界下标按透明处理
            palette.AsSpan(at, 4).CopyTo(rgba.AsSpan(i * 4));
        }
        return rgba;
    }

    static byte[]? Direct(int type, byte[] src, int pixels)
    {
        switch (type)
        {
            case TypeArgb1555 when src.Length >= pixels * 2:
            {
                var dest = new byte[pixels * 4];
                for (int i = 0; i < pixels; i++)
                {
                    int value = src[i * 2] | src[i * 2 + 1] << 8;
                    dest[i * 4] = (byte)(((value >> 10) & 31) * 255 / 31);
                    dest[i * 4 + 1] = (byte)(((value >> 5) & 31) * 255 / 31);
                    dest[i * 4 + 2] = (byte)((value & 31) * 255 / 31);
                    dest[i * 4 + 3] = (value & 0x8000) != 0 ? (byte)255 : (byte)0;
                }
                return dest;
            }
            case TypeArgb4444 when src.Length >= pixels * 2:
            {
                var dest = new byte[pixels * 4];
                for (int i = 0; i < pixels; i++)
                {
                    int value = src[i * 2] | src[i * 2 + 1] << 8;
                    dest[i * 4] = (byte)(((value >> 8) & 15) * 17);
                    dest[i * 4 + 1] = (byte)(((value >> 4) & 15) * 17);
                    dest[i * 4 + 2] = (byte)((value & 15) * 17);
                    dest[i * 4 + 3] = (byte)(((value >> 12) & 15) * 17);
                }
                return dest;
            }
            case TypeArgb8888 when src.Length >= pixels * 4:
            {
                var dest = new byte[pixels * 4];
                for (int i = 0; i < pixels; i++)
                {
                    dest[i * 4] = src[i * 4 + 2];
                    dest[i * 4 + 1] = src[i * 4 + 1];
                    dest[i * 4 + 2] = src[i * 4];
                    dest[i * 4 + 3] = src[i * 4 + 3];
                }
                return dest;
            }
            default:
                return null;
        }
    }

}
