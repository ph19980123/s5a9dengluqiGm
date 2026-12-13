using System.Collections.Concurrent;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Marriage;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Builders;
using DfoServer.Network.Projection;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

// 换区后 03F8（COUPLE_SIMPLE_INFO / town_peer_marriage）的补发时机：
// 进区那 1~2 秒客户端正在装载场景，任何 03F8 都会重建夫妻表现对象/惰性创建戒指特效 → Loading 读条。
// 规则：换区那一批不发；1500ms 后且本人真正移动（不是入场位置同步）才补一次；窗口内 Refresh/AlignPhase/通用发布一律不发。
internal static class TownMarriageCatchUpTests
{
    const ushort CoupleSimpleInfo = 1016;

    sealed class ManualClock : TimeProvider
    {
        DateTimeOffset now = new(2026, 11, 28, 2, 39, 0, TimeSpan.FromHours(8));
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(int milliseconds) => now = now.AddMilliseconds(milliseconds);
    }

    sealed class Client : IAsyncDisposable
    {
        readonly TownPresence presence;
        readonly CancellationTokenSource stop = new();
        bool disposed;
        public AccountOwners.Lease Owner { get; }
        public GameConnectionSender Sender { get; }
        public ConcurrentQueue<(ushort Opcode, string Action, byte[] Body)> Sent { get; } = new();

        public Client(AccountOwners owners, TownPresence presence, ushort id, string account)
        {
            this.presence = presence;
            Owner = owners.Acquire(account, stop.Cancel);
            Sender = new(Owner, Stream.Null, stop, id, (_, opcode, _, body, action) => Sent.Enqueue((opcode, action, body.ToArray())));
        }

