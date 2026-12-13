using DfoServer.Game.Session;
using DfoServer.Game.Dungeons;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

// 单体通关公告：NOTI502 type2（聊天行系统消息，CP936），不是团本 626 的专用格式。
// 同一个副本实例只播一次；结算重复上报时不再重复刷屏。
internal static class DungeonClearAnnouncementProjection
{
    internal static void Personal(GameConnectionContext context, FormalDungeonReceipt receipt, string challenge)
    {
        byte server = context.Channel.ServerIndex;
        // 先取广播闸门再领播报权：闸门为空说明该会话已不在可广播状态，不能消耗掉播报权。
        if (context.Session.CaptureServerBroadcastGuard(server) is not { } guard ||
            !context.Session.TryClaimDungeonClearAnnouncement(receipt)) return;
        context.Sender.Post(0, (ushort)NotiPacketType.SERVER_NOTICE_MESSAGE,
            ServerNoticePackets.Chat($"恭喜{receipt.Character.Name}成功通关{challenge}！"),
            "dungeon_clear_announcement", guard);
    }

    // 绝望之塔单独一档：只有第100层升级为服务器组广播，其余层仍只发本区组。
    internal static void Despair(GameConnectionContext context, DungeonDespairClearReceipt receipt,
        OnlineSessionDirectory? online)
    {
        if (!context.Session.TryClaimDungeonClearAnnouncement(receipt.Dungeon)) return;
        var body = ServerNoticePackets.Chat(
            $"恭喜{receipt.Commit.Character.Name}成功通关绝望之塔第{receipt.Pending.Entry.Layer}层！");
        byte server = context.Channel.ServerIndex;
        if (receipt.Pending.Entry.Layer == 100 && online is not null)
        {
            online.PostServerGroup(server, (ushort)NotiPacketType.SERVER_NOTICE_MESSAGE, body,
                "despair_clear_announcement", () => true);
            return;
        }
        if (context.Session.CaptureServerBroadcastGuard(server) is { } guard)
            context.Sender.Post(0, (ushort)NotiPacketType.SERVER_NOTICE_MESSAGE, body,
                "despair_clear_announcement", guard);
    }

    // 只有这些玩法在官方文案里有通关播报；练习/团本/其它副本保持静默，不自己编文案。
    internal static void Special(GameConnectionContext context, FormalDungeonReceipt receipt)
    {
        if (receipt.Entry.RaidEntry is not null || receipt.Entry.IsPractice) return;
        string? challenge = receipt.Entry.IsTayberrs ? "泰波尔斯"
            : receipt.Entry.Hope is not null ? "代号：希望"
            : receipt.Entry.DungeonId == 400000105 ? "魔界大战挑战模式"
            : null;
        if (challenge is not null) Personal(context, receipt, challenge);
    }
}
