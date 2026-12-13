using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Party;
using DfoServer.Game.Quests;
using DfoServer.Game.Session;
using DfoServer.Game.Town;
using DfoServer.GameWorld.Guilds;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;

namespace DfoServer.Game.Guild;

internal sealed record GuildTeleportRequest(Location Target, byte Source);
internal sealed record GuildTeleportEntitlement(uint GuildId, long JoinedAtUnix);
internal sealed record GuildTeleportPeer(GuildManagementIdentity Identity, byte Slot,
    Action<GuildTeleportStatus> Status, Func<TownTravelReceipt, Task> Travel,
    Func<InventoryResult, Task> Inventory, ulong SerialFloor);
internal sealed record GuildTeleportPosition(GuildTeleportPeer Peer, Character Expected, Location Destination, Location Return);
internal sealed record GuildTeleportCommitPlan(string RequestId, GuildTeleportEntitlement Entitlement,
    GuildTeleportPeer Leader, GuildTeleportPosition[] Positions, InventoryPlan Payment, Func<bool> IsCurrent);
internal sealed record GuildTeleportCommit(ushort Error, Character[]? Characters = null, bool Replayed = false,
    InventoryResult? Payment = null)
{
    public bool Success => Error == 0;
}
internal interface IGuildTeleportStore
{
    GuildTeleportEntitlement? ReadGuildTeleportEntitlement(AccountOwners.Lease owner, ushort characterId);
    GuildTeleportCommit CommitGuildTeleport(GuildTeleportCommitPlan plan);
}
internal sealed class GuildTeleportOffer(GuildTeleportRequest wire, GuildTeleportRequest request, string requestId,
    GuildTeleportPeer leader, GuildTeleportPeer[] peers, PartySnapshot? party, GuildTeleportEntitlement entitlement, long deadline)
{
    public GuildTeleportRequest Wire { get; } = wire;
    public GuildTeleportRequest Request { get; } = request;
    public string RequestId { get; } = requestId;
    public GuildTeleportPeer Leader { get; } = leader;
    public GuildTeleportPeer[] Peers { get; } = peers;
    public PartySnapshot? Party { get; } = party;
    public GuildTeleportEntitlement Entitlement { get; } = entitlement;
    public long Deadline { get; } = deadline;
    public Dictionary<ushort, byte> Answers { get; } = new() { [leader.Identity.CharacterId] = 1 };
    public int State;
    public byte Phase;
    public ITimer? Timer;
    public GuildTeleportPosition[]? Positions;
}
internal sealed record GuildTeleportStatus(GuildTeleportOffer Offer, byte Phase, (ushort Id, byte Slot, byte Answer)[] Answers);
internal sealed record GuildTeleportResult(ushort Error, GuildTeleportOffer? Offer = null,
    (GuildTeleportPeer Peer, TownTravelReceipt Travel)[]? Travels = null, bool Replayed = false, InventoryResult? Payment = null)
{
    public bool Success => Error == 0;
}

