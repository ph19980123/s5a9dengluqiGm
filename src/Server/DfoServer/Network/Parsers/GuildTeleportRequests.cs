using System.Buffers.Binary;
using DfoServer.Game.Guild;

namespace DfoServer.Network.Parsers;

internal static class GuildTeleportRequests
{
    // 023D5340 读取：town:u8 + area:u8 + x:u16 + y:u16 + direction:u8 + source:u8，共8B。
    // 参考服实测（D:\ref-teleport.pcapng，119.656 C2S 434 `27 00 AB 0B 5D 01 05 05`）公会窗口的
    // 公会传送来源是5，不是0；0 保留给本服旧帧。来源1是组队光环合同，必须继续在这一层拒绝。
    // 队伍窗口的 source=4 目前没有官服样本，未支持，仍按拒绝处理：勿在没有抓包前误改这一行。
    public static bool TryBegin(ReadOnlySpan<byte> body, out GuildTeleportRequest? request)
    {
        request = null;
        if (body.Length != 8 || body[6] != 5 || body[7] is not (0 or 5)) return false;
        ushort x = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]), y = BinaryPrimitives.ReadUInt16LittleEndian(body[4..]);
        if (x > short.MaxValue || y > short.MaxValue) return false;
        request = new(new(body[0], body[1], x, y, body[6]), body[7]); return true;
    }
}
