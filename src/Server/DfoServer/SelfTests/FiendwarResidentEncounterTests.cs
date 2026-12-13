using DfoServer.Game.Party;
using DfoServer.Game.Raids;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

// 驻留遇敌去重只认“同一场战役 + 同一协调者 + 同一目标 + 同一批成员”，
// 同一 Party 快照才允许幂等发布；战况刷新不能把已接受/已拒绝/执行中的请求换人重放。
internal static class FiendwarResidentEncounterTests
{
    internal static void RunCore()
    {
        int before = Count;
        // 只验证驻留凭据的身份比较；构造Battle不需要真实漩涡战场脚本。
        var battle = new AntonRaidBattle(AntonRaidBattleTests.Script(10));
        var otherBattle = new AntonRaidBattle(AntonRaidBattleTests.Script(10));
        var raid = new RaidParty(1, 1, "Raid", "Raid"u8.ToArray(), default, 0, [], 8, 1);
        var sameRaid = raid with { };
        var members = new RaidParty(2, 1, "Team", "Team"u8.ToArray(), default, 0, [], 4, 1);
        var sameMembers = members with { };
        var target = new FiendwarDungeonTarget(battle.Instance, 13, 100, 7, 0, 91001, 0, 2);
        var encounter = new FiendwarResidentEncounter(raid, members, battle, null!, target, null,
            DateTimeOffset.UnixEpoch.AddMinutes(5));

        That(encounter.SameAttempt(encounter with { }) && encounter.SameRequest(encounter with { }),
            "同一场战役、协调者、目标、成员与Party快照视为同一请求");
        That(encounter.SameAttempt(new(raid, sameMembers, battle, null!, target, null, DateTimeOffset.UnixEpoch)) &&
            encounter.SameRequest(new(raid, sameMembers, battle, null!, target, null, DateTimeOffset.UnixEpoch)),
            "成员名册按成员集合比较，Party按引用比较；内容相同的快照仍可复验");
        That(!encounter.SameAttempt(encounter with { Target = target with { EnemySerial = 91002 } }),
            "敌军serial变化视为另一场遭遇，不能复用旧请求");
        That(!encounter.SameAttempt(encounter with { Target = target with { MonsterSerial = 1 } }) &&
            !encounter.SameAttempt(encounter with { Target = target with { Generation = 8 } }) &&
            !encounter.SameAttempt(encounter with { Target = target with { Grade = 2 } }) &&
            !encounter.SameAttempt(encounter with { Target = target with { MazeOrdinal = 3 } }),
            "目标代次、怪物、档位或迷宫序号任一变化都不可幂等发布");
        That(!encounter.SameAttempt(new(raid, members, otherBattle, null!, target, null, DateTimeOffset.UnixEpoch)),
            "不同Battle实例不能共享驻留请求");
        That(!encounter.SameRequest(new(sameRaid, members, battle, null!, target, null, DateTimeOffset.UnixEpoch)),
            "同一战役但不同RaidParty对象只能算同一尝试，不能按幂等请求放行");
        That(!encounter.SameRequest(encounter with { Party = new PartySnapshot(1, [], 0, 0) }),
            "Party快照引用变化必须重新捕获，不能复用旧发布凭据");
        Console.WriteLine($"FiendwarResidentEncounterTests: {Count - before} passed");
    }
}