        public Task Drain() => Sender.Send(1, 1347, [1], "marriage-catchup-barrier").WaitAsync(TimeSpan.FromSeconds(2));
        public int Count(ushort opcode) => Sent.Count(row => row.Opcode == opcode);
        public string[] Actions(ushort opcode) => Sent.Where(row => row.Opcode == opcode).Select(row => row.Action).ToArray();
        public void Clear() => Sent.Clear();

        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            presence.Remove(Sender);
            await Sender.DisposeAsync();
            Owner.Dispose();
            stop.Dispose();
        }
    }

    sealed class Bench : IAsyncDisposable
    {
        public AccountOwners Owners { get; } = new();
        public ServerLog Log { get; }
        public ManualClock Clock { get; } = new();
        public TownPresence Presence { get; }

        public Bench(string root)
        {
            Directory.CreateDirectory(Path.Combine(root, "logs"));
            Log = new ServerLog(Path.Combine(root, "logs"));
            Presence = new TownPresence(Catalog(), clock: Clock, marriage: new MarriageAppearance(new Dictionary<int, uint>()), log: Log);
        }

        public async ValueTask DisposeAsync()
        {
            Log.Flush();
            Log.Dispose();
        }
    }

    // 单城镇两个区域；区域(1,0)另有一个任务阶段地图，用来触发不换 town/area 的 AlignPhase。
    static TownCatalog Catalog()
    {
        var point = new Location(1, 0, 10, 10);
        TownMap Map(string path) => new(path, [new(new(0, 0, 100, 100), [], [])], [], false, []);
        TownArea Area(byte area, TownMap[] phases, TownPhase[] shifts) =>
            new(1, area, 1, [], [], [], null, Map("town1-area" + area + ".map"), phases, shifts);
        return new TownCatalog(new()
        {
            [(1, 0)] = Area(0, [Map("town1-area0-phase1.map")], [new TownPhase(0, 777)]),
            [(1, 1)] = Area(1, [], [])
        }, point, point, new(0, [], []), [], new Dictionary<uint, uint[]>());
    }

    static Character Role(ushort id, string name, Location position, MarriageRecord? marriage = null, int[]? quests = null) =>
        new(id, 0, name, 1, position, position) { CompletedQuests = quests ?? [], Marriage = marriage };

    static async Task Clear(IEnumerable<Client> clients)
    {
        foreach (var client in clients) client.Clear();
        foreach (var client in clients) await client.Drain();
        foreach (var client in clients) client.Clear();
    }

    public static async Task RunAsync()
    {
        int assertions = Count;
        string root = Path.Combine(Path.GetTempPath(), "S5A9-marriage-catchup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var bench = new Bench(root);
        var presence = bench.Presence;
        var clock = bench.Clock;
        var owners = bench.Owners;
        var town = new Location(1, 0, 10, 10);
        // 同一份婚姻关系：A=First、B=Second，双方 Active，03F8 正文由 MarriageAppearance 生成。
        var marriage = new MarriageRecord(Guid.NewGuid(), 0, 1, 1, 2, 4);
        var roleA = Role(1, "CatchUpA", town, marriage);
        var roleB = Role(2, "CatchUpB", town, marriage);
        var a = new Client(owners, presence, 1, "marriage-catchup-a");
        var b = new Client(owners, presence, 2, "marriage-catchup-b");
        var b2 = new Client(owners, presence, 3, "marriage-catchup-b2");
        var c = new Client(owners, presence, 4, "marriage-catchup-c");
        try
        {
            // 场景 5：同区（非 areaSwitch）入场行为不变，同伴的夫妻信息当场下发。
            presence.Join(b.Owner, b.Sender, roleB);
            await b.Drain();
            await Clear([a, b]);
            presence.Join(a.Owner, a.Sender, roleA);
            await a.Drain();
            await b.Drain();
            That(a.Count(CoupleSimpleInfo) == 1 && a.Sent.Single(row => row.Opcode == CoupleSimpleInfo).Action == "town_peer_marriage",
                "同区入场（非 areaSwitch）仍按原时机立即下发同伴的 03F8，行为不变");
            That(b.Count(CoupleSimpleInfo) == 1, "同区入场时本人 03F8 也照旧发给同伴");
            presence.Remove(a.Sender);
            presence.Remove(b.Sender);
            await a.Drain();
            await b.Drain();
            await Clear([a, b]);

            // 场景 1：换区（areaSwitch）那一批不夹带 03F8；紧接着的入场位置同步也不补发。
            presence.Join(b.Owner, b.Sender, roleB);
            await b.Drain();
            await Clear([a, b]);
            presence.Join(a.Owner, a.Sender, roleA, areaSwitch: true);
            await a.Drain();
            await b.Drain();
            That(a.Sent.Any(row => row.Opcode == (ushort)NotiPacketType.USERINFO), "换区入场仍为同伴建立 Actor（02 先到）");
            That(a.Count(CoupleSimpleInfo) == 0, "换区（areaSwitch）本人那一批不含 03F8（06→23→24→02→03→23→22）");
            That(b.Count(CoupleSimpleInfo) == 1 && b.Actions(CoupleSimpleInfo)[0] == "town_peer_marriage",
                "换区本人的 03F8 照旧发给同场景同伴，只让出本人进区那一批");
            await Clear([a, b]);
            presence.Move(a.Owner, a.Sender, roleA);
            await a.Drain();
            await b.Drain();
            That(a.Count(CoupleSimpleInfo) == 0, "入场位置同步（坐标未变）不补发 03F8");

            // 场景 2：换区 1500ms 后真正移动 → 只补发一次，动作名 town_marriage_catchup。
            clock.Advance(1500);
            var moved = roleA with { Position = town with { X = 11 } };
            presence.Move(a.Owner, a.Sender, moved);
            await a.Drain();
            await b.Drain();
            That(a.Count(CoupleSimpleInfo) == 1 && a.Actions(CoupleSimpleInfo)[0] == "town_marriage_catchup",
                "换区 1.5s 后真正移动才补发一次同伴夫妻信息，日志动作名区分补发");
            await Clear([a, b]);

            // 场景 3：连续多次 Move 只补第一次（换区窗口内也只记一次抑制）。
            presence.Move(a.Owner, a.Sender, moved with { Position = town with { X = 12 } });
            presence.Move(a.Owner, a.Sender, moved with { Position = town with { X = 13 } });
            await a.Drain();
            await b.Drain();
            That(a.Count(CoupleSimpleInfo) == 0, "连续多次 Move 不再重复补发 03F8");
            await Clear([a, b]);

            // 场景 4a：换区窗口内的 Refresh（marriageOnly 与普通刷新）都不发 03F8。
            presence.Join(a.Owner, a.Sender, moved, areaSwitch: true);
            await a.Drain();
            await b.Drain();
            await Clear([a, b]);
            presence.Refresh(a.Owner, a.Sender, moved, marriageOnly: true);
            await a.Drain();
            await b.Drain();
            That(b.Count(CoupleSimpleInfo) == 0, "换区窗口内的 Refresh(marriageOnly) 不再发 03F8");
            presence.Refresh(a.Owner, a.Sender, moved);
            await a.Drain();
            await b.Drain();
            That(b.Count(CoupleSimpleInfo) == 0, "换区窗口内的普通 Refresh 也不再发 03F8");
            That(b.Sent.Any(row => row.Opcode == (ushort)NotiPacketType.USERINFO), "换区窗口内的 Refresh 仍刷新外观，只拦 03F8");

            // 场景 4b：换区窗口内的通用 Publish(1016) 同样被门禁拦下。
            presence.Publish(a.Owner, a.Sender, CoupleSimpleInfo, [1, 2, 3, 4], "test_couple_publish");
            await b.Drain();
            That(b.Count(CoupleSimpleInfo) == 0, "通用 Publish 走 1016 时同样受换区窗口门禁");
            await Clear([a, b]);

            // 场景 4c：AlignPhase（同 town/area 的 PVF 阶段迁移）在窗口内也不发 03F8。
            var roleB2 = Role(3, "CatchUpB2", town, marriage, [777]);
            var roleC = Role(4, "CatchUpC", town, marriage);
            presence.Remove(a.Sender);
            await a.Drain();
            presence.Remove(b.Sender);
            await b.Drain();
            await Clear([a, b2, c]);
            presence.Join(b2.Owner, b2.Sender, roleB2);
            presence.Join(c.Owner, c.Sender, roleC);
            await b2.Drain();
            await c.Drain();
            await Clear([a, b2, c]);
            // A 在阶段 0 入区（同伴 C 也在阶段 0），换区窗口开启；随后 Move 把 A 迁到阶段 1（同伴 B2）。
            presence.Join(a.Owner, a.Sender, Role(1, "CatchUpA", town, marriage), areaSwitch: true);
            await a.Drain();
            await c.Drain();
            await Clear([a, b2, c]);
            presence.Move(a.Owner, a.Sender, roleA with { CompletedQuests = [777] });
            await a.Drain();
            await b2.Drain();
            That(b2.Sent.Any(row => row.Opcode == (ushort)NotiPacketType.USERINFO), "阶段迁移确实发生并把 A 投递进 B2 的场景");
            That(b2.Count(CoupleSimpleInfo) == 0 && a.Count(CoupleSimpleInfo) == 0,
                "换区窗口内的 AlignPhase 阶段迁移两端都不发 03F8");
            // 窗口结束后仍然只补一次：flag 没丢，也不会在窗口里提前清掉。
            clock.Advance(1500);
            presence.Move(a.Owner, a.Sender, roleA with { CompletedQuests = [777], Position = town with { X = 14 } });
            await a.Drain();
            await b2.Drain();
            That(a.Count(CoupleSimpleInfo) == 1 && a.Actions(CoupleSimpleInfo)[0] == "town_marriage_catchup",
                "窗口内被拦下的补发没有丢，窗口结束后的真实移动只补一次");
            That(b2.Count(CoupleSimpleInfo) == 0, "补发只发同伴的夫妻信息，不在窗口外重复广播本人");

            // 日志：town_marriage_catchup / town_marriage_suppressed 均落到 server.jsonl，原因可复核。
            bench.Log.Flush();
            string log;
            using (var stream = new FileStream(Path.Combine(root, "logs", "server.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(stream))
                log = reader.ReadToEnd();
            That(log.Contains("\"Kind\":\"town_marriage_catchup\"") && log.Contains("\"DelayMs\":"),
                "补发日志 town_marriage_catchup 含延迟毫秒");
            That(log.Contains("\"Kind\":\"town_marriage_suppressed\"") && log.Contains("\"Reason\":\"area-switch-window\""),
                "门禁日志 town_marriage_suppressed 含原因 area-switch-window");
        }
        finally
        {
            // 先释放发送者与日志句柄，再删临时目录（server.jsonl 仍被 ServerLog 持有）。
            await c.DisposeAsync();
            await b2.DisposeAsync();
            await b.DisposeAsync();
            await a.DisposeAsync();
            await bench.DisposeAsync();
            TestFiles.DeleteDirectory(root, true);
        }

        Console.WriteLine($"PASS {Count - assertions} 换区夫妻信息补发时机断言");
    }
}
