using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers;

internal sealed partial class RaidHandler
{
    async Task<CommandResult> OtherUserAsync(Protocol.GameConnectionContext context, Packet request)
    {
        Parsers.RaidOtherUserRequest parsed;
        try { parsed = Parsers.RaidRequests.OtherUser(request.Body); }
        catch (InvalidDataException) { return CommandResult.Unhandled; }
        if (parsed.Mode is not (0 or 1 or 2 or 3) || Actor(context) is not { } actor) return CommandResult.Unhandled;
        if (context.Session.ChannelEntry is not { } entry || !MatchesType(actor, Game.Raids.RaidTypes.FromChannelType(entry.Type)))
            return CommandResult.Unhandled;
        if (parsed.Mode == 3) return await PvpRecordAsync(context, actor, parsed);
        var target = online?.FindReadyCharacter(parsed.Character);
        if (parsed.Mode is 0 or 2)
        {
            // 使用目标会话的不可变角色数据，不跨账号嵌套取得owner。
            var snapshot = target?.PublicCharacter(parsed.Character);
            if (snapshot is null || snapshot.Channel.ServerIndex != parsed.Server || snapshot.Channel.Number != parsed.Channel)
                return CommandResult.Handled;
            bool CurrentTarget() => actor.IsCurrent && context.Session.ChannelEntry?.Identity == actor.Channel &&
                snapshot.IsUnchanged() && target!.ChannelEntry?.Identity == snapshot.Channel;
            if (parsed.Mode == 0)
            {
                if (town is null) return CommandResult.Unhandled;
                await town.OtherPlayerAsync(context, snapshot, CurrentTarget, raid: true);
                log.Write("raid_character_info", new { Connection = context.Id, parsed.Character, parsed.Server, parsed.Channel });
                return CommandResult.Handled;
            }
            await context.Notify(NotiPacketType.RAID_OTHER_CHANNEL_USER_TITLE_BOOK,
                Builders.TitlePackets.RaidBook(snapshot.Character.Inventory, snapshot.Channel.ServerIndex,
                    snapshot.Channel.Number, parsed.Character), "raid_character_title_book", CurrentTarget);
            log.Write("raid_character_title_book", new { Connection = context.Id, parsed.Character, parsed.Server, parsed.Channel });
            return CommandResult.Handled;
        }
        var history = target?.NameHistory(parsed.Character);
        if (history is null || history.Target.Channel.ServerIndex != parsed.Server || history.Target.Channel.Number != parsed.Channel)
            return CommandResult.Handled;
        bool Current() => actor.IsCurrent && context.Session.ChannelEntry?.Identity == actor.Channel &&
            history.Target.IsUnchanged() && target!.ChannelEntry?.Identity == history.Target.Channel;
        await context.Notify(NotiPacketType.RAID_OTHER_CHANNEL_CHARAC_NAME_CHANGE_LOG,
            Builders.CharacterNameHistoryPackets.RaidList(history.Names, history.Target.Channel.ServerIndex,
                history.Target.Channel.Number, parsed.Character), "raid_character_name_history", Current);
        log.Write("raid_character_name_history", new { Connection = context.Id, parsed.Character, parsed.Server, parsed.Channel,
            Count = history.Names.Length });
        return CommandResult.Handled;
    }

    async Task<CommandResult> CheckUserAsync(Protocol.GameConnectionContext context, Packet request)
    {
        Parsers.RaidUserRequest parsed;
        try { parsed = Parsers.RaidRequests.CheckUser(request.Body); }
        catch (InvalidDataException) { return CommandResult.Unhandled; }
        if (Actor(context) is not { } actor) return CommandResult.Unhandled;
        var target = online?.FindReadyCharacter(parsed.Character)?.CaptureRaidRejoinActor(registry);
        // 字段序以客户端 01DC6A70 为准（channel,character,server）；这里再容错一次反序，
        // 免得以后再因为两个 u8 的顺序把「在线未入团」误判成不可达 —— 那会让客户端清 pending、
        // 不刷新右键菜单，表现为团队频道里没有「邀请攻坚队」。
        bool located = target is not null &&
            (target.Channel.ServerIndex == parsed.Server && target.Channel.Number == parsed.Channel ||
             target.Channel.ServerIndex == parsed.Channel && target.Channel.Number == parsed.Server);
        // 在线且同频道就必须回成功体（key=0 表示"他没团"）：客户端 ACK891 的失败分支会清掉 pending
        // 和菜单指针，且不刷新已打开的菜单。参考服对"在线未入团"也回成功。
        bool reachable = located && target!.Session.ChannelEntry is { } entry &&
            MatchesType(actor, Game.Raids.RaidTypes.FromChannelType(entry.Type));
        var party = reachable ? registry.FindVisible(target!) : null;
        await context.Reply(CmdPacketType.RAID_CHECK_RAID_USER,
            reachable ? Builders.RaidPackets.CheckedUser(party) : Builders.RaidPackets.CreateFailure(),
            reachable ? "raid_user_checked" : "raid_user_unavailable", () => actor.IsCurrent);
        log.Write("raid_user_check", new { Connection = context.Id, parsed.Character, parsed.Server, parsed.Channel,
            Found = reachable, Key = party?.Key.ToString("X8"), Members = party?.Members.Length ?? 0 });
        return CommandResult.Handled;
    }

    Task<CommandResult> MemberStateAsync(Protocol.GameConnectionContext context, Packet request)
    {
        bool inactive;
        try { inactive = Parsers.RaidRequests.MemberState(request.Body); }
        catch (InvalidDataException) { return Task.FromResult(CommandResult.Unhandled); }
        if (context.Session.CaptureRaidRejoinActor(registry) is not { } actor) return Task.FromResult(CommandResult.Unhandled);
        var change = registry.ChangeMemberState(actor, inactive);
        if (change is not null) registry.Publish(change);
        return Task.FromResult(CommandResult.Handled);
    }
}
