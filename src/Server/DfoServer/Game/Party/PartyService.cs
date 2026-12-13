using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Caching;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.Game.Social;

namespace DfoServer.Game.Party;

internal sealed record PartyMember(SocialActor Actor, PublicCharacterSnapshot Identity, byte Slot)
{
    public bool IsCurrent() => Actor.IsCurrent() && Actor.Session.Phase is
        SessionPhase.Town or SessionPhase.MapSelect or SessionPhase.Loading or SessionPhase.Dungeon or SessionPhase.Settlement;
    // 队伍面板百分比按发送时刻取实时角色；换角或接管过渡窗口回退到入队快照，避免串用其他角色的虚弱值。
    internal Character CurrentCharacter => Actor.Session.Selected is { } current && current.Id == Actor.Character.Id
        ? current : Actor.Character;
}
internal sealed record PartySnapshot(ushort Id, PartyMember[] Members, byte Leader, long Revision)
{
    public SemaphoreSlim Commands { get; } = new(1, 1);
    public PartySettings Settings { get; init; } = PartySettings.Default;
    public Guid? EvildomWarBattleId { get; init; }
    public Guid? FiendwarBattleId { get; init; }
    public Guid? PreyBattleId { get; init; }
    public byte PreyBoardingArea { get; init; }
    public long PreyBoardingOrder { get; init; }
}
internal enum PartyNoticeKind { Invite, Accepted, Refused, Updated, Removed, Endpoints, SceneChanged, LeaderChanged, SettlementCard, FrameChanged, Joined }
internal enum PartyRemovalReason { None, Kicked }
internal readonly record struct PartyInviteDisplay(ushort Fatigue, ushort Stamina, ushort AntiEvil);
internal sealed record PartyNotice(PartyNoticeKind Kind, PartyMember Recipient, PartyMember? Peer = null,
    PartySnapshot? Party = null, uint PeerId = 0, Func<bool>? Guard = null, PartyDungeonInstance? Dungeon = null)
{
    public ImmutableArray<DungeonCardView?> CardEvent { get; init; }
    public PartyRemovalReason RemovalReason { get; init; }
    public PartyInviteDisplay? InviteDisplay { get; init; }
    public bool SceneRebind { get; init; }
    // 切区/到站后客户端已丢弃其他队友对象时为 true：投影先补 02，再发 11/09/26。
    public bool SceneActors { get; init; }
    // 仅诊断用：PartyProjection 把本次实际入队的 opcode 顺序追加到这份列表，
    // Publish 在整批发布后汇总成 party_delivery_order，便于线上核对 02…→153→11→09→26。
    public List<ushort>? Delivery { get; init; }
}
internal sealed record PartyResult(ushort Error, PartyNotice[] Notices)
{
    public bool Accepted => Error == 0;
}

internal sealed partial class PartyService
{
    sealed class Invitation(PartyMember source, PartyMember target, uint peer, DateTimeOffset expires)
    {
        public readonly PartyMember Source = source, Target = target;
        public readonly uint Peer = peer;
        public readonly DateTimeOffset Expires = expires;
        public volatile bool Active = true;
        public bool Current(DateTimeOffset now) => Active && now < Expires && Source.IsCurrent() && Target.IsCurrent();
    }
    // 客户端原生邀请列表可同时保留多名邀请者（DSTR31184..31187 的列表/删除文案）；旧实现只按目标角色号
    // 存一条，新邀请会覆盖旧邀请，晚一点接受旧邀请就落进「不存在」分支并被误报成「对方已退出游戏」。
    // 现在按（邀请者,被邀请者）稳定角色号做键，同一目标可同时存在多条待处理邀请。
    static uint InvitationKey(ushort source, ushort target) => (uint)source << 16 | target;
    readonly ISocialStore social;
    readonly TimeProvider timer;
    readonly IEvildomWarGuideStore? guideStore;
    readonly Func<Character, int>? inviteAntiEvil;
    readonly Action<ushort, IReadOnlyList<ushort>>? relayReleased;
    // 外部日志注入：Game层不引用Infrastructure，Runtime把server.jsonl的写入口传进来。
    readonly Action<string, object>? deliveryLog;
    readonly object deliveryGate = new();
    readonly object gate = new();
    readonly GameCacheIndex<ushort, PartySnapshot> parties;
    readonly GameCacheIndex<uint, Invitation> invitations;
    ushort nextId;
    long revision;
    readonly HashSet<ushort> reservedRaidSquads = [];
    public PartyService(ISocialStore social, TimeProvider? clock = null, GameCache? memory = null,
        IEvildomWarGuideStore? guideStore = null, Func<Character, int>? inviteAntiEvil = null,
        Action<ushort, IReadOnlyList<ushort>>? relayReleased = null, Action<string, object>? deliveryLog = null)
    {
        this.social = social;
        timer = clock ?? TimeProvider.System;
        this.guideStore = guideStore;
        this.inviteAntiEvil = inviteAntiEvil;
        this.relayReleased = relayReleased;
        this.deliveryLog = deliveryLog;
        var cache = memory ?? new GameCache();
        parties = cache.CreateIndex<ushort, PartySnapshot>();
        invitations = cache.CreateIndex<uint, Invitation>();
    }
    public event Action? Changed;
    internal SemaphoreSlim EvildomWarRecoveryGate { get; } = new(1, 1);
    public void PresenceChanged() => Changed?.Invoke();

