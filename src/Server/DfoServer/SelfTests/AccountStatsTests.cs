using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class AccountStatsTests
{
    public static void RunCore()
    {
        int start = Count;
        string root = Path.Combine(Path.GetTempPath(), "account-stats-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "game.db");
            var items = new ItemCatalog(null!, new Dictionary<int, string>(), new Dictionary<int, string>(), 0);
            items.PrefillTemplates(new[] { 3, 4, 5, 6 }.ToDictionary(rarity => 9100 + rarity,
                rarity => new ItemTemplate(9100 + rarity, ItemKind.Equipment, 0, 1, 0, 1, 0, rarity, 1,
                    "[free]", ushort.MaxValue, 0, "stats fixture")));
            var repository = new CharacterRepository(path, rewardItems: items);
            var owners = new AccountOwners();
            using var owner = owners.Acquire("stats-first", () => { });
            using var other = owners.Acquire("stats-other", () => { });
            var first = repository.Create(owner, new("StatsFirst", new(1, 0, 10, 10), null)
                { DungeonState = new(256, 1, 0, 0, 0) });
            var second = repository.Create(owner, new("StatsSecond", new(1, 0, 10, 10), null));
            var outsider = repository.Create(other, new("StatsOther", new(1, 0, 10, 10), null));
            using var db = new SqliteConnection("Data Source=" + path + ";Pooling=False");
            db.Open();
            long Query(string sql)
            {
                using var command = db.CreateCommand();
                command.CommandText = sql;
                return Convert.ToInt64(command.ExecuteScalar());
            }
            void Sql(string sql) { using var command = db.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery(); }
            That(Query("SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('account_stats_daily','account_stats_receipts')") == 2,
                "真实仓储初始化应用统计migration及两张账本表");
            var monday = DateTimeOffset.Parse("2026-11-30T06:00:00+08:00");
            void Add(string account, ushort id, long amount, DateTimeOffset at, string? receipt = null, bool commit = true)
            {
                using var tx = db.BeginTransaction();
                CharacterRepository.AddAccountStat(db, tx, account, id, "fatigue", amount, "fixture", receipt, at);
                if (commit) tx.Commit();
            }
            Add(owner.Account, first.Id, 2, monday.AddTicks(-1), "before-six");
            Add(owner.Account, first.Id, 3, monday, "at-six");
            Add(owner.Account, first.Id, 99, monday, "at-six");
            Add(owner.Account, second.Id, 5, monday, "second-role");
            Add(other.Account, outsider.Id, 11, monday, "at-six");
            Add(owner.Account, first.Id, 13, monday.AddDays(1), "future");
            That(Query("SELECT count(DISTINCT day) FROM account_stats_daily") == 3, "北京时间06点前后落入不同自然统计日");
            string Read(byte period, bool role = false, DateTimeOffset? at = null) =>
                repository.ReadAccountStats(owner, first.Id, period, role, at ?? monday);
            static long Total(string text, int index)
            {
                string line = text.Split('\n').First(row => row.StartsWith("total\t", StringComparison.Ordinal));
                return long.Parse(line.Split('\t')[index + 1]);
            }
            That(Read(0).Contains("current\tStatsFirst\n", StringComparison.Ordinal) &&
                repository.ReadAccountStats(owner, second.Id, 0, false, monday)
                    .Contains("current\tStatsSecond\n", StringComparison.Ordinal),
                "当前角色直接来自选角身份，与账号汇总和是否有事件无关");
            That(Total(Read(0), 0) == 8 && Total(Read(0, true), 0) == 3,
                "今日账号汇总与单角色隔离，重复receipt不累加且不计未来日");
            That(Total(Read(0, at: monday.AddTicks(-1)), 0) == 2 && Total(Read(1), 0) == 8 &&
                Total(Read(1, at: monday.AddTicks(-1)), 0) == 2, "周一06点切换周周期，边界前属于上周");
            That(Total(Read(2), 0) == 10 && Total(Read(2, at: monday.AddDays(1)), 0) == 23,
                "累计保留历史并以查询统计日截止");
            That(Total(repository.ReadAccountStats(other, outsider.Id, 2, false, monday), 0) == 11,
                "相同receipt允许不同账号分别登记且读取不串号");
            Reject<InvalidDataException>(() => repository.ReadAccountStats(other, first.Id, 0, false), "禁止跨账号选角读取");
            Reject<InvalidDataException>(() => repository.ReadAccountStats(owner, first.Id, 3, false), "非法周期拒绝");
            That(owner.Execute(() => Read(2)) == Read(2), "同owner Execute内嵌套ReadAccountStats安全重入");
            Add(owner.Account, first.Id, 17, monday, "rollback", commit: false);
            That(Query("SELECT count(*) FROM account_stats_receipts WHERE event_id='rollback'") == 0 && Total(Read(2), 0) == 10,
                "真实事务回滚同时撤销统计及receipt");
            Add(owner.Account, first.Id, 17, monday, "rollback");
            That(Total(Read(2), 0) == 27, "回滚后相同receipt可正常重试");
            Add(owner.Account, first.Id, 0, monday, "zero");
            Add(owner.Account, first.Id, -1, monday, "negative");
            That(Query("SELECT count(*) FROM account_stats_receipts WHERE event_id IN ('zero','negative')") == 0,
                "零及负增量不占receipt");
            Reject<SqliteException>(() => Sql("INSERT INTO account_stats_daily VALUES('x',1,'x','2026-11-30','fatigue','bad',0)"),
                "账本schema拒绝非正增量");

            var map = new DungeonMap("boss", new(0, 0), 76126, "map/stats-fixture.map");
            var maze = new DungeonMaze(0, 1, 1, "stats-fixture", [map.Position], [map.Position], [map], []);
            var entry = new DungeonEntryPlan(first.Id, first.Revision, 3, 0, byte.MaxValue, 0, maze, map, map);
            var monster = new DungeonRoomMonster(1, [1, 0, 3, 100, 100, 0, 1, 1], "[fixed]", "[normal]", "monster/stats.mob");
            var plan = new DungeonMonsterPlan(new(map, [monster], [], []), [new(0, 20, 1, 3, monster)]);
            That(SinglePlayerDungeonRun.TryCreate(entry, first.DungeonState!.LastAttempt, 1, new([plan], []), new FixtureAuthority(),
                out var run, out _), "无需PVF建立真实疲劳扣点实例");
            long fatigueBefore = Query("SELECT sum(amount) FROM account_stats_daily WHERE metric='fatigue'");
            Sql("CREATE TRIGGER stats_failure AFTER INSERT ON account_stats_daily WHEN NEW.source='room' BEGIN SELECT RAISE(ABORT,'stats rollback'); END");
            Reject<SqliteException>(() => repository.ConsumeDungeonRoomFatigue(owner, first, run!), "账本写故障回滚真实房间疲劳事务");
            var unchanged = repository.LoadCharacter(owner, first.Slot);
            That(unchanged.Revision == first.Revision && unchanged.Fatigue == first.Fatigue &&
                Query("SELECT sum(amount) FROM account_stats_daily WHERE metric='fatigue'") == fatigueBefore,
                "失败后疲劳、revision及统计均保持原值");
            Sql("DROP TRIGGER stats_failure");
            first = repository.ConsumeDungeonRoomFatigue(owner, first, run!);
            That(first.Fatigue!.Remaining == unchanged.Fatigue!.Remaining - 1 &&
                Query("SELECT sum(amount) FROM account_stats_daily WHERE source='room'") == 1, "重试真实扣点与统计原子提交");
            That(repository.ConsumeDungeonRoomFatigue(owner, unchanged, run!).Revision == first.Revision &&
                Query("SELECT sum(amount) FROM account_stats_daily WHERE source='room'") == 1, "原房间提交恢复不重复扣点或累计");

            InventoryItem Equipment(int id, short slot) => new(0, new(InventoryListType.Main, slot), new(id, ItemKind.Equipment, 1));
            first = repository.CommitInventory(owner, first, new(first.Inventory, first.Inventory with
                { Items = first.Inventory.Items.AddRange(new[] { Equipment(9103, 9), Equipment(9104, 10), Equipment(9105, 11), Equipment(9106, 12) }) }, "stats-grant"));
            That(Query("SELECT sum(amount) FROM account_stats_daily WHERE metric='unique'") == 1 &&
                Query("SELECT sum(amount) FROM account_stats_daily WHERE metric='epic'") == 1 &&
                Query("SELECT sum(amount) FROM account_stats_daily WHERE metric='legendary'") == 1 &&
                Query("SELECT count(*) FROM account_stats_receipts WHERE event_id LIKE 'equipment:%'") == 3,
                "真实分配UID按品质3、4、6计数，品质5排除且不占receipt");
            var epic = first.Inventory.Items.Single(item => item.Core.ItemId == 9104);
            first = repository.CommitInventory(owner, first, new(first.Inventory, first.Inventory with
                { Items = first.Inventory.Items.Replace(epic, epic with { Position = new(InventoryListType.Main, 13) }) }, "stats-move"));
            That(Query("SELECT sum(amount) FROM account_stats_daily WHERE metric='epic'") == 1, "已有UID移动不重复统计");
            long maxUid = Query("SELECT max(item_uid) FROM character_inventory_items");
            first = repository.CommitInventory(owner, first, new(first.Inventory, first.Inventory with
                { Items = first.Inventory.Items.Where(item => item.Core.Kind != ItemKind.Equipment).ToImmutableArray() }, "stats-delete"));
            That(Query("SELECT sum(amount) FROM account_stats_daily WHERE metric='epic'") == 1, "删除装备保留历史获得数");
            first = repository.CommitInventory(owner, first, new(first.Inventory, first.Inventory with
                { Items = first.Inventory.Items.Add(Equipment(9104, 9)) }, "stats-regrant"));
            That(first.Inventory.Items.Single(item => item.Core.ItemId == 9104).Uid > maxUid &&
                Query("SELECT sum(amount) FROM account_stats_daily WHERE metric='epic'") == 2,
                "删除最高UID后AUTOINCREMENT不复用，重新获得不被旧receipt吞掉");
            var cold = new CharacterRepository(path, rewardItems: new ItemCatalog(null!, new Dictionary<int, string>(), new Dictionary<int, string>(), 0));
            first = cold.CommitInventory(owner, first, new(first.Inventory, first.Inventory with
                { Items = first.Inventory.Items.Add(Equipment(9199, 10)) }, "stats-cold"));
            That(first.Inventory.Items.Any(item => item.Core.ItemId == 9199) &&
                Query("SELECT sum(amount) FROM account_stats_daily WHERE metric='epic'") == 2,
                "统计模板未预载不阻断既有资产事务，不猜测品质");
            That(Total(new CharacterRepository(path).ReadAccountStats(owner, first.Id, 2, false), 2) == 2,
                "冷仓储重开保持独立账本统计");
            long goldBefore = first.Inventory.Gold;
            first = repository.CommitInventory(owner, first, new(first.Inventory,
                first.Inventory with { Gold = checked((uint)(goldBefore + 101)) }, "stats-gold-income"));
            first = repository.CommitInventory(owner, first, new(first.Inventory,
                first.Inventory with { Gold = checked(first.Inventory.Gold - 37) }, "stats-gold-expense"));
            That(Query("SELECT sum(amount) FROM account_stats_daily WHERE metric='gold_in' AND source='stats-gold-income'") == 101 &&
                Query("SELECT sum(amount) FROM account_stats_daily WHERE metric='gold_out' AND source='stats-gold-expense'") == 37,
                "金币按真实背包事务差额分开记录收支");
            string goldText = repository.ReadAccountStats(owner, first.Id, 2, true);
            That(goldText.Contains("gold\t收入：stats-gold-income\t101\n", StringComparison.Ordinal) &&
                goldText.Contains("gold\t支出：stats-gold-expense\t37\n", StringComparison.Ordinal),
                "金币来源和金额序列化，不用零值占位");
            Sql("CREATE TRIGGER gold_stats_failure AFTER INSERT ON account_stats_daily WHEN NEW.source='stats-gold-rollback' BEGIN SELECT RAISE(ABORT,'gold rollback'); END");
            Reject<SqliteException>(() => repository.CommitInventory(owner, first, new(first.Inventory,
                first.Inventory with { Gold = first.Inventory.Gold + 7 }, "stats-gold-rollback")),  "金币账本故障回滚资产事务");
            That(repository.LoadCharacter(owner, first.Slot).Inventory.Gold == first.Inventory.Gold &&
                Query("SELECT count(*) FROM account_stats_daily WHERE source='stats-gold-rollback'") == 0,
                "金币和账本回滚后保持一致");
            Sql("DROP TRIGGER gold_stats_failure");
            using var replacement = owners.Acquire(owner.Account, () => { });
            Reject<InvalidOperationException>(() => repository.ReadAccountStats(owner, first.Id, 0, false), "失效owner不可读取");
        }
        finally
        {
            SqliteDatabaseBootstrap.ReleaseRuntimePool();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
        Console.WriteLine($"PASS AccountStatsTests ({Count - start} checks): SQLite ledger, rollback, periods, owners, receipts, equipment");
    }

    sealed class FixtureAuthority : DungeonCombatAuthority;
}
