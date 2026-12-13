using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Town;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    // 未决提交和已冻结连图/回放依赖原快照；未提交手册及已提交回答缓存仍可随普通操作失效。
    bool CanTeleport() => pendingRental is null && Ready && Phase == SessionPhase.Town && Selected is not null && !HasPendingTownQuestCommit &&
        !HasActiveDungeonContinuation && !HasPendingQuestReplay && !HasPendingFormalCard;

    public TeleportResult TeleportPotion(PotionTeleportRequest request, TeleportService service, bool blocked = false) =>
        PlanTeleport(character => service.Potion(character, request, service.Clock.GetUtcNow().ToUnixTimeMilliseconds()), service.Clock, blocked);

    public TeleportResult TeleportGuildMap(PotionTeleportRequest request, TeleportService service, string requestId,
        bool blocked = false) => pieces is null ? new("guild-teleport-unavailable") :
        PlanTeleport(character => service.GuildMap(character, request, pieces, service.Clock.GetUtcNow().ToUnixTimeMilliseconds()),
            service.Clock, blocked, contextCurrent: CanGuildTeleport, guildRequestId: requestId);

    public TeleportResult TeleportSolo(SoloTeleportRequest request, TeleportService service, TeleportTarget? target,
        Func<bool>? targetCurrent = null, bool blocked = false) => PlanTeleport(character =>
        service.Solo(character, request, target, service.Clock.GetUtcNow().ToUnixTimeMilliseconds()), service.Clock, blocked, targetCurrent);

    public TeleportResult TeleportSingleMemberParty(PartyTeleportRequest request, TeleportService service, bool blocked = false)
    {
        var captured = CurrentParty?.Invoke();
        if (captured is not { Members.Length: 1 } ||
            !ReferenceEquals(captured.Members[0].Actor.Session, this) || captured.Leader != captured.Members[0].Slot) return new("party-context-unavailable");
        // 原生流程将队长视为已同意；当前队伍确实只有本人，不创建虚假的待确认成员。
        return PlanTeleport(character => service.Party(character, request, service.Clock.GetUtcNow().ToUnixTimeMilliseconds()),
            service.Clock, blocked, contextCurrent: () => ReferenceEquals(CurrentParty?.Invoke(), captured) &&
                captured.Members[0].IsCurrent());
    }

    // 团本内“小队移动”只移动发起者所在Squad，不把整个攻坚队或其它分队一起移动。
    // 副本/结算阶段会话可能已不持有当前团绑定，按目录反查(会话或owner+角色)，不只读CurrentRaidParty。
    internal DfoServer.Game.Raids.RaidMember[] CurrentRaidSquadMembers() => raidRegistry?.FindSquadBySession(this) ?? [];

    // 由各成员自己的连接发布23/24、379与377；坐标与冷却先在本会话owner内提交。
    internal Func<TownTravelReceipt, byte[], Task>? PartyAuraTravelArrived { get; set; }

    // 团本“回到城镇”由结果窗72分支逐个提交后用本回调发布普通返城帧；不重放光环379/377。
    internal Func<TownTravelReceipt, Task>? SquadReturnArrived { get; set; }

    // 战况表“小队移动→回到城镇”（ref2 抓包）：每个成员自己的连接先回S2C72{1,1,2}，再走普通返城投影；
    // 返回值是本成员本次实际写出的opcode，供raid_board_return逐人核对。缺少此入口时调用方回退SquadReturnArrived。
    internal Func<byte, byte, TownTravelReceipt, Task<ushort[]>>? SquadBoardReturnArrived { get; set; }

    // 官方434由队伍上下文移动整队：发起者携带光环资格，随行成员只按同一目的地规划；各自owner独立提交。
    internal sealed record PartyAuraPlan(TeleportPlan Plan, Character Expected, long Generation, long Epoch);

    internal PartyAuraPlan? PreparePartyAura(PartyTeleportRequest request, TeleportService service, bool caster) =>
        owner.Execute<PartyAuraPlan?>(() =>
        {
            if (!CanTeleport() || Selected is not { } character) return null;
            long now = service.Clock.GetUtcNow().ToUnixTimeMilliseconds();
            var (_, plan) = caster ? service.Party(character, request, now) : service.PartyCompanion(character, request, now);
            return plan is null ? null : new PartyAuraPlan(plan, character, owner.Generation, SelectionEpoch);
        });

    internal TeleportResult CommitPartyAura(PartyAuraPlan prepared, TimeProvider clock)
    {
        return owner.Execute(() =>
        {
            if (!CanTeleport() || SelectionEpoch != prepared.Epoch || !ReferenceEquals(Selected, prepared.Expected))
                return new TeleportResult("party-context-changed");
            var plan = prepared.Plan;
            long elapsed = Math.Max(0, clock.GetUtcNow().ToUnixTimeMilliseconds() - plan.Now);
            plan = plan with { Cooldowns = plan.Cooldowns with
            {
                PotionUntil = Shift(plan.Cooldowns.PotionUntil, prepared.Expected.TeleportCooldowns.PotionUntil),
                AuraUntil = Shift(plan.Cooldowns.AuraUntil, prepared.Expected.TeleportCooldowns.AuraUntil),
                UpgradeAuraUntil = Shift(plan.Cooldowns.UpgradeAuraUntil, prepared.Expected.TeleportCooldowns.UpgradeAuraUntil),
                PartyAuraUntil = Shift(plan.Cooldowns.PartyAuraUntil, prepared.Expected.TeleportCooldowns.PartyAuraUntil),
                PrivilegeUntil = Shift(plan.Cooldowns.PrivilegeUntil, prepared.Expected.TeleportCooldowns.PrivilegeUntil)
            } };
            long Shift(long next, long previous) => next == previous ? next : checked(next + elapsed);
            Selected = repository.CommitTeleport(owner, plan);
            InvalidateImageCommunication(); InvalidateExpertJobStore();
            var inventory = new InventoryResult(true, 0, plan.Inventory)
            {
                Receipt = new(Selected, owner.Generation, SelectionEpoch)
                {
                    PreviousQuests = prepared.Expected.ActiveMainQuests,
                    PreviousSkillSwitchInventory = prepared.Expected.SkillSwitchInventory
                }
            };
            return new TeleportResult("committed", new(new(Selected, owner.Generation, SelectionEpoch), inventory) { AuraKind = plan.AuraKind });
        });
    }

    TeleportResult PlanTeleport(Func<Character, (string Reason, TeleportPlan? Plan)> prepare, TimeProvider clock, bool blocked,
        Func<bool>? targetCurrent = null, Func<bool>? contextCurrent = null, string? guildRequestId = null)
    {
        var capture = owner.Execute(() => (Character: CanTeleport() && !blocked && contextCurrent?.Invoke() != false ? Selected : null, SelectionEpoch));
        if (capture.Character is not { } character) return new("invalid-state");
        var prepared = prepare(character);
        return owner.Execute(() =>
        {
            if (!CanTeleport() || SelectionEpoch != capture.SelectionEpoch || !ReferenceEquals(Selected, character))
                throw new InvalidOperationException("传送规划期间角色状态已变化");
            if (prepared.Plan is not { } plan) return new TeleportResult(prepared.Reason);
            if (contextCurrent?.Invoke() == false) return new TeleportResult("party-context-changed");
            if (targetCurrent?.Invoke() == false) return new TeleportResult("player-target-changed");
            // 冷资源解析耗时不占用成功后的冷却时长；只平移本次实际启动的那一类。
            long elapsed = Math.Max(0, clock.GetUtcNow().ToUnixTimeMilliseconds() - plan.Now);
            plan = plan with { Cooldowns = plan.Cooldowns with
            {
                PotionUntil = Shift(plan.Cooldowns.PotionUntil, character.TeleportCooldowns.PotionUntil),
                AuraUntil = Shift(plan.Cooldowns.AuraUntil, character.TeleportCooldowns.AuraUntil),
                UpgradeAuraUntil = Shift(plan.Cooldowns.UpgradeAuraUntil, character.TeleportCooldowns.UpgradeAuraUntil),
                PartyAuraUntil = Shift(plan.Cooldowns.PartyAuraUntil, character.TeleportCooldowns.PartyAuraUntil),
                PrivilegeUntil = Shift(plan.Cooldowns.PrivilegeUntil, character.TeleportCooldowns.PrivilegeUntil)
            } };
            long Shift(long next, long previous) => next == previous ? next : checked(next + elapsed);
            if (guildRequestId is not null)
            {
                var committed = repository.CommitGuildMapTeleport(owner, plan, guildRequestId);
                if (committed.Character is null)
                    return new TeleportResult(committed.Reason) { Replayed = committed.Replayed };
                Selected = committed.Character;
            }
            else Selected = repository.CommitTeleport(owner, plan);
            InvalidateImageCommunication();
            InvalidateExpertJobStore();
            var inventory = new InventoryResult(true, 0, plan.Inventory)
            {
                Receipt = new(Selected, owner.Generation, SelectionEpoch)
                {
                    PreviousQuests = character.ActiveMainQuests,
                    PreviousSkillSwitchInventory = character.SkillSwitchInventory
                }
            };
            return new TeleportResult("committed", new(new(Selected, owner.Generation, SelectionEpoch), inventory) { AuraKind = plan.AuraKind });
        });
    }

    public bool CanPrecheckTeleport(TeleportService service, bool blocked = false)
    {
        var captured = owner.Execute(() => CanTeleport() && !blocked ? Selected : null);
        if (captured is null) return false;
        long now = service.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        // 与470一致：个人传送资格由客户端地图决定，这里只拦组队光环与已生效的个人冷却。
        var ability = service.Aura(captured, now);
        bool qualified = ability is not { Kind: AuraAbilityKind.PartyTeleport } &&
            (ability is not { Kind: AuraAbilityKind.SoloTeleport or AuraAbilityKind.UpgradeSoloTeleport } personal ||
                captured.TeleportCooldowns.Until(personal.Kind) <= now);
        return owner.Execute(() => qualified && CanTeleport() && ReferenceEquals(Selected, captured));
    }
}
