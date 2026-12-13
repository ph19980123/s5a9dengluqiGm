using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.Game.Town;
using DfoServer.GameWorld.Channels;

namespace DfoServer.Game.Raids;

// 只引用原会话和登记身份，不保存第二份在线角色或资产快照。
internal sealed record RaidActor(GameSession Session, AccountOwners.Lease Owner, long Epoch,
    ushort Character, string Name, ChannelIdentity Channel)
{
    public bool IsCurrent => Owner.IsCurrent && Session.SelectionEpoch == Epoch && Session.Selected?.Id == Character;
    public bool CanManage => IsCurrent && Session.CanChangeTownParty &&
        RaidAdmissionPlan.Rejection(Session.ChannelEntry, Session.Selected!) is null;
    // 申请/邀请/晚加入的资格判据：不要求 Phase==Town（队长在候战区、副本、加载都能被申请），
    // 仍要求角色在线、有选中角色、频道与团本准入门禁有效。
    public bool CanBeRaidPeer => IsCurrent && Session.Ready && Session.Selected is not null &&
        Session.ChannelEntry is not null && RaidAdmissionPlan.Rejection(Session.ChannelEntry, Session.Selected) is null;
}
internal sealed record RaidMember(RaidActor Actor, byte Slot, byte Squad = 0, bool Inactive = false)
{
    internal RaidTownLifetime TownPublication { get; init; } = new();
    // 普雷原生编队使用分队*10+座次；Slot仍是攻坚成员加入顺序。
    public byte PreyPosition { get; init; }
}
internal sealed record RaidParty(uint Key, byte Type, string Title, byte[] TitleBytes, ChannelIdentity Channel,
    ushort Leader, ImmutableArray<RaidMember> Members, int Capacity, long Revision)
{
    // 生命周期引用随record with保留；Key回绕、改名及编队不改变实例身份。
    internal RaidTownLifetime TownIdentity { get; } = new();
    public string LeaderName => Members.Single(m => m.Actor.Character == Leader).Actor.Name;
    public RaidStarted? Started { get; init; }
    public int StartMinimum { get; init; } = 1;
    public bool Guide { get; init; }
    public byte RecruitRoles { get; init; } = 7;
}
// 归原团/成员所有的单向发布资格；发送线程只读，不取得团目录或账号锁。
internal sealed class RaidTownLifetime
{
    int active = 1;
    internal bool IsCurrent => Volatile.Read(ref active) != 0;
    internal void Invalidate() => Interlocked.Exchange(ref active, 0);
}
internal readonly record struct RaidTownScene(RaidTownLifetime? Raid = null, RaidStarted? Started = null,
    AccountOwners.Lease? IsolatedOwner = null, long Epoch = 0)
{
    public bool Equals(RaidTownScene other) => ReferenceEquals(Raid, other.Raid) &&
        ReferenceEquals(Started, other.Started) && ReferenceEquals(IsolatedOwner, other.IsolatedOwner) && Epoch == other.Epoch;
    public override int GetHashCode() => HashCode.Combine(Raid,
        Started is null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Started), IsolatedOwner, Epoch);
}
internal sealed record RaidTownScope(RaidTownScene Scene, RaidActor? Actor = null, RaidTownLifetime? Member = null)
{
    internal static RaidTownScope Public { get; } = new(default(RaidTownScene));
    internal bool IsCurrent => Scene.Raid?.IsCurrent != false && Member?.IsCurrent != false && Actor?.IsCurrent != false;
}
internal sealed record RaidChange(RaidParty Before, RaidParty? After, RaidActor? Removed = null, bool Kicked = false)
{
    internal TownTravelReceipt? TownReturn { get; init; }
    internal ushort? StateMember { get; init; }
}
internal sealed record RaidWaiting(RaidActor Actor, byte Type);
internal sealed record RaidInvitation(RaidActor Source, RaidActor Target, uint Raid, uint Peer, DateTimeOffset Expires);
// 申请/邀请失败原因。错误码语义由客户端 ACK10/ACK11 决定（2026-11-27 反汇编）：
//   3  = 目标角色真的不在线/不存在（dstr 698「对方已退出游戏」）；
//   4  = 队伍已满（dstr 699「队伍人员已满」）；
//   18 = 已在别的攻坚队（dstr 701「对方已有队伍」）；
//   19 = 其它策略拒绝（dstr 704「对方无法加入队伍」），包括已开团/阶段不允许/资格不足/跨频道。
// 3 只能表示"人不在"，不能再拿来当"已开团/在副本/队满"的通用失败码。
internal enum RaidPeerReject : byte { None = 0, TargetMissing = 3, Full = 4, AlreadyInRaid = 18, Unavailable = 19 }
// Promoted：本次同意让一个未公布的静默占位团第一次成立，调用方要补建团帧。
// Abandoned：被邀请方自己那个单人团已在同一把锁内撤掉，调用方要发布并把客户端真正退掉。
// Aborted：同一次失败/拒绝撤掉的其它邀请，调用方负责通知被邀请方。
// Error：失败原因（0 表示无失败或调用方按既有默认处理）。
internal sealed record RaidJoinResult(bool Accepted, RaidInvitation? Invitation = null, RaidChange? Change = null,
    bool Promoted = false, RaidChange? Abandoned = null, RaidInvitation[]? Aborted = null, ushort Error = 0)
{
    // 晚加入成功时的实际入团者（申请→团长同意时是申请人，邀请→对方同意时是被邀请方）。
    public RaidActor? Entrant { get; init; }
}
internal sealed record RaidDirectoryChange(RaidParty? Party = null, RaidWaiting? Waiting = null, bool Removed = false);
internal sealed record RaidRemovalNotices(ImmutableArray<RaidWaiting> Waiting, ImmutableArray<RaidChange> Changes);

// 进程内招募聚合；锁内不访问数据库、不取得账号锁、不等待网络。业务先持原owner，双人操作按既有锁序。
internal sealed partial class RaidRegistry
{
    readonly object gate = new();
    readonly Dictionary<uint, RaidParty> parties = [];
    readonly Dictionary<ushort, RaidWaiting> waiting = [];
    readonly Dictionary<(ushort Source, ushort Target), RaidInvitation> invitations = [];
    readonly Dictionary<ChannelIdentity, ushort> next = [];
    // 招募窗口订阅只保留原会话身份，随选角失效清理；不是在线角色或资产目录。
    readonly Dictionary<GameSession, RaidActor> observers = [];
    // 双方都没团时点「邀请攻坚队」：团先在注册表里静默建好，等对方同意才对外公布（官服行为）。
    readonly HashSet<uint> pendingImplicit = [];
    readonly TimeProvider timer;
    AntonRaidRejoin? rejoin;
    long revision;

    public RaidRegistry() { timer = TimeProvider.System; }

    // 团解散/团长退出时把该团还没回应的邀请一并撤回，否则被邀请方点「同意」只会看到
    // 客户端弹「对方已退出游戏」（目标团记录已经不存在）。
    // 邀请方在挂起邀请后又自己建了团：把待回应邀请改挂到新团上（官服里邀请继续有效），
    // 否则被邀请方点「同意」时老占位团已经没了，客户端只会弹「对方已退出游戏」。
    public void RemapInvitations(RaidInvitation[] revoked, uint key)
    {
        lock (gate) foreach (var invitation in revoked) invitations[(invitation.Source.Character, invitation.Target.Character)] = invitation with { Raid = key };
    }

