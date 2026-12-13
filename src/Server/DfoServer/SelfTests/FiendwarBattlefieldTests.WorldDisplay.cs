using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection;
using DfoServer.Game.Accounts;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Raids;
using DfoServer.Network;
using DfoServer.Network.Projection;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class FiendwarBattlefieldTests
{
    // 只合成已提交的不可变领域视图；1525构造、FIFO守卫及written记账均走真实生产发送路径。
    internal static async Task WorldDisplayProjectionAsync(FiendwarScript script)
    {
        int before = Count;
        script = BoardScript(script);
        await WorldDisplayConnectionAsync(script);
        await WorldDisplayActiveWriteAsync(script, fail: false);
        await WorldDisplayActiveWriteAsync(script, fail: true);
        Console.WriteLine($"PASS {Count - before} 漩涡世界成员显示与1525发送水位断言");
    }

    static ImmutableDictionary<ushort, int> WorldDisplaySafeUsers() =>
        ImmutableDictionary<ushort, int>.Empty.Add(55, 28).Add(2, 27).Add(7, 31);

    static AntonRaidBattleView WorldDisplaySetUsers(AntonRaidBattle battle,
        ImmutableDictionary<ushort, int> safe, ImmutableDictionary<ushort, int> worlds)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(AntonRaidBattle);
        lock (type.GetField("gate", flags)!.GetValue(battle)!)
        {
            var view = battle.View;
            var next = view with
            {
                Revision = view.Revision + 1,
                FiendwarPositions = safe,
                FiendwarWorldOccupants = worlds,
                FiendwarRecoveryEnds = view.FiendwarRecoveryEnds.SetItem(2, 1793410400u)
            };
            type.GetField("current", flags)!.SetValue(battle, next);
            return next;
        }
    }

    static bool WorldDisplaySameUsers(IReadOnlyDictionary<ushort, int> actual,
        IReadOnlyDictionary<ushort, int> expected) => actual.Count == expected.Count &&
        expected.All(row => actual.TryGetValue(row.Key, out int area) && area == row.Value);

    static async Task WorldDisplayConnectionAsync(FiendwarScript script)
    {
        var battle = BoardBattle(script);
        var safe = WorldDisplaySafeUsers();
        var empty = ImmutableDictionary<ushort, int>.Empty;
        var worlds = empty.Add(55, 30);
        var shown = safe.SetItems(worlds);
        using var owner = new AccountOwners().Acquire("fiendwar-world-display", () => { });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stream = new BoardHeldStream(2, fail: false);
        var frames = new List<byte[]>();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0,
            (_, opcode, _, body, _) => { if (opcode == 1525) frames.Add(body.ToArray()); });
        var context = BoardContext(owner, sender, stream, stop);
        var initial = WorldDisplaySetUsers(battle, safe, empty);
        await Post(initial);
        WorldDisplayCheckRows(frames.Single(), empty, safe);
        That(WorldDisplaySameUsers(Written(), safe), "首次1525实际写后缓存完整安全位置，含对侧桥居民");
        frames.Clear();

        var occupied = WorldDisplaySetUsers(battle, safe, worlds);
        await Post(occupied);
        var entered = WorldDisplayCheckRows(frames.Single(), safe, shown);
        That(entered.Any(row => row is { Operation: 2, Area: 28, Character: 55 }) &&
            entered.Any(row => row is { Operation: 1, Area: 30, Character: 55 }) &&
            entered.Any(row => row is { Operation: 1, Area: 27, Character: 2, RecoveryEnd: 1793410400u }) &&
            entered.Any(row => row is { Operation: 1, Area: 31, Character: 7 }),
            "世界入场删除本人source再添加30，对侧未入场成员及真实桥居民仍完整保留");
        That(WorldDisplaySameUsers(Written(), safe.SetItems(occupied.FiendwarWorldOccupants)) &&
            ReferenceEquals(occupied.FiendwarPositions, safe) && battle.FiendwarPosition(55) == 28,
            "1525已写缓存等于安全图加世界覆盖，展示不会修改真实安全位置");
        frames.Clear();

        var cancelled = WorldDisplaySetUsers(battle, safe, empty);
        await Post(cancelled);
        var returned = WorldDisplayCheckRows(frames.Single(), shown, safe);
        That(returned.Any(row => row is { Operation: 2, Area: 30, Character: 55 }) &&
            returned.Any(row => row is { Operation: 1, Area: 28, Character: 55 }) &&
            WorldDisplaySameUsers(Written(), safe),
            "取消世界展示先删实际已写30，再恢复source，并更新已写水位");
        frames.Clear();

        occupied = WorldDisplaySetUsers(battle, safe, worlds);
        await Post(occupied);
        WorldDisplayCheckRows(frames.Single(), safe, shown);
        frames.Clear();
        var held = sender.Send(0, 2, [1], "fiendwar_world_stale_hold");
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var stale = WorldDisplaySetUsers(battle, safe, empty.Add(55, 31));
            RaidCombatProjection.PostFiendwarSnapshot(context, battle, stale, () => true);
            var latest = WorldDisplaySetUsers(battle, safe, empty);
            RaidCombatProjection.PostFiendwarSnapshot(context, battle, latest, () => true);
            That(WorldDisplaySameUsers(Written(), shown) && frames.Count == 0,
                "旧revision及恢复快照只排队时，不提前覆盖上次实际已写世界水位");
        }
        finally { stream.Release.TrySetResult(); }
        await held.WaitAsync(TimeSpan.FromSeconds(5));
        await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var recovered = WorldDisplayCheckRows(frames.Single(), shown, safe);
        That(recovered.Any(row => row is { Operation: 2, Area: 30, Character: 55 }) &&
            !recovered.Any(row => row.Character == 55 && row.Area == 31) &&
            WorldDisplaySameUsers(Written(), safe) && sender.PendingBytes == 0,
            "跳过旧世界31快照后，从实际已写30求删除，恢复source且归还全部发送预算");

        ImmutableDictionary<ushort, int> Written() => owner.Execute(() => context.FiendwarUsers);
        async Task Post(AntonRaidBattleView view)
        {
            RaidCombatProjection.PostFiendwarSnapshot(context, battle, view, () => true);
            await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    static async Task WorldDisplayActiveWriteAsync(FiendwarScript script, bool fail)
    {
        var battle = BoardBattle(script);
        var safe = WorldDisplaySafeUsers();
        var empty = ImmutableDictionary<ushort, int>.Empty;
        var worlds = empty.Add(55, 30).Add(2, 31);
        var shown = safe.SetItems(worlds);
        using var owner = new AccountOwners().Acquire("fiendwar-world-active-" + fail, () => { });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stream = new BoardHeldStream(1525, fail, occurrence: 2);
        var frames = new List<byte[]>();
        await using var sender = new GameConnectionSender(owner, stream, stop, 0,
            (_, opcode, _, body, _) => { if (opcode == 1525) frames.Add(body.ToArray()); });
        var context = BoardContext(owner, sender, stream, stop);
        var initial = WorldDisplaySetUsers(battle, safe, empty);
        RaidCombatProjection.PostFiendwarSnapshot(context, battle, initial, () => true);
        await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
        WorldDisplayCheckRows(frames.Single(), empty, safe);
        That(WorldDisplaySameUsers(Written(), safe), "持帧用例先真实写出source基线");
        frames.Clear();

        var occupied = WorldDisplaySetUsers(battle, safe, worlds);
        RaidCombatProjection.PostFiendwarSnapshot(context, battle, occupied, () => true);
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            That(WorldDisplaySameUsers(Written(), safe) && frames.Count == 0,
                "世界1525实际帧尚未写完时，已写缓存必须仍是source");
            var restored = WorldDisplaySetUsers(battle, safe, empty);
            RaidCombatProjection.PostFiendwarSnapshot(context, battle, restored, () => true);
            That(!battle.IsCurrent(occupied) && WorldDisplaySameUsers(Written(), safe),
                "写帧中revision改变和恢复排队均不得提前更新1525缓存");
        }
        finally { stream.Release.TrySetResult(); }

        if (fail)
        {
            await stream.Failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await sender.DisposeAsync();
            That(stop.IsCancellationRequested && frames.Count == 0 && sender.PendingBytes == 0 &&
                WorldDisplaySameUsers(Written(), safe),
                "世界1525写失败保持最后实际source水位，不记录失败世界帧并清空队列预算");
        }
        else
        {
            await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
            That(frames.Count == 2, "已开始写的旧revision世界帧和后续恢复帧均实际写出一次");
            WorldDisplayCheckRows(frames[0], safe, shown);
            var restored = WorldDisplayCheckRows(frames[1], shown, safe);
            That(restored.Count(row => row.Operation == 2 && row.Area is 30 or 31) == 2 &&
                WorldDisplaySameUsers(Written(), safe) && sender.PendingBytes == 0,
                "旧revision帧成功后仍记其实际世界水位，后继帧删除两个真实世界占位再回source");
        }

        ImmutableDictionary<ushort, int> Written() => owner.Execute(() => context.FiendwarUsers);
    }

    static (uint Operation, byte Area, uint Character, uint RecoveryEnd)[] WorldDisplayCheckRows(byte[] body,
        IReadOnlyDictionary<ushort, int> previous, IReadOnlyDictionary<ushort, int> expected)
    {
        That(body.Length == 1 + body[0] * 13, "1525保持计数加完整13字节行");
        var rows = Enumerable.Range(0, body[0]).Select(index =>
        {
            int at = 1 + index * 13;
            return (Operation: BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at)), Area: body[at + 4],
                Character: BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 5)),
                RecoveryEnd: BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 9)));
        }).ToArray();
        That(rows.All(row => row.Operation is 1 or 2) &&
            rows.Select(row => row.Operation).SequenceEqual(rows.Select(row => row.Operation).OrderDescending()),
            "1525所有删除行位于添加行之前，不能先把同角色插入另一地区");
        var adds = rows.Where(row => row.Operation == 1).ToArray();
        That(adds.Length == expected.Count && adds.Select(row => row.Character).Distinct().Count() == adds.Length &&
            adds.All(row => row.Character <= ushort.MaxValue && expected.TryGetValue((ushort)row.Character, out int area) && area == row.Area),
            "1525完整添加集合每人仅一行，区域等于期望展示图");
        var regions = previous.Select(row => (Character: (uint)row.Key, Area: checked((byte)row.Value))).ToHashSet();
        foreach (var row in rows)
        {
            if (row.Operation == 2)
                That(regions.Remove((row.Character, row.Area)) && row.RecoveryEnd == 0,
                    "1525删除精确使用客户端上次已写地区，删除行不携带恢复时间");
            else regions.Add((row.Character, row.Area));
            That(regions.GroupBy(member => member.Character).All(group => group.Count() == 1),
                "逐行应用真实1525后，同一角色不会同时残留在两个地区成员表");
        }
        That(regions.SetEquals(expected.Select(row => (Character: (uint)row.Key, Area: checked((byte)row.Value)))),
            "逐行应用1525删除和添加后，地区成员表完整等于期望展示图");
        return rows;
    }
}
