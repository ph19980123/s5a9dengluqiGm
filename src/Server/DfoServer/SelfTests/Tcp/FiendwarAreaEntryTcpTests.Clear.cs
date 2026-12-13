using System.Reflection;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Raids;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class FiendwarAreaEntryTcpTests
{
    // 复用已由36安装的真实单人/四人Run，完整走37、45与39；不为每个事务边界冷启服务。
    static void VerifyClearPosition(GameSession[] sessions, TcpPeer[] members, TcpTestFixture fixture,
        LukeRaidClockTests.Clock clock, RaidResources mode, List<WirePacket> entered,
        Func<TcpPeer, List<WirePacket>> read)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var pending = sessions[0].CurrentFiendwarPending()!;
        var battle = pending.Battle;
        var instance = sessions[0].PartyDungeon!;
        var sourcePositions = sessions.Select(session => session.Selected!.Position).ToArray();
        var sourceReturns = sessions.Select(session => session.Selected!.Return).ToArray();
        string safeSql = Positions();
        That(pending.IsCurrent && sessions.All(session => session.CurrentFiendwarPending() == pending) &&
            pending.Members.Select(row => row.Expected.Position).SequenceEqual(sourcePositions) &&
            pending.Members.All(row => battle.FiendwarPosition(row.Actor.Character) == row.Expected.Position.Area) &&
            battle.View.Fiendwar!.Areas[pending.Target.Area].Occupied,
            "正式入图仍保持全员完整source位置，临时目标独立占用，不能把展示位置写入Selected/DB/1525");
        var info = entered.Single(row => row is { Kind: 0, Opcode: 28 }).Body;
        var map = entered.Single(row => row is { Kind: 0, Opcode: 29 }).Body;
        var route = AntonTcpProbe.Route(mode.EntryCatalog!, pending.Target.Dungeon, info[7], map[0], map[1], info[8], info[9]);
        Load();
        VerifyRejectedResult("真实死亡之前");
        ushort terminalKey = 0;
        byte terminalLevel = 0;
        for (int room = 0; room < route.Length; room++)
        {
            if (room != 0)
            {
                var move = new byte[100]; move[0] = checked((byte)route[room].X); move[1] = checked((byte)route[room].Y);
                members[0].Send(45, move);
                var moved = members.Select(read).ToArray();
                map = moved[0].Single(row => row is { Kind: 0, Opcode: 29 }).Body;
                Load();
            }
            bool terminal = room + 1 == route.Length;
            if (terminal)
            {
                ushort failed = members[Math.Min(1, members.Length - 1)].Id;
                string sawFirstUpdate = members.Length == 1 ? "" :
                    $" AND (SELECT area FROM characters WHERE id={members[0].Id})={pending.Target.Area}";
                fixture.Sql($"CREATE TRIGGER fail_fiendwar_clear_member BEFORE UPDATE OF area ON characters " +
                    $"WHEN NEW.id={failed} AND NEW.area={pending.Target.Area}{sawFirstUpdate} " +
                    "BEGIN SELECT RAISE(ABORT,'clear member rollback'); END");
            }
            if (map.Length == 16) continue;
            foreach (int actor in Enumerable.Range(0, map[18]).OrderBy(index => map[19 + index * 22 + 13] == 3))
            {
                int at = 19 + actor * 22;
                if (map[at + 21] == 1 || map[at + 13] == 9) continue;
                ushort key = U16(map, at + 6);
                members[0].Send(39, FormalDungeonTcpTests.Death(key, members[0].Id, map[at + 12]));
                var died = members.Select(read).ToArray();
                That(died.All(rows => rows.Any(row => row is { Kind: 0, Opcode: 38 })),
                    "真实死亡个人事务成功，清图位置事务失败仍向全部成员发布38");
                if (terminal) { terminalKey = key; terminalLevel = map[at + 12]; }
            }
        }
        That(terminalKey != 0 && fixture.Events().Any(row => row.GetProperty("Kind").GetString() == "fiendwar_clear_position_failed"),
            "真实清图触发故障日志；四人触发器只有观察到第一成员同事务已写目标后才中断第二成员");
        var facts = sessions.Select(session => session.CurrentFormalDungeonScene()!.Snapshot.Identity.InstanceId).ToArray();
        var deathSnapshots = sessions.Select(session => session.Selected!).ToArray();
        That(facts.All(id => id == instance.Id) && sessions.All(session => session.CurrentFormalDungeonScene()!.Snapshot.Phase == SinglePlayerDungeonPhase.Settlement) &&
            pending.IsCurrent && Positions() == safeSql && sessions.Select(session => session.Selected!.Position).SequenceEqual(sourcePositions) &&
            sessions.Select(session => session.Selected!.Return).SequenceEqual(sourceReturns) &&
            pending.Members.All(row => !battle.HasDungeonContribution(row.Actor, instance.Id) &&
                battle.FiendwarPosition(row.Actor.Character) == row.Expected.Position.Area),
            "第二成员位置UPDATE失败回滚全员安全位置和返回点，保留个人死亡及原ClearFact，不提前清战场/登记贡献");
        VerifyRejectedResult("个人ClearFact存在但全员clear位置事务失败");
        fixture.Sql("DROP TRIGGER fail_fiendwar_clear_member");
        if (members.Length > 1)
            foreach (string window in new[] { "target-replaced", "local-deadline", "battle-deadline" }) VerifyClearWindow(window);

        // 重复原死亡只经原共享完成入口消费保留的ClearFact，不重复死亡奖励或重新进图。
        members[0].Send(39, FormalDungeonTcpTests.Death(terminalKey, members[0].Id, terminalLevel));
        var clearedFrames = members.Select(read).ToArray();
        That(pending.Completed && !pending.Cancelled && sessions.All(session => session.CurrentFiendwarPending() is null) &&
            sessions.Select(session => session.Selected!.Position).SequenceEqual(pending.Members.Select(row => row.Plan.Position!)) &&
            members.All(member => member.SavedTownPosition().Area == pending.Target.Area) &&
            pending.Members.All(row => battle.FiendwarPosition(row.Actor.Character) == pending.Target.Area &&
                battle.HasDungeonContribution(row.Actor, instance.Id)) &&
            sessions.Select((session, index) => session.Selected!.Revision == deathSnapshots[index].Revision + 1).All(value => value),
            "同一ClearFact重放一次原子提交全员目标位置、最新revision与贡献，pending准确消费");
        foreach (var frames in clearedFrames)
            VerifyBoardUsers(frames, members.ToDictionary(member => member.Id, _ => pending.Target.Area),
                "原ClearFact位置事务提交后，各接收连接1525的全员actor行才转为目标");
        string completedSql = fixture.Snapshot("SELECT id,revision,town,area,x,y,return_town,return_area,return_x,return_y FROM characters ORDER BY id");
        members[0].Send(39, FormalDungeonTcpTests.Death(terminalKey, members[0].Id, terminalLevel));
        foreach (var member in members) read(member);
        That(completedSql == fixture.Snapshot("SELECT id,revision,town,area,x,y,return_town,return_area,return_x,return_y FROM characters ORDER BY id"),
            "完成后原39重放不重复位置事务、死亡奖励或revision");
        var parties = sessions.Select(session => session.CurrentParty?.Invoke()).ToArray();
        var inventories = sessions.Select(session => session.Selected!.Inventory).ToArray();
        var failureCounts = battle.View.FiendwarFailureCounts;
        var recoveryEnds = battle.View.FiendwarRecoveryEnds;
        string ledger = ResultLedger();
        // 四人场只由末成员（非队长）发第一份真实46，不等每位成员报告，也不发送42/72。
        members[^1].Send(46, ResultReport());
        foreach (var member in members.OrderBy(member => member == members[^1] ? 0 : 1))
        {
            var frames = read(member);
            int ack = frames.FindIndex(row => row is { Kind: 1, Opcode: 72, Body: [1, 1, 2] });
            int town = frames.FindIndex(row => row is { Kind: 0, Opcode: 24, Body: [57, byte area, ..] } && area == pending.Target.Area);
            That(ack >= 0 && town > ack && !frames.Any(row => row is { Kind: 1, Opcode: 46 } or
                { Kind: 0, Opcode: 15 or 27 or 28 or 29 or 34 or 35 or 587 or 600 } or
                { Kind: 0, Opcode: 1523, Body: [3, ..] }),
                "首份真实clear46沿原全队结果退场逐连接先ACK72再真实24到已提交目标，不进入普通结算或终局movie");
        }
        That(sessions.All(session => session.Phase == SessionPhase.Town && session.CurrentFormalDungeonScene() is null && session.PartyDungeon is null) &&
            sessions.Select(session => session.Selected!.Position).SequenceEqual(pending.Members.Select(row => row.Plan.Position!)) &&
            members.All(member => member.SavedTownPosition().Area == pending.Target.Area) &&
            sessions.Select((session, index) => session.CurrentParty?.Invoke() is { } party && party.Id == parties[index]!.Id &&
                party.Members.Length == members.Length && session.Selected!.Inventory == inventories[index]).All(value => value) &&
            battle.View.FiendwarFailureCounts == failureCounts && battle.View.FiendwarRecoveryEnds == recoveryEnds && ledger == ResultLedger(),
            "真实clear46无需42即全员回已提交目标，原队伍/资产/清图奖励保持且无战败次数或禁闭惩罚");
        VerifyRejectedResult("退出后重复原46", exited: true);
        That(ledger == ResultLedger() && battle.View.FiendwarFailureCounts == failureCounts && battle.View.FiendwarRecoveryEnds == recoveryEnds &&
            sessions.Select((session, index) => session.Selected!.Inventory == inventories[index]).All(value => value),
            "退出后重复46也不追加奖励、体力惩罚或战败禁闭");

        string Positions() => fixture.Snapshot("SELECT id,town,area,x,y,return_town,return_area,return_x,return_y FROM characters ORDER BY id");
        byte[] ResultReport() => DungeonSettlementProtocolTests.Report(members.Select(member => (member.Id, (byte)90)).ToArray());
        string ResultLedger() => fixture.Snapshot("SELECT * FROM character_raid_runs ORDER BY character_id,raid_type") +
            fixture.Snapshot("SELECT * FROM character_raid_reward_receipts ORDER BY character_id,kind") +
            fixture.Snapshot("SELECT * FROM character_dungeon_settlement_receipts ORDER BY character_id,event_id") +
            fixture.Snapshot("SELECT * FROM character_dungeon_growth_receipts ORDER BY character_id,event_id") +
            fixture.Snapshot("SELECT * FROM guild_contribution_events ORDER BY character_id,event_id");
        void VerifyRejectedResult(string stage, bool exited = false)
        {
            string before = fixture.Snapshot() + ResultLedger();
            members[^1].Send(46, ResultReport());
            foreach (var member in members.OrderBy(member => member == members[^1] ? 0 : 1))
                That(!read(member).Any(row => row is { Kind: 1, Opcode: 46 or 72 } or
                    { Kind: 0, Opcode: 24 or 15 or 27 or 28 or 29 or 34 or 35 }),
                    stage + "的46不发成功退场或普通结算包");
            That(before == fixture.Snapshot() + ResultLedger() && sessions.All(session => exited
                ? session.Phase == SessionPhase.Town && session.PartyDungeon is null
                : ReferenceEquals(session.PartyDungeon, instance) && session.CurrentFormalDungeonScene()!.Snapshot.Identity.InstanceId == instance.Id),
                stage + "的46不改变位置、奖励或原Run");
        }
        void Load()
        {
            foreach (var member in members) member.Send(37, new byte[8]);
            foreach (var member in members)
                That(read(member).Any(row => row is { Kind: 1, Opcode: 37, Body: [1] }), "原共享Run全员37完成真实加载屏障");
        }
        void VerifyClearWindow(string window)
        {
            var before = battle.View;
            string sql = fixture.Snapshot("SELECT id,revision,town,area,x,y,return_town,return_area,return_x,return_y FROM characters ORDER BY id");
            var selected = sessions.Select(session => session.Selected).ToArray();
            int advance = 0;
            using var held = new ManualResetEventSlim();
            using var proceed = new ManualResetEventSlim();
            var writer = Task.Run(() =>
            {
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = fixture.Database, Pooling = false }.ToString());
                db.Open();
                using var lease = db.BeginWrite("FiendwarAreaEntryTcpTests.ClearCommitWindow");
                held.Set();
                That(proceed.Wait(TimeSpan.FromSeconds(10)), "清图SQL注入器等待原共享完成入口");
                var writerGate = (SemaphoreSlim)typeof(SqliteWriteGate).GetField("Gate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                var waiters = typeof(SemaphoreSlim).GetField("m_waitCount", flags) ?? typeof(SemaphoreSlim).GetField("_waitCount", flags)!;
                That(SpinWait.SpinUntil(() => Convert.ToInt32(waiters.GetValue(writerGate)) > 0, TimeSpan.FromSeconds(10)),
                    "真实clear位置事务已进入writer等待，SQL期间未持Battle锁");
                var battleGate = typeof(AntonRaidBattle).GetField("gate", flags)!.GetValue(battle)!;
                lock (battleGate)
                {
                    if (window == "target-replaced")
                    {
                        var field = before.Fiendwar!;
                        field = field with { Areas = field.Areas.SetItem(pending.Target.Area, new()) };
                        var changed = typeof(AntonRaidBattle).GetMethod("ProjectFiendwar", flags)!.Invoke(battle, [before, field]);
                        typeof(AntonRaidBattle).GetField("current", flags)!.SetValue(battle, changed);
                    }
                    else
                    {
                        advance = window == "local-deadline"
                            ? checked((battle.FiendwarDefinition!.Areas[pending.Target.Area].LimitSeconds * 2 + 1) * 1000) : 3610 * 1000;
                        clock.AdvanceMillisecondsWithoutCallbacks(advance);
                        if (window == "local-deadline") That(clock.GetUtcNow() < before.Fiendwar!.Deadline,
                            "局部clear截止独立于总期限，尚未到达攻坚总deadline");
                    }
                }
            });
            That(held.Wait(TimeSpan.FromSeconds(10)), "清图writer注入器已取得原写预算");
            bool accepted;
            try
            {
                proceed.Set();
                accepted = instance.Execute(current => GameSession.CompleteRaidPartyDungeon(current, instance.Id, out _));
            }
            finally
            {
                writer.GetAwaiter().GetResult();
                // 仅还原本次故障注入夹具，复用同一真实ClearFact；生产代码不回拨时钟、不恢复旧目标。
                clock.AdvanceMillisecondsWithoutCallbacks(-advance);
                lock (typeof(AntonRaidBattle).GetField("gate", flags)!.GetValue(battle)!)
                    typeof(AntonRaidBattle).GetField("current", flags)!.SetValue(battle, before);
            }
            That(!accepted && sql == fixture.Snapshot("SELECT id,revision,town,area,x,y,return_town,return_area,return_x,return_y FROM characters ORDER BY id") &&
                sessions.Select((session, index) => ReferenceEquals(session.Selected, selected[index])).All(value => value) &&
                !pending.Completed && pending.Members.All(row => !battle.HasDungeonContribution(row.Actor, instance.Id)),
                $"clear writer等待中的{window}最终复验整队回滚，不提交安全位置、贡献或pending");
        }
    }
}
