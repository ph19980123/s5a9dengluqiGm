using System.Buffers.Binary;
using DfoServer.Game.Characters;
using DfoServer.Game.Raids;

namespace DfoServer.Network.Builders;

// 攻坚终局公告正文（opcode 626）：
// u32 团本类型 + u32 队名长度 + 队名 + u32 团长名长度 + 团长名 + u8 是否引导 + u8 保留。
internal static class RaidClearAnnouncementPackets
{
    internal static byte[] Body(RaidKind kind, string teamName, string leaderName, bool guide)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        ArgumentNullException.ThrowIfNull(teamName);
        ArgumentNullException.ThrowIfNull(leaderName);
        var team = CharacterName.Encoding.GetBytes(teamName);
        var leader = CharacterName.Encoding.GetBytes(leaderName);
        if (team.Length is < 1 or >= 256) throw new ArgumentOutOfRangeException(nameof(teamName));
        if (leader.Length is < 1 or >= 256) throw new ArgumentOutOfRangeException(nameof(leaderName));
        var body = new byte[14 + team.Length + leader.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(body, (uint)kind);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), team.Length);
        team.CopyTo(body, 8);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(8 + team.Length), leader.Length);
        leader.CopyTo(body, 12 + team.Length);
        body[^2] = guide ? (byte)1 : (byte)0;
        return body;
    }
}