    public RaidInvitation[] RevokeInvitations(uint key)
    {
        lock (gate)
        {
            var revoked = invitations.Where(pair => pair.Value.Raid == key).Select(pair => pair.Value).ToArray();
            foreach (var invitation in revoked) invitations.Remove((invitation.Source.Character, invitation.Target.Character));
            return revoked;
        }
    }

    // 未对外公布（客户端还不知道）的团：邀请方点「邀请」时静默建，对方同意才公布。
    // 建团与首发邀请必须原子完成：分两步时"已建好但还没挂邀请"的占位团会被目录/清理路径回收。
    // 返回值里的 Raid 就是新建占位团的 key；调用方只有拿到非 null 才算占位成功。
    public RaidInvitation? ReserveInvite(RaidActor source, RaidActor target, uint peer, byte type, string title,
        byte[] titleBytes, int capacity, int startMinimum, byte recruitRoles)
    {
        // 同频道是当前已证的 peer 邀请合同（参考服 ref2/ref5/ref7 双方都在同一 type50 频道）。
        if (source.Owner.Account == target.Owner.Account || source.Channel != target.Channel) return null;
        return Pair<RaidInvitation>(source, target, () =>
        {
            lock (gate)
            {
                PruneImplicitLocked();
                if (!source.CanManage || !target.CanManage || capacity is < 1 or > 255 || recruitRoles is < 1 or > 7 ||
                    FindCore(source) is not null || FindCore(target) is not null ||
                    source.Session.ChannelEntry is not { } channel || RaidTypes.FromChannelType(channel.Type) != type) return null;
                uint reserved = Allocate(source.Channel);
                var party = new RaidParty(reserved, type, title, titleBytes, source.Channel, source.Character,
                    [new(source, 0)], capacity, ++revision) { StartMinimum = startMinimum, RecruitRoles = recruitRoles };
                parties.Add(reserved, party);
                pendingImplicit.Add(reserved);
                waiting.Remove(source.Character);
                var invitation = new RaidInvitation(source, target, reserved, peer, Now.AddSeconds(30));
                invitations[(source.Character, target.Character)] = invitation;
                return invitation;
            }
        });
    }

    public bool TakePendingImplicit(uint key) { lock (gate) return pendingImplicit.Remove(key); }

    // 静默占位团只靠"还有一条活着的邀请"存在。邀请过期、被撤或目标失效后它必须一起消失，
    // 否则它会以一个客户端从未见过的"已有团"挡住所有者之后的真实建团/入团。
    // 调用方必须已持有 gate；这里只回收进程内记录，不发布任何帧。
    void PruneImplicitLocked()
    {
        foreach (var key in pendingImplicit.ToArray())
        {
            bool live = parties.TryGetValue(key, out var party) && party.Members.Length == 1 &&
                invitations.Values.Any(invitation => invitation.Raid == key && invitation.Expires > Now &&
                    invitation.Source.IsCurrent && invitation.Target.IsCurrent);
            if (live) continue;
            pendingImplicit.Remove(key);
            foreach (var pair in invitations.Where(pair => pair.Value.Raid == key).ToArray()) invitations.Remove(pair.Key);
            // 已进人的团是真实团，不能因为丢了 pending 标记就删除；只有单人占位才回收。
            if (party is not { Members.Length: 1 }) continue;
            party.TownIdentity.Invalidate();
            parties.Remove(key);
        }
    }

    // 撤销一个未公布的占位团（连同它的全部邀请）。只有单人团会被删除，已进人的真实团保留。
    RaidInvitation[] AbortImplicitLocked(uint raid)
    {
        if (!pendingImplicit.Remove(raid)) return [];
        var revoked = invitations.Where(pair => pair.Value.Raid == raid).Select(pair => pair.Value).ToArray();
        foreach (var invitation in revoked) invitations.Remove((invitation.Source.Character, invitation.Target.Character));
        if (parties.TryGetValue(raid, out var party) && party.Members.Length == 1)
        {
            party.TownIdentity.Invalidate();
            parties.Remove(raid);
        }
        return revoked;
    }

    // 还有别的活邀请时，拒绝/失败一条不能把整个占位团撤掉；最后一条走了才回收。
    RaidInvitation[] AbortImplicitIfUnusedLocked(uint raid) =>
        invitations.Values.Any(row => row.Raid == raid && row.Expires > Now) ? [] : AbortImplicitLocked(raid);

    // 进入任何"我有没有团/我能不能建团"的判断前先清掉自己名下的过期占位团。
    public void PruneImplicit() { lock (gate) PruneImplicitLocked(); }
    public RaidRegistry(TimeProvider? clock) { timer = clock ?? TimeProvider.System; }
    DateTimeOffset Now => timer.GetUtcNow();

