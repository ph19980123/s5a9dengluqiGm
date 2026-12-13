using DfoServer.Game.Guild;

namespace DfoServer.Network.Builders;

internal static class GuildManagementPackets
{
    public static byte[] Error(ushort code) => [0, (byte)code, (byte)(code >> 8)];

    public static byte[] Invitation(GuildInvitation invite)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var state = invite.Guild;
        PacketEncoding.WriteString(writer, state.Guild.Name);
        PacketEncoding.WriteString(writer, invite.Inviter.Name);
        PacketEncoding.WriteString(writer, state.Promotion);
        // 参考服样本：这一格是出勤数，不是公会等级；写等级会让邀请页「每周访客」显示成等级。
        writer.Write(invite.Attendance);
        writer.Write(state.Guild.MemberCount);
        byte[] tags = Enumerable.Range(0, 32).Where(bit => (state.Tags & (1u << bit)) != 0).Select(bit => (byte)bit).ToArray();
        writer.Write((byte)tags.Length);
        writer.Write(tags);
        writer.Write(state.Guild.Id);
        PacketEncoding.WriteString(writer, state.Guild.MasterName);
        // 参考服 59B 尾部：标签位图、保留 u32、创建时间、人数上限、公会阶位、等级。
        writer.Write(state.Tags);
        writer.Write(0u);
        writer.Write(state.Guild.CreatedAtUnix);
        writer.Write((uint)Math.Max(invite.Capacity, state.Members.Length));
        writer.Write(state.Guild.Tier);
        writer.Write(state.Guild.Level);
        return stream.ToArray();
    }

    public static byte[] InvitationResult(byte result, string name)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(result);
        if (result < 2) PacketEncoding.WriteString(writer, name);
        return stream.ToArray();
    }

    public static byte[] Departed(GuildManagementCommit commit, byte region)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)1);
        // 参考服抓包：第 2 字节是发起方所在大区，不是主动/被动。
        writer.Write(region);
        PacketEncoding.WriteString(writer, commit.GuildName);
        writer.Write((byte)0);
        PacketEncoding.WriteString(writer, commit.Removed?.Name ?? "");
        return stream.ToArray();
    }
}
