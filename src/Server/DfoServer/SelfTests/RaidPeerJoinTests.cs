using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Net;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Raids;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Builders;
using DfoServer.Network.Handlers;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

// 「好友列表→参加/邀请攻坚队」(C2S 10/11，body[2]=10 申请/邀请共用，15 是右键菜单查询) 的领域回归。
// 参考服 ref2/ref5/ref7（端口23140）里双方都在同一 type50 频道：申请→团长同意→申请人正常入团。
// 这里锁住三件事：
//   1. 团长点「同意」不能把目标团（自己那个单人团）撤掉；
//   2. 静默占位团只有所有者一人、对目录不可见，拒绝/失败/超时都必须整体撤销；
//   3. 被邀请方自己也有单人团时，同意后两个团归并成一个，同一角色不能同时属于两个团。
internal static class RaidPeerJoinTests
{
    public static void RunCore()
    {
        string root = Path.Combine(Path.GetTempPath(), "s5a9-raid-peer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        List<GameSession> sessions = [];
        List<AccountOwners.Lease> leases = [];
        try
        {
            var point = new Location(1, 0, 10, 10);
            var map = new TownMap("raid-peer.map", [new(new(0, 0, 20, 20), [], [])], [], false, []);
            var towns = new TownCatalog(new() { [(1, 0)] = new(1, 0, 1, [], [], [], point, map, [], []) },
                point, point, new(0, [], []), [], new Dictionary<uint, uint[]>());
            var owners = new AccountOwners();
            var repository = new CharacterRepository(Path.Combine(root, "game.db"));
            var clock = new MutableClock(new DateTimeOffset(2026, 11, 21, 0, 0, 0, TimeSpan.Zero));
            var registry = new RaidRegistry(clock);
            RaidActor Make(int index)
            {
                var owner = owners.Acquire("raid-peer-" + index, () => { });
                leases.Add(owner);
                if (repository.ListRoster(owner).Length == 0)
                    repository.Create(owner, new("Peer" + index, point, point)
                    { Level = 85, CompletedQuests = [12829, 3779] });
                var session = new GameSession(repository, towns, owner, entry: new(new(2, 19), 23, "[raid]"));
                sessions.Add(session); session.Select(0); session.MarkReady();
                return session.CaptureRaidActor(registry)!;
            }

            // 1. 申请(mode10)→团长同意：团长自己的单人团不能被撤，双方进入同一个团。
            var applyLeader = Make(0);
            var applicant = Make(1);
            var applied = registry.Create(applyLeader, 0, "apply", "apply"u8.ToArray(), 20)!;
            That(registry.Invite(applicant, applyLeader, 0) is not null, "无团角色可以向队长发出申请");
            var accepted = registry.Respond(applyLeader, applicant.Character, true);
            That(accepted.Accepted && !accepted.Promoted && accepted.Abandoned is null,
                "团长同意申请：不是静默占位成立，也没有撤掉任何团");
            That(accepted.Change is { After: { } joined } && ReferenceEquals(joined, registry.Find(applyLeader)) &&
                joined.Key == applied.Key && joined.Members.Length == 2 && registry.Count == 1,
                "同意后仍只有团长原来的一个团，团长和申请人同团");
            That(registry.Find(applicant)?.Key == applied.Key, "申请人进入的是原团，没有新建第二个团");
            registry.Leave(applicant, applicant.Character);
            registry.Leave(applyLeader, applyLeader.Character);
            That(registry.Count == 0, "申请流程清理后没有残留团");

            // 2. 邀请(mode15)先静默占位：对目录和按key查询都不可见，对方同意才第一次成立。
            var inviter = Make(2);
            var invitee = Make(3);
            var reserved = registry.ReserveInvite(inviter, invitee, 0, 0, "invite", "invite"u8.ToArray(), 20, 1, 7);
            That(reserved is not null && registry.Find(inviter) is { Members.Length: 1 }, "邀请在注册表里静默占位且只有所有者一人");
            uint placeholderKey = reserved?.Raid ?? 0;
            That(placeholderKey != 0 && registry.List(inviter.Channel, 0).Length == 0 && registry.CrossList(0).Length == 0 &&
                registry.Find(placeholderKey, inviter.Channel) is null,
                "未公布的占位团不出现在招募目录、跨频道搜索或按key查询里");
            That(registry.Create(inviter, 0, "again", "again"u8.ToArray(), 20) is null && registry.Count == 1,
                "占位期间所有者不能再建出第二个团");
            var promoted = registry.Respond(invitee, inviter.Character, true);
            That(promoted is { Accepted: true, Promoted: true, Change.After.Members.Length: 2 },
                "对方同意时静默占位团第一次成立并带两名成员");
            That(registry.List(inviter.Channel, 0).Length == 1 && registry.Find(placeholderKey, inviter.Channel) is not null,
                "成立后同一个key才出现在招募目录里");
            registry.Leave(invitee, invitee.Character);
            registry.Leave(inviter, inviter.Character);

            // 3. 拒绝：最后一个待回应邀请被拒后占位团整体撤销，不能永远以"已有团"挡住所有者。
            var declinerHost = Make(4);
            var decliner = Make(5);
            That(registry.ReserveInvite(declinerHost, decliner, 0, 0, "decline", "decline"u8.ToArray(), 20, 1, 7) is not null,
                "占位团发出邀请");
            var declined = registry.Respond(decliner, declinerHost.Character, false);
            That(declined is { Accepted: true, Change: null, Invitation: not null }, "拒绝回执携带原邀请供通知");
            That(registry.Find(declinerHost) is null && registry.Count == 0 &&
                !registry.Respond(decliner, declinerHost.Character, true).Accepted,
                "最后一个邀请被拒后占位团整体撤销，旧邀请不能再次消费");
            That(registry.Create(declinerHost, 0, "fresh", "fresh"u8.ToArray(), 20) is not null,
                "撤销后所有者可以正常建出真实团");
            registry.Leave(declinerHost, declinerHost.Character);

            // 4. 超时：邀请过期后占位团必须一起回收，过期邀请不能同意。
            var staleOwner = Make(6);
            var staleTarget = Make(7);
            That(registry.ReserveInvite(staleOwner, staleTarget, 0, 0, "stale", "stale"u8.ToArray(), 20, 1, 7) is not null,
                "占位团发出会过期的邀请");
            clock.Advance(TimeSpan.FromSeconds(31));
            registry.PruneImplicit();
            That(registry.Find(staleOwner) is null && registry.Count == 0, "邀请过期后占位团被回收");
            That(!registry.Respond(staleTarget, staleOwner.Character, true).Accepted, "过期邀请不能同意");
            That(registry.Create(staleOwner, 0, "after", "after"u8.ToArray(), 20) is not null,
                "超时回收后所有者不会被自己的隐形团挡住");
            registry.Leave(staleOwner, staleOwner.Character);

            // 5. 被邀请方自己在等待期间也建了单人团：同意时两个团归并成一个，不能并存。
            var host = Make(8);
            var guest = Make(9);
            var hostParty = registry.Create(host, 0, "host", "host"u8.ToArray(), 20)!;
            That(registry.Invite(host, guest, 0) is not null, "先发出邀请再让被邀请方自己建团");
            var guestParty = registry.Create(guest, 0, "guest", "guest"u8.ToArray(), 20)!;
            var merged = registry.Respond(guest, host.Character, true);
            That(merged is { Accepted: true, Abandoned: { After: null } } abandoned &&
                abandoned.Abandoned!.Before.Key == guestParty.Key,
                "同意时撤掉被邀请方自己的单人团并交出可发布的变更");
            That(merged.Change is { After: { } target } && target.Key == hostParty.Key && target.Members.Length == 2 &&
                registry.Find(guest)?.Key == hostParty.Key && registry.Find(guestParty.Key, guest.Channel) is null &&
                registry.Count == 1,
                "归并后同一角色只属于一个团，被撤的单人团连key都不存在");
            registry.Leave(guest, guest.Character);
            registry.Leave(host, host.Character);

            // 6. 目标没有团：申请直接失败，不能给申请人凭空建团（占位只属于 mode15 邀请）。
            var loner = Make(10);
            var raidlessTarget = Make(11);
            That(registry.Invite(loner, raidlessTarget, 0) is null && registry.Find(loner) is null && registry.Count == 0,
                "目标无团时申请失败，不给申请人建出隐形团");

            // 7. 同一占位团可以同时邀请多人：拒绝一条不能撤掉还有其它邀请的团。
            var multiOwner = Make(12);
            var first = Make(13);
            var second = Make(14);
            That(registry.ReserveInvite(multiOwner, first, 0, 0, "multi", "multi"u8.ToArray(), 20, 1, 7) is not null &&
                registry.Invite(multiOwner, second, 0) is not null,
                "同一占位团可以同时发出多条邀请");
            That(registry.Respond(first, multiOwner.Character, false).Accepted && registry.Find(multiOwner) is not null,
                "拒绝一条不能撤掉仍有其它邀请的占位团");
            var secondJoin = registry.Respond(second, multiOwner.Character, true);
            That(secondJoin is { Accepted: true, Promoted: true, Change.After.Members.Length: 2 },
                "剩余邀请仍可同意并让占位团成立");
            registry.Leave(second, second.Character);
            registry.Leave(multiOwner, multiOwner.Character);
            That(registry.Count == 0, "全部用例结束不残留团");
            That(sessions.Count == 15, "用例确实使用全部独立角色夹具");
        }
        finally
        {
            foreach (var session in sessions) session.End();
            foreach (var lease in leases) lease.Dispose();
            TestFiles.DeleteDirectory(root, recursive: true);
        }
    }

    // 端到端（内存连接/真实SQLite/真实命令分派）：锁住三条入口的实际 wire 结果。
    // 关键回归：请求层只把 C2S10 body[2]==10 路由到团本 peer 流程，15 是右键菜单查询；
    // 曾经按 mode15 才建静默占位团，导致"两人都没团→邀请"直接回 00 03 0A（客户端提示对方已退出游戏）。
    public static async Task RunHandlerAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "s5a9-raid-peer-handler-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        List<GameSession> sessions = [];
        List<AccountOwners.Lease> leases = [];
        List<GameConnectionSender> senders = [];
        List<CancellationTokenSource> stops = [];
        try
        {
            var point = new Location(1, 0, 10, 10);
            var map = new TownMap("raid-peer-handler.map", [new(new(0, 0, 20, 20), [], [])], [], false, []);
            // 晚加入要落到候战区（安徒恩 19/2）：补一块真实存在的候战区域，落点由 TownCatalog.Spawn 给出。
            var towns = new TownCatalog(new() { [(1, 0)] = new(1, 0, 1, [], [], [], point, map, [], []),
                [(19, 2)] = new(19, 2, 1, [], [], [], point, map, [], []) },
                point, point, new(0, [], []), [], new Dictionary<uint, uint[]>());
            var owners = new AccountOwners();
            var repository = new CharacterRepository(Path.Combine(root, "game.db"));
            var registry = new RaidRegistry();
            var online = new OnlineSessionDirectory();
            // 门票口径：安徒恩门票 100 x1；普雷(3) 不在目录里 → 晚加入不扣票。
            var definition = new RaidDefinition(0, "synthetic/raid-peer-handler.etc", 20, 1, 1) { EntryCost = new RaidCost(100, 1) };
            var catalog = new RaidCatalog(ImmutableDictionary<byte, RaidDefinition>.Empty.Add(0, definition));
            var pieces = new EpicPieceCatalog("[piece list]\n9001 9002\n[/piece list]");
            using var log = new ServerLog(Path.Combine(root, "logs"));
            var commands = new GameCommandRegistry();
            var parties = new Game.Party.PartyService(repository);
            var raids = new RaidHandler(log, catalog, registry, online);
            // 正式接线：C2S10/11 由 PlayerInteractionHandler 按 body[2]==10 转给团本模块（15 先被菜单消费）。
            new PlayerInteractionHandler(parties, online, log, raids: raids).Register(commands);
            commands.Seal();

            HandlerPeer Make(int index, int ticket = 0, DfoServer.GameWorld.Channels.ChannelEntry? entry = null)
            {
                var owner = owners.Acquire("raid-peer-handler-" + index, () => { });
                leases.Add(owner);
                if (repository.ListRoster(owner).Length == 0)
                {
                    var character = new NewCharacter("PeerH" + index, point, point) { Level = 85, CompletedQuests = [12829, 3779] };
                    if (ticket > 0)
                        character = character with
                        {
                            Inventory = new([new InventoryItem(0, new(InventoryListType.Main, 121), new(100, ItemKind.Material, ticket))])
                        };
                    repository.Create(owner, character);
                }
                var session = new GameSession(repository, towns, owner, entry: entry ?? new(new(2, 19), 23, "[raid]"), pieces: pieces);
                sessions.Add(session); session.Select(0); session.MarkReady();
                var stream = new MemoryStream();
                var stop = new CancellationTokenSource();
                stops.Add(stop);
                var frames = new List<(byte Kind, ushort Opcode, byte[] Body)>();
                var sender = new GameConnectionSender(owner, stream, stop, 0,
                    (kind, opcode, _, body, _) => frames.Add((kind, opcode, body.ToArray())));
                senders.Add(sender);
                var context = new GameConnectionContext(new(index + 1, IPAddress.Loopback, stream, stop), owner, session, sender);
                var actor = session.CaptureRaidActor(registry)!;
                online.Register(owner, session);
                // 与 GameProtocolHandler 同一套投递入口：NOTI7/NOTI8、名册、补建团帧、失败体都走本连接发送泵。
                session.RaidPeerNoticeArrived = (recipient, peer, peerId, invite, mode) =>
                    RaidProjection.Peer(context, recipient, peer, peerId, invite, mode);
                session.RaidNoticeArrived = (change, actor) => RaidProjection.Notice(context, change, actor);
                session.RaidCreatedOnAccept = (party, actor) => RaidProjection.CreatedOnAccept(context, party, actor);
                // 晚加入者本人补帧（RAID_STATE/战斗快照/候战区迁移）；本夹具不装配 TownProjection，只验证战斗态帧。
                session.RaidLateJoinArrived = (party, actor) => RaidProjection.LateJoin(context, party, actor, town: null);
                session.RaidPeerRefused = actor =>
                    context.Sender.Post(1, (ushort)CmdPacketType.RESPONSE_PEER, PartyPackets.Failure(133, 10),
                        "raid_peer_refused", () => actor.IsCurrent);
                return new(actor, context, frames);
            }

            async Task DispatchAsync(HandlerPeer peer, CmdPacketType opcode, byte[] body)
            {
                That(await commands.DispatchAsync(peer.Context, new Packet(1, (ushort)opcode, body)) == CommandResult.Handled,
                    $"C2S{(ushort)opcode} 由团本模块处理");
                await peer.Context.Sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            // 进行中的团夹具：走真实 CommitStart 提交（Started 写入 + 开团清空邀请，与线上一致）。
            RaidParty StartParty(RaidActor leader, byte type, string title, int capacity, Guid? instance = null, byte leaderPosition = 0, params RaidActor[] extra)
            {
                var party = registry.Create(leader, type, title, System.Text.Encoding.UTF8.GetBytes(title), capacity, 1)!;
                // 普雷：开战前团长已把本人编到 11，晚加入者必须避开这个已占位。
                if (type == 3 && leaderPosition > 0)
                    That(registry.AssignPrey(leader, leader.Character, leaderPosition) is not null, title + " 普雷位置夹具");
                List<RaidActor> members = [leader];
                foreach (var actor in extra)
                {
                    That(registry.Invite(leader, actor, 0) is not null, title + " 开团前邀请夹具");
                    That(registry.Respond(actor, leader.Character, true).Accepted, title + " 开团前入团夹具");
                    members.Add(actor);
                }
                var started = new RaidStarted(instance ?? Guid.NewGuid(), DateTimeOffset.UtcNow,
                    members.Select((member, slot) => (member.Character, (byte)slot, (byte)0)).ToImmutableArray());
                // 邀请/编队都会替换 RaidParty 实例：CommitStart 按引用复验，必须重新取当前快照。
                party = registry.Find(leader)!;
                var reservations = members.Select(member => new RaidStartReservation(member, member.Session.Selected!,
                    member.Session.Selected!.Position,
                    new(member.Session.Selected!.Inventory, member.Session.Selected!.Inventory, "raid_start_fixture"))).ToImmutableArray();
                var result = registry.CommitStart(leader, party, reservations, new RaidCost(0, 0),
                    () => (started, members.Select(member => member.Session.Selected!).ToImmutableArray(), Array.Empty<Game.Party.PartyNotice>()));
                That(result.Error == 0, title + " 开团夹具提交成功");
                return registry.Find(leader)!;
            }
            static async Task DrainAsync(HandlerPeer peer) =>
                await peer.Context.Sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));

            static byte[] PeerRequest(ushort target, uint peer = 0, ushort extra = 14)
            {
                var body = new byte[13];
                BinaryPrimitives.WriteUInt16LittleEndian(body, target);
                body[2] = 10;
                BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(3), peer);
                BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(7), extra);
                return body;
            }
            static byte[] PeerResponse(ushort target)
            {
                var body = new byte[7];
                BinaryPrimitives.WriteUInt16LittleEndian(body, target);
                body[2] = 10;
                return body;
            }
            static bool Has(List<(byte Kind, ushort Opcode, byte[] Body)> frames, byte kind, ushort opcode, byte[]? body = null) =>
                frames.Any(frame => frame.Kind == kind && frame.Opcode == opcode && (body is null || frame.Body.SequenceEqual(body)));

            // (a) 两人都没团 → 邀请(mode10) → 同意 → 邀请者建团、两人入团。
            var a = Make(0);
            var b = Make(1);
            await DispatchAsync(a, CmdPacketType.REQUEST_PEER, PeerRequest(b.Actor.Character));
            await DrainAsync(b);
            That(Has(a.Frames, 1, 10, [1]), "两人都没团时邀请必须回 ACK10 成功体，不能再回 00 03 0A");
            That(b.Frames.Any(frame => frame.Kind == 0 && frame.Opcode == 7 && frame.Body.Length == 17),
                "被邀请方收到 mode10 NOTI7 17B（含疲劳/复活币/客户端自带u16尾部）");
            That(registry.Find(a.Actor) is { Members.Length: 1 } pending && registry.Count == 1 &&
                registry.List(a.Actor.Channel, 0).Length == 0 && registry.Find(pending.Key, a.Actor.Channel) is null,
                "邀请者名下先有一个不可见占位团，且只有一个");
            await DispatchAsync(b, CmdPacketType.RESPONSE_PEER, PeerResponse(a.Actor.Character));
            await DrainAsync(a);
            That(Has(b.Frames, 1, 11), "同意方收到 ACK11 成功体");
            That(registry.Count == 1 && registry.Find(a.Actor) is { Members.Length: 2 } created &&
                created.Leader == a.Actor.Character && registry.Find(b.Actor)?.Key == created.Key,
                "(a) 同意后只有一个团：邀请者是团长，两人同团");
            That(Has(a.Frames, 1, 664) && Has(a.Frames, 0, 591) && Has(b.Frames, 0, 591),
                "占位团成立时补发 ACK664/0x24F 给邀请者，入团方也收到 0x24F");
            registry.Leave(b.Actor, b.Actor.Character);
            registry.Leave(a.Actor, a.Actor.Character);
            That(registry.Count == 0, "(a) 清理后无残留团");

            // (b) 目标已有团 → 参加(mode10) → 团长同意 → 申请人入原团（不能另建第二个团）。
            var c = Make(2);
            var d = Make(3);
            var targetParty = registry.Create(c.Actor, 0, "apply", "apply"u8.ToArray(), 20)!;
            await DispatchAsync(d, CmdPacketType.REQUEST_PEER, PeerRequest(c.Actor.Character));
            That(Has(d.Frames, 1, 10, [1]), "(b) 参加申请回 ACK10 成功体");
            That(registry.Find(d.Actor) is null && registry.Count == 1, "(b) 申请阶段不给申请人建团");
            await DispatchAsync(c, CmdPacketType.RESPONSE_PEER, PeerResponse(d.Actor.Character));
            That(registry.Count == 1 && registry.Find(c.Actor) is { Members.Length: 2 } applied &&
                applied.Key == targetParty.Key && registry.Find(d.Actor)?.Key == targetParty.Key,
                "(b) 同意后申请人进入原团，团长自己的团没有被撤也没有新团");
            registry.Leave(d.Actor, d.Actor.Character);
            registry.Leave(c.Actor, c.Actor.Character);

            // (c) 邀请方自己已有团 → 邀请(mode10) → 同意 → 被邀请方入邀请方的团。
            var e = Make(4);
            var f = Make(5);
            var hostParty = registry.Create(e.Actor, 0, "host", "host"u8.ToArray(), 20)!;
            await DispatchAsync(e, CmdPacketType.REQUEST_PEER, PeerRequest(f.Actor.Character));
            await DrainAsync(f);
            That(Has(e.Frames, 1, 10, [1]), "(c) 团长邀请回 ACK10 成功体");
            That(Has(f.Frames, 0, 7) && registry.Count == 1 && registry.Find(f.Actor) is null,
                "(c) 被邀请方收到邀请且没有先建团");
            await DispatchAsync(f, CmdPacketType.RESPONSE_PEER, PeerResponse(e.Actor.Character));
            await DrainAsync(e);
            That(registry.Count == 1 && registry.Find(e.Actor) is { Members.Length: 2 } hosted &&
                hosted.Key == hostParty.Key && hosted.Leader == e.Actor.Character && registry.Find(f.Actor)?.Key == hostParty.Key,
                "(c) 同意后被邀请方进入邀请方的团，仍只有一个团");
            That(!Has(e.Frames, 1, 665) && !Has(f.Frames, 1, 665), "(c) 有团邀请路径不需要撤任何人的团");
            registry.Leave(f.Actor, f.Actor.Character);
            registry.Leave(e.Actor, e.Actor.Character);
            That(registry.Count == 0, "三条路径结束都不残留团");

            // 阶段0：申请/同意失败按原因分型，只有目标真的找不到才回 3（00 03 0A）。
            static byte[] Fail(ushort error) => PartyPackets.Failure(error, 10);
            var unknown = Make(6);
            await DispatchAsync(unknown, CmdPacketType.REQUEST_PEER, PeerRequest(60000));
            That(Has(unknown.Frames, 1, 10, Fail(3)), "目标角色不在线 → ACK10 3（对方已退出游戏），不是 19");
            unknown.Frames.Clear();

            // 队满：2/2 未开战，第三个人申请回 4（队伍人员已满）。
            var fullLeader = Make(7);
            var fullMember = Make(8);
            var fullParty = registry.Create(fullLeader.Actor, 0, "full", "full"u8.ToArray(), 2)!;
            That(registry.Invite(fullLeader.Actor, fullMember.Actor, 0) is not null && registry.Respond(fullMember.Actor, fullLeader.Actor.Character, true).Accepted &&
                registry.Find(fullLeader.Actor) is { Members.Length: 2 }, "队满夹具组成 2/2");
            var third = Make(9);
            await DispatchAsync(third, CmdPacketType.REQUEST_PEER, PeerRequest(fullLeader.Actor.Character));
            That(Has(third.Frames, 1, 10, Fail(4)), "队伍已满 → ACK10 4（队伍人员已满）");
            third.Frames.Clear();
            registry.Leave(fullMember.Actor, fullMember.Actor.Character);
            registry.Leave(fullLeader.Actor, fullLeader.Actor.Character);

            // 双方都已有团：申请回 18（对方已有队伍），不再回 3。
            var sideA = Make(10);
            var sideB = Make(11);
            registry.Create(sideA.Actor, 0, "sideA", "sideA"u8.ToArray(), 20);
            registry.Create(sideB.Actor, 0, "sideB", "sideB"u8.ToArray(), 20);
            await DispatchAsync(sideB, CmdPacketType.REQUEST_PEER, PeerRequest(sideA.Actor.Character));
            That(Has(sideB.Frames, 1, 10, Fail(18)), "双方都已有团 → ACK10 18（对方已有队伍）");
            sideB.Frames.Clear();
            registry.Leave(sideB.Actor, sideB.Actor.Character);
            registry.Leave(sideA.Actor, sideA.Actor.Character);

            // 阶段1：进行中的团（队长在候战区）可被申请、同意，并按原子事务真正入团。
            var lateBattle = new AntonRaidBattle(AntonRaidBattleTests.Script(10));
            var lateLeader = Make(12);
            var lateApplicant = Make(13, ticket: 1);
            var lateBinding = lateLeader.Actor.Session.PrepareRaidCombatStart(lateLeader.Actor, lateBattle);
            That(lateBinding is not null, "晚加入夹具：队长绑定战斗聚合");
            lateBinding!.Install();
            _ = StartParty(lateLeader.Actor, 0, "late", 12, lateBattle.Instance);
            await DispatchAsync(lateApplicant, CmdPacketType.REQUEST_PEER, PeerRequest(lateLeader.Actor.Character));
            That(Has(lateApplicant.Frames, 1, 10, [1]), "进行中的团仍可申请 → ACK10 成功（不再回 00 03 0A）");
            That(registry.Find(lateApplicant.Actor) is null, "申请阶段不给申请人建团");
            lateApplicant.Frames.Clear();
            await DispatchAsync(lateLeader, CmdPacketType.RESPONSE_PEER, PeerResponse(lateApplicant.Actor.Character));
            That(Has(lateLeader.Frames, 1, 11), "队长同意进行中的团 → ACK11 成功");
            var joined = registry.Find(lateLeader.Actor)!;
            That(joined is { Members.Length: 2, Started.Participants.Length: 2 } &&
                joined.Started!.Participants.Single(row => row.Character == lateApplicant.Actor.Character) is { Slot: 1, Squad: 1 } &&
                joined.Members.Single(member => member.Actor.Character == lateApplicant.Actor.Character) is { Slot: 1, Squad: 1 },
                "晚加入：Members 与 Started.Participants 同一事务生效，slot 避开已占位、安徒恩自动落入 1 分队");
            That(lateBattle.MemberCount == 2, "晚加入：战斗聚合里也有两人，不是半入团");
            That(lateApplicant.Actor.Session.Selected is { Position: { Town: 19, Area: 2 } }, "晚加入：落点提交到候战区 19/2");
            That(lateApplicant.Actor.Session.Selected!.Inventory.Items.Where(item => item.Core.ItemId == 100)
                .Sum(item => (long)item.Core.Count) == 0, "晚加入：门票按既有入场代价只扣一次");
            That(Has(lateApplicant.Frames, 0, 0x024F) && Has(lateApplicant.Frames, 0, 0x024B) && Has(lateApplicant.Frames, 0, 0x0256),
                "晚加入：op0/op2/op3 名册 + RAID_STATE + EntryCost 都发到入团者本连接");
            That(Has(lateApplicant.Frames, 0, 664), "晚加入：入团方收到 ACK664（CREATE_RAID 成功）");
            lateApplicant.Frames.Clear(); lateLeader.Frames.Clear();

            // 已开团且队满：第三个申请人回 4（队伍人员已满）。
            var fullStartBattle = new AntonRaidBattle(AntonRaidBattleTests.Script(10));
            var fullStartLeader = Make(14);
            var fullStartMember = Make(15);
            var fullStartBinding = fullStartLeader.Actor.Session.PrepareRaidCombatStart(fullStartLeader.Actor, fullStartBattle);
            fullStartBinding!.Install();
            _ = StartParty(fullStartLeader.Actor, 0, "fullstarted", 2, fullStartBattle.Instance, extra: [fullStartMember.Actor]);
            var overflow = Make(16, ticket: 1);
            await DispatchAsync(overflow, CmdPacketType.REQUEST_PEER, PeerRequest(fullStartLeader.Actor.Character));
            That(Has(overflow.Frames, 1, 10, Fail(4)), "进行中的团已满 → ACK10 4（队伍人员已满）");
            overflow.Frames.Clear();

            // 无票：申请允许，同意在门票事务处拒绝并整体回滚（名册/战斗/背包都不变），回 19 不是 3。
            var noTicketBattle = new AntonRaidBattle(AntonRaidBattleTests.Script(10));
            var noTicketLeader = Make(17);
            var noTicketApplicant = Make(18);
            var noTicketBinding = noTicketLeader.Actor.Session.PrepareRaidCombatStart(noTicketLeader.Actor, noTicketBattle);
            noTicketBinding!.Install();
            _ = StartParty(noTicketLeader.Actor, 0, "noticket", 12, noTicketBattle.Instance);
            await DispatchAsync(noTicketApplicant, CmdPacketType.REQUEST_PEER, PeerRequest(noTicketLeader.Actor.Character));
            That(Has(noTicketApplicant.Frames, 1, 10, [1]), "无票不影响申请（申请阶段不扣票）");
            noTicketApplicant.Frames.Clear();
            await DispatchAsync(noTicketLeader, CmdPacketType.RESPONSE_PEER, PeerResponse(noTicketApplicant.Actor.Character));
            That(Has(noTicketLeader.Frames, 1, 11, Fail(19)), "无票同意 → ACK11 19（对方无法加入队伍），不是 3");
            var noTicketParty = registry.Find(noTicketLeader.Actor)!;
            That(noTicketParty is { Members.Length: 1, Started.Participants.Length: 1 } && noTicketBattle.MemberCount == 1,
                "无票失败整体回滚：名册/Participants/战斗都不留下半入团");
            noTicketLeader.Frames.Clear();

            // 跨频道申请：同类型频道但 ChannelIdentity 不同 → 19（对方无法加入队伍），不是 3。
            var crossLeader = Make(19);
            var crossApplicant = Make(20, entry: new(new(3, 19), 23, "[raid]"));
            _ = registry.Create(crossLeader.Actor, 0, "cross", "cross"u8.ToArray(), 20);
            await DispatchAsync(crossApplicant, CmdPacketType.REQUEST_PEER, PeerRequest(crossLeader.Actor.Character));
            That(Has(crossApplicant.Frames, 1, 10, Fail(19)), "跨频道申请 → ACK10 19，仍不是 3（698）");
            crossApplicant.Frames.Clear();

            // 申请竞态：申请已到时团长开团（CommitStart 清空待回应邀请），随后点同意必须回 19/4，绝不能回 3。
            var raceLeader = Make(21);
            var raceApplicant = Make(22);
            var raceParty = registry.Create(raceLeader.Actor, 0, "race", "race"u8.ToArray(), 20)!;
            await DispatchAsync(raceApplicant, CmdPacketType.REQUEST_PEER, PeerRequest(raceLeader.Actor.Character));
            That(Has(raceApplicant.Frames, 1, 10, [1]), "竞态夹具：申请先到");
            raceApplicant.Frames.Clear();
            var raceCharacter = raceLeader.Actor.Session.Selected!;
            var raceStart = new RaidStarted(Guid.NewGuid(), DateTimeOffset.UtcNow, [(raceLeader.Actor.Character, (byte)0, (byte)0)]);
            That(registry.CommitStart(raceLeader.Actor, raceParty,
                [new RaidStartReservation(raceLeader.Actor, raceCharacter, raceCharacter.Position,
                    new(raceCharacter.Inventory, raceCharacter.Inventory, "race_fixture"))], new RaidCost(0, 0),
                () => (raceStart, [raceCharacter], Array.Empty<Game.Party.PartyNotice>())).Error == 0,
                "竞态夹具：申请期间开团");
            await DispatchAsync(raceLeader, CmdPacketType.RESPONSE_PEER, PeerResponse(raceApplicant.Actor.Character));
            That(Has(raceLeader.Frames, 1, 11, Fail(19)), "申请期间开团 → 同意回 19，不是 3");
            var raceAfter = registry.Find(raceLeader.Actor)!;
            That(raceAfter is { Members.Length: 1, Started.Participants.Length: 1 }, "竞态下不写 Members，名册保持 1/20");
            raceLeader.Frames.Clear();

            // 普雷：晚加入自动分配空 PreyPosition（squad*10+seat），Squad 必须与十位一致。
            var preyBattle = new AntonRaidBattle(AntonRaidBattleTests.Script(10));
            var preyLeader = Make(23, entry: new(new(2, 19), 50, "[prey]"));
            var preyApplicant = Make(24, entry: new(new(2, 19), 50, "[prey]"));
            var preyBinding = preyLeader.Actor.Session.PrepareRaidCombatStart(preyLeader.Actor, preyBattle);
            preyBinding!.Install();
            _ = StartParty(preyLeader.Actor, 3, "prey", 12, preyBattle.Instance, leaderPosition: 11);
            await DispatchAsync(preyApplicant, CmdPacketType.REQUEST_PEER, PeerRequest(preyLeader.Actor.Character));
            That(Has(preyApplicant.Frames, 1, 10, [1]), "普雷进行中的团可申请");
            preyApplicant.Frames.Clear();
            await DispatchAsync(preyLeader, CmdPacketType.RESPONSE_PEER, PeerResponse(preyApplicant.Actor.Character));
            var preyJoined = registry.Find(preyLeader.Actor)!;
            var preyEntrant = preyJoined.Members.Single(member => member.Actor.Character == preyApplicant.Actor.Character);
            That(preyEntrant is { Slot: 1, Squad: 1, PreyPosition: 12 },
                "普雷晚加入自动分配空 PreyPosition=12、Squad=1（不用团长开战后补编队）");
            That(preyJoined.Started!.Participants.Single(row => row.Character == preyApplicant.Actor.Character) is { Slot: 1, Squad: 1 },
                "普雷 Participants 的分队与 PreyPosition 十位一致");
            preyLeader.Frames.Clear();

            // 收尾：已开团后团长不能踢人，按成员本人退团清理（self-leave 不受 Started 限制）。
            foreach (var leader in new[] { lateLeader, fullStartLeader, noTicketLeader, crossLeader, raceLeader, preyLeader })
            {
                if (registry.Find(leader.Actor) is not { } cleanup) continue;
                foreach (var member in cleanup.Members.ToArray()) registry.Leave(member.Actor, member.Actor.Character);
            }
            That(registry.Count == 0, "阶段1用例结束不残留进行中的团");
        }
        finally
        {
            foreach (var sender in senders) await sender.DisposeAsync();
            foreach (var stop in stops) stop.Dispose();
            foreach (var session in sessions) session.End();
            foreach (var lease in leases) lease.Dispose();
            TestFiles.DeleteDirectory(root, recursive: true);
        }
    }

    sealed record HandlerPeer(RaidActor Actor, GameConnectionContext Context,
        List<(byte Kind, ushort Opcode, byte[] Body)> Frames);

    sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        DateTimeOffset value = now;
        public override DateTimeOffset GetUtcNow() => value;
        public void Advance(TimeSpan delta) => value += delta;
    }
}
