using DfoServer.Game.Social;
using DfoServer.Game.Session;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers;

internal sealed class SocialHandler(ISocialStore store, SocialService service, OnlineSessionDirectory online, ServerLog log) : IGameCommandModule
{
    public void Register(GameCommandRegistry commands)
    {
        foreach (var opcode in new[] { CmdPacketType.ADD_UNITED_SERVER_FRIEND, CmdPacketType.DELETE_UNITED_SERVER_FRIEND,
            CmdPacketType.REGISITER_TO_BLACKLIST, CmdPacketType.DELETE_TO_BLACKLIST, CmdPacketType.REQUEST_BLACKLIST,
            CmdPacketType.ACCOUNT_FRIEND_ADD_REQUEST, CmdPacketType.ACCOUNT_FRIEND_ACCEPT, CmdPacketType.ACCOUNT_FRIEND_DELETE,
            CmdPacketType.ACCOUNT_FRIEND_REFUSE_CANCEL, CmdPacketType.UPDATE_ACCOUNT_FRIEND_INFO,
            CmdPacketType.UPDATE_BLACK_USER_MEMO_INFO, CmdPacketType.UPDATE_ACCOUNT_FRIEND_GROUP_INFO, CmdPacketType.ACCOUNT_FRIEND_REFRESH })
            commands.Register(opcode, HandleAsync, nameof(SocialHandler), UserStateRequirement.WorldReady);
    }
    async Task<CommandResult> HandleAsync(GameConnectionContext context, Packet packet)
    {
        if (context.Session.CaptureSocialActor() is not { } actor) return CommandResult.Handled;
        var opcode = (CmdPacketType)packet.Opcode;
        if (opcode == CmdPacketType.UPDATE_ACCOUNT_FRIEND_GROUP_INFO)
        {
            var groups = SocialRequests.AccountGroups(packet.Body);
            store.SaveAccountGroups(actor, groups);
            log.Write("social_committed", new { Connection = context.Id, Character = actor.Character.Id, packet.Opcode });
            await context.Reply(opcode, SocialPackets.Ack(0), "account_friend_groups_saved", actor.IsCurrent);
            // 成功ACK不重建分组下拉；仅回放本次已提交的四组，不另读库或刷新好友列表。
            await context.Notify(NotiPacketType.ACCOUNT_FRIEND_GROUP_INFO, SocialPackets.AccountGroups(groups), "account_friend_groups", actor.IsCurrent);
            return CommandResult.Handled;
        }
        if (opcode == CmdPacketType.ACCOUNT_FRIEND_REFRESH)
        {
            if (packet.Body.Length != 0) throw new InvalidDataException("好友刷新请求必须为空");
            var groups = store.AccountGroups(actor);
            await context.Notify(NotiPacketType.ACCOUNT_FRIEND_GROUP_INFO, SocialPackets.AccountGroups(groups), "account_friend_groups", actor.IsCurrent);
            // 打开好友列表只回分组，不重发整份列表：整表会让客户端把每行当状态变化，每开一次就播报一次上线。
            return CommandResult.Handled;
        }
        if (opcode == CmdPacketType.UPDATE_BLACK_USER_MEMO_INFO)
        {
            var memo = SocialRequests.BlacklistMemo(packet.Body);
            var updated = store.UpdateSocialMemo(actor, memo.Name, memo.Memo, true);
            log.Write(updated.Accepted ? "social_committed" : "social_rejected", new { Connection = context.Id,
                Character = actor.Character.Id, packet.Opcode, updated.Error });
            // 012B9F00 发送后直接更新本地备注；没有1538应答消费者，回放真实列表校正结果。
            await context.Reply(CmdPacketType.REQUEST_BLACKLIST,
                SocialPackets.Blacklist(store.CharacterLinks(actor.Character.Id, true), context.Channel.ServerIndex),
                "blacklist_memo", actor.IsCurrent);
            return CommandResult.Handled;
        }
        if (opcode == CmdPacketType.REQUEST_BLACKLIST)
        {
            if (packet.Body.Length != 0) return CommandResult.Unhandled;
            await context.Reply(opcode, SocialPackets.Blacklist(store.CharacterLinks(actor.Character.Id, true), context.Channel.ServerIndex),
                "blacklist", actor.IsCurrent);
            return CommandResult.Handled;
        }
        bool friend = opcode is CmdPacketType.ADD_UNITED_SERVER_FRIEND or CmdPacketType.DELETE_UNITED_SERVER_FRIEND;
        bool block = opcode is CmdPacketType.REGISITER_TO_BLACKLIST or CmdPacketType.DELETE_TO_BLACKLIST;
        bool add = opcode is CmdPacketType.ADD_UNITED_SERVER_FRIEND or CmdPacketType.REGISITER_TO_BLACKLIST;
        var request = friend ? SocialRequests.Character(packet.Body, add) : block ? SocialRequests.Blacklist(packet.Body, add)
            : SocialRequests.Account(packet.Body, packet.Opcode);
        SocialResult result;
        bool localServer = !friend && !block || request.Server == 0 || request.Server == context.Channel.ServerIndex;
        if (!localServer) result = new(block ? (ushort)77 : (ushort)21);
        else if (friend || block)
            result = store.ChangeCharacterLink(actor, request.Name, block, !add, request.Memo, DateTimeOffset.UtcNow);
        else if (opcode == CmdPacketType.ACCOUNT_FRIEND_ADD_REQUEST)
            result = store.RequestAccountFriend(actor, request.Name, request.Message, request.Group, request.Memo, DateTimeOffset.UtcNow);
        else if (opcode == CmdPacketType.UPDATE_ACCOUNT_FRIEND_INFO)
            result = store.UpdateSocialMemo(actor, request.Name, request.Memo, false, request.Mode);
        else
            result = store.ResolveAccountFriend(actor, request.Name, opcode == CmdPacketType.ACCOUNT_FRIEND_ACCEPT,
                opcode == CmdPacketType.ACCOUNT_FRIEND_DELETE, opcode == CmdPacketType.ACCOUNT_FRIEND_REFUSE_CANCEL && request.Mode == 5,
                request.Memo, request.Group);
        byte[] ack = SocialPackets.Ack(result.Error);
        if (result.Accepted)
        {
            if (block && add)
                ack = SocialPackets.BlockAdded(store.CharacterLinks(actor.Character.Id, true).Single(row => row.Person.Id == result.Person!.Id));
            else if (block) ack = SocialPackets.Build(w => { w.Write((byte)1); w.Write(1u); PacketEncoding.WriteString(w, request.Name); });
            else if (opcode == CmdPacketType.UPDATE_ACCOUNT_FRIEND_INFO)
                ack = SocialPackets.Build(w => { w.Write((byte)1); PacketEncoding.WriteString(w, request.Name);
                    PacketEncoding.WriteString(w, request.Memo); w.Write(request.Mode); });
            else if (!friend)
                ack = SocialPackets.AccountAck(request.Name, request.Group, request.Memo,
                    opcode is CmdPacketType.ACCOUNT_FRIEND_ADD_REQUEST or CmdPacketType.ACCOUNT_FRIEND_ACCEPT,
                    opcode == CmdPacketType.ACCOUNT_FRIEND_REFUSE_CANCEL ? request.Mode : null);
        }
        log.Write(result.Accepted ? "social_committed" : "social_rejected", new { Connection = context.Id, Character = actor.Character.Id,
            packet.Opcode, result.Error, Target = result.Person?.Id });
        await context.Reply(opcode, ack, "social_result", actor.IsCurrent);
        if (result.Accepted)
        {
            if (opcode == CmdPacketType.ACCOUNT_FRIEND_DELETE)
            {
                await context.Notify(NotiPacketType.ACCOUNT_FRIEND_DELETE, SocialPackets.Name(request.Name), "account_friend_deleted", actor.IsCurrent);
                if (result.Person is { } target && online.Find(target.Account) is { } peer && peer.CaptureSocialActor() is { } other)
                    other.Session.SocialAccountDeleted?.Invoke(context.Session.ReadAdventureName(), other.IsCurrent);
            }
            // 1443只改本人备注/分组：ACK已原样回放名字+备注+分组(mode)，客户端据此本地更新，
            // 这里再整表下发1376会被客户端当成一次"冒险团好友上线"（行数1且频道非零）。
            if (opcode != CmdPacketType.UPDATE_ACCOUNT_FRIEND_INFO)
            {
                // 角色好友/黑名单的增删不改变冒险团好友表：只补273，不重投1376（单行会被当成上线提示）。
                service.Refresh(actor.Owner.Account, accountSnapshot: !friend && !block);
                if (!friend && !block && result.Person is { } p) service.Refresh(p.Account);
            }
        }
        return CommandResult.Handled;
    }
}