    internal RaidPreparationResult CommitPreparation(RaidPreparationPlan plan, PartyService ordinary,
        RaidPartyBatch batch, CancellationToken cancellation)
    {
        lock (gate)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!ReferenceEquals(batch.Raid, plan) || !plan.IsCurrent(this))
                return RaidPreparationResult.Reject("raid-preparation-stale");
        }
        // 全团current owner阻止成员、编队、委任、离队、开战与当前会话失效；旧generation收尾只匹配旧Session/epoch。
        // 复验至安装没有await、SQL或外部回调。不持目录gate等待Party gate，兼容普通队伍中的StartedRaid查询。
        return ordinary.CommitRaidPreparation(batch, cancellation);
    }

    internal void BindRejoin(AntonRaidRejoin service) => rejoin = service;

    // 在移除成员前调用。只读取原 Battle 视图和名册，不取得其它账号锁。
    internal AntonRaidDisconnectFact? CaptureAntonDisconnect(RaidActor actor, AntonRaidBattle battle, Guid? run, bool wasLoading)
    {
        if (rejoin is not { Enabled: true } || battle.Kind != RaidKind.Anton) return null;
        var view = battle.View;
        if (view.Instance != battle.Instance || view.State is not (AntonRaidBattleState.Fighting or AntonRaidBattleState.Reward) ||
            view.ClockFaulted || view.PhaseExpired) return null;
        lock (gate)
        {
            var party = FindCore(actor);
            if (party is not { Type: 0, Started: { } started } || started.InstanceId != battle.Instance) return null;
            var member = party.Members.FirstOrDefault(m => Same(m.Actor, actor));
            return member is null ? null : new AntonRaidDisconnectFact(actor.Owner.Account, actor.Character, actor.Epoch, actor.Owner,
                party.Key, battle.Instance, actor.Channel, member.Slot, member.Squad, run, wasLoading);
        }
    }

    internal bool CommitAntonDisconnect(AntonRaidDisconnectFact fact)
    {
        if (rejoin is not { Enabled: true }) return false;
        lock (gate)
        {
            if (!parties.TryGetValue(fact.Key, out var party) || party.Type != 0 || party.Channel != fact.Channel ||
                party.Started?.InstanceId != fact.Instance ||
                party.Members.Any(m => m.Actor.Character == fact.Character && m.Actor.Epoch == fact.Epoch)) return false;
        }
        return rejoin.Record(fact);
    }

    internal bool AntonBattleAlive(AntonRaidDisconnectFact fact)
    {
        RaidMember[] members;
        lock (gate)
        {
            if (!parties.TryGetValue(fact.Key, out var party) || party.Type != 0 || party.Channel != fact.Channel ||
                party.Started?.InstanceId != fact.Instance) return false;
            members = party.Members.ToArray();
        }
        foreach (var member in members)
        {
            AntonRaidBattle? battle;
            try { battle = member.Actor.Session.CurrentRaidBattle(member.Actor); }
            catch (InvalidOperationException) { continue; }
            if (battle is not { Kind: RaidKind.Anton } || battle.Instance != fact.Instance) continue;
            var view = battle.View;
            return view.Instance == fact.Instance && view.State is AntonRaidBattleState.Fighting or AntonRaidBattleState.Reward &&
                !view.ClockFaulted && !view.PhaseExpired;
        }
        return false;
    }

    internal bool AntonMemberCurrent(AntonRaidDisconnectFact fact)
    {
        lock (gate) return parties.TryGetValue(fact.Key, out var party) &&
            party.Members.Any(m => m.Actor.Character == fact.Character && m.Actor.IsCurrent);
    }

    void PruneEmptyLukeLocked()
    {
        foreach (var row in parties.Where(row => (row.Value.Type is 1 or 2 || row.Value is { Type: 3, Guide: false }) && row.Value.Members.IsEmpty &&
            rejoin?.HasLukeParty(row.Key) != true).ToArray())
        {
            row.Value.TownIdentity.Invalidate();
            parties.Remove(row.Key);
        }
    }
    public int Count { get { lock (gate) { PruneEmptyLukeLocked(); PruneImplicitLocked(); return parties.Count; } } }
    public RaidParty? Find(RaidActor actor) { lock (gate) return FindCore(actor); }
    // 对外查询（891 右键菜单判断"他有没有团"）不能看到未公布的静默占位团：
    // 它连所有者自己的客户端都还没建过，被外人看到就会引来一条指向隐形团的申请。
    public RaidParty? FindVisible(RaidActor actor)
    {
        lock (gate)
        {
            PruneImplicitLocked();
            var party = FindCore(actor);
            return party is not null && !pendingImplicit.Contains(party.Key) ? party : null;
        }
    }
    // 副本/结算阶段会话不一定还持有当前团绑定（CurrentRaidParty依赖raidRegistry与FindCurrent的epoch/IsCurrent），
    // 这里按会话或(owner租约,角色)只读反查仍在团内的成员，再取同Squad；不建团、不改团状态。
    public RaidParty? FindPartyBySession(GameSession session)
    {
        lock (gate)
        {
            foreach (var candidate in parties.Values)
            {
                if (pendingImplicit.Contains(candidate.Key)) continue;
                if (candidate.Members.Any(m => MatchesSession(m, session))) return candidate;
            }
            return null;
        }
    }

    public RaidMember[] FindSquadBySession(GameSession session)
    {
        var party = FindPartyBySession(session);
        if (party is null) return [];
        var self = party.Members.FirstOrDefault(member => MatchesSession(member, session));
        return self is null ? [] : party.Members.Where(member => member.Squad == self.Squad).ToArray();
    }

    static bool MatchesSession(RaidMember member, GameSession session) =>
        ReferenceEquals(member.Actor.Session, session) ||
        ReferenceEquals(member.Actor.Owner, session.Owner) && member.Actor.Character == session.Selected?.Id;

    public RaidParty? FindCurrent(GameSession session, long epoch)
    {
        // 未公布的静默占位团不能当成会话的"当前团"：客户端还没有它，同屏隔离/开战判定也不应受它影响。
        lock (gate) return parties.Values.FirstOrDefault(p => !pendingImplicit.Contains(p.Key) &&
            p.Members.Any(m => ReferenceEquals(m.Actor.Session, session) && m.Actor.Epoch == epoch && m.Actor.IsCurrent));
    }

    // 调用方已按固定全团账号顺序取锁；聚合gate内只复验与提交，不等待网络。
    internal RaidStartResult CommitStart(RaidActor actor, RaidParty expected, System.Collections.Immutable.ImmutableArray<RaidStartReservation> reservations, GameWorld.Raids.RaidCost cost,
        Func<(RaidStarted Start, System.Collections.Immutable.ImmutableArray<Characters.Character> Characters, Game.Party.PartyNotice[] Notices)?> commit)
    {
        lock (gate)
        {
            var current = FindCore(actor);
            if (current?.Started is not null) return new(0, "already-started", Replay: true);
            if (!ReferenceEquals(current, expected) || expected.Leader != actor.Character ||
                reservations.Any(r => !r.Actor.Session.MatchesRaidStart(r))) return new(19, "raid-members-changed");
        }
        // 全团owner阻止本团变更；数据库等待不占用其它攻坚队共用的目录gate。
        if (commit() is not { } result) return new(19, "member-party-conflict");
        lock (gate)
        {
            var started = expected with { Started = result.Start, Revision = ++revision };
            if (expected is { Type: 2, Guide: false })
            {
                foreach (var member in expected.Members) member.TownPublication.Invalidate();
                started = started with { Members = expected.Members.Select(member =>
                    member with { TownPublication = new() }).ToImmutableArray() };
            }
            parties[expected.Key] = started;
            foreach (var key in invitations.Where(i => i.Value.Raid == expected.Key).Select(i => i.Key).ToArray()) invitations.Remove(key);
            RemoveCrossRaidLocked(expected.Key);
            return new(0, "started", new(started, reservations, result.Characters, result.Notices, cost));
        }
    }
    // 未公布的静默占位团不能被任何人按 key 查到或搜到：它只有所有者自己的邀请流程知道。
    public RaidParty? Find(uint key, ChannelIdentity channel)
    { lock (gate) { PruneEmptyLukeLocked(); PruneImplicitLocked(); return parties.TryGetValue(key, out var party) && party.Channel == channel && !pendingImplicit.Contains(key) ? party : null; } }
    public RaidParty[] List(ChannelIdentity channel, byte type)
    { lock (gate) { PruneEmptyLukeLocked(); PruneImplicitLocked(); return parties.Values.Where(p => p.Channel == channel && p.Type == type && p.Started is null && !pendingImplicit.Contains(p.Key)).OrderBy(p => p.Key).ToArray(); } }
    public bool IsCurrent(RaidParty party)
    { lock (gate) return parties.TryGetValue(party.Key, out var current) && ReferenceEquals(current, party); }
    public void Observe(RaidActor actor) { lock (gate) if (actor.IsCurrent) observers[actor.Session] = actor; }
    public bool CanPublishDirectory(RaidActor recipient, RaidDirectoryChange change)
    {
        lock (gate)
        {
            if (!recipient.IsCurrent || !observers.TryGetValue(recipient.Session, out var current) || !Same(current, recipient)) return false;
            if (change.Party is { } party)
                return change.Removed ? !parties.ContainsKey(party.Key) : parties.TryGetValue(party.Key, out var p) && ReferenceEquals(p, party);
            if (change.Waiting is { } row)
                return change.Removed ? !waiting.ContainsKey(row.Actor.Character) :
                    waiting.TryGetValue(row.Actor.Character, out var w) && ReferenceEquals(w, row);
            return false;
        }
    }
    public RaidWaiting[] Waiting(ChannelIdentity channel, byte type)
    { lock (gate) return waiting.Values.Where(w => w.Actor.IsCurrent && w.Actor.Channel == channel && w.Type == type).OrderBy(w => w.Actor.Character).ToArray(); }
    // 创建前捕获将被移除的候战项；它可能属于接管前尚未完成收尾的旧会话。
    public RaidWaiting? Waiting(RaidActor actor)
    { lock (gate) return actor.IsCurrent ? waiting.GetValueOrDefault(actor.Character) : null; }
    public bool IsWaitingSnapshot(ChannelIdentity channel, byte type, RaidWaiting[] rows)
    {
        lock (gate)
        {
            var current = waiting.Values.Where(w => w.Actor.IsCurrent && w.Actor.Channel == channel && w.Type == type).ToArray();
            return current.Length == rows.Length && rows.All(row => current.Contains(row));
        }
    }
    public bool IsListSnapshot(ChannelIdentity channel, byte type, RaidParty[] rows)
    {
        lock (gate)
        {
            PruneImplicitLocked();
            return parties.Values.Count(p => p.Channel == channel && p.Type == type && p.Started is null && !pendingImplicit.Contains(p.Key)) == rows.Length &&
                rows.All(row => parties.TryGetValue(row.Key, out var current) && ReferenceEquals(current, row));
        }
    }
    RaidParty? FindCore(RaidActor actor) => parties.Values.FirstOrDefault(p => p.Members.Any(m => Same(m.Actor, actor)));
    static bool Same(RaidActor a, RaidActor b) => ReferenceEquals(a.Session, b.Session) && a.Epoch == b.Epoch &&
        ReferenceEquals(a.Owner, b.Owner) && a.Character == b.Character;

    public RaidParty? Create(RaidActor actor, byte type, string title, byte[] titleBytes, int capacity, int startMinimum = 1, bool guide = false,
        byte recruitRoles = 7) => actor.Owner.Execute(() =>
    {
        lock (gate)
        {
            // 没有活邀请的旧占位团先回收，不能让它以"已有团"挡住本次真实建团。
            PruneImplicitLocked();
            if (!actor.CanManage || recruitRoles is < 1 or > 7 || capacity is < 1 or > 255 || guide && (type is not (2 or 3) || capacity != 1 || startMinimum != 1) || FindCore(actor) is not null ||
                parties.Values.Any(p => p.Members.Any(m => m.Actor.Character == actor.Character && m.Actor.IsCurrent))) return null;
            uint key = Allocate(actor.Channel);
            // 团长建团时也不预分队：红/黄/绿 × 1-4 座全部由团长在攻坚队窗口里手动分配。
            // 原来普雷默认把团长塞进红队 1-1（Squad=1/PreyPosition=11），和客户端原生表现不一致。
            var party = new RaidParty(key, type, title, titleBytes, actor.Channel, actor.Character,
                [new(actor, 0, guide ? (byte)1 : (byte)0)], capacity, ++revision)
                { StartMinimum = startMinimum, Guide = guide, RecruitRoles = recruitRoles };
            parties.Add(key, party);
            waiting.Remove(actor.Character);
            return party;
        }
    });

    // 返回值对应ACK667已证的两种拒绝；其它非法身份由调用方保持未处理。
    public ushort? AddWaiting(RaidActor actor, byte type) => actor.Owner.Execute<ushort?>(() =>
    {
        lock (gate)
        {
            PruneImplicitLocked();
            if (!actor.CanManage) return 0x13;
            if (FindCore(actor) is not null) return 0x13;
            if (waiting.TryGetValue(actor.Character, out var current) && Same(current.Actor, actor)) return 0x12;
            waiting[actor.Character] = new(actor, type);
            return null;
        }
    });

    public RaidChange? Rename(RaidActor actor, byte type, string title, byte[] titleBytes, byte? recruitRoles = null) => actor.Owner.Execute(() =>
    {
        lock (gate)
        {
            var old = FindCore(actor);
            if (!actor.CanManage || recruitRoles is < 1 or > 7 || old is null || old.Started is not null || old.Leader != actor.Character || old.Type != type) return null;
            var updated = old with { Title = title, TitleBytes = titleBytes, RecruitRoles = recruitRoles ?? old.RecruitRoles, Revision = ++revision };
            parties[old.Key] = updated;
            return new RaidChange(old, updated);
        }
    });

    // 退出普通分队后把本人攻坚队 Squad 归零（席位保留、名册不动）。
    // 只有已开战的分队制团本(安徒恩/卢克)适用：开战前清零会直接破坏 RaidPreparationPlan.Capture 与
    // AntonRaidStart 的「必须已分队」门禁；超时空/普雷没有分队=普通队伍的概念，由调用方在更外层拒绝。
    public RaidChange? DetachSquad(RaidActor actor) => actor.Owner.Execute(() =>
    {
        lock (gate)
        {
            var old = FindCore(actor);
            if (old is null || !RaidTypes.SquadBased(old)) return null;
            int index = -1;
            for (int at = 0; at < old.Members.Length; at++)
                if (Same(old.Members[at].Actor, actor)) { index = at; break; }
            if (index < 0) return null;
            // 幂等：同版本返回，调用方据此跳过发布，不推进 revision。
            if (old.Members[index].Squad == 0) return new(old, old);
            return CommitDetachSquad(old, index);
        }
    });

    // 团长踢人后清被踢者的 Squad：与本人退队同语义，但由团长触发、目标是别人。
    // 不取目标 owner（目标可能已被移出名册/正在切换），只在本团 gate 内按角色号定位。
    public RaidChange? DetachSquad(RaidActor leader, ushort target) => leader.Owner.Execute(() =>
    {
        lock (gate)
        {
            var old = FindCore(leader);
            if (old is null || !RaidTypes.SquadBased(old) || old.Leader != leader.Character) return null;
            int index = -1;
            for (int at = 0; at < old.Members.Length; at++)
                if (old.Members[at].Actor.Character == target) { index = at; break; }
            if (index < 0) return null;
            if (old.Members[index].Squad == 0) return new(old, old);
            return CommitDetachSquad(old, index);
        }
    });

    RaidChange CommitDetachSquad(RaidParty old, int index)
    {
        var updated = old with
        {
            Members = old.Members.SetItem(index, old.Members[index] with { Squad = 0 }),
            Revision = ++revision
        };
        parties[old.Key] = updated;
        return new(old, updated);
    }

    // 普通队伍成立(≥2人)后按官方规则自动分配分队（单人队不占号，见 OnPartyFormed 的调用条件）：
    //   1) 锚点在「并入本队新成员后」仍 ≤4 的分队 → 全队并入该分队
    //      （「邀请者在1队/4队 → 加入1队/4队」；被接受方的队伍分队优先，方向一致）
    //   2) 否则取当前一个成员都没有的最小分队（「团里没有任何分队→1队」「已有1队→2队」）
    //   3) 再否则取并入后仍 ≤4 的最小分队
    //   4) 都失败 → 保持 Squad=0 并返回 null（调用方写日志；进图会被 Squad>0 门禁拒，属明确边界）
    // 只对已开战的分队制团本生效；开战前分队由团长手动 Assign。characters 语义是「刚刚成立的普通队伍成员」。
    public RaidChange? AssignPartySquad(RaidActor actor, ushort anchor, IReadOnlyList<ushort> characters) => actor.Owner.Execute<RaidChange?>(() =>
    {
        lock (gate)
        {
            var old = FindCore(actor);
            if (old is null || !RaidTypes.SquadBased(old) || characters.Count < 2 || !characters.Contains(anchor)) return null;
            int max = RaidTypes.SquadCount(old.Capacity);
            int Count(byte squad) => old.Members.Count(member => member.Squad == squad);
            bool Present(ushort character, byte squad) =>
                old.Members.Any(member => member.Actor.Character == character && member.Squad == squad);
            int Joiners(byte squad) => characters.Count(character => !Present(character, squad));
            byte target = 0;
            byte preferred = old.Members.FirstOrDefault(member => member.Actor.Character == anchor)?.Squad ?? 0;
            if (preferred is >= 1 && Count(preferred) + Joiners(preferred) <= 4) target = preferred;
            if (target == 0)
                for (int squad = 1; squad <= max && target == 0; squad++)
                    if (Count((byte)squad) == 0) target = (byte)squad;
            if (target == 0)
                for (int squad = 1; squad <= max && target == 0; squad++)
                    if (Count((byte)squad) + Joiners((byte)squad) <= 4) target = (byte)squad;
            if (target == 0) return null;
            var updated = old.Members;
            bool changed = false;
            for (int at = 0; at < updated.Length; at++)
            {
                if (!characters.Contains(updated[at].Actor.Character) || updated[at].Squad == target) continue;
                updated = updated.SetItem(at, updated[at] with { Squad = target });
                changed = true;
            }
            // 幂等：分队已正确时返回同版本，调用方仍发布一次以刷新客户端面板。
            if (!changed) return new(old, old);
            var after = old with { Members = updated, Revision = ++revision };
            parties[old.Key] = after;
            return new(old, after);
        }
    });

    public RaidChange? Assign(RaidActor actor, ushort target, byte squad) => actor.Owner.Execute(() =>
    {
        lock (gate)
        {
            var old = FindCore(actor);
            if (!actor.CanManage || old is null || old.Started is not null || old.Leader != actor.Character || squad > (old.Capacity + 3) / 4) return null;
            int index = -1;
            for (int at = 0; at < old.Members.Length; at++)
                if (old.Members[at].Actor.Character == target && old.Members[at].Actor.IsCurrent) { index = at; break; }
            if (index < 0 || squad != 0 && old.Members.Count(m => m.Squad == squad && m.Actor.Character != target) >= 4) return null;
            if (old.Members[index].Squad == squad) return new(old, old);
            var updated = old with { Members = old.Members.SetItem(index, old.Members[index] with { Squad = squad }), Revision = ++revision };
            parties[old.Key] = updated;
            return new RaidChange(old, updated);
        }
    });

    public RaidChange? AssignPrey(RaidActor actor, ushort target, byte position) => actor.Owner.Execute<RaidChange?>(() =>
    {
        lock (gate)
        {
            var old = FindCore(actor);
            int squad = position / 10, seat = position % 10;
            if (!actor.CanManage || old is not { Type: 3, Started: null } || old.Leader != actor.Character ||
                old.Guide && position != 11 ||
                position != 0 && (squad < 1 || squad > (old.Capacity + 3) / 4 || seat is < 1 or > 4)) return null;
            int index = -1;
            for (int at = 0; at < old.Members.Length; at++)
                if (old.Members[at].Actor.Character == target && old.Members[at].Actor.IsCurrent) { index = at; break; }
            if (index < 0 || position != 0 && (old.Members.Any(member => member.Actor.Character != target && member.PreyPosition == position) ||
                old.Members.Count(member => member.Actor.Character != target && member.Squad == squad) >= 4)) return null;
            if (old.Members[index].PreyPosition == position && old.Members[index].Squad == squad) return new(old, old);
            var updated = old with
            {
                Members = old.Members.SetItem(index, old.Members[index] with { Squad = (byte)squad, PreyPosition = position }),
                Revision = ++revision
            };
            parties[old.Key] = updated;
            return new(old, updated);
        }
    });

    public RaidChange? TransferLeadership(RaidActor actor, ushort target)
    {
        if (target == actor.Character) return null;
        RaidActor? recipient;
        lock (gate) recipient = FindCore(actor)?.Members.FirstOrDefault(m => m.Actor.Character == target)?.Actor;
        if (recipient is null) return null;
        // 固定双方再按账号锁序复验；接管、重选或退出后的旧成员不能接任。
        return Pair<RaidChange>(actor, recipient, () =>
        {
            lock (gate)
            {
                var old = FindCore(actor);
                if (!actor.CanManage || !recipient.CanManage || old is null || old.Started is not null || old.Leader != actor.Character ||
                    !old.Members.Any(m => Same(m.Actor, recipient))) return null;
                var updated = old with { Leader = target, Revision = ++revision };
                parties[old.Key] = updated;
                foreach (var key in invitations.Where(p => p.Value.Raid == old.Key).Select(p => p.Key).ToArray())
                    invitations.Remove(key);
                RemoveCrossRaidLocked(old.Key);
                return new(old, updated);
            }
        });
    }

    internal string LastLeaveReason { get; private set; } = "";

    public RaidChange? Leave(RaidActor actor, ushort target) => actor.Owner.Execute(() =>
    {
        lock (gate)
        {
            var party = FindCore(actor);
            // 本人退出不受 CanManage 限制：攻坚等待区/鸟背里 CanChangeTownParty 可能被失败退场义务短暂压住，
            // 旧逻辑直接拒绝 665，客户端只被本地传送回门口、团仍在。本人离团必须允许清理原攻坚绑定。
            if (party is null) { LastLeaveReason = "party-missing"; return null; }
            if (target != actor.Character && (!actor.CanManage || party.Leader != actor.Character || party.Started is not null))
            { LastLeaveReason = "not-leader-or-started"; return null; }
            var removed = party.Members.FirstOrDefault(m => m.Actor.Character == target);
            if (removed is null) { LastLeaveReason = "target-not-member"; return null; }
            LastLeaveReason = "ok";
            return RemoveCore(party, removed.Actor, target != actor.Character);
        }
    });

    RaidChange RemoveCore(RaidParty old, RaidActor actor, bool kicked = false)
    {
        foreach (var member in old.Members.Where(m => Same(m.Actor, actor))) member.TownPublication.Invalidate();
        var members = old.Members.Where(m => !Same(m.Actor, actor)).ToImmutableArray();
        bool keepLuke = (old.Type is 1 or 2 || old is { Type: 3, Guide: false }) && old.Started is not null && rejoin?.HasLukeParty(old.Key) == true;
        RaidParty? updated = members.IsEmpty && !keepLuke ? null : old with
        {
            Members = members,
            Leader = old.Leader == actor.Character && !members.IsEmpty ? members.MinBy(m => m.Slot)!.Actor.Character : old.Leader,
            Revision = ++revision
        };
        if (updated is null) { old.TownIdentity.Invalidate(); parties.Remove(old.Key); rejoin?.DropParty(old.Key); }
        else parties[old.Key] = updated;
        pendingImplicit.Remove(old.Key);
        foreach (var key in invitations.Where(p => p.Value.Raid == old.Key ||
            Same(p.Value.Source, actor) || Same(p.Value.Target, actor)).Select(p => p.Key).ToArray()) invitations.Remove(key);
        RemoveCrossRaidLocked(old.Key);
        return new(old, updated is { Members.IsEmpty: true } ? null : updated, actor, kicked);
    }

    // 可在旧generation收尾调用，只按原Session/epoch移除，绝不按角色号删除接管者。
    public void RemoveSession(GameSession session, long epoch) => PublishRemoval(RemoveSessionNotices(session, epoch));

    // 生命周期在原owner内只提交；通知由最外层owner释放后的收尾发布。
    internal RaidRemovalNotices RemoveSessionNotices(GameSession session, long epoch)
    {
        List<RaidChange> changes = [];
        List<RaidWaiting> removedWaiting = [];
        lock (gate)
        {
            if (observers.TryGetValue(session, out var observer) && observer.Epoch == epoch) observers.Remove(session);
            foreach (var row in waiting.Where(p => ReferenceEquals(p.Value.Actor.Session, session) && p.Value.Actor.Epoch == epoch).ToArray())
            { waiting.Remove(row.Key); removedWaiting.Add(row.Value); }
            foreach (var party in parties.Values.ToArray())
                if (party.Members.FirstOrDefault(m => ReferenceEquals(m.Actor.Session, session) && m.Actor.Epoch == epoch) is { } member)
                    changes.Add(RemoveCore(party, member.Actor));
            foreach (var key in invitations.Where(p =>
                ReferenceEquals(p.Value.Source.Session, session) && p.Value.Source.Epoch == epoch ||
                ReferenceEquals(p.Value.Target.Session, session) && p.Value.Target.Epoch == epoch).Select(p => p.Key).ToArray()) invitations.Remove(key);
            foreach (var row in crossInvitations.Where(p =>
                ReferenceEquals(p.Value.Source.Session, session) && p.Value.Source.Epoch == epoch ||
                ReferenceEquals(p.Value.Target.Session, session) && p.Value.Target.Epoch == epoch).ToArray()) crossInvitations.Remove(row.Key);
            // 散人换频道只清旧会话通知，已获队长授权的短期凭证仍由新owner复验。
            PruneCrossLocked();
            // 占位团的目标下线后它的邀请已经没用了，留下会挡住所有者之后的真实建团/入团。
            PruneImplicitLocked();
        }
        return new(removedWaiting.ToImmutableArray(), changes.ToImmutableArray());
    }

    internal void PublishRemoval(RaidRemovalNotices notices)
    {
        foreach (var row in notices.Waiting) PublishDirectory(new(Waiting: row, Removed: true));
        foreach (var change in notices.Changes) Publish(change);
    }

    public RaidInvitation? Invite(RaidActor source, RaidActor target, uint peer) => Invite(source, target, peer, out _);

    // 分型入口：调用方按 reject 回 3/4/18/19，不再把所有失败统一翻成 3。
    public RaidInvitation? Invite(RaidActor source, RaidActor target, uint peer, out RaidPeerReject reject)
    {
        reject = RaidPeerReject.Unavailable;
        var reason = RaidPeerReject.Unavailable;
        // 同频道是当前已证的 peer 邀请/申请合同（参考服 ref2/ref5/ref7 双方都在 type50 的同一频道）；
        // 跨频道入团走 822/823 的 Cross 通道，不在这里放宽。
        if (source.Owner.Account == target.Owner.Account || source.Channel != target.Channel) return null;
        var invitation = Pair<RaidInvitation>(source, target, () =>
        {
            lock (gate)
            {
                // 没有活邀请的占位团不能以"已有团"挡住真正要发的邀请。
                PruneImplicitLocked();
                if (!source.CanBeRaidPeer || !target.CanBeRaidPeer) return null;
                var a = FindCore(source); var b = FindCore(target);
                if (a is not null && b is not null) { reason = RaidPeerReject.AlreadyInRaid; return null; }
                var party = a ?? b;
                if (party is null) { reason = RaidPeerReject.Unavailable; return null; }
                if (party.Leader != (a is null ? target.Character : source.Character)) return null;
                if (source.Session.ChannelEntry is not { } channel || party.Type != RaidTypes.FromChannelType(channel.Type)) return null;
                // 已开团仍允许申请/邀请（阶段1）；只有阶段终局、引导团或阶段超限才回 19。
                if (party.Started is not null && !CanApplyLate(party)) return null;
                if (party.Members.Length >= party.Capacity) { reason = RaidPeerReject.Full; return null; }
                var expired = invitations.Where(p => p.Value.Expires <= Now || !p.Value.Source.IsCurrent || !p.Value.Target.IsCurrent).ToArray();
                foreach (var row in expired) invitations.Remove(row.Key);
                // 邀请过期后，它对应的静默占位团也要撤：只剩这一条邀请时整个占位团回收。
                foreach (var raid in expired.Select(row => row.Value.Raid).Distinct().ToArray()) AbortImplicitIfUnusedLocked(raid);
                // 每个接收者最多保留该团容量个请求；重发同一对只续用原请求，不增加队列。
                var pair = (source.Character, target.Character);
                if (invitations.TryGetValue(pair, out var existing)) { reason = RaidPeerReject.None; return existing; }
                if (invitations.Count(p => Same(p.Value.Target, target)) >= party.Capacity) return null;
                var created = new RaidInvitation(source, target, party.Key, peer, Now.AddSeconds(30));
                invitations[pair] = created;
                reason = RaidPeerReject.None;
                return created;
            }
        });
        reject = invitation is null && reason == RaidPeerReject.None ? RaidPeerReject.Unavailable : reason;
        return invitation;
    }

    public RaidJoinResult Respond(RaidActor recipient, ushort sourceCharacter, bool accept, uint peer = 0)
    {
        if (peer == 0 && (accept ? ConsumeCross(recipient, sourceCharacter) : DeclineCross(recipient, sourceCharacter)) is { } cross)
            return cross;
        RaidInvitation? captured;
        lock (gate) invitations.TryGetValue((sourceCharacter, recipient.Character), out captured);
        if (captured is null || !Same(captured.Target, recipient)) return new(false, Error: (ushort)RaidPeerReject.Unavailable);
        return Pair<RaidJoinResult>(captured.Source, recipient, () =>
        {
            lock (gate)
            {
                var key = (sourceCharacter, recipient.Character);
                // peer 是客户端自带的关联号，不是安全边界：实测申请报文带 100000、同意报文带 0
                // （参考服同一动作两边都是 0）。只要求「回 0 就任意匹配、回非 0 才要求相等」，
                // 否则申请→同意必定在 accepted=0 被拒，客户端弹「对方已退出游戏」。
                if (!invitations.TryGetValue(key, out var current) || !ReferenceEquals(current, captured) ||
                    current.Expires <= Now || (peer != 0 && current.Peer != peer) || !current.Source.CanBeRaidPeer || !recipient.CanBeRaidPeer)
                    return new(false, Aborted: AbortImplicitIfUnusedLocked(captured.Raid), Error: (ushort)RaidPeerReject.Unavailable);
                invitations.Remove(key);
                if (!accept) return new(true, current, Aborted: AbortImplicitIfUnusedLocked(current.Raid));
                // 已开团在这里仍然拒绝（阶段1的晚加入走 JoinLate 分支，不能只写 Members 造成半入团）。
                if (!parties.TryGetValue(current.Raid, out var old) || old.Started is not null)
                    return new(false, Aborted: AbortImplicitIfUnusedLocked(current.Raid), Error: (ushort)RaidPeerReject.Unavailable);
                var leader = old.Members.FirstOrDefault(m => m.Actor.Character == old.Leader);
                if (leader is null || !(Same(leader.Actor, current.Source) || Same(leader.Actor, recipient)))
                    return new(false, Aborted: AbortImplicitIfUnusedLocked(current.Raid), Error: (ushort)RaidPeerReject.Unavailable);
                var entrant = Same(leader.Actor, recipient) ? current.Source : recipient;
                if (old.Members.Length >= old.Capacity)
                    return new(false, Aborted: AbortImplicitIfUnusedLocked(current.Raid), Error: (ushort)RaidPeerReject.Full);
                // 被邀请方自己在等待期间也建了个团：只有单人、未开战、且不是本次要加入的目标团时才撤掉，
                // 否则它会在注册表里和本次入团并存成两个团。申请流程里点「同意」的是目标团团长，
                // own 就是 old 本身，绝不能撤（原来的 Handler 无条件撤，直接把团长的团删了）。
                RaidChange? abandoned = null;
                RaidInvitation[] orphaned = [];
                if (FindCore(entrant) is { } own)
                {
                    // 目标/申请人已经在别的攻坚队里：回 18（对方已有队伍），不再回 3。
                    if (own.Key == old.Key || own.Started is not null || own.Members.Length != 1)
                        return new(false, Aborted: AbortImplicitIfUnusedLocked(current.Raid), Error: (ushort)RaidPeerReject.AlreadyInRaid);
                    // 撤自己的团会连带删掉它名下尚未回应的邀请，先记下来交给调用方通知被邀请方。
                    orphaned = invitations.Where(pair => pair.Value.Raid == own.Key).Select(pair => pair.Value).ToArray();
                    abandoned = RemoveCore(own, own.Members[0].Actor);
                }
                byte slot = (byte)Enumerable.Range(0, old.Capacity).First(n => old.Members.All(m => m.Slot != n));
                // 分队（红/黄/绿 × 1-4 座）由团长进团后手动分，服务端不能替玩家分配；
                // 新成员保持 Squad=0 / PreyPosition=0（未分队），和客户端原生表现一致。
                var updated = old with { Members = old.Members.Add(new(entrant, slot)), Revision = ++revision };
                parties[old.Key] = updated;
                // 同意这一刻占位团才成立：在同一把锁内摘掉 pending 标记，调用方不会再走"还没公布"分支。
                bool promoted = pendingImplicit.Remove(old.Key);
                if (waiting.TryGetValue(entrant.Character, out var wait) && Same(wait.Actor, entrant)) waiting.Remove(entrant.Character);
                return new(true, current, new(old, updated), promoted, abandoned, orphaned);
            }
        }) ?? new(false, Error: (ushort)RaidPeerReject.Unavailable);
    }

    // 进行中的团是否还允许晚加入：阶段到终局、引导团（单人）不再收人；"队满"由容量判据单独回 4。
    // 权威判定仍在各团本 Battle.JoinLate（Completed/PhaseExpired/容量），这里只做聚合层粗筛。
    public bool CanApplyLate(RaidParty party) => party.Started is { } started && !party.Guide &&
        started.Phase < RaidTypes.PhaseMax(party.Type);

    // 只读：申请→同意时判断目标团是否已开团（已开团走 JoinLate，未开团仍走 Respond）。
    public RaidParty? PeerParty(RaidActor recipient, ushort sourceCharacter)
    {
        lock (gate)
            return invitations.TryGetValue((sourceCharacter, recipient.Character), out var current) &&
                Same(current.Target, recipient) && parties.TryGetValue(current.Raid, out var party) ? party : null;
    }

    // 晚加入原子事务：邀请复验、slot/分队/普雷位置分配、Battle.JoinLate、Members 与 Started.Participants
    // 在同一把 gate 内提交；任何一步失败都不写名册，绝不出现"名册有、战斗没有"的半入团。
    // 门票/战斗绑定/落点由调用方在成功后提交，失败由调用方 DetachStart + UndoLateJoin 回滚（此前不发布加入帧）。
    public RaidJoinResult JoinLate(RaidActor recipient, ushort sourceCharacter, uint peer, AntonRaidBattle? battle)
    {
        RaidInvitation? captured;
        lock (gate) invitations.TryGetValue((sourceCharacter, recipient.Character), out captured);
        if (captured is null || !Same(captured.Target, recipient)) return new(false, Error: (ushort)RaidPeerReject.Unavailable);
        return Pair<RaidJoinResult>(captured.Source, recipient, () =>
        {
            lock (gate)
            {
                var key = (sourceCharacter, recipient.Character);
                if (!invitations.TryGetValue(key, out var current) || !ReferenceEquals(current, captured) || current.Expires <= Now ||
                    (peer != 0 && current.Peer != peer) || !current.Source.CanBeRaidPeer || !recipient.CanBeRaidPeer)
                    return new(false, Aborted: AbortImplicitIfUnusedLocked(captured.Raid), Error: (ushort)RaidPeerReject.Unavailable);
                if (!parties.TryGetValue(current.Raid, out var old) || old.Started is not { } started || !CanApplyLate(old))
                    return new(false, Aborted: AbortImplicitIfUnusedLocked(current.Raid), Error: (ushort)RaidPeerReject.Unavailable);
                var leader = old.Members.FirstOrDefault(m => m.Actor.Character == old.Leader);
                if (leader is null || !(Same(leader.Actor, current.Source) || Same(leader.Actor, recipient)))
                    return new(false, Aborted: AbortImplicitIfUnusedLocked(current.Raid), Error: (ushort)RaidPeerReject.Unavailable);
                var entrant = Same(leader.Actor, recipient) ? current.Source : recipient;
                // 申请人已在别的攻坚队（含自己的单人团）：晚加入不走"归并单人团"，直接回 18（对方已有队伍）。
                if (FindCore(entrant) is not null)
                    return new(false, Aborted: AbortImplicitIfUnusedLocked(current.Raid), Error: (ushort)RaidPeerReject.AlreadyInRaid);
                if (old.Members.Length >= old.Capacity)
                    return new(false, Aborted: AbortImplicitIfUnusedLocked(current.Raid), Error: (ushort)RaidPeerReject.Full);
                // slot 同时避开现有 Members 与 Started.Participants：开团竞态残留的不一致项也不能再分配。
                var usedSlots = old.Members.Select(m => (int)m.Slot).Concat(started.Participants.Select(p => (int)p.Slot)).ToHashSet();
                int slot = Enumerable.Range(0, old.Capacity).FirstOrDefault(n => !usedSlots.Contains(n), -1);
                if (slot < 0) return new(false, Aborted: AbortImplicitIfUnusedLocked(current.Raid), Error: (ushort)RaidPeerReject.Full);
                byte squad = 0; byte preyPosition = 0;
                if (old is { Type: 3, Guide: false })
                {
                    // 普雷：PreyPosition = squad*10 + seat（11..34），分队号必须与十位一致（与开战校验同口径）；
                    // 开战后 AssignPrey 拒绝补位，所以必须在本事务内自动分配一个空位。
                    var occupied = old.Members.Select(m => (int)m.PreyPosition).Where(p => p > 0).ToHashSet();
                    int position = Enumerable.Range(11, 24).FirstOrDefault(p => !occupied.Contains(p), 0);
                    if (position == 0) return new(false, Aborted: AbortImplicitIfUnusedLocked(current.Raid), Error: (ushort)RaidPeerReject.Full);
                    preyPosition = (byte)position; squad = (byte)(position / 10);
                }
                else if (RaidTypes.SquadBased(old.Type))
                {
                    // 安徒恩/卢克：分队=普通队伍，单队最多 4 人。普通分队 Party 的映射不在本事务内（阶段1边界），
                    // 这里只保证名册分队合法且不超 4；找不到空位按队满回 4。
                    int limit = RaidTypes.SquadCount(old.Capacity);
                    squad = (byte)Enumerable.Range(1, limit).FirstOrDefault(s => old.Members.Count(m => m.Squad == s) < 4, 0);
                    if (squad == 0) return new(false, Aborted: AbortImplicitIfUnusedLocked(current.Raid), Error: (ushort)RaidPeerReject.Full);
                }
                // 战斗聚合先成功再写名册：JoinLate 失败只回 19，不留下任何名册/Participants 变更。
                if (battle is null || battle.Instance != started.InstanceId || !battle.JoinLate(entrant))
                    return new(false, Aborted: AbortImplicitIfUnusedLocked(current.Raid), Error: (ushort)RaidPeerReject.Unavailable);
                var member = new RaidMember(entrant, (byte)slot, squad) { PreyPosition = preyPosition };
                var updated = old with
                {
                    Members = old.Members.Add(member),
                    Started = started with { Participants = started.Participants.Add((entrant.Character, (byte)slot, squad)) },
                    Revision = ++revision
                };
                parties[old.Key] = updated;
                invitations.Remove(key);
                if (waiting.TryGetValue(entrant.Character, out var wait) && Same(wait.Actor, entrant)) waiting.Remove(entrant.Character);
                return new(true, current, new(old, updated)) { Entrant = entrant };
            }
        }) ?? new(false, Error: (ushort)RaidPeerReject.Unavailable);
    }

    // 晚加入后置步骤（战斗绑定/门票/落点）失败时撤销刚写入的名册与 Participants；此前未发布任何加入帧。
    // 只按 key+角色号在本团内定位，不取目标 owner（调用方可能已释放），也不动别人的席位。
    public RaidChange? UndoLateJoin(uint key, ushort character)
    {
        lock (gate)
        {
            if (!parties.TryGetValue(key, out var old) || old.Started is not { } started) return null;
            int index = -1;
            for (int at = 0; at < old.Members.Length; at++)
                if (old.Members[at].Actor.Character == character) { index = at; break; }
            if (index < 0) return null;
            var participants = started.Participants.Where(row => row.Character != character).ToImmutableArray();
            var updated = old with
            {
                Members = old.Members.RemoveAt(index),
                Started = started with { Participants = participants },
                Revision = ++revision
            };
            if (updated.Members.IsEmpty) { old.TownIdentity.Invalidate(); parties.Remove(key); }
            else parties[key] = updated;
            return new(old, updated.Members.IsEmpty ? null : updated);
        }
    }

    static T? Pair<T>(RaidActor a, RaidActor b, Func<T?> operation) where T : class
    {
        try { return AccountOwners.Lease.ExecuteTogether(a.Owner, b.Owner, operation); }
        catch (InvalidOperationException) when (!a.Owner.IsCurrent || !b.Owner.IsCurrent) { return null; }
    }

    public void Publish(RaidChange change)
    {
        if (change.StateMember is null)
            PublishDirectory(new(Party: change.After ?? change.Before, Removed: change.After is null));
        foreach (var member in change.Before.Members)
            member.Actor.Session.RaidNoticeArrived?.Invoke(change, member.Actor);
        if (change.After is { } after)
            foreach (var member in after.Members.Where(m => !change.Before.Members.Any(old => Same(old.Actor, m.Actor))))
                member.Actor.Session.RaidNoticeArrived?.Invoke(change, member.Actor);
        // 「移出待机/招募列表」(0251+0250) 要发，但必须排在加入流程的帧之后：
        // 参考服同意那一段本身没有这两帧（它的等待列表还会残留已入团的人，是它的 bug），
        // 而我们把它们插在 op3/op0/ACK 中间，客户端会在加入过程中重绘招募列表。
        if (change.After is { } joined)
            foreach (var member in joined.Members.Where(m => !change.Before.Members.Any(old => Same(old.Actor, m.Actor))))
                PublishDirectory(new(Waiting: new(member.Actor, joined.Type), Removed: true));
    }

    public void PublishDirectory(RaidDirectoryChange change)
    {
        var channel = change.Party?.Channel ?? change.Waiting!.Actor.Channel;
        RaidActor[] recipients;
        lock (gate) recipients = observers.Values.Where(a => a.IsCurrent && a.Channel == channel).ToArray();
        foreach (var actor in recipients)
        {
            // 团员由成员投影发送完整状态；招募列表的订阅者只更新记录，不打开别人的窗口。
            if (change.Party is { } party && party.Members.Any(m => Same(m.Actor, actor))) continue;
            // 待机/等候组队(0250/0251)：当事人自己在 SET_RAID_WAITING 应答里已经收到完整列表。
            // 参考服还会把 0251 广播给同频道其他人，但实机验证那会让**对方客户端直接崩溃**
            // （参考服自己也是同款崩溃），所以这一帧不再发出去；对方刷新/搜索待机列表时重新取快照即可。
            if (change.Waiting is not null) continue;
            actor.Session.RaidDirectoryNoticeArrived?.Invoke(change, actor);
        }
    }

    public void PublishWaiting(RaidActor actor)
    {
        RaidWaiting? row;
        lock (gate) waiting.TryGetValue(actor.Character, out row);
        if (row is not null && Same(row.Actor, actor)) PublishDirectory(new(Waiting: row));
    }

    uint Allocate(ChannelIdentity channel)
    {
        ushort low = next.GetValueOrDefault(channel);
        uint high = ((uint)channel.ServerIndex << 24) | ((uint)channel.Number << 16);
        for (int attempt = 0; attempt < ushort.MaxValue; attempt++)
        {
            low = (ushort)(low == ushort.MaxValue ? 1 : low + 1);
            if (!parties.ContainsKey(high | low)) { next[channel] = low; return high | low; }
        }
        throw new InvalidOperationException("频道攻坚队编号已用完");
    }
}
