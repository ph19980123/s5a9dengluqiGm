using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Raids;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Projection;

internal static class RaidProjection
{
    // 名册地点（等待区域颜色）来源；由 Runtime 注入在线场景目录。
    public static TownPresence? Presence { get; set; }
    public static void Directory(GameConnectionContext context, RaidDirectoryChange change, RaidActor recipient, bool enableLuke = false)
    {
        bool Guard() => recipient.Session.CanPublishRaidDirectory(recipient, change);
        if (change.Party is { } party)
        {
            if (change.Removed || party.Started is not null)
                context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY, RaidPackets.RemoveRecord(party.Key), "raid_record_removed", Guard);
            else
            {
                context.Sender.Post(0, (ushort)NotiPacketType.RAID_LIST, List(party, enableLuke, context), "raid_recruiting_record", Guard);
                context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY, Record(party, enableLuke, context), "raid_recruiting_updated", Guard);
            }
        }
        else if (change.Waiting is { } row)
        {
            // 停发 0251 RAID_WAITING_MODIFY：ARAD 023A12D0 在 u8 标志与 u16 角色之后还要读若干 schema 字段
            // 和一个名字串，我们只写 3 字节时客户端会越过包尾把下一包的字节当成长度，并向 254 字节栈缓冲
            // memcpy（2026-11-26 实机闪退，崩溃 EIP 048C9587，两个客户端在同意入队后同时崩溃）。
            // 字段宽度未确认前不再发送该增量；待机名单改用完整快照 0250：023A1070 按 u16 计数逐项读
            // u16 角色/u8 类型/两个 u8 字段，空列表和全字段列表都不会越包；关掉快照会让队长完全收不到申请
            // （2026-11-26 实机）。完整快照带版本守卫；并发登记使旧快照失效时，由最新变更携带完整列表，
            // 避免覆盖较新的增量。
            var rows = recipient.Session.RaidWaitingSnapshot(recipient, row.Type);
            context.Sender.Post(0, (ushort)NotiPacketType.RAID_WAITING_LIST,
                RaidPackets.WaitingList(rows.Select(w => (w.Actor.Character, w.Type)).ToArray()), "raid_waiting_snapshot",
                () => recipient.Session.CanPublishRaidWaiting(recipient, row.Type, rows));
        }
    }
    public static (ushort Character, byte[] Name, byte Squad)[] Members(RaidParty party) =>
        party.Members.OrderBy(m => m.Slot).Select(m => (m.Actor.Character, CharacterName.Encoding.GetBytes(m.Actor.Name), m.Squad)).ToArray();

    // 参考服 ref-tail2：普雷侧区切换只重投本人的 591 op3 名册行（139B = key+op+count+130B 装备块），
    // 不重发 op0/op2、也不重投整团；客户端据此只更新本人地点，不重建攻坚队。
    internal static void PostPreySideMember(GameConnectionContext context, RaidParty party, ushort character, Func<bool> guard)
    {
        var member = Members(party).Where(row => row.Character == character).ToArray();
        if (member.Length == 0) return;
        var view = CombatSnapshot(party)?.View;
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY,
            RaidPackets.OpenWithSquads(party.Key, member, ClearCounts(party), PreyPositions(party),
                PreyRetryDeadlines(party, view), PreyLocations(party, view), MemberCaptains(party)),
            "prey_side_member_updated", guard);
    }
    internal static IReadOnlyDictionary<ushort, byte>? PreyPositions(RaidParty party) => party.Type == 3
        ? party.Members.ToDictionary(member => member.Actor.Character, member => member.PreyPosition) : null;
    internal static IReadOnlyDictionary<uint, byte> PreyLeaderPositions(IEnumerable<RaidParty> parties) =>
        parties.Where(party => party.Type == 3).ToDictionary(party => party.Key,
            party => party.Members.Single(member => member.Actor.Character == party.Leader).PreyPosition);
    internal static IReadOnlyDictionary<uint, ushort>? PreyLeaderLocations(IEnumerable<RaidParty> parties)
    {
        var rows = parties.Where(party => party.Type == 3).ToArray();
        if (rows.Length == 0) return null;
        return rows.ToDictionary(party => party.Key, party =>
            PreyLocations(party, CombatSnapshot(party)?.View)?.GetValueOrDefault(party.Leader) ?? 0);
    }
    // 记录/搜索行里的队长职业、等级与装备摘要。只读该会话当前角色引用（与 RaidActor.IsCurrent 同源，不取他人账号锁）；
    // 换角或接管期间取不到就退回零值，行宽不变，仍能被客户端按记录长度解析。
    internal static RaidPackets.RaidCaptain Captain(RaidParty party)
    {
        var leader = party.Members.Single(member => member.Actor.Character == party.Leader).Actor;
        var character = leader.Session.Selected is { } current && current.Id == party.Leader ? current : null;
        return new(character?.Job ?? (byte)0, character?.GrowType ?? (byte)0, character?.Level ?? (byte)0,
            character is null ? [] : Equipment(character.Inventory));
    }

    internal static IReadOnlyDictionary<uint, RaidPackets.RaidCaptain> Captains(IEnumerable<RaidParty> parties) =>
        parties.ToDictionary(party => party.Key, Captain);

    // 装备外观摘要：只取外观槽 0..12（时装0..11、光环9、武器12），按槽位升序。
    // 参考服 756 样本为 0..7、9，最多不超过 12；宠物26/宠物装备27-29/勋章32/幻化33/护石34 属于 Actor 的完整
    // 穿戴表，不在这段记录摘要里，塞进去会让 756 行远超参考服的条目数（实测对方整行失效）。
    static (uint Slot, uint ItemId)[] Equipment(InventorySnapshot inventory) =>
        inventory.Items
            .Where(item => item.Position.List == InventoryListType.Equipment && item.Position.Index is >= 0 and <= 12)
            .OrderBy(item => item.Position.Index)
            .Select(item => (checked((uint)item.Position.Index), checked((uint)item.Core.ItemId)))
            .ToArray();
    internal static IReadOnlyDictionary<ushort, byte>? ClearCounts(RaidParty party)
    {
        if (party.Started is not { } started) return null;
        foreach (var member in party.Members)
            if (member.Actor.Session.RaidRosterClearSnapshot(member.Actor, started.InstanceId) is { } counts) return counts;
        return null;
    }
    // 普雷名册行 +0x27 的地点：开战读战斗视图，开战前（等待区域阶段）读在线场景的攻坚团范围。
    // 参考服样本：在等待区域内=2，走出来=1；我们原来等待阶段返回 null，行里是 0 → 全团显示红名。
    internal static IReadOnlyDictionary<ushort, ushort>? PreyLocations(RaidParty party, AntonRaidBattleView? view) =>
        party.Type != 3 ? null
        : party.Started is not null && view is not null
            ? party.Members.ToDictionary(member => member.Actor.Character,
                member => view.PreyMemberLocations.GetValueOrDefault(member.Actor.Character, (ushort)2))
            : Presence is null ? null
            : party.Members.ToDictionary(member => member.Actor.Character,
                member => Presence.RaidLocation(member.Actor.Character));
    internal static IReadOnlyDictionary<(ushort Character, int Dungeon), uint>? PreyRetryDeadlines(RaidParty party, AntonRaidBattleView? view) =>
        party is { Type: 3, Guide: false, Started: { } started } && view is { } current && current.Instance == started.InstanceId
            ? current.PreyMemberRetryDeadlines : null;
    internal static (AntonRaidBattle Battle, AntonRaidBattleView View)? CombatSnapshot(RaidParty party)
    {
        if (party.Started is not { } started) return null;
        foreach (var member in party.Members)
            if (member.Actor.Session.RaidRosterBattleSnapshot(member.Actor, started.InstanceId) is { } snapshot) return snapshot;
        return null;
    }

        internal static byte DisplayState(RaidParty party, AntonRaidBattleView? view, GameConnectionContext? recipient = null) =>
        party is { Type: 3, Guide: false } && view is { PhaseExpired: true } ?
            recipient?.LukePhaseExit?.ReturnPending(view.Instance) == true ? (byte)3 : (byte)6 :
        party is { Type: 3 } && view is { State: AntonRaidBattleState.Fighting } &&
            (view.Phase == 0 && view.Symbols.GetValueOrDefault("[prepare raid]") != 1 ||
                recipient?.PreyBoardingPending(view.Instance) == true) ? (byte)1 :
            view is not null ? (byte)view.State : party.Started is null ? (byte)0 : (byte)2;

    public static byte[] Record(RaidParty party, bool enableLuke = false, GameConnectionContext? recipient = null)
    {
        var view = CombatSnapshot(party)?.View;
        return RaidPackets.UpdateRecord(party.Key, party.TitleBytes, party.Type, party.Leader,
            CharacterName.Encoding.GetBytes(party.LeaderName), party.Members.Single(m => m.Actor.Character == party.Leader).Squad,
            DisplayState(party, view, recipient),
            checked((byte)(view?.Phase ?? party.Started?.Phase ?? 0)), CanStart(party, enableLuke), party.Guide, party.RecruitRoles,
            PreyPositions(party)?.GetValueOrDefault(party.Leader) ?? 0,
            PreyLocations(party, view)?.GetValueOrDefault(party.Leader) ?? 0, Captain(party));
    }

    public static byte[] List(RaidParty party, bool enableLuke = false, GameConnectionContext? recipient = null)
    {
        var view = CombatSnapshot(party)?.View;
        return RaidPackets.RaidList(party.Key, party.TitleBytes, party.Type, party.Leader,
            CharacterName.Encoding.GetBytes(party.LeaderName), party.Members.Single(m => m.Actor.Character == party.Leader).Squad,
            DisplayState(party, view, recipient),
            checked((byte)(view?.Phase ?? party.Started?.Phase ?? 0)), CanStart(party, enableLuke), party.Guide, party.RecruitRoles,
            PreyPositions(party)?.GetValueOrDefault(party.Leader) ?? 0,
            PreyLocations(party, view)?.GetValueOrDefault(party.Leader) ?? 0, Captain(party),
            checked((byte)party.Members.Length));
    }

    // 0x24F op0：记录 + 名册一体。参考服建团只发它，成员变更也用它重投。
    public static byte[] Install(RaidParty party, bool enableLuke = false, GameConnectionContext? recipient = null)
    {
        var view = CombatSnapshot(party)?.View;
        return RaidPackets.Install(party.Key, party.TitleBytes, party.Type, party.Leader,
            CharacterName.Encoding.GetBytes(party.LeaderName), party.Members.Single(m => m.Actor.Character == party.Leader).Squad,
            DisplayState(party, view, recipient),
            checked((byte)(view?.Phase ?? party.Started?.Phase ?? 0)), CanStart(party, enableLuke), party.Guide, party.RecruitRoles,
            PreyPositions(party)?.GetValueOrDefault(party.Leader) ?? 0,
            PreyLocations(party, view)?.GetValueOrDefault(party.Leader) ?? 0, Captain(party),
            Members(party), ClearCounts(party), PreyPositions(party), PreyLocations(party, view), PreyRetryDeadlines(party, view),
            MemberCaptains(party));
    }

    // 名册里每个成员的职业/等级/装备摘要：参考服 op0/op3 的成员块是带装备的 130B，缺了会让客户端按短布局读串位。
    internal static IReadOnlyDictionary<ushort, RaidPackets.RaidCaptain> MemberCaptains(RaidParty party)
    {
        var rows = new Dictionary<ushort, RaidPackets.RaidCaptain>(party.Members.Length);
        foreach (var member in party.Members)
        {
            var character = member.Actor.Session.PublicCharacter(member.Actor.Character)?.Character;
            rows[member.Actor.Character] = new(character?.Job ?? (byte)0, character?.GrowType ?? (byte)0,
                character?.Level ?? (byte)0, character is null ? [] : Equipment(character.Inventory));
        }
        return rows;
    }

    internal static bool CanStart(RaidParty party, bool enableLuke = false) => (party.Type is 0 or 2 or 3 || party.Type == 1 && enableLuke) && party.Started is null &&
        party.Members.Length >= party.StartMinimum && party.Members.All(m => (party.Type == 2 || m.Squad != 0) && m.Actor.IsCurrent) &&
        (party is not { Type: 3, Guide: false } || party.Members.All(member => member.Squad is >= 1 and <= 3 &&
            member.PreyPosition / 10 == member.Squad && member.PreyPosition % 10 is >= 1 and <= 4) &&
            party.Members.Select(member => member.PreyPosition).Distinct().Count() == party.Members.Length);

    public static void Cost(GameConnectionContext context, RaidCostStatus[] rows, RaidActor recipient, Func<bool>? current = null) =>
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_ENTRY_COST_INFO, RaidPackets.EntryCosts(rows), "raid_entry_cost_snapshot",
            () => recipient.IsCurrent && (current?.Invoke() ?? true));

    public static void Started(GameConnectionContext context, TownProjection town, RaidStartReceipt receipt, RaidActor recipient)
    {
        var party = receipt.Party;
        int index = Enumerable.Range(0, receipt.Reservations.Length).Single(i => receipt.Reservations[i].Actor.Character == recipient.Character);
        var character = receipt.Characters[index];
        bool moved = receipt.Reservations[index].Expected.Position != character.Position;
        bool Guard() => recipient.IsCurrent && recipient.Session.StartedRaid?.InstanceId == party.Started!.InstanceId &&
            (party.Type != (byte)RaidKind.Luke || recipient.Session.CanChangeTownParty &&
                recipient.Session.CanPublishRaid(recipient, party) && ReferenceEquals(recipient.Session.Selected, character) &&
                receipt.Battle is { } battle && recipient.Session.CanPublishRaidBattle(recipient, battle));
        bool ready = recipient.Owner.Execute(() =>
        {
            if (!Guard()) return false;
            // 清场先入队，其后的实际提交帧不因同次迁移递增发送epoch而丢弃。
            if (moved) town.QueueRaidDeparture(context, character, Guard);
            else town.RefreshRaidScope(context, recipient);
            return true;
        });
        if (!ready) return;
        var plan = receipt.Reservations[index].Inventory;
        context.Sender.Post(0, (ushort)(receipt.Resync ? NotiPacketType.ITEM_LIST : NotiPacketType.UPDATE_ITEM_LIST),
            receipt.Resync ? Builders.Inventory.InventoryPackets.Full(character.Inventory) :
                Builders.Inventory.InventoryPackets.Delta(character.Inventory, Game.Inventory.Models.InventoryListType.Main, plan.ChangedSlots.ToArray()),
            receipt.Resync ? "raid_start_inventory_resync" : "raid_start_cost_committed", Guard);
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY,
            Record(party, recipient: context), "raid_start_record", Guard);
        foreach (var notice in receipt.Squads.Where(n => ReferenceEquals(n.Recipient.Actor.Session, recipient.Session)))
        {
            var original = notice.Guard;
            PartyProjection.Notice(context, party.Type == (byte)RaidKind.Luke
                ? notice with { Guard = () => Guard() && (original?.Invoke() ?? true) } : notice);
        }
        var rows = receipt.Characters.Select(c => new RaidCostStatus(c.Id, 2, (short)Math.Min(short.MaxValue,
            c.Inventory.Items.Where(i => i.Position.List == Game.Inventory.Models.InventoryListType.Main &&
                i.Core.ItemId == receipt.Cost.ItemId).Sum(i => (long)i.Core.Count)))).ToArray();
        Cost(context, rows, recipient, party.Type == (byte)RaidKind.Luke ? Guard : null);
        // 594无载荷，先安装同分队普通Party；其后11/12按同一普通接收器幂等确认。
        if (party.Type != 3)
            context.Sender.Post(0, (ushort)(party.Type == 2 ? NotiPacketType.PREPARE_START_FIEND_WAR : NotiPacketType.PREPARE_START_RAID), [], "raid_prepare", Guard);
        recipient.Owner.Execute(() => { if (moved && Guard()) town.QueueRaidArrival(context, character, Guard); return true; });
        if (party.Type == 2 && receipt.Battle is { } fiendwarInitial && recipient.Session.CurrentRaidBattle(recipient) is { } fiendwarBattle)
        {
            context.Sender.Post(0, (ushort)NotiPacketType.START_FIEND_WAR, [], "fiendwar_started", Guard,
                () =>
                {
                    context.FiendwarTimers = context.FiendwarTimers.Clear();
                    context.ResetFiendwarFacilityDisplay();
                });
            RaidCombatProjection.PostFiendwarSnapshot(context, fiendwarBattle, fiendwarInitial,
                () => Guard() && recipient.Session.CanPublishRaidBattle(recipient, fiendwarInitial));
        }
        if (party.Type == (byte)RaidKind.Luke && receipt.Battle is { } initial &&
            recipient.Session.CurrentRaidBattle(recipient) is { } currentBattle)
            RaidCombatProjection.PostLukeSnapshot(context, currentBattle, initial, Guard, restore: true);
        if (party.Type == (byte)RaidKind.Prey && receipt.Battle is { } preyInitial &&
            recipient.Session.CurrentRaidBattle(recipient) is { } preyBattle)
        {
            RaidCombatProjection.PostPreySnapshot(context, preyBattle, preyInitial,
                () => Guard() && recipient.Session.CanPublishRaidBattle(recipient, preyInitial));
        }
        if (party.Type == (byte)RaidKind.Anton && receipt.Battle is { } antonInitial &&
            recipient.Session.CurrentRaidBattle(recipient) is { } antonBattle)
            RaidCombatProjection.PostAntonSnapshot(context, antonBattle, antonInitial,
                () => Guard() && recipient.Session.CanPublishRaidBattle(recipient, antonInitial));
        if (receipt.Battle is { } battle)
            RaidCombatProjection.PostState(context, battle, recipient, Guard, "raid_started_state");
        else context.Sender.Post(0, (ushort)NotiPacketType.RAID_STATE,
            receipt.Battle is { } anton ? RaidCombatPackets.State(anton) : RaidPackets.Started(party.Started!.Phase), "raid_started_state", Guard);
    }

    // 晚加入（进行中的团）：名册/记录/ACK664/EntryCost 已由 Notice 的加入分支发出；
    // 这里只补「人在城里、客户端不知道团已开战」缺的那几帧：战斗快照 + RAID_STATE，再把本人迁入候战区。
    // 顺序与 Started 一致：迁移/记录 → 战斗快照 → RAID_STATE；迁城必须用本人连接（context 就是入团者的连接）。
    public static void LateJoin(GameConnectionContext context, RaidParty party, RaidActor actor, TownProjection? town = null)
    {
        if (party.Started is not { } started) return;
        bool Guard() => actor.IsCurrent && context.Session.StartedRaid?.InstanceId == started.InstanceId;
        bool Scene() => Guard() && context.Session.CanPublishRaid(actor, party);
        if (context.Session.Selected is { } character && character.Position.Town is 19 or 32 or 57 or 59)
        {
            if (town is not null)
            {
                // 与开战迁移同一套：先清场（USER_LEAVE 06 只影响本机 Actor），补记录帧，再按新位置入场。
                town.QueueRaidDeparture(context, character, Guard);
                context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY, Record(party, recipient: context), "raid_late_record", Scene);
                town.QueueRaidArrival(context, character, Guard);
            }
            else context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY, Record(party, recipient: context), "raid_late_record", Scene);
        }
        else town?.RefreshRaidScope(context, actor);
        if (context.Session.CurrentRaidBattle(actor) is { } battle)
        {
            var view = battle.View;
            bool Battle() => Scene() && context.Session.CanPublishRaidBattle(actor, view);
            if (party.Type == (byte)RaidKind.Prey)
                RaidCombatProjection.PostPreySnapshot(context, battle, view, Battle);
            else if (party.Type == (byte)RaidKind.Luke)
                RaidCombatProjection.PostLukeSnapshot(context, battle, view, Battle, restore: true);
            else if (party.Type == (byte)RaidKind.Anton)
                RaidCombatProjection.PostAntonSnapshot(context, battle, view, Battle, restore: true);
            RaidCombatProjection.PostState(context, view, actor, Battle, "raid_late_state");
            return;
        }
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_STATE, RaidPackets.Started(started.Phase), "raid_late_state", Scene);
    }

    public static void Notice(GameConnectionContext context, RaidChange change, RaidActor recipient, bool enableLuke = false, TownProjection? town = null)
    {
        // 只把通知作为刷新触发；迟到的After不能重新安装已经退出或重建的团身份。
        if (recipient.IsCurrent && !(change.TownReturn is not null && change.Removed is { } returning &&
            ReferenceEquals(returning.Session, recipient.Session) && returning.Epoch == recipient.Epoch))
            town?.RefreshRaidScope(context, recipient);
        if (change.Removed is { } removed && ReferenceEquals(removed.Session, recipient.Session) && removed.Epoch == recipient.Epoch)
        {
            // 本人退出由Handler先回复ACK665；随后必须补591/op1删记录再清场，否则失败演出后窗口无"我的团本"可删。
            context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY,
                RaidPackets.RemoveRecord(change.Before.Key), "raid_record_removed_self", () => recipient.IsCurrent);
            // 本人退出由Handler回复；强退通知不能在重建攻坚队后清掉新窗口。
            if (change.Kicked)
                context.Sender.Post(1, (ushort)CmdPacketType.LEAVE_RAID, [1, 1], "raid_kicked",
                    () => recipient.IsCurrent && !recipient.Session.HasCurrentRaid(recipient));
            if (change.TownReturn is { } receipt && town is not null)
            {
                bool Current() => recipient.IsCurrent && !recipient.Session.HasCurrentRaid(recipient) &&
                    ReferenceEquals(recipient.Session.Selected, receipt.Character);
                town.QueueRaidDeparture(context, receipt.Character, Current);
                town.QueueRaidArrival(context, receipt.Character, Current);
            }
            return;
        }
        if (change.After is not { } after) return;
        bool Guard() => recipient.Session.CanPublishRaid(recipient, after);
        if (change.StateMember is { } stateMember)
        {
            var member = after.Members.Single(row => row.Actor.Character == stateMember);
            context.Sender.Post(0, (ushort)NotiPacketType.RAID_MEMBER_CHANGE_STATE,
                RaidPackets.MemberState(stateMember, member.Inactive), "raid_member_activity", Guard);
            // 并发改变可使旧增量失效；最新完整快照保留其他成员已经提交的状态。
            States(context, after, recipient);
            return;
        }
        // 加入：严格照参考服「按连接分开」的收包（dnf95-ref2 94.18s 分端口核对）：
        //   组长连接：000B ACK + 024F op3 名册 + 0256 门票
        //   入团连接：0008 通知 + 024F op0 记录+名册 + 0298 ACK664 + 0256 门票
        // 组长的连接**不能**收到 op0 —— 多这一帧客户端会重复安装记录，点「同意」两边闪退。
        if (after.Members.Length > change.Before.Members.Length)
        {
            bool leaderSide = recipient.Character == after.Leader;
            // 入团这一组帧只用「连接仍然有效」作守卫：
            // 原来用 CanPublishRaid（还要求 registry.IsCurrent(party)），入团瞬间团实例可能刚被替换，
            // 守卫求值失败会把 op0/ACK 静默吞掉 → 名册里有他、他本机却不弹攻坚队窗口（退团两次也是同一现象）。
            bool JoinGuard() => recipient.IsCurrent;
            // 参考服同意后双方各收一帧 USER_AREA：内容是「对方成员」的 Town/Area/X/Y/Direction/flags（10B）。
            // 缺这一帧客户端拿不到新队友的位置，加入流程收不了尾。
            // 但这一帧没有房间身份，客户端在 023D7AD0 的远端分支上按 town/area 直接建对方地图实体；
            // 团本频道的落地房间（32/0、57/0、59/0、19/0 这些 Gate_Seria 变体）按账号分房，两人本应各自独立，
            // 跨房发这帧会让客户端在落地房间里直接建出对方角色（用户实测「入团后在赛丽亚房间互相看见」）。
            // 因此只在两人当前确实共处同一场景时发送：招募街区等公共街区、候战区、攻坚队实例内都满足。
            bool SameScene(ushort character) => Presence?.SharesScene(recipient.Character, character) ?? true;
            foreach (var member in after.Members.Where(m => m.Actor.Character != recipient.Character))
                if (member.Actor.Session.PublicCharacter(member.Actor.Character) is { } other && SameScene(other.Character.Id))
                    context.Sender.Post(0, (ushort)NotiPacketType.USER_AREA,
                        TownPackets.Position(other.Character, area: true), "raid_joined_area", JoinGuard);
            if (leaderSide)
                context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY,
                    RaidPackets.OpenWithSquads(after.Key, Members(after), ClearCounts(after), PreyPositions(after),
                        PreyRetryDeadlines(after, CombatSnapshot(after)?.View), PreyLocations(after, CombatSnapshot(after)?.View),
                        MemberCaptains(after)),
                    "raid_members_updated", JoinGuard);
            else
            {
                // 入团方必须收到和「走进攻坚等待区域」时完全一样的那一组重投：op0 记录+名册 → op2 记录 → op3 名册。
                // 只发 op0 时客户端不会把团认成自己的（团管理器 +4 仍是 FFFFFFFF、+8 是 0），
                // 表现为"半入团"：创建攻坚队还亮着、退团要退两次，走进待机区被这组包一整才变成真入团。
                context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY, Install(after, enableLuke, context),
                    "raid_member_install", JoinGuard);
                context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY, Record(after, enableLuke, context),
                    "raid_member_record_updated", JoinGuard);
                context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY,
                    RaidPackets.OpenWithSquads(after.Key, Members(after), ClearCounts(after), PreyPositions(after),
                        PreyRetryDeadlines(after, CombatSnapshot(after)?.View), PreyLocations(after, CombatSnapshot(after)?.View),
                        MemberCaptains(after)),
                    "raid_members_updated", JoinGuard);
                States(context, after, recipient);
            }
            if (!leaderSide)
                context.Sender.Post(0, (ushort)CmdPacketType.CREATE_RAID, RaidPackets.CreateSuccess(after.Key), "raid_joined_ack", JoinGuard);
            // 参考服同意后还会推一帧 0256 门票费用（14B = 2 行）；缺它客户端停在加入等待。
            context.Sender.Post(0, (ushort)NotiPacketType.RAID_ENTRY_COST_INFO,
                RaidPackets.EntryCostRows(Members(after).Select(member => member.Character).ToArray()),
                "raid_joined_entry_cost", JoinGuard);
            // 入团后把每个成员的「同屏可见范围」重算一遍：
            // 建团时只刷新了团长，新成员还留在公开场景，两边因此互相看不见。
            RefreshScopes(after);
            return;
        }
        // 其它变更（改名/离队/编队）：op0 记录+名册一体 + op2 记录 + op3 名册 + 完整成员状态。
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY, Install(after, enableLuke, context), "raid_member_install", Guard);
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY, Record(after, enableLuke, context), "raid_member_record_updated", Guard);
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY,
            RaidPackets.OpenWithSquads(after.Key, Members(after), ClearCounts(after), PreyPositions(after),
                PreyRetryDeadlines(after, CombatSnapshot(after)?.View), PreyLocations(after, CombatSnapshot(after)?.View),
                MemberCaptains(after)),
            "raid_members_updated", Guard);
        // 每次最新名册变更携带完整状态，避免并发改名/入团淘汰先前状态增量后留下旧显示。
        States(context, after, recipient);
    }

    internal static void States(GameConnectionContext context, RaidParty party, RaidActor recipient) =>
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_MEMBERS_STATE, RaidPackets.MemberStates(party), "raid_member_activity_snapshot",
            () => recipient.Session.CanPublishRaid(recipient, party));

    // 进团队频道时主动推一份 756 快照。
    // 客户端右键菜单的「邀请攻坚队 / 参加攻坚队」靠本机缓存的团记录判断（参考服抓包：登录后客户端自动 833、服务端回 756，
    // 之后菜单才出现「参加攻坚队」；整段没有任何广播记录帧）。本服客户端不会自动搜，所以由服务端在入城时补这一份。
    public static Func<DfoServer.GameWorld.Channels.ChannelEntry, (byte Type, IReadOnlyList<RaidParty> Parties)?>? Searches { get; set; }

    public static void PushSearchSnapshot(GameConnectionContext context, byte raidType, IReadOnlyList<RaidParty> parties,
        Func<bool>? guard = null, bool recruitingOnly = true)
    {
        // 登录/入城时补的这一份与客户端自动 833 同义（默认勾选「只查看招募中的攻坚队」）；
        // 取消勾选后的完整列表只由客户端搜索请求触发。
        var rows = (recruitingOnly ? parties.Where(p => p.Started is null) : parties).ToArray();
        // 目录行不带收件人：LukePhaseExit/PreyBoardingPending 是本连接自己的状态，不能拿来判定别人的团。
        var states = rows.ToDictionary(p => p.Key, p => DisplayState(p, CombatSnapshot(p)?.View));
        var body = RaidPackets.SearchResults((uint)rows.Length, 0, rows.Select(p =>
            (p.Key, p.TitleBytes, p.Type, p.Leader, CharacterName.Encoding.GetBytes(p.LeaderName),
                p.Members.Single(m => m.Actor.Character == p.Leader).Squad, CanStart(p), checked((byte)p.Members.Length),
                p.RecruitRoles)).ToArray(), rows.Where(p => p.Guide).Select(p => p.Key).ToHashSet(),
                PreyLeaderPositions(rows), Captains(rows), PreyLeaderLocations(rows), states);
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_OTHER_CHANNEL_LIST, body, "raid_search_snapshot", guard);
    }

    // 把团里每个成员的城镇场景按当前团身份重算一次（建团/入团/换区后调用）。
    // 只刷新团长会导致"团长在团场景、新成员在公开场景"，双方互相看不见。
    // 每次重算用 CaptureRaidTownScope：只有候战区与攻坚团实例区域会给出团内场景，
    // 团本频道的落地房间（32/0、57/0、59/0、19/0 这些 Gate_Seria 变体，按账号分房）、57/1 招募街区与普通城镇都返回 Public，
    // 所以入团本身不会把两人合并到落地房间的同屏范围，只是把候战区/实例内的成员对齐到同一团身份。
    internal static void RefreshScopes(RaidParty party)
    {
        if (Presence is not { } presence) return;
        foreach (var member in party.Members)
        {
            try
            {
                if (member.Actor.Session.Selected is not { } character) continue;
                presence.RefreshScopeByCharacter(member.Actor.Character, member.Actor.Session.CaptureRaidTownScope(character));
            }
            catch (InvalidOperationException) { }
        }
    }

    public static void Peer(GameConnectionContext context, RaidActor recipient, RaidActor peer, uint peerId, bool invite, byte mode = 10)    {
        if (peer.Session.PublicCharacter(peer.Character) is not { } identity) return;
        bool Guard() => recipient.IsCurrent && peer.IsCurrent && recipient.Session.CanChangeTownParty && peer.Session.CanChangeTownParty;
        // 参考服抓包：申请/同意这一段只发 NOTI7/NOTI8 这一个小包（17B/9B），不再补一份 USERINFO Actor。
        // 多发那份完整 Actor 会让客户端在对方已经存在的情况下再建一次实体，现象就是点「同意」两边闪退。
        context.Sender.Post(0, (ushort)(invite ? NotiPacketType.REQUEST_PEER : NotiPacketType.RESPONSE_PEER),
            RaidPackets.Peer(peer.Character, peerId, invite,
                identity.Character.Fatigue?.Remaining ?? 0,
                checked((ushort)Math.Clamp(identity.Character.Inventory.ReviveCoins, 0, ushort.MaxValue)), 0, 0, mode), "raid_peer", Guard);
    }

    // 双方都没团时的邀请：团在对方「同意」那一刻才真正成立，这里给邀请方补上建团帧
    // （op0 记录+名册、0256 门票、ACK664），顺序与 CreateAsync 一致。
    public static void CreatedOnAccept(GameConnectionContext context, RaidParty party, RaidActor actor, bool enableLuke = false)
    {
        bool Guard() => actor.IsCurrent && context.Session.CanPublishRaid(actor, party);
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY, Install(party, enableLuke, context), "raid_created_on_accept", Guard);
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_ENTRY_COST_INFO,
            RaidPackets.EntryCostRows(Members(party).Select(member => member.Character).ToArray()), "raid_created_on_accept_cost", Guard);
        context.Sender.Post(1, (ushort)CmdPacketType.CREATE_RAID, RaidPackets.CreateSuccess(party.Key), "raid_created_on_accept_ack",
            () => actor.IsCurrent && context.Session.HasRaidKey(actor, party.Key));
    }
}