    public PartySnapshot[] Snapshot() { lock (gate) return parties.SnapshotValues(); }

    internal PartySnapshot? BindEvildomWar(PartySnapshot expected, Guid battle)
    {
        lock (gate)
        {
            if (!parties.TryGetValue(expected.Id, out var current) || !ReferenceEquals(current, expected)) return null;
            var bound = expected with { EvildomWarBattleId = battle, Revision = ++revision };
            parties.Set(bound.Id, bound);
            return bound;
        }
    }

    internal PartyNotice[] RemoveStaleEvildomWarMembers(Guid battle)
    {
        lock (gate)
        {
            var party = parties.SnapshotValues().SingleOrDefault(p => p.EvildomWarBattleId == battle);
            if (party is null) return [];
            var stale = party.Members.Where(member => !member.Actor.IsCurrent()).ToArray();
            return stale.Length == 0 ? [] : Remove(party, stale);
        }
    }

    internal PartyNotice[] RestoreEvildomWarMember(GameSession session, Guid battleId, byte slot, byte mode,
        Func<PartySnapshot, bool> restore)
    {
        if (Capture(session) is not { } member) return [];
        return member.Actor.Execute(() =>
        {
            PartySnapshot? existing;
            PartySnapshot candidate;
            lock (gate)
            {
                if (Find(member) is not null || !member.IsCurrent() || !session.CanChangeTownParty) return [];
                existing = parties.SnapshotValues().SingleOrDefault(p => p.EvildomWarBattleId == battleId);
                if (existing is not null && (existing.Members.Length >= 4 || existing.Members.Any(m => m.Slot == slot))) return [];
                if (existing is null && AllocateId() == ushort.MaxValue) return [];
                if (existing is null) reservedRaidSquads.Add(nextId);
                candidate = existing is null ? new(nextId, [member with { Slot = slot }], slot, ++revision)
                {
                    Settings = PartySettings.Default with { Kind = 5, KindArgument = mode }, EvildomWarBattleId = battleId
                } : existing with { Members = [..existing.Members, member with { Slot = slot }], Revision = ++revision };
            }
            // SQL不得占用Party gate；本人的owner仍由调用方持有。
            try
            {
                if (!restore(candidate)) return [];
                lock (gate)
                {
                    if (existing is not null && (!parties.TryGetValue(existing.Id, out var current) || !ReferenceEquals(current, existing)))
                        throw new InvalidOperationException("魔界恢复期间队伍发生变化");
                    session.AdvancePartyMembership();
                    parties.Set(candidate.Id, candidate);
                    return candidate.Members.Select(m => Updated(candidate, m)).ToArray();
                }
            }
            finally { if (existing is null) lock (gate) reservedRaidSquads.Remove(candidate.Id); }
        });
    }

