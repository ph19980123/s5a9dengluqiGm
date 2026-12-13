using System.Buffers.Binary;
using System.Net;
using DfoServer.Game.Accounts;
using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Builders;
using DfoServer.Network.Handlers;
using DfoServer.Network.Protocol;
using DfoServer.Network.Projection;
using DfoServer.Persistence;
using DfoServer.Testing;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

// 「外人向普通队员申请加入」的官方语义回归（C2S 0x0A 13B mode0，不是攻坚队 mode10）：
//   exe 0x02D98A80 没有「邀请者/被申请者必须是队长」判定（0x02D992DE..0x02D99366 组 13B：
//   target u16 / mode u8 / peer u32 / extra u16 / 0 u32，0x02D97900 组 C2S11 7B）；
//   参考服 ref-teleport.txt 84.939 外人申请目标队员 B → 85.170 服务端把 NOTI7 17B 直发 B 本人
//   （发件人 u16 / mode0 / peer u32 / 疲劳 u16 / 虚弱 u16 / 抗魔 u16 / 0 u32），
//   92.255 B 回 C2S11 7B → 92.338 ACK11 4B 01..、92.339 给申请者 NOTI8 7B，随后双方各收四连。
// 这里锁住：申请发给谁谁审核（不转队长）、普通队员同意即入队且队长不变、四连顺序、
// 拒绝/过期/队满(4)/已有队(18)/目标不在线(3) 的错误码。
internal static class PartyApplyToMemberTests
{
    public static async Task RunCore()
    {
        int before = TestCheck.Count;
        string root = Path.Combine(Path.GetTempPath(), "s5a9-party-apply-member-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var peers = new List<Peer>();
        var leases = new List<AccountOwners.Lease>();
        try
        {
            var point = new Location(1, 0, 10, 10);
            var map = new TownMap("party-apply.map", [new(new(0, 0, 20, 20), [], [])], [], false, []);
            var towns = new TownCatalog(new() { [(1, 0)] = new(1, 0, 1, [], [], [], point, map, [], []) },
                point, point, new(0, [], []), [], new Dictionary<uint, uint[]>());
            var repository = new CharacterRepository(Path.Combine(root, "game.db"));
            var owners = new AccountOwners();
            var online = new OnlineSessionDirectory();
            using var log = new ServerLog(Path.Combine(root, "logs"));
            var clock = new Clock(new DateTimeOffset(2026, 11, 28, 0, 0, 0, TimeSpan.Zero));
            var orders = new List<string>();
            var parties = new PartyService(repository, clock, inviteAntiEvil: _ => 0,
                deliveryLog: (kind, detail) =>
                {
                    if (kind == "party_delivery_order" &&
                        detail.GetType().GetProperty("Order")?.GetValue(detail) is string order)
                        orders.Add(order);
                });
            var commands = new GameCommandRegistry();
            // 正式接线：C2S10/11 body[2]==0 走普通队伍；本夹具不装配团本/交易/城镇扩展。
            new PlayerInteractionHandler(parties, online, log).Register(commands);
            commands.Seal();

            for (int index = 0; index < 7; index++)
            {
                var lease = owners.Acquire("party-apply-" + index, () => { });
                leases.Add(lease);
                repository.Create(lease, new("Apply" + index, point, point));
                var session = new GameSession(repository, towns, lease);
                session.Select(0);
                session.MarkReady();
                // 11 端点包按“有端点的人数”写 count；每名成员都登记，四连才完整。
                session.SetPartyEndpoint(new PartyEndpoint(0,
                    BinaryPrimitives.ReadUInt32LittleEndian(IPAddress.Parse("10.9.0." + (index + 1)).GetAddressBytes()),
                    BinaryPrimitives.ReadUInt32LittleEndian(IPAddress.Parse("192.168.9." + (index + 1)).GetAddressBytes()),
                    checked((ushort)(32000 + index)), 1400));
                session.SetPeerAccount(checked(3000u + (uint)index));
                online.Register(lease, session);
                peers.Add(new Peer(index + 1, lease, session));
            }

            var leader = peers[0];
            var member = peers[1];
            var applicant = peers[2];
            var decliner = peers[3];
            var late = peers[4];
            var fill = peers[5];
            var overflow = peers[6];

            async Task DrainAll()
            {
                foreach (var peer in peers) await peer.DrainAsync();
            }
            async Task Dispatch(Peer peer, CmdPacketType opcode, byte[] body)
            {
                That(await commands.DispatchAsync(peer.Context, new Packet(1, (ushort)opcode, body)) == CommandResult.Handled,
                    $"C2S{(ushort)opcode} 由队伍模块处理");
                await DrainAll();
            }
            void ClearAll()
            {
                foreach (var peer in peers) peer.Clear();
                orders.Clear();
            }
            async Task FormParty(Peer host, Peer guest, uint peerId)
            {
                ClearAll();
                await Dispatch(host, CmdPacketType.REQUEST_PEER, Request(guest.Session.Selected!.Id, peerId));
                That(Has(host, 1, CmdPacketType.REQUEST_PEER, [1]), "夹具邀请回 ACK10 01");
                That(Has(guest, 0, NotiPacketType.REQUEST_PEER), "夹具被邀请方收 NOTI7");
                ClearAll();
                await Dispatch(guest, CmdPacketType.RESPONSE_PEER, Accept(host.Session.Selected!.Id, 0));
                That(Has(guest, 1, CmdPacketType.RESPONSE_PEER, PartyPackets.Response(host.Session.Selected!.Id)),
                    "夹具同意回 ACK11 4B");
                ClearAll();
            }

            // 夹具：L(slot0) + M(slot1) 的双人队，M 是普通队员。
            await FormParty(leader, member, 1);
            That(parties.Current(leader.Session) is { Members.Length: 2, Leader: 0 } fixture,
                "夹具队伍为普通队员场景");

            // 1) 外人 A 向普通队员 M 申请：C2S10 13B mode0，NOTI7 直达 M 本人，不转队长。
            ClearAll();
            await Dispatch(applicant, CmdPacketType.REQUEST_PEER, Request(member.Session.Selected!.Id, 0x11223344));
            That(Has(applicant, 1, CmdPacketType.REQUEST_PEER, [1]), "申请方 ACK10 只有 01（mode0）");
            var notice = member.Frames.Where(frame => frame.Kind == 0 && frame.Opcode == (ushort)NotiPacketType.REQUEST_PEER).ToArray();
            That(notice.Length == 1 && notice[0].Body.Length == 17 &&
                U16(notice[0].Body, 0) == applicant.Session.Selected!.Id && notice[0].Body[2] == 0 &&
                BinaryPrimitives.ReadUInt32LittleEndian(notice[0].Body.AsSpan(3)) == 0x11223344,
                "NOTI7 17B 直达被申请的队员本人：[source u16][mode0][peer u32][疲劳/虚弱/抗魔 u16][0 u32]");
            That(!Has(leader, 0, NotiPacketType.REQUEST_PEER), "不转队长：队长收不到任何 NOTI7");
            That(parties.Current(leader.Session) is { Members.Length: 2 }, "申请阶段不改变目标队伍");

            // 2) 该队员本人同意：申请人并入目标队，队长仍是 L，申请人占 slot2。
            ClearAll();
            await Dispatch(member, CmdPacketType.RESPONSE_PEER, Accept(applicant.Session.Selected!.Id, 0));
            That(Has(member, 1, CmdPacketType.RESPONSE_PEER, PartyPackets.Response(applicant.Session.Selected!.Id)),
                "队员同意回 ACK11 4B（01 + 申请人 u16 + mode0）");
            That(parties.Current(leader.Session) is { Members.Length: 3, Leader: 0 } applied &&
                applied.Members.Single(m => ReferenceEquals(m.Actor.Session, applicant.Session)).Slot == 2,
                "普通队员同意即可入队：申请人是 slot2，队长仍为原队长");
            var memberApply = member.Frames.Skip(1).ToArray();
            var leaderApply = leader.Frames.ToArray();
            var applicantApply = applicant.Frames.ToArray();
            CheckJoin(memberApply, 3, 2, "同意方M");
            CheckJoin(leaderApply, 3, 2, "队长L");
            That(applicantApply.Length == 8 && applicantApply.Take(6).Select(frame => frame.Opcode)
                    .SequenceEqual(memberApply.Take(6).Select(frame => frame.Opcode)) &&
                applicantApply[6].Opcode == (ushort)NotiPacketType.USERINFO &&
                applicantApply[7].Opcode == (ushort)NotiPacketType.RESPONSE_PEER &&
                U16(applicantApply[7].Body, 0) == member.Session.Selected!.Id && applicantApply[7].Body[2] == 0,
                "申请人四连之后另收接受通知 02+NOTI8（mode0）：" + string.Join(",", applicantApply.Select(frame => frame.Opcode)));
            CheckJoin(applicantApply.Take(6).ToArray(), 3, 2, "申请人A");
            That(orders.Count(order => order == "02,02,99,0B,09,1A") == 2 &&
                orders.Count(order => order == "02,02,99,0B,09,1A,02,08") == 1,
                "party_delivery_order：队长/队员 02,02→四连，申请人四连后 02,08: " + string.Join(" | ", orders));

            // 3) 队员拒绝：队伍不变，申请方收 ACK11 133，拒绝方不收四连。
            ClearAll();
            await Dispatch(decliner, CmdPacketType.REQUEST_PEER, Request(member.Session.Selected!.Id, 7));
            ClearAll();
            await Dispatch(member, CmdPacketType.RESPONSE_PEER, Decline(decliner.Session.Selected!.Id));
            That(parties.Current(leader.Session) is { Members.Length: 3 }, "队员拒绝后队伍不变");
            That(Has(decliner, 1, CmdPacketType.RESPONSE_PEER, PartyPackets.Failure(133)),
                "拒绝时申请方收 ACK11 133（组队邀请被拒）");
            That(member.Frames.Count == 0, "拒绝方不产生四连");
            ClearAll();

            // 4) 过期：超过 30 秒后队员同意回 ACK11 19，不入队。
            await Dispatch(late, CmdPacketType.REQUEST_PEER, Request(member.Session.Selected!.Id, 9));
            ClearAll();
            clock.Advance(TimeSpan.FromSeconds(31));
            await Dispatch(member, CmdPacketType.RESPONSE_PEER, Accept(late.Session.Selected!.Id, 0));
            That(Has(member, 1, CmdPacketType.RESPONSE_PEER, PartyPackets.Failure(19)),
                "过期后队员同意回 ACK11 19（对方无法加入队伍）");
            That(parties.Current(leader.Session) is { Members.Length: 3 }, "过期申请不改变队伍");

            // 5) 队满：四人队时外人向普通队员申请回 ACK10 4。
            await FormParty(leader, fill, 11);
            That(parties.Current(leader.Session) is { Members.Length: 4 }, "夹具补满四人队");
            ClearAll();
            await Dispatch(overflow, CmdPacketType.REQUEST_PEER, Request(member.Session.Selected!.Id, 13));
            That(Has(overflow, 1, CmdPacketType.REQUEST_PEER, PartyPackets.Failure(4)), "队满回 ACK10 4");
            That(parties.Current(leader.Session) is { Members.Length: 4 }, "队满申请不改变队伍");

            // 6) 已有队：申请人自己在别的队伍时回 ACK10 18。
            await FormParty(late, decliner, 15);
            ClearAll();
            await Dispatch(late, CmdPacketType.REQUEST_PEER, Request(member.Session.Selected!.Id, 17));
            That(Has(late, 1, CmdPacketType.REQUEST_PEER, PartyPackets.Failure(18)),
                "双方各有队伍回 ACK10 18，而不是误导性的 4/19");

            // 7) 目标角色真的不在线才回 3。
            ClearAll();
            await Dispatch(overflow, CmdPacketType.REQUEST_PEER, Request(60000, 19));
            That(Has(overflow, 1, CmdPacketType.REQUEST_PEER, PartyPackets.Failure(3)), "目标不在线回 ACK10 3");
        }
        finally
        {
            foreach (var peer in peers) await peer.DisposeAsync();
            foreach (var lease in leases) lease.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(root, true);
        }
        Console.WriteLine($"PASS {TestCheck.Count - before} party apply-to-member assertions");
    }

    static byte[] Request(ushort target, uint peer)
    {
        var body = new byte[13];
        BinaryPrimitives.WriteUInt16LittleEndian(body, target);
        body[2] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(3), peer);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(7), 14);
        return body;
    }

    static byte[] Accept(ushort target, uint peer)
    {
        var body = new byte[7];
        BinaryPrimitives.WriteUInt16LittleEndian(body, target);
        body[2] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(3), peer);
        return body;
    }

    // C2S 11 的拒绝体：7B 主体 + u16 0x0085。
    static byte[] Decline(ushort target)
    {
        var body = new byte[9];
        BinaryPrimitives.WriteUInt16LittleEndian(body, target);
        body[2] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(7), 0x85);
        return body;
    }

    static bool Has(Peer peer, byte kind, CmdPacketType opcode, byte[]? body = null) =>
        peer.Frames.Any(frame => frame.Kind == kind && frame.Opcode == (ushort)opcode &&
            (body is null || frame.Body.SequenceEqual(body)));

    static bool Has(Peer peer, byte kind, NotiPacketType opcode) =>
        peer.Frames.Any(frame => frame.Kind == kind && frame.Opcode == (ushort)opcode);

    // 32 位小端读角色号等字段。
    static ushort U16(byte[] body, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(offset));

    // 成员集合变化的四连：02…（除本人外的每名成员）→ 153 → 11 → 09 → 26。
    static void CheckJoin(IReadOnlyList<(byte Kind, ushort Opcode, byte[] Body)> frames, int expectedMembers, int expectedActors, string label)
    {
        That(frames.Count == expectedActors + 4, label + "：02…+四连，数量与顺序固定");
        That(frames.Take(expectedActors).All(frame => frame.Opcode == (ushort)NotiPacketType.USERINFO),
            label + "：先补每名队友的 02 Actor");
        var sync = frames.Skip(expectedActors).ToArray();
        That(sync.Select(frame => frame.Opcode).SequenceEqual(new[]
        {
            (ushort)NotiPacketType.PARTY_MEMBER_REALTIME_INFO,
            (ushort)NotiPacketType.USER_UDP_IP_PORT,
            (ushort)NotiPacketType.PARTY_INFO,
            (ushort)NotiPacketType.UDP_HOST
        }), label + "：四连严格为 153 → 11 → 09 → 26");
        That(sync[1].Body[0] == expectedMembers && sync[1].Body.Length == 1 + expectedMembers * 22,
            label + "：11 的 count 为全员且每项 22B");
        That(sync[2].Body[9] == 0, label + "：09 为 action0 全量名册");
        That(sync[3].Body is [0], label + "：26 为真实队长槽0");
    }

    sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        DateTimeOffset current = now;
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan delta) => current += delta;
    }

    internal sealed class Peer : IAsyncDisposable
    {
        readonly MemoryStream stream = new();
        readonly CancellationTokenSource stop = new();
        readonly GameConnectionSender sender;
        public GameSession Session { get; }
        public GameConnectionContext Context { get; }
        public List<(byte Kind, ushort Opcode, byte[] Body)> Frames { get; } = [];

        public Peer(int id, AccountOwners.Lease owner, GameSession session)
        {
            Session = session;
            sender = new GameConnectionSender(owner, stream, stop, 0,
                (kind, opcode, _, body, _) => Frames.Add((kind, opcode, body.ToArray())));
            Context = new GameConnectionContext(new(id, IPAddress.Loopback, stream, stop), owner, session, sender);
            // 与线上同一条投影路径：NOTI7/NOTI8、02、四连都由 PartyProjection 入队。
            session.PartyNoticeArrived = notice => PartyProjection.Notice(Context, notice);
            // 只让本人与自己同场景：队友必须先收 02 才允许四连。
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