internal sealed class GuildTeleportService(IGuildTeleportStore store, PartyService parties, TownCatalog towns,
    GuildManagementService management, int teleportCost, EpicPieceCatalog pieces, TimeProvider? clock = null,
    Action<Exception>? onError = null) : IDisposable
{
    readonly object gate = new();
    readonly Dictionary<GameSession, GuildTeleportOffer> pending = new();
    readonly Dictionary<GameSession, GuildTeleportOffer> last = new();
    bool disposed;
    readonly TimeProvider time = clock ?? TimeProvider.System;
    long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    public GuildTeleportResult Begin(GameSession session, GuildTeleportRequest request, string requestId)
    {
        GuildTeleportResult Reject(string stage, string reason, long? coins = null, int? count = null)
        {
            return new(7);
        }
        // 来源5=参考服实测的公会窗口公会传送，来源0=本服旧帧；1是组队光环。
        // 队伍窗口的 source=4 目前没有官服样本，未支持（仍回7），勿在没有抓包前误改这一行。
        if (request.Source is not (0 or 5) || request.Target.Direction != 5 || !GuildEconomyService.ValidRequestId(requestId))
            return Reject("begin.header",
                $"source={request.Source} direction={request.Target.Direction} wire={request.Target} " +
                $"requestIdValid={GuildEconomyService.ValidRequestId(requestId)}");
        var party = parties.Current(session);
        var members = party?.Members;
        if (party is not null && (members!.Length is < 1 or > 4 ||
            !members.Any(member => ReferenceEquals(member.Actor.Session, session) && member.Slot == party.Leader)))
            return Reject("begin.party",
                $"party={party.Id} leader={party.Leader} revision={party.Revision} " +
                $"slots=[{string.Join(",", members.Select(member => member.Slot))}] " +
                $"selfSlots=[{string.Join(",", members.Where(member => ReferenceEquals(member.Actor.Session, session)).Select(member => member.Slot))}] " +
                $"live=[{string.Join(",", members.Select(member => member.IsCurrent() ? 1 : 0))}]",
                count: members.Length);
        GuildTeleportPeer[] peers;
        if (members is null)
        {
            var own = session.CaptureGuildTeleport(0);
            if (own is null) return Reject("begin.capture", "solo-capture-null", count: 1);
            peers = [own];
        }
        else
        {
            var captures = members.Select(member => member.Actor.Session.CaptureGuildTeleport(member.Slot)).ToArray();
            if (captures.Any(peer => peer is null))
                return Reject("begin.capture",
                    $"party-capture-null failed=[{string.Join(",", captures.Select((peer, index) =>
                        peer is null ? members[index].Slot.ToString() : "ok"))}] " +
                    $"live=[{string.Join(",", members.Select(member => member.IsCurrent() ? 1 : 0))}] " +
                    $"phase=[{string.Join(",", members.Select(member => member.Actor.Session.Phase.ToString()))}]",
                    count: members.Length);
            peers = captures.Select(peer => peer!).OrderBy(peer => peer.Identity.CharacterId).ToArray();
        }
        var leader = peers.Single(peer => ReferenceEquals(peer.Identity.Session, session));
        if (peers.Any(peer => peer.Identity.Channel != leader.Identity.Channel) || peers.Select(peer => peer.Identity.Owner.Account).Distinct().Count() != peers.Length)
            return Reject("begin.peers",
                $"channelMismatch={peers.Any(peer => peer.Identity.Channel != leader.Identity.Channel)} " +
                $"accounts=[{string.Join(",", peers.Select(peer => peer.Identity.Owner.Account))}]", count: peers.Length);
        var entitlement = store.ReadGuildTeleportEntitlement(leader.Identity.Owner, leader.Identity.CharacterId);
        if (entitlement is null)
            return Reject("begin.guild",
                $"no-guild-row character={leader.Identity.CharacterId} account={leader.Identity.Owner.Account}",
                count: peers.Length);
        var wire = request;
        lock (gate)
        {
            if (disposed) return Reject("begin.lock", "service-disposed", count: peers.Length);
            if (last.TryGetValue(session, out var previous) && previous.Leader.Identity.Epoch == leader.Identity.Epoch)
            {
                if (previous.RequestId == requestId)
                    return previous.Phase is not (2 or 3) && previous.Wire == wire && previous.Entitlement.GuildId == entitlement.GuildId &&
                        previous.Entitlement.JoinedAtUnix == entitlement.JoinedAtUnix ? new(0, previous, Replayed: true) :
                        Reject("begin.replay",
                            $"same-request phase={previous.Phase} wireSame={previous.Wire == wire} " +
                            $"guild={previous.Entitlement.GuildId}/{entitlement.GuildId} " +
                            $"joined={previous.Entitlement.JoinedAtUnix}/{entitlement.JoinedAtUnix}", count: peers.Length);
                if (request.Target is { Town: 0, Area: 0, X: 0, Y: 0 }) request = request with { Target = previous.Request.Target };
            }
            if (pending.Count + peers.Length > 2048 || peers.Any(peer => pending.ContainsKey(peer.Identity.Session)))
                return Reject("begin.pending",
                    $"pending={pending.Count} size={peers.Length} " +
                    $"dup={peers.Any(peer => pending.ContainsKey(peer.Identity.Session))}", count: peers.Length);
        }
        // 434（公会传送）本身是按次付费的商品：`stackable/490011001/chn_490011710.stk`
        // 「可以将个人或所有组队成员传送到想要前往的位置。使用时，消耗5个公会硬币。」
        // 费用取自 `etc/guildreform.etc` 的 `[guild teleport cost]`，货币是 490011648「公会硬币」。
        // 发起时只校验余额，避免向队友询问一个必然无法提交的目的地；真正扣费与角色位移同一事务提交。
        // 目的地与任务准入在窗口登记前验证，禁止为不可到达的位置询问队友。
        var positions = PreparePositions(peers, request.Target, "begin.positions");
        if (positions is null) return new(7);
        var leaderPosition = positions.Single(position => ReferenceEquals(position.Peer.Identity.Session, session));
        var leaderPayment = Payment(leaderPosition.Expected);
        if (!leaderPayment.Accepted)
            return Reject("begin.payment",
                $"accepted=false error={leaderPayment.Error} reason={leaderPayment.RejectReason} cost={teleportCost}",
                count: peers.Length);
        var offer = new GuildTeleportOffer(wire, request, requestId, leader, peers, party, entitlement, checked(Now + 30000));
        lock (gate)
        {
            if (disposed || pending.Count + peers.Length > 2048 || peers.Any(peer => pending.ContainsKey(peer.Identity.Session)))
                return Reject("begin.register",
                    $"disposed={disposed} pending={pending.Count} size={peers.Length} " +
                    $"dup={peers.Any(peer => pending.ContainsKey(peer.Identity.Session))}", count: peers.Length);
            foreach (var peer in peers) pending.Add(peer.Identity.Session, offer);
            last[session] = offer;
            if (peers.Length == 1) offer.State = 1;
        }
        return new(0, offer);
    }

    public void Activate(GuildTeleportOffer offer)
    {
        if (offer.Peers.Length < 2) return;
        GuildTeleportStatus? notice;
        lock (gate)
        {
            if (offer.State != 0 || disposed) return;
            notice = Status(offer, 0);
            offer.Timer = time.CreateTimer(_ => TimeoutOffer(offer), null,
                TimeSpan.FromMilliseconds(Math.Max(1, offer.Deadline - Now)), Timeout.InfiniteTimeSpan);
        }
        Deliver(notice);
    }
    public GuildTeleportResult Confirm(GameSession session, byte answer, ulong serial)
    {
        GuildTeleportOffer? offer; GuildTeleportStatus? notice = null; bool complete = false;
        var identity = session.CaptureGuildManagement();
        if (identity is null || answer is not (0 or 1))
        {
            return new(7);
        }
        lock (gate)
        {
            if (!pending.TryGetValue(session, out offer) || offer.State != 0)
            {
                return new(7);
            }
            var peer = offer.Peers.Single(value => ReferenceEquals(value.Identity.Session, session));
            if (peer.Identity.CharacterId != identity.CharacterId || peer.Identity.Epoch != identity.Epoch || serial <= peer.SerialFloor)
            {
                return new(7);
            }
            if (Now >= offer.Deadline) notice = CloseLocked(offer, 3);
            else if (answer == 0)
            {
                // 与435正文同枚举：0=拒绝，1=同意，未答复在377里写2（参考服实测）。
                offer.Answers[identity.CharacterId] = 0; notice = CloseLocked(offer, 2);
            }
            else if (!ReferenceEquals(session, offer.Leader.Identity.Session))
            {
                offer.Answers[identity.CharacterId] = 1;
                complete = offer.Answers.Count == offer.Peers.Length;
                if (complete) { offer.State = 1; offer.Timer?.Dispose(); offer.Timer = null; }
                else notice = Status(offer, 0);
            }
        }
        if (notice is not null) Deliver(notice);
        return complete ? Complete(offer!) : new(0, offer);
    }

    public GuildTeleportResult Complete(GuildTeleportOffer offer)
    {
        bool accepted = false;
        lock (gate)
        {
            if (!disposed && offer.State == 1 && pending.TryGetValue(offer.Leader.Identity.Session, out var current))
                accepted = ReferenceEquals(current, offer);
        }
        if (!accepted) return new(7, offer);
        var positions = PreparePositions(offer.Peers, offer.Request.Target, "complete.positions");
        if (positions is null) return Abort(offer, "positions-null");
        var leaderPosition = positions.Single(position => ReferenceEquals(position.Peer.Identity.Session, offer.Leader.Identity.Session));
        var payment = Payment(leaderPosition.Expected);
        if (!payment.Accepted || payment.Plan is not { Changed: true })
            return Abort(offer, $"payment accepted={payment.Accepted} error={payment.Error} changed={payment.Plan?.Changed} " +
                $"cost={teleportCost}");
        offer.Positions = positions;
        bool Current()
        {
            // 与原判定同一顺序：任一条件不成立即 false；失败时多写一行原因。
            if (disposed) return CurrentFail("service-disposed");
            if (offer.State != 1) return CurrentFail($"state={offer.State}");
            if (Now >= offer.Deadline) return CurrentFail($"deadline-expired span={Now - offer.Deadline}ms");
            foreach (var position in positions)
            {
                if (!position.Peer.Identity.IsCurrent())
                    return CurrentFail($"identity-not-current character={position.Peer.Identity.CharacterId} slot={position.Peer.Slot}");
                if (!position.Peer.Identity.Session.IsGuildTeleportCurrent(position))
                    return CurrentFail($"session-not-current character={position.Peer.Identity.CharacterId} slot={position.Peer.Slot}");
            }
            if (offer.Party is null)
            {
                if (parties.Current(offer.Leader.Identity.Session) is not null) return CurrentFail("solo-but-party-appeared");
            }
            else if (!parties.IsCurrent(offer.Party))
            {
                return CurrentFail($"party-not-current id={offer.Party.Id} leader={offer.Party.Leader} revision={offer.Party.Revision} " +
                    $"slots=[{string.Join(",", offer.Party.Members.Select(member => member.Slot))}] " +
                    $"live=[{string.Join(",", offer.Party.Members.Select(member => member.IsCurrent() ? 1 : 0))}] " +
                    $"stillListed={parties.Current(offer.Leader.Identity.Session) is { } current && current.Id == offer.Party.Id}");
            }
            return true;

            bool CurrentFail(string reason)
            {
                return false;
            }
        }
        GuildTeleportCommit committed;
        try
        {
            committed = AccountOwners.Lease.ExecuteGroup(offer.Peers.Select(peer => (peer.Identity.Owner, peer.Identity.CharacterId)).ToArray(), () =>
            {
                if (!Current()) return new GuildTeleportCommit(7);
                var result = store.CommitGuildTeleport(new(offer.RequestId, offer.Entitlement, offer.Leader, positions, payment.Plan!, Current));
                if (result.Success && !result.Replayed)
                    for (int i = 0; i < positions.Length; i++) positions[i].Peer.Identity.Session.InstallGuildTeleport(positions[i], result.Characters![i]);
                return result;
            });
        }
        catch (Exception error) when (error is not (OutOfMemoryException or AccessViolationException))
        {
            onError?.Invoke(error); return Abort(offer, "commit-exception");
        }
        if (!committed.Success) return Abort(offer, $"commit-error={committed.Error} replayed={committed.Replayed}");
        lock (gate) CloseLocked(offer, 1);
        if (committed.Replayed) return new(0, offer, Replayed: true);
        var travels = positions.Select((position, index) => (position.Peer,
            new TownTravelReceipt(committed.Characters![index], position.Peer.Identity.Owner.Generation, position.Peer.Identity.Epoch))).ToArray();
        return new(0, offer, travels, Payment: committed.Payment);
    }
    public async Task PublishAsync(GuildTeleportResult result)
    {
        if (!result.Success || result.Offer is not { } offer) return;
        if (result.Travels is null)
        {
            if (result.Replayed && offer.Party is not null)
            {
                GuildTeleportStatus status; lock (gate) status = Status(offer, offer.Phase);
                Deliver(status);
            }
            return;
        }
        if (result.Payment is { } payment && offer.Leader.Identity.IsCurrent()) await offer.Leader.Inventory(payment);
        GuildTeleportStatus complete; lock (gate) complete = Status(offer, 1);
        // 单人队同样需要377收尾：客户端在发送434前已打开组队传送状态窗，state/substate=1 才会关闭。
        if (offer.Party is not null) Deliver(complete);
        foreach (var (peer, travel) in result.Travels)
            if (peer.Identity.IsCurrent()) await peer.Travel(travel);
        var state = management.Store.ReadGuildManagement(offer.Leader.Identity.Owner, offer.Leader.Identity.CharacterId);
        if (state is not null) management.Publish(new(0, state.Guild.Id, state.Revision, Members: state.Members));
    }

    GuildTeleportPosition[]? PreparePositions(GuildTeleportPeer[] peers, Location target, string stage)
    {
        if (target.Town == 10 || target.Direction != 5 || target.X > short.MaxValue || target.Y > short.MaxValue)
        {
            return null;
        }
        var positions = new List<GuildTeleportPosition>();
        foreach (var peer in peers)
        {
            var character = peer.Identity.Session.PrepareGuildTeleport(peer.Identity);
            if (character is null)
            {
                return null;
            }
            var completed = QuestEligibility.Completed(character);
            string admission = towns.DestinationAdmission(target, character.Level, completed);
            bool room = towns.IsRoom(target, completed), hall = towns.IsGuildHall(target, completed), position = towns.IsPosition(target, completed);
            if (admission != "ready" || room || hall || !position)
            {
                return null;
            }
            positions.Add(new(peer, character, target, towns.ResolveRoomReturn(target, character.Return, character.Level, completed)));
        }
        return positions.ToArray();
    }
    InventoryResult Payment(Character leader) => InventoryMaterialConsumptionService.Plan(leader.Inventory,
        [new(GuildNpcCatalog.MemberCoinItem, teleportCost)], pieces, time.GetUtcNow());
    GuildTeleportResult Abort(GuildTeleportOffer offer, string reason)
    {
        GuildTeleportStatus notice; lock (gate) notice = CloseLocked(offer, Now >= offer.Deadline ? (byte)3 : (byte)2);
        if (offer.Peers.Length > 1) Deliver(notice);
        return new(7, offer);
    }
    static GuildTeleportStatus Status(GuildTeleportOffer offer, byte phase) => new(offer, phase,
        offer.Peers.Select(peer => (peer.Identity.CharacterId, peer.Slot, offer.Answers.GetValueOrDefault(peer.Identity.CharacterId))).ToArray());
    GuildTeleportStatus CloseLocked(GuildTeleportOffer offer, byte phase)
    {
        offer.State = 2; offer.Phase = phase; offer.Timer?.Dispose(); offer.Timer = null;
        foreach (var peer in offer.Peers)
            if (pending.TryGetValue(peer.Identity.Session, out var registered) && ReferenceEquals(registered, offer)) pending.Remove(peer.Identity.Session);
        return Status(offer, phase);
    }
    static void Deliver(GuildTeleportStatus notice)
    {
        foreach (var peer in notice.Offer.Peers)
            if (peer.Identity.IsCurrent()) peer.Status(notice);
    }
    void TimeoutOffer(GuildTeleportOffer offer)
    {
        try
        {
            GuildTeleportStatus? notice;
            lock (gate) notice = offer.State == 0 ? CloseLocked(offer, 3) : null;
            if (notice is not null) Deliver(notice);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or AccessViolationException)) { onError?.Invoke(error); }
    }
    public void Close(GameSession session)
    {
        GuildTeleportStatus? notice;
        lock (gate)
        {
            last.Remove(session);
            notice = pending.TryGetValue(session, out var offer) && offer.State == 0 ? CloseLocked(offer, 2) : null;
        }
        if (notice is not null && notice.Offer.Peers.Length > 1) Deliver(notice);
    }
    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            foreach (var offer in pending.Values.Distinct().ToArray()) CloseLocked(offer, 2);
            pending.Clear(); last.Clear();
        }
    }
}