    // 普通Party仍是每分队一至四人；预留与SQL之间不持Party gate，提交后仅安装已规划的新队。
    internal (DfoServer.Game.Raids.RaidStarted Start, System.Collections.Immutable.ImmutableArray<DfoServer.Game.Characters.Character> Characters, PartyNotice[] Notices)?
        CreateRaidSquads(DfoServer.Game.Raids.RaidParty raid,
            Func<(DfoServer.Game.Raids.RaidStarted Start, System.Collections.Immutable.ImmutableArray<DfoServer.Game.Characters.Character> Characters)> commit,
            RaidPartyBatch? prepared = null)
    {
        var captured = prepared is null
            ? raid.Members.OrderBy(m => m.Slot).Select(m => (Raid: m, Member: Capture(m.Actor.Session))).ToArray() : [];
        var squads = new List<PartySnapshot>();
        var created = new List<PartySnapshot>();
        PartyNotice[] notices;
        lock (gate)
        {
            // 引导只有本人一队；客户端可能已经用CMD12建立普通单人队，沿用该队身份和设置。
            var single = raid is { Type: 3, Guide: true, Capacity: 1, Members.Length: 1 } && captured.Length == 1 &&
                captured[0].Member is { } member ? Find(member) : null;
            if (single is not null && (single.Members.Length != 1 || !IsCurrent(single) ||
                single.Members[0].Slot != single.Leader)) return null;
            if (prepared is not null && (raid.Type != 1 || !ReferenceEquals(prepared.Raid.Source, raid) ||
                !RaidBatchMatches(prepared) || !RaidBindingsCurrent(prepared.Raid, prepared.Bindings) ||
                prepared.Groups.Any(g => g.Members.Any(m => !m.IsCurrent() || !m.Actor.Session.CanChangeTownParty ||
                    m.Actor.Session.StartedRaid is not null)))) return null;
            if (prepared is null && captured.Any(m => m.Member is null || Find(m.Member) is { } existing && !ReferenceEquals(existing, single))) return null;
            var groups = single is not null ? new[] { new RaidPartyGroup([..single.Members], single.Settings, single) } :
                prepared?.Groups.ToArray() ?? captured.GroupBy(m => m.Raid.Squad).OrderBy(g => g.Key)
                .Select(group => new RaidPartyGroup([..group.OrderBy(m => raid is { Type: 3, Guide: false }
                    ? m.Raid.PreyPosition : m.Raid.Slot).Select((m, slot) => m.Member! with { Slot = (byte)slot })],
                    PartySettings.Default with { TitleCode = 0, Title = $"Party : {group.Key}", Capacity = 4,
                        Dungeon = uint.MaxValue, Difficulty = 5 }, null)).ToArray();
            if (groups.Any(g => g.Members.Length is < 1 or > 4) ||
                prepared is null && captured.Any(m => m.Raid.Squad == 0)) return null;
            try
            {
                foreach (var group in groups)
                {
                    if (group.Existing is { } existing) { squads.Add(existing); continue; }
                    if (AllocateId() == ushort.MaxValue)
                    { foreach (var reserved in created) reservedRaidSquads.Remove(reserved.Id); return null; }
                    reservedRaidSquads.Add(nextId);
                    var squad = new PartySnapshot(nextId, [..group.Members], 0, ++revision) { Settings = group.Settings };
                    squads.Add(squad); created.Add(squad);
                }
                // 复用队也发送完整名单用于594收敛；通知全部在SQL前构造，不在付费后进行业务规划。
                notices = squads.SelectMany(p => p.Members.Select(m => Updated(p, m))).ToArray();
            }
            catch { foreach (var reserved in created) reservedRaidSquads.Remove(reserved.Id); throw; }
        }
        try
        {
            var committed = commit();
            lock (gate)
            {
                foreach (var squad in created)
                {
                    foreach (var member in squad.Members) member.Actor.Session.AdvancePartyMembership();
                    parties.Set(squad.Id, squad);
                }
            }
            return (committed.Start, committed.Characters, notices);
        }
        finally { lock (gate) foreach (var squad in created) reservedRaidSquads.Remove(squad.Id); }
    }

    ushort AllocateId()
    {
        for (int i = 0; i < ushort.MaxValue; i++)
        {
            nextId = (ushort)((nextId + 1) % ushort.MaxValue);
            if (!parties.TryGetValue(nextId, out _) && !reservedRaidSquads.Contains(nextId)) return nextId;
        }
        return ushort.MaxValue;
    }

    public PartyResult SetInformation(GameSession session, byte operation, PartySettings settings, bool blocked = false)
    {
        // ACK12的21分支为本版已确认的拒绝，不借用其它版本的错误提示。
        if (blocked || Capture(session) is not { } member || operation > 1 || settings.Capacity is < 1 or > 4 ||
            settings.TitleCode == 0 && string.IsNullOrWhiteSpace(settings.Title))
            return Reject(21);
        return member.Actor.Execute(() =>
        {
            // 普雷实际队伍只由左右空间形成，不能由普通建队请求创建单人队或覆盖空间队伍设置。
            if (session.CapturePreyBoarding() is { Battle.PreyGuide: false }) return Reject(21);
            if (settings is { Kind: 5, KindArgument: 2 } && guideStore is not null)
                return SetEvildomWarGuideInformation(session, member, operation, settings);
            lock (gate)
            {
                if (!member.IsCurrent() || !session.CanChangeTownParty) return Reject(21);
                var party = Find(member);
                // 原生快捷改名请求不携带招募选项；省略时沿用已提交设置。
                settings = settings with { Option = settings.Option ?? party?.Settings.Option ?? PartySettings.Default.Option };
                if (party is null)
                {
                    if (operation != 0 || AllocateId() == ushort.MaxValue) return Reject(21);
                    session.AdvancePartyMembership();
                    party = new(nextId, [member], 0, ++revision) { Settings = settings };
                }
                else
                {
                    if (party.Members.Single(m => ReferenceEquals(m.Actor.Session, session)).Slot != party.Leader ||
                        party.Members.Length > settings.Capacity || party.Members.Any(m => !m.IsCurrent() || m.Actor.Session.Phase != SessionPhase.Town))
                        return Reject(21);
                    if (party.Settings == settings) return new(0, []);
                    party = party with { Settings = settings, Revision = ++revision };
                }
                parties.Set(party.Id, party);
                return new PartyResult(0, party.Members.Select(m => Updated(party, m)).ToArray());
            }
        });
    }

