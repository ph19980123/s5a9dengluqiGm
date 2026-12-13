using DfoServer.Game.Social;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal sealed class SocialProjection(SocialService service, ISocialStore store)
{
    public void Initialize(GameConnectionContext context, bool channelSwitch = false)
    {
        // 12B6830会创建并加载隐藏好友面板，1702填充分组；否则右键5DB窗口读取空下拉项。
        if (context.Session.CaptureSocialActor() is not { } actor) return;
        var groups = store.AccountGroups(actor);
        context.Sender.Post(0, (ushort)NotiPacketType.ACCOUNT_FRIEND_GROUP_INFO, SocialPackets.AccountGroups(groups),
            "account_friend_groups", actor.IsCurrent);
        // 原生换频道（C2S4 直发、客户端不请求名册）时客户端重建了普通好友面板，273必须补回去；
        // 冒险团面板是账号级的、换线后仍在，1376 不重投（单行会被当成上线事件，见 Notice）。
        service.Refresh(context.Owner.Account, accountSnapshot: !channelSwitch);
        // 观察者方向的上线仍要回放：换频道前旧连接已离线，不补这一帧好友会一直看到离线。
        if (context.Session.Selected is { } c) service.PresenceChanged(c.Id, context.Owner.Account);
    }
    public static void Notice(GameConnectionContext context, SocialView view)
    {
        context.Sender.Post(0, (ushort)NotiPacketType.UNITED_SERVER_FRIEND_INFO, SocialPackets.CharacterFriends(view.Characters),
            "character_friends", view.IsCurrent);
        // 273子命令0静默恢复含频道的完整列表；274会直接显示上下线提示，只能回放本次事件目标。
        foreach (var row in view.Characters.Where(row => row.Link.Person.Id == view.ChangedCharacter))
            context.Sender.Post(0, (ushort)NotiPacketType.INOUT_UNITED_SERVER_FRIEND, SocialPackets.CharacterPresence(row),
                "character_friend_presence", view.IsCurrent);
        // 好友下线/回选角时把客户端缓存的 Actor 移掉：对方不在本频道时城镇同步不会替他清，
        // 客户端会一直留着那份"同频道在线"的 Actor，右键菜单就还按在线给邀请/交易选项。
        // 但本人 Actor 永不移除：同账号角色互为好友时，SocialObservers 的 character 分支会把本账号
        // 也算成观察者，Refresh 于是把「自己变动」回投到本连接；客户端 023D1929 按 id 删 Actor 会删掉
        // 玩家自己并清队伍槽，随后崩溃。2026-11-23 定位：只有 test 崩，3/3 登录都发了 USER_LEAVE(1)。
        if (view.ChangedCharacter is { } gone &&
            gone != context.Session.Selected?.Id &&
            !view.Characters.Any(row => row.Link.Person.Id == gone && row.Online) &&
            !view.Accounts.Any(row => row.Link.Person.Id == gone && row.Online))
            context.Sender.Post(0, (ushort)NotiPacketType.USER_LEAVE, TownPackets.RemoveActor(gone),
                "friend_actor_leave", view.IsCurrent);
        // 1376：客户端 023B4F72 把「行数==1 且频道非零」的表当成一条好友上线事件（提示串 0x5F5E153 只在 023B4FB3），
        // 多行才是静默刷新。所以整表只在冒险团好友真有增删改时下发；平时只回放本次变状态的那一行。
        if (view.AccountSnapshot)
            context.Sender.Post(0, (ushort)NotiPacketType.ACCOUNT_FRIEND_INFO, SocialPackets.AccountFriends(view.Accounts),
                "account_friends", view.IsCurrent);
        else if (view.ChangedAccount is { } account)
        {
            var changed = view.Accounts.Where(row => string.Equals(row.Link.Person.Account, account, StringComparison.Ordinal)).ToArray();
            if (changed.Length != 0)
                context.Sender.Post(0, (ushort)NotiPacketType.ACCOUNT_FRIEND_INFO, SocialPackets.AccountFriends(changed),
                    "account_friends", view.IsCurrent);
        }
        context.Sender.Post(0, (ushort)NotiPacketType.ACCOUNT_FRIEND_REQUEST_INFO, SocialPackets.Requests(view.Requests),
            "account_friend_requests", view.IsCurrent);
    }
}
