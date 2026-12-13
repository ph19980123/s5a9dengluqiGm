using DfoServer.Game.Party;
using DfoServer.Game.Raids;
using DfoServer.Game.Town;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using DfoServer.Network.Projection;
using DfoServer.Network.Projection.Inventory;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers;

internal sealed partial class TeleportHandler(TeleportService service, TownProjection town, InventoryProjection inventory,
    TownPresence presence, ServerLog log, GuildTeleportHandler? guildTeleport = null) : IGameCommandModule
{
    public void Register(GameCommandRegistry commands)
    {
        commands.Register(CmdPacketType.TELEPORT, PotionAsync, nameof(TeleportHandler));
        commands.Register(CmdPacketType.PRECHECK_SOLO_TELEPOART, PrecheckAsync, nameof(TeleportHandler));
        commands.Register(CmdPacketType.SOLO_TELEPOART, SoloAsync, nameof(TeleportHandler));
        commands.Register(CmdPacketType.PARTY_TELEPORT, PartyAsync, nameof(TeleportHandler));
        commands.Register(CmdPacketType.PRIVILEGE_SERVICE_TELEPORT, PrivilegeAsync, nameof(TeleportHandler));
    }

    async Task<CommandResult> PotionAsync(GameConnectionContext context, Packet packet)
    {
        var request = TeleportRequests.Potion(packet.Body);
        bool guildMap = TeleportService.IsGuildMap(request);
        var result = guildMap
            ? context.Session.TeleportGuildMap(request, service, context.Session.GuildRequestIdentity(packet.RequestSerial), context.BlocksTownActions)
            : context.Session.TeleportPotion(request, service, context.BlocksTownActions);
        Log(context, packet, result);
        if (result.Replayed)
        {
            await context.Reply(CmdPacketType.TELEPORT, TeleportPackets.Potion(request), "guild_map_teleport_replayed");
            return CommandResult.Handled;
        }
        if (result.Receipt is not { } receipt)
        {
            await context.Reply(CmdPacketType.TELEPORT, guildMap ? new byte[] { 0, 0, 0 } : TeleportPackets.PotionRejected(),
                guildMap ? "guild_map_teleport_rejected" : "teleport_potion_rejected");
            return CommandResult.Handled;
        }
        bool CanSend() => context.Session.CanPublishTravel(receipt.Travel);
        await context.Reply(CmdPacketType.TELEPORT, TeleportPackets.Potion(request),
            guildMap ? "guild_map_teleport_committed" : "teleport_potion_committed", CanSend);
        await inventory.RefreshAsync(context, receipt.Inventory, refreshEquipment: false, suppressMainNotice: true);
        await town.TravelAsync(context, receipt.Travel);
        return CommandResult.Handled;
    }

    async Task<CommandResult> PrecheckAsync(GameConnectionContext context, Packet packet)
    {
        string name = CharacterRequests.CheckName(packet.Body);
        var target = context.Session.CanPrecheckTeleport(service, context.BlocksTownActions)
            ? presence.TeleportTarget(context.Channel, name) : null;
        if (target?.CharacterId == context.Session.Selected?.Id) target = null;
        await context.Reply(CmdPacketType.PRECHECK_SOLO_TELEPOART,
            target is null ? TeleportPackets.PrecheckRejected() : TeleportPackets.Precheck(target), "teleport_player_precheck");
        return CommandResult.Handled;
    }

    async Task<CommandResult> SoloAsync(GameConnectionContext context, Packet packet)
    {
        var request = TeleportRequests.Solo(packet.Body);
        var target = request.CharacterId > 0 ? presence.TeleportTarget(context.Channel, characterId: request.CharacterId) : null;
        var result = context.Session.TeleportSolo(request, service, target,
            request.CharacterId > 0 ? () => target is not null && presence.CurrentTeleportTarget(target) : null, context.BlocksTownActions);
        Log(context, packet, result);
        if (result.Receipt is not { } receipt)
        {
            await context.Reply(CmdPacketType.SOLO_TELEPOART, TeleportPackets.SoloRejected(), "teleport_aura_rejected");
            return CommandResult.Handled;
        }
        bool CanSend() => context.Session.CanPublishTravel(receipt.Travel);
        await context.Reply(CmdPacketType.SOLO_TELEPOART, new byte[] { 1 }, "teleport_aura_committed", CanSend);
        await town.TravelAsync(context, receipt.Travel, auraTeleport: true);
        await context.Notify(NotiPacketType.AURA_TYPE_COOLTIME, TeleportPackets.Cooldown(receipt.Travel.Character,
            service.Clock.GetUtcNow().ToUnixTimeMilliseconds(), receipt.AuraKind), "teleport_aura_cooldown", CanSend);
        return CommandResult.Handled;
    }

    // 官方434由发起者一次性提交整队：各成员连接在这里绑定自己的旅行发布入口，坐标/冷却归各自Session owner。
    public void PrepareContext(GameConnectionContext context)
    {
        context.Session.PartyAuraTravelArrived = async (receipt, status) =>
        {
            long epoch = receipt.SelectionEpoch;
            bool Current() => context.Owner.IsCurrent && context.Session.Ready && context.Session.SelectionEpoch == epoch &&
                context.Session.Selected?.Id == receipt.Character.Id;
            using var publication = context.Sender.QueuePublication(Current);
            await town.TravelAsync(context, receipt, auraTeleport: true, partyTeleport: true, partyStatus: status);
            if (Current())
                context.Sender.Post(0, (ushort)NotiPacketType.AURA_TYPE_COOLTIME,
                    TeleportPackets.Cooldown(receipt.Character, service.Clock.GetUtcNow().ToUnixTimeMilliseconds()),
                    "teleport_party_cooldown", Current);
        };
        // 团本小队“回到城镇”：与原结果窗返城同一发布（USER_STATE+23/24+buff）；不带光环379/377，也不发378。
        context.Session.SquadReturnArrived = receipt => town.ReturnFromFormalDungeonAsync(context, receipt, "raid_squad_result_town");
        // 战况表“小队移动→回到城镇”（ref2 抓包）：每个同队成员自己的连接先回72{1,1,2}，再走同一普通返城投影。
        // 返回实际写出的opcode列表，供raid_board_return日志逐人核对；观察者默认不安装。
        context.Session.SquadBoardReturnArrived = async (state, option, receipt) =>
        {
            var opcodes = new List<ushort>();
            void Observe(ushort opcode) { lock (opcodes) opcodes.Add(opcode); }
            context.Sender.WrittenOpcode = Observe;
            try
            {
                bool CanSend() => context.Session.CanPublishTravel(receipt);
                await context.Reply(CmdPacketType.EPLP_COMMAND, DungeonSettlementPackets.ResultCommand(state, option),
                    "raid_board_return_ack", CanSend);
                await town.ReturnFromFormalDungeonAsync(context, receipt, "raid_board_return_town");
                lock (opcodes) return opcodes.ToArray();
            }
            finally { context.Sender.WrittenOpcode = null; }
        };
    }

    async Task<CommandResult> PartyAsync(GameConnectionContext context, Packet packet)
    {
        var request = TeleportRequests.Party(packet.Body);
        if (request.Source is 0 or 5 && guildTeleport is not null) return await guildTeleport.BeginAsync(context, packet);
        // 团本内“小队移动”按Squad整体移动；不在团本时才回落到普通队伍上下文。
        if (context.Session.CurrentRaidSquadMembers() is { Length: > 1 } squad && squad.Length <= 4)
            return await SquadMoveAsync(context, request, squad);
        if (context.Session.CurrentParty?.Invoke() is { Members.Length: > 1 } party)
            return await PartyMembersAsync(context, request, party);
        var result = context.Session.TeleportSingleMemberParty(request, service, context.BlocksTownActions);
        Log(context, packet, result);
        long now = service.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (result.Receipt is not { } receipt)
        {
            int remaining = TeleportPackets.RemainingSeconds(context.Session.Selected?.TeleportCooldowns.PartyAuraUntil ?? 0, now);
            await context.Reply(CmdPacketType.PARTY_TELEPORT,
                TeleportPackets.PartyRejected(request, remaining, result.Reason == "aura-cooldown" ? (ushort)22 : (ushort)19),
                "teleport_party_rejected");
            return CommandResult.Handled;
        }
        bool CanSend() => context.Session.CanPublishTravel(receipt.Travel);
        await context.Reply(CmdPacketType.PARTY_TELEPORT, [1], "teleport_party_committed", CanSend);
        await town.TravelAsync(context, receipt.Travel, auraTeleport: true, partyTeleport: true);
        await context.Notify(NotiPacketType.AURA_TYPE_COOLTIME, TeleportPackets.Cooldown(receipt.Travel.Character,
            service.Clock.GetUtcNow().ToUnixTimeMilliseconds(), receipt.AuraKind), "teleport_party_cooldown", CanSend);
        return CommandResult.Handled;
    }

    // 官方434请求正文只有目的地与来源，不带成员列表：服务端按发起者队伍上下文决定移动谁。
    // 团本内“小队移动”移动的是发起者所在Squad；普通队伍移动整队。先为全部在线成员规划，再各自owner提交。
    async Task<CommandResult> PartyMembersAsync(GameConnectionContext context, PartyTeleportRequest request, PartySnapshot party)
    {
        var requester = party.Members.FirstOrDefault(member => ReferenceEquals(member.Actor.Session, context.Session));
        if (context.BlocksTownActions || requester is null || party.Leader != requester.Slot)
        {
            await context.Reply(CmdPacketType.PARTY_TELEPORT, TeleportPackets.PartyRejected(request, 0, 19), "teleport_party_rejected");
            return CommandResult.Handled;
        }
        var online = party.Members.OrderBy(member => member.Slot).Where(member => member.IsCurrent())
            .Select(member => (Session: member.Actor.Session, Character: (ushort)member.Actor.Character.Id)).ToArray();
        return await MoveMembersAsync(context, request, online,
            Array.FindIndex(online, member => ReferenceEquals(member.Session, context.Session)));
    }

    // 团本内按发起者Squad取成员：377发起槽用Squad内座位，不把其它分队或整团一起移动。
    async Task<CommandResult> SquadMoveAsync(GameConnectionContext context, PartyTeleportRequest request, RaidMember[] squad)
    {
        var online = squad.Where(member => member.Actor.IsCurrent)
            .Select(member => (Session: member.Actor.Session, Character: member.Actor.Character)).ToArray();
        int requester = Array.FindIndex(online, member => ReferenceEquals(member.Session, context.Session));
        if (context.BlocksTownActions || requester < 0 || online.Length != squad.Length)
        {
            await context.Reply(CmdPacketType.PARTY_TELEPORT, TeleportPackets.PartyRejected(request, 0, 19), "teleport_party_rejected");
            return CommandResult.Handled;
        }
        return await MoveMembersAsync(context, request, online, requester);
    }

    async Task<CommandResult> MoveMembersAsync(GameConnectionContext context, PartyTeleportRequest request,
        (DfoServer.Game.Session.GameSession Session, ushort Character)[] members, int requesterIndex)
    {
        var self = context.Session;
        if (requesterIndex < 0 || members.Length < 2) return CommandResult.Unhandled;
        var plans = new List<(DfoServer.Game.Session.GameSession Session, DfoServer.Game.Session.GameSession.PartyAuraPlan Plan)>(members.Length);
        foreach (var member in members)
        {
            var prepared = member.Session.PreparePartyAura(request, service, ReferenceEquals(member.Session, self));
            if (prepared is null) break;
            plans.Add((member.Session, prepared));
        }
        if (plans.Count != members.Length)
        {
            await context.Reply(CmdPacketType.PARTY_TELEPORT, TeleportPackets.PartyRejected(request, 0, 19), "teleport_party_rejected");
            return CommandResult.Handled;
        }
        // 377按8槽排列：发起槽由客户端识别，其余成员均为已同意；不参与的空槽保持FFFF/0。
        var status = TeleportPackets.PartyStatus(request.Target.Town, (ushort)requesterIndex,
            members.Select(member => (member.Character, (byte)1)).ToArray());
        var committed = new List<(DfoServer.Game.Session.GameSession Session, TeleportReceipt Receipt)>(plans.Count);
        foreach (var (session, plan) in plans)
        {
            if (session.CommitPartyAura(plan, service.Clock).Receipt is not { } receipt) break;
            committed.Add((session, receipt));
        }
        if (committed.Count != plans.Count)
            log.Write("teleport_party_partial", new { Connection = context.Id, Planned = plans.Count, Committed = committed.Count });
        if (committed.Count == 0)
        {
            await context.Reply(CmdPacketType.PARTY_TELEPORT, TeleportPackets.PartyRejected(request, 0, 19), "teleport_party_rejected");
            return CommandResult.Handled;
        }
        await context.Reply(CmdPacketType.PARTY_TELEPORT, [1], "teleport_party_committed");
        foreach (var (session, receipt) in committed)
        {
            if (ReferenceEquals(session, self))
            {
                await town.TravelAsync(context, receipt.Travel, auraTeleport: true, partyTeleport: true, partyStatus: status);
                await context.Notify(NotiPacketType.AURA_TYPE_COOLTIME, TeleportPackets.Cooldown(receipt.Travel.Character,
                    service.Clock.GetUtcNow().ToUnixTimeMilliseconds()), "teleport_party_cooldown");
                continue;
            }
            if (session.PartyAuraTravelArrived is { } arrived) await arrived(receipt.Travel, status);
        }
        log.Write("teleport_party", new { Connection = context.Id, Members = committed.Count, Town = request.Target.Town,
            Area = request.Target.Area, request.Source, Squad = requesterIndex });
        return CommandResult.Handled;
    }

    void Log(GameConnectionContext context, Packet packet, TeleportResult result) => log.Write("teleport",
        new { Connection = context.Id, packet.Opcode, result.Accepted, result.Reason,
            context.Session.Selected?.Id, context.Session.Selected?.Position, context.Session.Selected?.Revision,
            AuraItem = context.Session.Selected?.Inventory.Find(new(DfoServer.Game.Inventory.Models.InventoryListType.Equipment, 9))?.Core.ItemId,
            Body = Convert.ToHexString(packet.Body) });
}