    public PartySnapshot? Current(GameSession session)
    {
        lock (gate) return parties.SnapshotValues().FirstOrDefault(p => p.Members.Any(m =>
            ReferenceEquals(m.Actor.Session, session) && m.IsCurrent()));
    }
    public bool IsCurrent(PartySnapshot party)
    {
        lock (gate) return parties.TryGetValue(party.Id, out var current) && ReferenceEquals(current, party) &&
            party.Members.All(m => m.IsCurrent());
    }

    static PartyMember? Capture(GameSession session)
    {
        if (!session.CanChangeTownParty || session.CaptureSocialActor() is not { } actor || session.PublicCharacter(actor.Character.Id) is not { } identity ||
            identity.Phase != SessionPhase.Town) return null;
        return new(actor, identity, 0);
    }
    PartySnapshot? Find(PartyMember member) => parties.SnapshotValues().FirstOrDefault(p => p.Members.Any(m =>
        ReferenceEquals(m.Actor.Session, member.Actor.Session) && m.Actor.Epoch == member.Actor.Epoch));
    public ushort PartyId(ushort character)
    {
        lock (gate) return parties.SnapshotValues().FirstOrDefault(p => p.Members.Any(m => m.Actor.Character.Id == character && m.IsCurrent()))?.Id ?? ushort.MaxValue;
    }
    public bool HasMultipleMembers(GameSession session)
    {
        lock (gate) return parties.SnapshotValues().Any(p => p.Members.Count(m => m.IsCurrent()) > 1 &&
            p.Members.Any(m => ReferenceEquals(m.Actor.Session, session) && m.IsCurrent()));
    }
    static PartyResult Reject(ushort code = 3) => new(code, []);
    static PartyResult Pair(PartyMember a, PartyMember b, Func<PartyResult> action)
    {
        try { return AccountOwners.Lease.ExecuteTogether(a.Actor.Owner, b.Actor.Owner, action); }
        catch (InvalidOperationException) when (!a.Actor.Owner.IsCurrent || !b.Actor.Owner.IsCurrent) { return Reject(); }
    }
    bool Blocked(PartyMember a, PartyMember b) => social.IsBlocked(a.Actor.Character.Id, b.Actor.Character.Id) ||
        social.IsBlocked(b.Actor.Character.Id, a.Actor.Character.Id);
    // 同一已开战的分队制攻坚队：两会话绑定同一个注册表，FindCurrent 返回同一个 RaidParty 引用。
    // 分队制门禁让超时空(2)/普雷(3) 始终为 false，它们的行为完全不变。
    static bool SameStartedSquadRaid(GameSession a, GameSession b) =>
        a.CurrentRaidParty is { Started: not null } raid && ReferenceEquals(raid, b.CurrentRaidParty) &&
        RaidTypes.SquadBased(raid);
    public PartyResult Invite(GameSession source, GameSession target, uint peer, bool blocked = false)
    {
        var a = Capture(source); var b = Capture(target);
        // 同一已开战分队制团本(安徒恩/卢克)内的成员允许重新组队：官方 594 回调本身就会为每个分队发
        // C2S12/C2S11（Docs\协议\副本.md:308 的 01DC9B30 过滤 + 01DC9C70/01DC9DEE 发送段），
        // 开战后一律拒绝等于把官方的自动组队链掐死（退队后回不来的根因）。
        // 其余情况（跨团、单方在团、超时空/普雷）保持原拒绝。
        bool sameRaid = SameStartedSquadRaid(source, target);
        if (blocked || a is null || b is null || !sameRaid && (source.StartedRaid is not null || target.StartedRaid is not null) ||
            a.Actor.Owner.Account == b.Actor.Owner.Account || a.Identity.Channel != b.Identity.Channel || Blocked(a, b))
            return Reject();
        if (inviteAntiEvil is null) throw new InvalidOperationException("组队邀请缺少抗魔计算器");
        // 显示邀请创建时的源角色资料；资源计算不占用双方owner或共享队伍锁。
        var character = a.Identity.Character;
        var display = new PartyInviteDisplay(source.FatigueForClient(character).Remaining,
            StaminaRecoveryService.Percent(character.Inventory, timer.GetUtcNow()), checked((ushort)inviteAntiEvil(character)));
        return Pair(a, b, () =>
        {
            if (!a.Identity.IsUnchanged() || !b.Identity.IsUnchanged()) return Reject();
            lock (gate)
            {
                var now = timer.GetUtcNow();
                foreach (var old in invitations.SnapshotValues().Where(i => !i.Current(now)).ToArray())
                {
                    old.Active = false;
                    invitations.Remove(InvitationKey(old.Source.Actor.Character.Id, old.Target.Actor.Character.Id));
                }
                if (!a.IsCurrent() || !b.IsCurrent() || !source.CanChangeTownParty || !target.CanChangeTownParty) return Reject();
                var pa = Find(a); var pb = Find(b);
                // 双方已在同一队伍：重发邀请只是幂等确认（客户端换图后队伍面板/成员对象可能已丢，
                // 但服务端队伍没变），不是容量问题，不能回 4「队伍人员已满」。
                if (pa is not null && pb is not null && ReferenceEquals(pa, pb)) return new(0, []);
                // 各自在别的队伍：目标确实有队伍，用 18「对方已有队伍」而不是误导性的队满。
                if (pa is not null && pb is not null) return Reject(18);
                if (pa is not null && pa.Members.Length >= pa.Settings.Capacity ||
                    pb is not null && pb.Members.Length >= pb.Settings.Capacity) return Reject(4);
                // 官方客户端 0x2D98A80 的邀请/申请例程没有「邀请者必须是队长」判定（队长门槛只在队伍面板
                // 按钮 0x37B8B8B→0x2D978A0→DSTR100001048），ACK10 码表也没有「不是队长」错误码。
                // 申请加入的语义是「申请发给谁，谁本人审核」：参考服 ref-teleport.txt 84.939 外人以
                // C2S10 13B mode0 申请目标 B，服务端 85.170 直接把 NOTI7 17B 发给 B（不看 B 是不是队长）；
                // B 92.255 回 C2S11 7B，92.339 起双方各收四连。因此目标是普通队员时不能回 19；
                // 这里只保留容量(4)、双方各有队(18)、阶段/过期(19)。fe6b62d 新增的「目标必须是队长」判定
                // 正是用户实测「对方无法加入队伍」的来源，删除。
                var key = InvitationKey(a.Actor.Character.Id, b.Actor.Character.Id);
                if (invitations.TryGetValue(key, out var existing))
                    // 幂等判定只比稳定身份（会话 + 选角代次）与本次 peer：邀请者在等待期间走门换区会改变
                    // 位置与 revision，旧实现用整份 SocialActor 值相等比较，于是同一次邀请被判成冲突并回 4，
                    // 用户看到的就是「邀请者换图一次后再邀请 → 队伍人员已满」，且邀请永远不会再到对方。
                    // 冲突不是「队满」，回 19（当前状态不允许）而不是 4。
                    return ReferenceEquals(existing.Source.Actor.Session, a.Actor.Session) &&
                        existing.Source.Actor.Epoch == a.Actor.Epoch && existing.Peer == peer
                        ? new PartyResult(0, []) : Reject(19);
                var invite = new Invitation(a, b, peer, now.AddSeconds(30));
                invitations.Add(key, invite);
                return new PartyResult(0, [new(PartyNoticeKind.Invite, b, a, PeerId: peer,
                    Guard: () => invite.Current(timer.GetUtcNow())) { InviteDisplay = display }]);
            }
        });
    }
    public PartyResult Respond(GameSession target, ushort sourceId, uint peer, bool accept, bool blocked = false)
    {
        if (blocked || !target.CanChangeTownParty) return Reject(19);
        Invitation? invite;
        lock (gate)
        {
            invitations.TryGetValue(InvitationKey(sourceId, target.Selected?.Id ?? 0), out invite);
            // 客户端可连续发送两次接受；已经同队的当前会话只确认完成，不重发名册。
            if (invite is null && accept && sourceId != target.Selected?.Id && parties.SnapshotValues().Any(p =>
                p.Members.Any(m => ReferenceEquals(m.Actor.Session, target) && m.IsCurrent()) &&
                p.Members.Any(m => m.Actor.Character.Id == sourceId && m.IsCurrent()))) return new(0, []);
        }
        // 邀请已过期/已被消费/来源不符/换角失效：官方 dstr 没有「邀请已过期」文案，ACK10/11 码表也没有
        // 对应码（3 仅表示来源角色真的离线，客户端显示「对方已退出游戏」）。这里用 ACK11 code19
        // 「对方无法加入队伍」(DSTR713)，只表达当前状态不能入队；绝不能再回 3。
        if (invite is null || invite.Source.Actor.Character.Id != sourceId ||
            !ReferenceEquals(invite.Target.Actor.Session, target) || !invite.Current(timer.GetUtcNow()) ||
            Blocked(invite.Source, invite.Target)) return Reject(19);
        var a = invite.Source; var b = invite.Target;
        return Pair(a, b, () =>
        {
            lock (gate)
            {
                // 复验时邀请已过期/被替换：同样回 19，不静默成功，也不回 3。
                if (!invite.Current(timer.GetUtcNow()) ||
                    !invitations.TryGetValue(InvitationKey(a.Actor.Character.Id, b.Actor.Character.Id), out var current) ||
                    !ReferenceEquals(current, invite)) return Reject(19);
                if (!a.Actor.Session.CanChangeTownParty || !b.Actor.Session.CanChangeTownParty ||
                    // 与 Invite 同一规则：同一已开战分队制团本内允许重新组队（普通分队只是团内的1-4人小队）。
                    // 邀请创建后团可能已开战/退团，所以在接受这一刻重新判定，不沿用邀请时的结论。
                    !SameStartedSquadRaid(a.Actor.Session, b.Actor.Session) &&
                        (a.Actor.Session.StartedRaid is not null || b.Actor.Session.StartedRaid is not null))
                    return Reject(19);
                invite.Active = false;
                invitations.Remove(InvitationKey(a.Actor.Character.Id, b.Actor.Character.Id));
                if (!accept) return new PartyResult(0, [new(PartyNoticeKind.Refused, a, b,
                    Guard: () => a.IsCurrent() && !invite.Active)]);
                // 邀请里保存的是邀请时刻的双方身份（频道/区域/坐标/阶段）。被邀请者在这期间换过城镇区域时，
                // 该快照已经过期：接受时按当前会话重新捕获，名册与成员 Actor 都用当前区域。
                // 任一方此刻不可捕获（选图/加载等过渡阶段）时保留原快照，不因刷新失败拒绝邀请。
                if (Capture(a.Actor.Session) is { } currentA) a = currentA;
                if (Capture(b.Actor.Session) is { } currentB) b = currentB;
                var pa = Find(a); var pb = Find(b);
                // 错误码只表达真实原因：4 仅表示队伍容量已满；双方各自已有队伍回 18「对方已有队伍」，
                // 阶段变化回 19「当前状态不允许」。官方 ACK10/11 码表无「邀请者不是队长」项。
                if (pa is not null && pb is not null) return Reject(18);
                var party = pa ?? pb;
                if (party is not null && party.Members.Any(m => m.Actor.Session.Phase != SessionPhase.Town)) return Reject(19);
                if (party is not null && party.Members.Length >= party.Settings.Capacity) return Reject(4);
                if (party is not null)
                {
                    // 邀请者可以是任意在队成员：接受后新成员并入邀请者当前队伍，不要求邀请者是队长。
                    var newcomer = pa is null ? a : b;
                    newcomer.Actor.Session.AdvancePartyMembership();
                    byte slot = Enumerable.Range(0, 4).Select(i => (byte)i).First(i => party.Members.All(m => m.Slot != i));
                    party = party with { Members = [..party.Members, newcomer with { Slot = slot }], Revision = ++revision };
                }
                else
                {
                    if (AllocateId() == ushort.MaxValue) return Reject();
                    a.Actor.Session.AdvancePartyMembership();
                    b.Actor.Session.AdvancePartyMembership();
                    party = new(nextId, [a, b with { Slot = 1 }], 0, ++revision);
                }
                parties.Set(party.Id, party);
                // 队员增补先给每一方安装全部成员的当前公开 Actor，随后 Updated 才发实时/端点/名册/主机。
                // 换图后双方客户端已把对方从本地角色表清掉（切区清场、好友离场都按角色号删对象），
                // 名册 09 只带角色号：缺这一批 02 时队员槽找不到对象，邀请者看不到队员、被邀请者 P2P 报网络冲突。
                // 顺序契约（客户端 0x023CDE19）：同一接收者的全部 02 必须先于 153→11→09→26 入队；
                // 11 命中查不到的 Actor 时整项静默丢弃、客户端不会重问，所以这里先 Joined 后 Updated。
                // Updated 对**每一个在队成员**各发一份四连，不是只发给新加入者：老队友的槽在场景重建后同样会丢对象。
                List<PartyNotice> joined = [];
                foreach (var recipient in party.Members)
                    foreach (var member in party.Members)
                        joined.Add(new PartyNotice(PartyNoticeKind.Joined, recipient, Peer: member, Party: party,
                            Guard: () => Latest(party, recipient)));
                joined.AddRange(party.Members.Select(m => Updated(party, m)));
                joined.Add(new PartyNotice(PartyNoticeKind.Accepted, a, b, PeerId: peer, Guard: () => Latest(party, a)));
                return new PartyResult(0, joined.ToArray());
            }
        });
    }
    public PartyResult TransferLeader(GameSession session, byte slot, bool blocked = false)
    {
        if (blocked || Capture(session) is not { } member) return Reject();
        PartySnapshot? expected;
        PartyMember? target;
        lock (gate)
        {
            expected = Find(member);
            target = expected?.Members.FirstOrDefault(m => m.Slot == slot);
        }
        if (expected is null || target is null || ReferenceEquals(target.Actor.Session, session)) return Reject();
        return Pair(member, target, () =>
        {
            lock (gate)
            {
                // 获取双方 owner 后重新核对快照，不能委任给已离队、换角或被接管的会话。
                if (!ReferenceEquals(Find(member), expected) || !member.IsCurrent() || !target.IsCurrent() ||
                    !session.CanChangeTownParty || !target.Actor.Session.CanChangeTownParty ||
                    expected.Members.Any(m => !m.IsCurrent() || m.Actor.Session.Phase != SessionPhase.Town) ||
                    expected.Members.Single(m => ReferenceEquals(m.Actor.Session, session)).Slot != expected.Leader)
                    return Reject();
                var party = expected with { Leader = slot, Revision = ++revision };
                parties.Set(party.Id, party);
                return new PartyResult(0, party.Members.Select(m => new PartyNotice(PartyNoticeKind.LeaderChanged, m,
                    Party: party, Guard: () => Latest(party, m))).ToArray());
            }
        });
    }
    // raidTeamLeave：攻坚队席位已按665/本请求确认的前提下，开战后仍允许退出普通分队。
    // 只在 Handler 的「城镇 + 已开战分队制团本 + 不在副本实例」通道传 true；其余调用方保持原拒绝。
    // 单人队解散与空队删除由 Remove 内部的既有分支完成（remaining.Length == 0 → parties.Remove）。
    public PartyResult Leave(GameSession session, byte? kickSlot = null, bool blocked = false, bool raidTeamLeave = false)
    {
        if (blocked || Capture(session) is not { } member) return Reject(19);
        return member.Actor.Execute(() =>
        {
            lock (gate)
            {
                if (!member.IsCurrent() || !session.CanChangeTownParty || !raidTeamLeave && session.StartedRaid is not null) return Reject(19);
                var party = Find(member);
                if (party is null) return Reject(19);
                var own = party.Members.Single(m => ReferenceEquals(m.Actor.Session, session));
                if (kickSlot is not null && (party.Leader != own.Slot || kickSlot == own.Slot)) return Reject(4);
                var removed = kickSlot is { } slot ? party.Members.FirstOrDefault(m => m.Slot == slot) : own;
                if (removed is null) return Reject(19);
                return new PartyResult(0, Remove(party, [removed], kickSlot is not null ? removed : null));
            }
        });
    }
    PartyNotice[] Remove(PartySnapshot party, PartyMember[] removed, PartyMember? kicked = null)
    {
        var remaining = party.Members.Except(removed).ToArray();
        bool boarding = party.PreyBattleId is not null && remaining.All(m =>
            m.Actor.Session.Phase == SessionPhase.Town && m.Actor.Session.PartyDungeon is null);
        // 待机空间只剩一人时双方都退出实际队伍；留场者的进侧顺序仍保存在原Session。
        if (boarding && remaining.Length == 1)
        {
            removed = [..removed, ..remaining];
            remaining = [];
        }
        var notices = removed.Select(m =>
        {
            long membership = m.Actor.Session.AdvancePartyMembership();
            return new PartyNotice(PartyNoticeKind.Removed, m, Party: party,
                Guard: () => m.Actor.IsCurrent() && m.Actor.Session.PartyMembershipVersion == membership && Absent(m))
            { RemovalReason = ReferenceEquals(m, kicked) ? PartyRemovalReason.Kicked : PartyRemovalReason.None };
        }).ToList();
        if (remaining.Length == 0) parties.Remove(party.Id);
        else
        {
            if (boarding) remaining = remaining.Select((member, slot) => member with { Slot = checked((byte)slot) }).ToArray();
            party = party with { Members = remaining, Leader = boarding ? (byte)0 :
                remaining.Any(m => m.Slot == party.Leader) ? party.Leader : remaining.Min(m => m.Slot),
                Revision = ++revision };
            parties.Set(party.Id, party);
            notices.AddRange(remaining.Select(m => Updated(party, m)));
        }
        // 队伍缩到单人时不再需要中转，连同留下者一并归还该队共用端口；队伍解散时removed已覆盖全员。
        // 两人以上仍保留共用端口，只有最后一名成员离开才真正释放，不等LRU回收。
        if (removed.Length != 0)
        {
            var released = remaining.Length <= 1
                ? removed.Concat(remaining).Select(member => member.Actor.Character.Id).ToArray()
                : removed.Select(member => member.Actor.Character.Id).ToArray();
            relayReleased?.Invoke(party.Id, released);
        }
        return notices.ToArray();
    }
    bool Latest(PartySnapshot party, PartyMember member, SessionPhase phase = SessionPhase.Town)
    {
        lock (gate) return member.IsCurrent() && member.Actor.Session.Phase == phase &&
            parties.TryGetValue(party.Id, out var current) && ReferenceEquals(current, party);
    }
    bool Absent(PartyMember member) { lock (gate) return Find(member) is null; }
    PartyNotice Updated(PartySnapshot party, PartyMember member)
    {
        var phase = member.Actor.Session.Phase;
        return new(PartyNoticeKind.Updated, member, Party: party, Guard: () => Latest(party, member, phase));
    }
    public PartyNotice[] EndpointChanged(GameSession session)
    {
        lock (gate)
        {
            var party = parties.SnapshotValues().FirstOrDefault(p => p.Members.Any(m => ReferenceEquals(m.Actor.Session, session) && m.IsCurrent()));
            return party is null ? [] : party.Members.Select(m => new PartyNotice(PartyNoticeKind.Endpoints, m, Party: party,
                Guard: () => Latest(party, m))).ToArray();
        }
    }
    // rebind只用于「副本返城到站」这一次重建：ref9 1190.389 该处补 0B/1A 重接P2P；
    // 普通换区（ref9 1113.7/1185.9 进入59/3的常规场景初始化）没有 0B/1A，不能共用。
    // sceneActors 由调用方按实际清场模式给出：只有客户端真的丢了队友对象（Forget/到站重建）才补 02。
    public PartyNotice[] SceneChanged(GameSession session, bool rebind = false, bool sceneActors = false)
    {
        lock (gate)
        {
            var party = parties.SnapshotValues().FirstOrDefault(p => p.Members.Any(m => ReferenceEquals(m.Actor.Session, session) && m.IsCurrent()));
            var member = party?.Members.Single(m => ReferenceEquals(m.Actor.Session, session));
            return party is null || member is null ? [] : [new(PartyNoticeKind.SceneChanged, member, Party: party,
                Guard: () => Latest(party, member)) { SceneRebind = rebind, SceneActors = sceneActors }];
        }
    }
    public PartyNotice[] FrameChanged(GameSession session, PublicCharacterSnapshot identity)
    {
        lock (gate)
        {
            var party = parties.SnapshotValues().FirstOrDefault(p => p.Members.Any(m =>
                ReferenceEquals(m.Actor.Session, session) && m.IsCurrent()));
            if (party is null || !identity.IsUnchanged()) return [];
            var source = party.Members.Single(m => ReferenceEquals(m.Actor.Session, session)) with { Identity = identity };
            return party.Members.Select(member =>
            {
                var phase = member.Actor.Session.Phase;
                return new PartyNotice(PartyNoticeKind.FrameChanged, member, Peer: source, Party: party,
                    Guard: () => identity.IsCurrent() && session.Phase == identity.Phase && Latest(party, member, phase));
            }).ToArray();
        }
    }
    public void Detach(GameSession session, long? retainedEpoch = null) => Publish(DetachNotices(session, retainedEpoch));

