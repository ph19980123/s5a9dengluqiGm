using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    RaidRegistry? raidRegistry;
    // 当前所属攻坚团（团队频道投递用；未入团为 null）。
    internal RaidParty? CurrentRaidParty => raidRegistry?.FindCurrent(this, SelectionEpoch);

    // 普雷等待区域进出后重投名册（591 op3）：客户端按成员行里的地点字节判断蓝/红，
    // 只改发送端字段而不重投，界面会停在旧颜色。
    internal void RefreshRaidRoster()
    {
        if (raidRegistry?.FindCurrent(this, SelectionEpoch) is not { Type: 3 } party) return;
        raidRegistry.Publish(new RaidChange(party, party));
    }

    public Action<RaidChange, RaidActor>? RaidNoticeArrived { get; set; }
    public Action<RaidParty, RaidActor>? RaidRecordNoticeArrived { get; set; }
    // 最后一位是客户端发来的 mode：10=申请、15=邀请，NOTI7 的尾部长度随它变化。
    public Action<RaidActor, RaidActor, uint, bool, byte>? RaidPeerNoticeArrived { get; set; }
    public Action<RaidDirectoryChange, RaidActor>? RaidDirectoryNoticeArrived { get; set; }
    // 邀请方在「对方同意」那一刻才真正建团：用这条把建团那几帧补给邀请方自己的连接。
    public Action<RaidParty, RaidActor>? RaidCreatedOnAccept { get; set; }
    // 待机/等候组队变更(0251)：只发给同频道其他人，当事人自己的列表在 SET_RAID_WAITING 应答里给。
    public Action<RaidWaiting, bool, RaidActor>? RaidWaitingChangedArrived { get; set; }
    public Action<RaidActor>? RaidPeerRefused { get; set; }
    public Action<RaidStartReceipt, RaidActor>? RaidStartArrived { get; set; }
    public Action<RaidCostStatus[], RaidActor>? RaidCostArrived { get; set; }
    // 晚加入者本人的补充帧：名册走 RaidNoticeArrived 的加入分支，这里只补 RAID_STATE/战斗快照与候战区迁移。
    public Action<RaidParty, RaidActor>? RaidLateJoinArrived { get; set; }

    // 正式开战身份归原Raid聚合，供进图轨读取；不以诊断对象代替实例。
    public RaidStarted? StartedRaid => raidRegistry?.FindCurrent(this, SelectionEpoch)?.Started;

    // 必须在进入城镇成员锁前捕获；发布只借用原聚合身份，不建立第二份团名册。
    internal RaidTownScope CaptureRaidTownScope(Characters.Character character) => owner.Execute(() =>
    {
        if (!Ready || !ReferenceEquals(Selected, character))
            throw new InvalidOperationException("城镇攻坚身份不属于当前角色快照");
        var position = character.Position;
        // 同屏范围只有候战区与开战后的攻坚团实例区域（ChannelAreaLanding.InRaidScopeArea）：
        // 团本频道落地房间 32/0、57/0、59/0、19/0 这些 Gate_Seria 变体按账号分房，57/1 招募街区与 57/33 官方引导是公共街区，
        // 这些位置一律返回 Public，入团/建团/RefreshScopes 都不会把两人放进同一屏。
        if (!Characters.ChannelAreaLanding.InRaidScopeArea(position)) return RaidTownScope.Public;
        var actor = new RaidActor(this, owner, SelectionEpoch, character.Id, character.Name, ChannelEntry?.Identity ?? default);
        RaidTownScope Isolated() => new(new(IsolatedOwner: owner, Epoch: SelectionEpoch), actor);
        var party = raidRegistry?.FindCurrent(this, SelectionEpoch);
        if (party is not { Guide: false } || party.Type is not (2 or 3))
            return position.Area == 2 || party?.Type == 3 ? Isolated() : RaidTownScope.Public;
        var member = party.Members.Single(m => ReferenceEquals(m.Actor.Session, this) && m.Actor.Epoch == SelectionEpoch);
        if (party.Started is null)
            return position.Area == 2 ? new(new(party.TownIdentity), member.Actor, member.TownPublication) : RaidTownScope.Public;
        // 开战瞬间（321 倒计时）与刚进图时 combat 快照还没建立，原来这里回退成「每人独立隔离」，
        // 结果队友在同一张图里也互相看不见（倒计时、斯雷克坤背部/头部/尾部全部命中）。
        // 改成回退到「团队场景」：场景 key 里已经含 town/area/map，不同地图本来就不会被合并，
        // 同一张图里的同团成员保持互相可见。
        var teamScope = new RaidTownScope(new(party.TownIdentity, party.Started), member.Actor, member.TownPublication);
        if (raidCombat is not { } combat || combat.Actor != member.Actor ||
            combat.Battle.Instance != party.Started.InstanceId || combat.Battle.FiendwarDefinition is not { Guide: false } definition)
            return teamScope;
        bool target = position.Area == 2 || definition.Script.WaitingRoom is { Town: 57 } waiting &&
            (position.Area == waiting.Area || definition.Areas.ContainsKey(position.Area));
        return target ? teamScope : RaidTownScope.Public;
    });

    internal Characters.Character? CaptureRaidStart(RaidActor actor)
    {
        try { return owner.Execute(() => actor.IsCurrent && CanChangeTownParty ? Selected : null); }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return null; }
    }
    internal RaidCostStatus CaptureRaidCost(RaidActor actor, GameWorld.Raids.RaidCost cost, bool committed)
    {
        try
        {
            return owner.Execute(() =>
            {
                long now = (timeProvider ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();
                long count = actor.IsCurrent && Selected is { } character ? character.Inventory.Items
                    .Where(item => item.Position.List == Inventory.Models.InventoryListType.Main && item.Core.ItemId == cost.ItemId &&
                        item.Core.EquipmentLockId == 0 && !item.Core.IsExpired(now)).Sum(item => (long)item.Core.Count) : 0;
                return new RaidCostStatus(actor.Character, committed ? (byte)2 : count >= cost.Count ? (byte)1 : (byte)0,
                    (short)Math.Clamp(count, 0, short.MaxValue));
            });
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return new(actor.Character, 0, 0); }
    }
    internal RaidParty? CaptureRaidRoster(RaidActor actor) => owner.Execute(() => actor.IsCurrent ? raidRegistry?.Find(actor) : null);
    internal bool MatchesRaidStart(RaidStartReservation reservation) => reservation.Actor.IsCurrent && CanChangeTownParty &&
        ReferenceEquals(Selected, reservation.Expected);
    internal void InstallRaidStart(RaidStartReservation reservation, Characters.Character committed)
    {
        if (!MatchesRaidStart(reservation)) throw new InvalidOperationException("攻坚开战提交后原会话已变化");
        Selected = committed;
    }

    public RaidActor? CaptureRaidActor(RaidRegistry registry, bool requireManage = true)
    {
        try
        {
            return owner.Execute(() =>
            {
                if (requireManage && !CanChangeTownParty || Selected is not { } character || ChannelEntry is null ||
                    RaidAdmissionPlan.Rejection(ChannelEntry, character) is not null) return null;
                if (raidRegistry is not null && !ReferenceEquals(raidRegistry, registry))
                    throw new InvalidOperationException("会话不能绑定另一套攻坚队目录");
                raidRegistry = registry;
                var actor = new RaidActor(this, owner, SelectionEpoch, character.Id, character.Name, ChannelEntry.Identity);
                registry.Observe(actor);
                return actor;
            });
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return null; }
    }

    // 申请/邀请/晚加入的目标捕获：不要求 Phase==Town（队长在候战区、副本、加载都可被申请），
    // 仍要求角色在线、频道与 RaidAdmissionPlan 准入有效；优先复用自己的战斗绑定（阶段2的口子）。
    public RaidActor? CaptureRaidPeerTarget(RaidRegistry registry)
    {
        try
        {
            return owner.Execute(() =>
            {
                if (!Ready || Selected is not { } character || ChannelEntry is null ||
                    RaidAdmissionPlan.Rejection(ChannelEntry, character) is not null) return null;
                if (raidCombat is { Actor.IsCurrent: true } combat) return combat.Actor;
                if (raidRegistry is not null && !ReferenceEquals(raidRegistry, registry))
                    throw new InvalidOperationException("会话不能绑定另一套攻坚队目录");
                raidRegistry = registry;
                var actor = new RaidActor(this, owner, SelectionEpoch, character.Id, character.Name, ChannelEntry.Identity);
                registry.Observe(actor);
                return actor;
            });
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return null; }
    }

    // 晚加入的战斗绑定：成员已在 registry 事务内 JoinLate 过，这里只安装会话绑定，不再调用 battle.Join。
    internal bool AttachRaidCombatLate(RaidActor actor, AntonRaidBattle battle) => owner.Execute(() =>
    {
        if (!Ready || raidCombat is not null || !ReferenceEquals(actor.Session, this) || !ReferenceEquals(actor.Owner, owner) ||
            !actor.IsCurrent || battle.Instance != raidRegistry?.Find(actor)?.Started?.InstanceId) return false;
        raidCombat = new(actor, battle);
        return true;
    });

    // 门票只读预检（不改背包）：未装配史诗碎片目录时保守判为不足，与正式入场同口径。
    internal bool CanPayRaidCost(RaidActor actor, GameWorld.Raids.RaidCost cost) => owner.Execute(() =>
        actor.IsCurrent && CanChangeTownParty && Selected is { } character && pieces is { } catalog &&
        InventoryMaterialConsumptionService.Plan(character.Inventory,
            [new ItemMaterialCost(cost.ItemId, cost.Count)], catalog, (timeProvider ?? TimeProvider.System).GetUtcNow()).Accepted);

    // 晚加入扣票：与普通消耗共用既有 PlanAndCommitInventory 事务，失败不写背包、不回执。
    internal InventoryResult CommitRaidCost(RaidActor actor, GameWorld.Raids.RaidCost cost)
    {
        if (pieces is not { } catalog) return InventoryResult.Reject(19);
        return PlanAndCommitInventory(character =>
            actor.IsCurrent && ReferenceEquals(character, Selected)
                ? InventoryMaterialConsumptionService.Plan(character.Inventory,
                    [new ItemMaterialCost(cost.ItemId, cost.Count)], catalog, (timeProvider ?? TimeProvider.System).GetUtcNow())
                : InventoryResult.Reject(19), 19, requireTown: true);
    }

    // 晚加入落点：把申请人提交到该团候战区（位置先落库，客户端随后按 QueueRaidDeparture/Arrival 迁移）。
    // 候战区必须是真实存在的区域；取不到落点时返回 null，由调用方决定是否回滚（阶段1按边界保留入团）。
    internal Town.TownTravelReceipt? MoveToRaidWaitingRoom(RaidActor actor, int town, int area)
    {
        try
        {
            return owner.Execute<Town.TownTravelReceipt?>(() =>
            {
                if (!actor.IsCurrent || !ReferenceEquals(actor.Session, this) || !ReferenceEquals(actor.Owner, owner) ||
                    !CanChangeTownParty || formalDungeon is not null || PartyDungeon is not null ||
                    town is < 0 or > 255 || area is < 0 or > 255 ||
                    !towns.Areas.ContainsKey(((byte)town, (byte)area)) || Selected is not { } character) return null;
                var target = towns.Spawn(new(checked((byte)town), checked((byte)area), 0, 0), completed);
                if (target is null) return null;
                var saved = character.Position.Town == town && character.Position.Area == area
                    ? character : SaveTownPosition(character, target, character.Return);
                if (saved is null) return null;
                Selected = saved;
                return new Town.TownTravelReceipt(saved, owner.Generation, SelectionEpoch) { RaidBattleChange = RecordPreyTownLocation() };
            });
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return null; }
    }

    public bool CanPublishRaid(RaidActor actor, RaidParty party) => actor.IsCurrent && raidRegistry?.IsCurrent(party) == true;
    public bool HasCurrentRaid(RaidActor actor) => actor.IsCurrent && raidRegistry?.Find(actor) is not null;
    public bool HasRaidKey(RaidActor actor, uint key) => actor.IsCurrent && raidRegistry?.Find(actor)?.Key == key;
    public bool CanPublishRaidDirectory(RaidActor actor, RaidDirectoryChange change) => raidRegistry?.CanPublishDirectory(actor, change) == true;
    public RaidWaiting[] RaidWaitingSnapshot(RaidActor actor, byte type) => raidRegistry?.Waiting(actor.Channel, type) ?? [];
    public bool CanPublishRaidWaiting(RaidActor actor, byte type, RaidWaiting[] rows) => actor.IsCurrent &&
        raidRegistry?.IsWaitingSnapshot(actor.Channel, type, rows) == true;

    // 单次退出的已提交回执，不存入Session，也不按角色号查找接管者。
    internal sealed class DepartureNotices
    {
        internal RaidRegistry? Registry;
        internal RaidRemovalNotices? Removal;
        internal AntonRaidBattle? Battle;
        internal AntonRaidDisconnectFact? Disconnect;
        internal Exception? PersistenceFailure;

        internal void CommitDisconnect()
        {
            var fact = Disconnect; Disconnect = null;
            if (fact is not null) Registry?.CommitAntonDisconnect(fact);
        }

        internal void Publish(Exception? earlier = null)
        {
            var registry = Registry; var removal = Removal; var battle = Battle;
            Registry = null; Removal = null; Battle = null;
            List<Exception> failures = [];
            if (PersistenceFailure is { } persistence) { PersistenceFailure = null; failures.Add(persistence); }
            try { if (removal is not null) registry!.PublishRemoval(removal); }
            catch (Exception error) { failures.Add(error); }
            try { if (battle?.Kind == RaidKind.Luke) battle.Publish(battle.View); }
            catch (Exception error) { failures.Add(error); }
            if (failures.Count == 0) return;
            // 保留先发生的业务异常及全部发布异常；发布故障不能截断已经提交的本地失效。
            if (earlier is not null) failures.Insert(0, earlier);
            if (failures.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            throw new AggregateException(failures);
        }
    }

    void InvalidateRaids(DepartureNotices notices, bool disconnected = false)
    {
        // 魔界大战开战记录随选角代次失效（CurrentEvildomWar 比较 SelectionEpoch），这里只清战斗状态。
        var registry = raidRegistry;
        AntonRaidDisconnectFact? fact = disconnected ? preparedAntonDisconnect : null;
        if (disconnected && registry is not null && raidCombat is { } combat)
        {
            bool inRun = Phase is SessionPhase.Loading or SessionPhase.Dungeon;
            fact ??= registry.CaptureAntonDisconnect(combat.Actor, combat.Battle,
                inRun ? PartyDungeon?.Id ?? partyDungeonRun : null, Phase == SessionPhase.Loading);
        }
        if (raidCombat is { } previous)
        {
            try { RecordFiendwarDeparture(previous.Actor, previous.Battle, disconnected); }
            catch (Exception error) { notices.PersistenceFailure = error; }
            previous.Battle.DetachStart(previous.Actor, disconnected);
            notices.Battle = previous.Battle;
        }
        raidCombat = null;
        raidDungeonAdmission = null;
        raidRegistry = null;
        partyDungeonRun = null;
        if (registry is not null)
        {
            notices.Registry = registry;
            notices.Removal = registry.RemoveSessionNotices(this, SelectionEpoch);
        }
        notices.Disconnect = fact;
        preparedAntonDisconnect = null;
    }
}
