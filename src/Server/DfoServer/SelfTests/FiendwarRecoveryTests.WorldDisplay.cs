using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using DfoServer.Game.Accounts;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Party;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.Game.Town;
using DfoServer.GameWorld.Raids;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class FiendwarRecoveryTests
{
    // Focused state-lifecycle regression. Start/actors/Selected/SQLite are real; pending and installed
    // Run fixtures are injected to isolate display projection from travel/handshake prerequisites.
    // Refresh, ProjectFiendwar, Cancel and ReleaseDungeon execute the production implementation.
    // This is not a TCP packet-order, admission, native-button pixel, or full Boss encounter test.
    internal static void RunWorldDisplay(string root, TcpTestResources resources)
    {
        int before = Count;
        foreach (int first in new[] { 30, 31 })
            CheckWorldDisplay(Path.Combine(root, "first-" + first), resources, first);
        Console.WriteLine($"Fiendwar world display lifecycle: {Count - before} passed");
    }

    static void CheckWorldDisplay(string root, TcpTestResources resources, int first)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "game.db");
        var repository = new CharacterRepository(path, resources.Quests);
        var owners = new AccountOwners();
        var leases = new List<AccountOwners.Lease>();
        var sessions = new List<GameSession>();
        var actors = new List<RaidActor>();
        var clock = new LukeRaidClockTests.Clock(DateTimeOffset.UtcNow);
        var definition = new RaidStartSettings { StartMinimumOverride = 1 }.Apply(RaidCatalog.Load(resources.Archive))
            .PrepareResources(resources.Archive, SelfTestCatalogs.Dungeons(resources.Archive), resources.ItemResources.Items).Find(2)!;
        var registry = new RaidRegistry(clock);
        var parties = new PartyService(repository);
        var items = resources.ItemResources;
        var start = new AntonRaidStart(registry, parties, repository, resources.Towns, items.EpicPieces, clock,
            fiendwarRewards: new(definition.Resources!.Fiendwar!, items.Items, items.Boosters, definition.Resources.FiendwarGuide!.Fiendwar),
            fiendwarFacilities: new(definition.Resources.Fiendwar!, definition.Resources.EntryCatalog!,
                DfoServer.GameWorld.Dungeons.DungeonRoomCatalog.Load(resources.Archive)));
        try
        {
            for (int index = 0; index < 3; index++)
            {
                var owner = owners.Acquire("fwdisplay" + first + "x" + index, () => { });
                leases.Add(owner);
                Seed(repository, owner, resources, "FwDisp" + first + "x" + index,
                    definition.Resources.Script.EntryCost!.ItemId, clock.GetUtcNow());
                var session = Session(repository, owner, resources, clock);
                session.CurrentParty = () => parties.Current(session);
                sessions.Add(session);
                actors.Add(session.CaptureRaidActor(registry)!);
            }
            That(registry.Create(actors[0], 2, "Display", "Display"u8.ToArray(), 8) is not null,
                "世界展示夹具使用真实攻坚队及会话");
            foreach (var actor in actors.Skip(1))
            {
                registry.Invite(actors[0], actor, 0);
                That(registry.Respond(actor, actors[0].Character, true).Accepted, "世界展示夹具真实邀请成员");
            }
            var started = start.Start(actors[0], registry.Find(actors[0])!, definition);
            That(started.Error == 0, "世界展示夹具正式扣票开战：" + started.Reason);
            var battle = sessions[0].CurrentRaidBattle(actors[0])!;
            var safe = battle.View.FiendwarPositions;
            var selected = sessions.Select(session => session.Selected).ToArray();
            string sql = Snapshot();
            var pendingMap = (Dictionary<ushort, AntonRaidBattle.FiendwarPending>)typeof(AntonRaidBattle)
                .GetField("fiendwarPending", hidden)!.GetValue(battle)!;
            var runs = (IDictionary)typeof(AntonRaidBattle).GetField("dungeonRuns", hidden)!.GetValue(battle)!;
            var encounters = (IDictionary)typeof(AntonRaidBattle).GetField("fiendwarEncounters", hidden)!.GetValue(battle)!;
            var currentField = typeof(AntonRaidBattle).GetField("current", hidden)!;
            var refresh = typeof(AntonRaidBattle).GetMethod("RefreshFiendwarOccupancyLocked", hidden)!;
            int other = first == 30 ? 31 : 30;

            That(battle.View.FiendwarWorldOccupants.IsEmpty, "无预占和Run时无世界展示覆盖");
            var single = AddPending(first, actors[0]);
            var frozen = battle.View;
            Expect((actors[0], first));
            That(!battle.View.FiendwarWorldOccupants.ContainsValue(other), "单侧预占立即展示，不等待另一世界");
            Unchanged();
            single.Cancel(notifyMembers: false);
            Expect();
            That(frozen.FiendwarWorldOccupants.GetValueOrDefault(actors[0].Character) == first,
                "取消发布新快照，不改变已捕获的不可变世界占用快照");

            var retry = AddPending(first, actors[0], actors[1]);
            Expect((actors[0], first), (actors[1], first));
            var opposite = AddPending(other, actors[2]);
            Expect((actors[0], first), (actors[1], first), (actors[2], other));
            opposite.Cancel(notifyMembers: false);
            Expect((actors[0], first), (actors[1], first));
            retry.Cancel(notifyMembers: false);
            Expect();
            Unchanged();

            var completed = AddPending(first, actors[0]);
            completed.Completed = true;
            Refresh();
            Expect();
            pendingMap.Remove(actors[0].Character);
            var superseded = AddPending(first, actors[0]);
            superseded.Superseded = true;
            Refresh();
            Expect();
            pendingMap.Remove(actors[0].Character);
            var ordinary = AddPending(27, actors[0]);
            Expect();
            ordinary.Cancel(notifyMembers: false);
            Unchanged();

            foreach (string terminal in new[] { "cleared", "failed" })
            {
                var activeView = battle.View;
                var pending = AddPending(first, actors[0], actors[1]);
                That(!pending.HasInstalledRun, "终态取消夹具尚无安装Run：" + terminal);
                Expect((actors[0], first), (actors[1], first));
                var view = battle.View;
                currentField.SetValue(battle, view with { Fiendwar = view.Fiendwar! with {
                    Cleared = terminal == "cleared", Failed = terminal == "failed" }, PhaseExpired = true });
                var terminalField = battle.View.Fiendwar;
                pending.Cancel(notifyMembers: false);
                Expect(); // Cancel itself must refresh display despite the terminal battlefield state.
                That(ReferenceEquals(terminalField, battle.View.Fiendwar),
                    "终态pending取消只重算展示，不改变终态战场：" + terminal);
                Unchanged();
                var cancelled = battle.View;
                currentField.SetValue(battle, cancelled with { Fiendwar = activeView.Fiendwar,
                    PhaseExpired = activeView.PhaseExpired });
                Refresh();
                Expect();
            }

            // Build the original run and encounter holders, then exercise the real public release path.
            // No fake Complete/ClearFact or database result transaction is claimed by this fixture.
            var runType = typeof(AntonRaidBattle).GetNestedType("RaidDungeonRun", BindingFlags.NonPublic)!;
            foreach (string terminal in new[] { "active", "cleared", "failed" })
            {
                var activeView = battle.View;
                var loading = AddPending(first, actors[0], actors[1]);
                Guid runId = Guid.NewGuid();
                var bindings = actors.Take(2).Select(actor => (Actor: actor,
                    Identity: new DungeonRunIdentity(actor.Character, 0, 1, runId, 1))).ToArray();
                var run = Activator.CreateInstance(runType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    binder: null, args: [runId, battle.View.Phase, checked((uint)loading.Target.Dungeon), (byte)0,
                        loading.Target.Generation, bindings], culture: null)!;
                runType.GetProperty("FiendwarTarget")!.SetValue(run, loading.Target);
                runType.GetProperty("AreaPending")!.SetValue(run, loading);
                runs.Add(runId, run);
                // Match the exact production Dictionary<Guid,(int,Scale,Started,Deadline)> value type.
                var encounter = (Area: first, Scale: new FiendwarCombatScale(bindings.Select(row => row.Actor.Character), sharedBoss: true),
                    Started: clock.GetUtcNow(), Deadline: clock.GetUtcNow().AddMinutes(20));
                encounters.Add(runId, encounter);
                Refresh();
                Expect((actors[0], first), (actors[1], first));
                runType.GetProperty("Installed")!.SetValue(run, true);
                loading.RunId = runId;
                Refresh();
                if (terminal != "active")
                {
                    var view = battle.View;
                    currentField.SetValue(battle, view with { Fiendwar = view.Fiendwar! with {
                        Cleared = terminal == "cleared", Failed = terminal == "failed" }, PhaseExpired = true });
                }
                var beforeCancelField = battle.View.Fiendwar;
                loading.Cancel(notifyMembers: false);
                Expect((actors[0], first), (actors[1], first));
                That(battle.View.FiendwarWorldOccupants.Count == 2,
                    "已安装Run在当前状态取消pending后，真实Active成员仍展示世界占用：" + terminal);
                if (terminal != "active")
                    That(ReferenceEquals(beforeCancelField, battle.View.Fiendwar),
                        "已安装Run终态取消只重算展示，不改变终态战场：" + terminal);
                Unchanged();
                That(battle.ReleaseDungeon(actors[0], runId, fiendwarFailure: false) is not null,
                    "真实逐人ReleaseDungeon释放第一成员：" + terminal);
                Expect((actors[1], first));
                That(battle.ReleaseDungeon(actors[1], runId, fiendwarFailure: false) is not null,
                    "真实末成员ReleaseDungeon退休原Run：" + terminal);
                Expect();
                That(!runs.Contains(runId) && !encounters.Contains(runId),
                    "最后释放移除原Run及encounter并立即清世界展示：" + terminal);
                Unchanged();
                var released = battle.View;
                currentField.SetValue(battle, released with { Fiendwar = activeView.Fiendwar,
                    PhaseExpired = activeView.PhaseExpired });
                Refresh();
                Expect();
            }
            var next = AddPending(other, actors[0]);
            Expect((actors[0], other));
            next.Cancel(notifyMembers: false);
            Expect();
            Unchanged();

            AntonRaidBattle.FiendwarPending AddPending(int area, params RaidActor[] members)
            {
                int dungeon = battle.FiendwarDefinition!.Areas[area].DungeonId;
                var target = new FiendwarDungeonTarget(battle.Instance, area, dungeon,
                    battle.View.DungeonGenerations.GetValueOrDefault(dungeon), 0, 0, 0, 0);
                var rows = members.Select(actor => new FiendwarAreaTravelReservation(actor, actor.Session.Selected!,
                    new TownTravelPlan(actor.Session.Selected!.Position with { Area = checked((byte)area) },
                        actor.Session.Selected.Return, "ready"), 0, actor.Session.SelectionEpoch,
                    _ => Task.FromResult(true), _ => { })).ToArray();
                var pending = new AntonRaidBattle.FiendwarPending(battle, target, rows);
                foreach (var actor in members) pendingMap.Add(actor.Character, pending);
                Refresh();
                return pending;
            }
            void Refresh() => refresh.Invoke(battle, null);
            void Expect(params (RaidActor Actor, int Area)[] expected)
            {
                var actual = battle.View.FiendwarWorldOccupants;
                That(actual.Count == expected.Length && expected.All(row => actual.GetValueOrDefault(row.Actor.Character, -1) == row.Area)
                    && actual.Values.All(area => area is 30 or 31), "世界占用快照准确且仅覆盖30/31：" + string.Join(",", expected.Select(row => row.Actor.Character + "=" + row.Area)));
            }
            void Unchanged() => That(ReferenceEquals(safe, battle.View.FiendwarPositions)
                && sessions.Select((session, index) => ReferenceEquals(session.Selected, selected[index])).All(value => value)
                && Snapshot() == sql, "世界展示生命周期不改安全位置、Selected、Return或SQLite角色数据");
        }
        finally
        {
            foreach (var session in sessions) session.End();
            foreach (var owner in leases) owner.Dispose();
        }

        string Snapshot()
        {
            using var db = new SqliteConnection("Data Source=" + path + ";Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT * FROM characters ORDER BY id";
            using var reader = command.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read())
                rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(index =>
                    reader.IsDBNull(index) ? "<null>" : reader.GetValue(index) is byte[] blob ? Convert.ToHexString(blob) : Convert.ToString(reader.GetValue(index), System.Globalization.CultureInfo.InvariantCulture))));
            return string.Join("\n", rows);
        }
    }
}