    // 生命周期用例在原owner内提交多个聚合，通知必须等owner释放后发布。
    internal PartyNotice[] DetachNotices(GameSession session, long? retainedEpoch = null)
    {
        List<PartyNotice> notices = [];
        lock (gate)
        {
            foreach (var invite in invitations.SnapshotValues().Where(i => ReferenceEquals(i.Source.Actor.Session, session) ||
                ReferenceEquals(i.Target.Actor.Session, session)).ToArray())
            {
                invite.Active = false;
                invitations.Remove(InvitationKey(invite.Source.Actor.Character.Id, invite.Target.Actor.Character.Id));
            }
            foreach (var party in parties.SnapshotValues().ToArray())
            {
                var removed = party.Members.Where(m => ReferenceEquals(m.Actor.Session, session) && m.Actor.Epoch != retainedEpoch).ToArray();
                if (removed.Length != 0) notices.AddRange(Remove(party, removed));
            }
        }
        return notices.ToArray();
    }
    public void Publish(IEnumerable<PartyNotice> notices, bool presenceChanged = true)
    {
        var batch = notices as IReadOnlyList<PartyNotice> ?? notices.ToArray();
        if (batch.Count == 0) return;
        // 同一接收者的一批通知共用一份顺序表；PartyProjection 入队时追加 opcode。
        Dictionary<GameSession, (List<ushort> Order, ushort Party)>? traces = deliveryLog is null ? null : [];
        foreach (var notice in batch)
        {
            var recipient = notice.Recipient.Actor;
            if (!recipient.IsCurrent()) continue;
            List<ushort>? order = null;
            if (traces is not null)
            {
                if (!traces.TryGetValue(recipient.Session, out var trace))
                    traces[recipient.Session] = trace = ([], notice.Party?.Id ?? ushort.MaxValue);
                order = trace.Order;
            }
            recipient.Session.PartyNoticeArrived?.Invoke(order is null ? notice : notice with { Delivery = order });
        }
        if (presenceChanged) PresenceChanged();
        if (traces is null) return;
        lock (deliveryGate)
            foreach (var (session, trace) in traces)
            {
                if (trace.Order.Count == 0) continue;
                // 线上核对用：接收者 + 本批实际入队的 opcode 顺序（十六进制，与抓包/发送日志一致）。
                deliveryLog!("party_delivery_order", new
                {
                    Character = session.Selected?.Id,
                    Party = trace.Party == ushort.MaxValue ? (ushort?)null : trace.Party,
                    Order = string.Join(",", trace.Order.Select(opcode => opcode.ToString("X2")))
                });
            }
    }
}
