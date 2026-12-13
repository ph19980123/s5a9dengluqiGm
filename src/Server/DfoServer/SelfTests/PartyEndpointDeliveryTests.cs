using System.Buffers.Binary;
using System.Net;
using DfoServer.Game.Accounts;
using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Channels;
using DfoServer.GameWorld.Towns;
using DfoServer.Network;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using DfoServer.Testing;

namespace DfoServer;

// 队伍端点/名册/主机下发时序：按去壳客户端判据（NOTI11=0x023CDD80 在 FindActor 查不到时整项静默丢弃）
// 固定为「02(如需) → 153 全员实时 → 11 全员端点 → 09 action0 全量名册 → 26 主机」，每名成员各一份，
// 成员集合变化只发一次、不周期补发；退出者只收 09 action3，不收四连。
internal static class PartyEndpointDeliveryTests
{
    public static async Task RunAsync()
    {
        int before = TestCheck.Count;
        string root = Path.Combine(Path.GetTempPath(), "s5a9-party-endpoint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var point = new Location(1, 0, 10, 10);
            var map = new TownMap("party-endpoint.map", [new(new(0, 0, 20, 20), [], [])], [], false, []);
            var towns = new TownCatalog(new() { [(1, 0)] = new(1, 0, 1, [], [], [], point, map, [], []) },
                point, point, new(0, [], []), [], new Dictionary<uint, uint[]>());
            var repository = new CharacterRepository(Path.Combine(root, "game.db"));
            var owners = new AccountOwners();
            var leases = new List<AccountOwners.Lease>();
            var sessions = new GameSession[3];
            var clients = new Client[3];
            try
            {
                for (int index = 0; index < sessions.Length; index++)
                {
                    var lease = owners.Acquire("party-endpoint-" + index, () => { });
                    leases.Add(lease);
                    repository.Create(lease, new("Endpoint" + index, point, point));
                    sessions[index] = new GameSession(repository, towns, lease);
                    sessions[index].Select(0);
                    sessions[index].MarkReady();
                    // 三名成员都已上报 CMD2 端点；11 的 count 必须等于名册人数而不是“有端点的人数”。
                    sessions[index].SetPartyEndpoint(new PartyEndpoint(0,
                        BinaryPrimitives.ReadUInt32LittleEndian(IPAddress.Parse("10.0.0." + (index + 1)).GetAddressBytes()),
                        BinaryPrimitives.ReadUInt32LittleEndian(IPAddress.Parse("192.168.8." + (index + 1)).GetAddressBytes()),
                        checked((ushort)(31000 + index)), 1400));
                    sessions[index].SetPeerAccount(checked(1000u + (uint)index));
                    clients[index] = new Client(lease, sessions[index]);
                }
                var orders = new List<string>();
                var parties = new PartyService(repository, inviteAntiEvil: _ => 0,
                    deliveryLog: (kind, detail) =>
                    {
                        if (kind == "party_delivery_order" &&
                            detail.GetType().GetProperty("Order")?.GetValue(detail) is string order)
                            orders.Add(order);
                    });
                TestCheck.That(parties.Invite(sessions[0], sessions[1], 1).Accepted &&
                    parties.Respond(sessions[1], sessions[0].Selected!.Id, 2, true).Accepted,
                    "端点时序夹具先建立双人队");
                clients[0].Clear(); clients[1].Clear();
                orders.Clear();

                // 1. 第三人加入：每一名在队成员各收一份四连，且 11 在两个 02 之后、count=3。
                var invite = parties.Invite(sessions[0], sessions[2], 3);
                var joined = parties.Respond(sessions[2], sessions[0].Selected!.Id, 4, true);
                TestCheck.That(invite.Accepted && joined.Accepted, "第三人接受邀请提交真实三人队");
                CheckRecipients(joined.Notices);
                // 顺序契约：Joined(02) 必须排在同一接收者的 Updated(153/11/9/26) 之前入队。
                CheckActorBeforeSync(joined.Notices);
                parties.Publish(joined.Notices);
                await DrainAll(clients);
                for (int index = 0; index < clients.Length; index++)
                {
                    // 邀请者额外收 Accepted 的 02+08（官方接受通知），01 不是四连；先只核对四连部分。
                    var frames = index == 0 ? clients[index].Frames.Take(6).ToList() : clients[index].Frames;
                    CheckJoin(frames, expectedMembers: 3, expectedActorFrames: 2,
                        label: "第三人加入后成员" + index);
                    if (index == 0)
                        TestCheck.That(clients[index].Frames.Skip(6).Select(frame => frame.Opcode).SequenceEqual(new[]
                            {
                                (ushort)NotiPacketType.USERINFO, (ushort)NotiPacketType.RESPONSE_PEER
                            }), "邀请者在四连之后才收接受通知 02+08");
                    clients[index].Clear();
                }
                TestCheck.That(orders.Count == 3, "party_delivery_order 为每名接收者各写一条");
                CheckDeliveryOrder(orders, "02,02,99,0B,09,1A");

                // 2. 一名成员退出：剩下两人各收一次四连，退出者只收 action3 名册删除。
                var leave = parties.Leave(sessions[2]);
                parties.Publish(leave.Notices);
                await DrainAll(clients);
                TestCheck.That(leave.Notices.Count(n => n.Kind == PartyNoticeKind.Removed) == 1 &&
                    leave.Notices.Count(n => n.Kind == PartyNoticeKind.Updated) == 2,
                    "退出事件只删除本人并为两名留下成员各生成一条成员集合变化");
                CheckLeave(clients[0].Frames, expectedMembers: 2, "退出后成员0");
                CheckLeave(clients[1].Frames, expectedMembers: 2, "退出后成员1");
                CheckRemoved(clients[2].Frames);
                for (int index = 0; index < clients.Length; index++) clients[index].Clear();

                // 3. 普通城镇换区：本人客户端重建场景后，先补异区队友的 Actor，再收 153/11/9/26；
                //    11 必须在 02 之后，否则客户端 0x023CDE19 查不到 Actor 会整项丢弃且不会重问。
                var scene = parties.SceneChanged(sessions[0], sceneActors: true);
                TestCheck.That(scene.Length == 1 && ReferenceEquals(scene[0].Recipient.Actor.Session, sessions[0]),
                    "普通换区只恢复切区者的队伍栏，不向仍持有其 Actor 的队友重投");
                orders.Clear();
                parties.Publish(scene);
                await DrainAll(clients);
                CheckScene(clients[0].Frames, expectedMembers: 2, absentMembers: 1);
                TestCheck.That(clients[1].Frames.Count == 0 && clients[2].Frames.Count == 0,
                    "换区通知不误发给队友或已退出成员");
                TestCheck.That(orders is ["02,99,0B,09,1A"], "换区的 party_delivery_order 为 02→153→11→09→26");
                for (int index = 0; index < clients.Length; index++) clients[index].Clear();

                // 4. 线上反序场景回归：服务端判定「同屏」时也必须先发 02。
                //    2026-11-28 09:27:35 线上加入者先收 153→11→9→26、之后才收 02(party_actor)，
                //    客户端 FindActor 查不到就让整项 11 静默丢弃，面板永久「连接中」。
                foreach (var client in clients) client.Context.SharesTownScene = (_, _) => true;
                var sameSceneInvite = parties.Invite(sessions[0], sessions[2], 5);
                var sameSceneJoin = parties.Respond(sessions[2], sessions[0].Selected!.Id, 6, true);
                TestCheck.That(sameSceneInvite.Accepted && sameSceneJoin.Accepted, "同屏第三人重新加入提交三人队");
                orders.Clear();
                parties.Publish(sameSceneJoin.Notices);
                await DrainAll(clients);
                for (int index = 0; index < clients.Length; index++)
                {
                    var frames = index == 0 ? clients[index].Frames.Take(6).ToList() : clients[index].Frames;
                    CheckJoin(frames, expectedMembers: 3, expectedActorFrames: 2, label: "同屏加入成员" + index);
                    clients[index].Clear();
                }
                TestCheck.That(orders.Count == 3 &&
                    orders.All(order => order.StartsWith("02,02,99,0B,09,1A", StringComparison.Ordinal)),
                    "同屏也必须每名接收者先收两个 02 再收四连: " + string.Join(" | ", orders));

                // 5. 跨频道成员：02 只进客户端跨频道缓存，FindActor 查不到，整项 11 必丢。
                //    这种接收者不发 11（发了也是丢），153/9/26 仍发；跨区（同频道不同城镇）不在此列。
                var current = parties.Current(sessions[0])!;
                var foreign = current.Members[0] with
                {
                    Identity = current.Members[0].Identity with { Channel = new ChannelIdentity(9, 9) }
                };
                var crossChannel = current with { Members = [foreign, .. current.Members.Skip(1)] };
                TestCheck.That(foreign.Identity.Channel != current.Members[1].Identity.Channel, "跨频道夹具频道不同");
                orders.Clear();
                parties.Publish([new PartyNotice(PartyNoticeKind.Updated, current.Members[1], Party: crossChannel)]);
                await DrainAll(clients);
                TestCheck.That(clients[1].Frames.Select(frame => frame.Opcode).SequenceEqual(new[]
                {
                    (ushort)NotiPacketType.PARTY_MEMBER_REALTIME_INFO,
                    (ushort)NotiPacketType.PARTY_INFO,
                    (ushort)NotiPacketType.UDP_HOST
                }), "跨频道成员不可解析时不发 11，只发 153/9/26: " +
                    string.Join(",", clients[1].Frames.Select(frame => frame.Opcode)));
                TestCheck.That(orders is ["99,09,1A"], "party_delivery_order 如实记录缺少 11");
            }
            finally
            {
                foreach (var client in clients) if (client is not null) await client.DisposeAsync();
                foreach (var lease in leases) lease.Dispose();
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine($"PASS {TestCheck.Count - before} party endpoint delivery assertions");
    }

    // party_delivery_order 必须按接收者记录 02… → 153 → 11 → 09 → 26；邀请者另有接受通知 02+08。
    static void CheckDeliveryOrder(IReadOnlyList<string> orders, string sync)
    {
        Console.WriteLine("party_delivery_order: " + string.Join(" | ", orders));
        TestCheck.That(orders.Count(order => order == sync) == 2 &&
            orders.Count(order => order == sync + ",02,08") == 1,
            "party_delivery_order 按接收者记录 02…→153→11→09→26: " + string.Join(" | ", orders));
    }

    static async Task DrainAll(Client[] clients)
    {
        foreach (var client in clients) await client.DrainAsync();
    }

    static void CheckRecipients(IReadOnlyList<PartyNotice> notices)
    {
        var updated = notices.Where(n => n.Kind == PartyNoticeKind.Updated).ToArray();
        TestCheck.That(updated.Length == 3 && updated.Select(n => n.Recipient.Actor.Session).Distinct().Count() == 3,
            "成员集合变化为每一名在队成员各生成一条 Updated 四连，不只发给新加入者");
        var joined = notices.Where(n => n.Kind == PartyNoticeKind.Joined).ToArray();
        TestCheck.That(joined.Length == 9 && joined.GroupBy(n => n.Recipient.Actor.Session)
                .All(group => group.Select(n => n.Peer!.Actor.Session).Distinct().Count() == 3),
            "每一名接收者都先收到全员 02 Actor（三人队 3×3）");
    }

    // 同一接收者的 02 必须先于 99/0B/09/1A：Respond 先追加全部 Joined 再追加 Updated，不能颠倒。
    static void CheckActorBeforeSync(IReadOnlyList<PartyNotice> notices)
    {
        foreach (var recipient in notices.Select(n => n.Recipient.Actor.Session).Distinct())
        {
            var own = notices.Where(n => ReferenceEquals(n.Recipient.Actor.Session, recipient)).ToArray();
            int lastJoined = Array.FindLastIndex(own, n => n.Kind == PartyNoticeKind.Joined);
            int firstUpdated = Array.FindIndex(own, n => n.Kind == PartyNoticeKind.Updated);
            TestCheck.That(lastJoined >= 0 && firstUpdated > lastJoined,
                "02 Joined 全部排在 153/11/9/26 的 Updated 之前");
        }
    }

    static void CheckJoin(List<Frame> frames, int expectedMembers, int expectedActorFrames, string label)
    {
        TestCheck.That(frames.Count == expectedActorFrames + 4, label + "：只发 02(如需)+四连，不重复补发");
        TestCheck.That(frames.Take(expectedActorFrames).All(frame => frame.Opcode == (ushort)NotiPacketType.USERINFO) &&
            frames.Skip(expectedActorFrames).Select(frame => frame.Opcode).SequenceEqual(new[]
            {
                (ushort)NotiPacketType.PARTY_MEMBER_REALTIME_INFO,
                (ushort)NotiPacketType.USER_UDP_IP_PORT,
                (ushort)NotiPacketType.PARTY_INFO,
                (ushort)NotiPacketType.UDP_HOST
            }), label + "：顺序严格为 02… → 153 → 11 → 9 → 26");
        CheckSync(frames.Skip(expectedActorFrames).ToArray(), expectedMembers, label);
        for (int index = 0; index < expectedActorFrames; index++)
            TestCheck.That(U16(frames[index].Body, 121) is not 0, label + "：02 是真实成员 Actor（116B 身份态后的角色号非零）");
    }

    static void CheckLeave(List<Frame> frames, int expectedMembers, string label)
    {
        TestCheck.That(frames.Count == 4, label + "：成员退出只收一次四连");
        TestCheck.That(frames.Select(frame => frame.Opcode).SequenceEqual(new[]
        {
            (ushort)NotiPacketType.PARTY_MEMBER_REALTIME_INFO,
            (ushort)NotiPacketType.USER_UDP_IP_PORT,
            (ushort)NotiPacketType.PARTY_INFO,
            (ushort)NotiPacketType.UDP_HOST
        }), label + "：退出后仍为 153 → 11 → 9 → 26");
        CheckSync(frames, expectedMembers, label);
        TestCheck.That(frames[2].Body[9] == 0, label + "：名册是 action0 全量而不是增量");
    }

    static void CheckRemoved(List<Frame> frames)
    {
        TestCheck.That(frames.Count == 1 && frames[0].Opcode == (ushort)NotiPacketType.PARTY_INFO &&
            frames[0].Body.Length == 11 && frames[0].Body[9] == 3,
            "退出者只收 09 action3 名册删除，不再收 153/11/26");
    }

    static void CheckScene(List<Frame> frames, int expectedMembers, int absentMembers)
    {
        TestCheck.That(frames.Count == absentMembers + 4, "换区只补不在新场景的队友 Actor，再发四连");
        TestCheck.That(frames.Take(absentMembers).All(frame => frame.Opcode == (ushort)NotiPacketType.USERINFO),
            "换区的 02 必须在 11 之前");
        CheckSync(frames.Skip(absentMembers).ToArray(), expectedMembers, "换区");
    }

    static void CheckSync(IReadOnlyList<Frame> frames, int expectedMembers, string label)
    {
        TestCheck.That(frames[1].Opcode == (ushort)NotiPacketType.USER_UDP_IP_PORT &&
            frames[2].Opcode == (ushort)NotiPacketType.PARTY_INFO &&
            frames[3].Opcode == (ushort)NotiPacketType.UDP_HOST,
            label + "：四连顺序为 153 → 11 → 9 → 26");
        byte[] endpoints = frames[1].Body;
        TestCheck.That(endpoints[0] == expectedMembers && endpoints.Length == 1 + expectedMembers * 22,
            label + "：11 的 count 为全员且每项 22B");
        byte[] roster = frames[2].Body;
        TestCheck.That(roster[9] == 0, label + "：09 为 action0 全量名册");
        TestCheck.That(frames[3].Body is [0], label + "：26 为真实队长槽0");
    }

    static ushort U16(byte[] body, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(offset));

    internal sealed record Frame(ushort Opcode, byte[] Body, string Action);

    internal sealed class Client : IAsyncDisposable
    {
        readonly CancellationTokenSource stop = new();
        readonly MemoryStream stream = new();
        readonly GameConnectionSender sender;
        public GameSession Session { get; }
        public GameConnectionContext Context { get; }
        public List<Frame> Frames { get; } = [];

        public Client(AccountOwners.Lease owner, GameSession session)
        {
            Session = session;
            sender = new GameConnectionSender(owner, stream, stop, 0,
                (_, opcode, _, body, action) => Frames.Add(new(opcode, body.ToArray(), action)));
            Context = new GameConnectionContext(new(1, IPAddress.Loopback, stream, stop), owner, session, sender);
            // 走真实 Publish → PartyNoticeArrived 路径，顺带覆盖 party_delivery_order。
            session.PartyNoticeArrived = notice => PartyProjection.Notice(Context, notice);
            // 只让本人与自己同场景：其余成员需要 02 才能被客户端的 FindActor 找到。
            Context.SharesTownScene = (first, second) => first == second;
        }

        public Task DrainAsync() => sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));

        public void Clear() => Frames.Clear();

        public async ValueTask DisposeAsync()
        {
            await sender.DisposeAsync();
            stop.Dispose();
            stream.Dispose();
        }
    }
}
