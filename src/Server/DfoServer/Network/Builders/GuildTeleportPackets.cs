using System.Buffers.Binary;
using DfoServer.Game.Guild;
using DfoServer.Game.Town;

namespace DfoServer.Network.Builders;

internal static class GuildTeleportPackets
{
    // 0234F540 失败分支仍读取 town:u8、剩余秒:i32 及请求来源:u8，共9B（00 + error:u16）。
    // 来源必须回显请求值：参考服实测公会窗口是5，回显0会让客户端留着旧等待态。
    public static byte[] Rejected(byte town, ushort error = 7, byte source = 0) =>
        TeleportPackets.PartyRejected(new PartyTeleportRequest(new(town, 0, 0, 0, 5), source), error: error);
    // 023D5340 读取：town:u8 + state:u8 + substate:u8 + requesterSlot:u16 + 8*(actorId:u16,answer:u8) + error:u8。
    // state=1 且 substate=1 是成功收尾（关闭发起人的组队传送状态窗）；0=等待，2=拒绝，3=超时。
    // 每行 answer 与 435 正文同枚举：1=同意，0=拒绝，2=未答复。
    // 参考服实测（119.790 / 125.440）：等待态队长1、未答复队友2；成功态两人皆1，其余空槽 FFFF/0。
    public static byte[] Status(GuildTeleportStatus notice)
    {
        byte[] body = new byte[30];
        body[0] = notice.Offer.Request.Target.Town; body[1] = notice.Phase;
        body[2] = notice.Phase == 1 ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(3), notice.Offer.Leader.Slot);
        for (int i = 0; i < 8; i++) BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(5 + i * 3), ushort.MaxValue);
        foreach (var (id, slot, answer) in notice.Answers)
        {
            if (slot > 7) throw new InvalidDataException("公会传送队伍槽越界");
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(5 + slot * 3), id); body[7 + slot * 3] = answer;
        }
        // 尚未答复的成员固定2（参考服等待态实测值），不是0——0 与435的“拒绝”同值。
        foreach (var peer in notice.Offer.Peers)
            if (!notice.Offer.Answers.ContainsKey(peer.Identity.CharacterId) && peer.Slot <= 7)
                body[7 + peer.Slot * 3] = 2;
        return body;
    }
}
