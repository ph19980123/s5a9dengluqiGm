using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class CreatureNameRecoveryTests
{
    // 客户端只要实例名非空就同时绘制实例名与物品名（两者相同也绘制两次），因此旧授予写入的
    // CRE 默认名必须被清成空串；真实改名、资源名为空的宠物以及只差空白的文本都不能误清。
    public static void RunCore()
    {
        int before = Count;
        string root = Path.Combine(Path.GetTempPath(), "creature-name-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "game.db");
            var repository = new CharacterRepository(path);
            using var owner = new AccountOwners().Acquire("creature-name-recovery", static () => { });
            var location = new Location(38, 1, 450, 234, 0);
            string truncated = new('名', 15); // 30 CP936 字节，正是旧 DefaultName 的截断结果
            string overlong = new('名', 20);
            var role = repository.Create(owner, new("PetNames", location, location)
            {
                Inventory = new([
                    Pet(7001, 0, "资源名", level: 5, mode: 1),
                    Pet(7001, 1, "自定义名", level: 6),
                    Pet(7001, 2, "", level: 7),
                    Pet(7002, 3, "资源名", level: 8),
                    Pet(7003, 4, truncated, level: 9),
                    Pet(7004, 5, "资源名", level: 10)
                ])
            });
            var catalog = new ItemCatalog(null!, null!, null!, 0);
            catalog.PrefillTemplates(new Dictionary<int, ItemTemplate>
            {
                [7001] = Template(7001, "资源名"),
                [7002] = Template(7002, ""),
                [7003] = Template(7003, overlong),
                [7004] = Template(7004, "其它资源名")
            });
            using var db = new SqliteConnection("Data Source=" + path + ";Pooling=False;Foreign Keys=True");
            db.Open();
            string Snapshot()
            {
                using var command = db.CreateCommand();
                command.CommandText = "SELECT item_uid,detail FROM inventory_creature_details ORDER BY item_uid";
                using var reader = command.ExecuteReader();
                var rows = new List<string>();
                while (reader.Read()) rows.Add(reader.GetInt64(0) + ":" + reader.GetString(1));
                return JsonSerializer.Serialize(rows);
            }
            void Sql(string sql)
            {
                using var command = db.CreateCommand();
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }

            var repaired = repository.RepairCreatureDefaultNames(catalog);
            var items = role.Inventory.Items.OrderBy(item => item.Position.Index).ToArray();
            long pollutedUid = items[0].Uid, customUid = items[1].Uid, unnamedUid = items[2].Uid;
            long noResourceUid = items[3].Uid, truncatedUid = items[4].Uid, otherResourceUid = items[5].Uid;
            That(repaired.Length == 2 && repaired[0] == new CreatureNameRepair(pollutedUid, 7001, "资源名") &&
                repaired[1] == new CreatureNameRepair(truncatedUid, 7003, truncated),
                "只修复与资源默认名逐字相同的存量实例名，长资源名按30字节截断结果命中");
            var loaded = repository.LoadCharacter(owner, role.Slot);
            That(loaded.Inventory.Find(new(InventoryListType.Pet, 0))!.Creature is { Name: "", Level: 5, Mode: 1, Mode1Field0: 10, Mode1Field1: 5 } &&
                loaded.Inventory.Find(new(InventoryListType.Pet, 1))!.Creature!.Name == "自定义名" &&
                loaded.Inventory.Find(new(InventoryListType.Pet, 2))!.Creature!.Name == "" &&
                loaded.Inventory.Find(new(InventoryListType.Pet, 3))!.Creature!.Name == "资源名" &&
                loaded.Inventory.Find(new(InventoryListType.Pet, 4))!.Creature!.Name == "" &&
                loaded.Inventory.Find(new(InventoryListType.Pet, 5))!.Creature!.Name == "资源名",
                "清空默认名只丢Name；真实改名、未改名、无资源名及不同文本的宠物全部保留");
            string cleaned = Snapshot();
            That(repository.RepairCreatureDefaultNames(catalog).Length == 0 && Snapshot() == cleaned,
                "重开再次修复幂等，不再改写任何已清理行");
            using (var output = new StringWriter())
            {
                using var log = new ServerLog(root, output, fileEnabled: false);
                log.Write("startup", new { Stage = "Creature name recovery", State = "complete", repaired[0].Uid, repaired[0].ItemId });
                That(output.ToString().Contains($"Creature default name cleared. uid={pollutedUid} item=7001."),
                    "修复日志以英文纯文本保留UID与模板，不输出玩家自定义名");
            }

            // 用真实行回填一份旧值，验证后续失败整笔回滚、不会留下半清空状态。
            string polluted = JsonSerializer.Serialize(new CreatureDetail { Name = "资源名", Level = 6, Satiety = 100, Experience = 60 });
            Sql($"UPDATE inventory_creature_details SET detail='{polluted}' WHERE item_uid={customUid}");
            string rollbackBefore = Snapshot();
            Sql("CREATE TRIGGER creature_name_recovery_fail BEFORE UPDATE ON inventory_creature_details " +
                "BEGIN SELECT RAISE(ABORT,'creature name rollback'); END");
            Reject<SqliteException>(() => repository.RepairCreatureDefaultNames(catalog), "宠物名修复中途SQL故障向上传播");
            That(Snapshot() == rollbackBefore, "修复失败不留下已清空的前置行或版本变化");
            Sql("DROP TRIGGER creature_name_recovery_fail");
            var second = repository.RepairCreatureDefaultNames(catalog);
            That(second.Length == 1 && second[0] == new CreatureNameRepair(customUid, 7001, "资源名") &&
                repository.LoadCharacter(owner, role.Slot).Inventory.Find(new(InventoryListType.Pet, 1))!.Creature!.Name == "",
                "回填的旧值在故障移除后仍能被同一规则修复");
            That(repository.RepairCreatureDefaultNames(catalog).Length == 0, "重复修复不再命中");
            That(loaded.Inventory.Items.All(item => item.Uid != 0) && unnamedUid != noResourceUid && otherResourceUid != 0,
                "修复保留原UID，不重排或重建宠物实例");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestFiles.DeleteDirectory(root, true);
        }
        Console.WriteLine($"PASS {Count - before} creature default name recovery assertions");
    }

    static InventoryItem Pet(int itemId, short slot, string name, byte level, byte mode = 0)
        => new(0, new(InventoryListType.Pet, slot), new(itemId, ItemKind.Creature, 0))
        {
            Creature = new()
            {
                Name = name, Level = level, Satiety = 100, Mode = mode,
                Mode1Field0 = mode == 1 ? (byte)10 : (byte)0, Mode1Field1 = mode == 1 ? (byte)5 : (byte)0,
                Experience = level * 10
            }
        };

    static ItemTemplate Template(int id, string resourceName) =>
        new(id, ItemKind.Creature, 26, 1, 0, 1, 0, 0, 0, "", 0, 0, "物品名") { CreatureName = resourceName };
}
