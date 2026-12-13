using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.CollectBox;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class CollectBoxAccountSharingTests
{
    public static void RunCore()
    {
        string root = Path.Combine(Path.GetTempPath(), "s5a9-collectbox-account-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "game.db");
            var repo = new CharacterRepository(path);
            var auth = new AuthenticationService(new AuthenticationRepository(path));
            auth.Create("collectbox_a", "fixture-password");
            auth.Create("collectbox_b", "fixture-password");
            var owners = new AccountOwners();
            using var accountA = owners.Acquire("collectbox_a", () => { });
            using var accountB = owners.Acquire("collectbox_b", () => { });
            var point = new Location(1, 0, 10, 10);
            var first = repo.Create(accountA, new("CBFirst", point, point));
            var second = repo.Create(accountA, new("CBSecond", point, point));
            var other1 = repo.Create(accountB, new("CBOther", point, point));
            var other2 = repo.Create(accountB, new("CBOther2", point, point));

            // Recreate a v223 per-character database: same slot/item overlaps and must dedupe,
            // unique items must be unioned, the earliest character's selected box is retained,
            // and expiration uses the later deadline so progress is never shortened.
            using (var db = new SqliteConnection("Data Source=" + path + ";Pooling=False;Foreign Keys=True"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = $"""
                    DROP TABLE account_collectbox_expirations;
                    DROP TABLE account_collectbox_slots;
                    DROP TABLE account_collectbox_state;
                    INSERT INTO character_collectbox_state(character_id,account,selected_box) VALUES
                        ({first.Id},'collectbox_a',1),({second.Id},'collectbox_a',2);
                    INSERT INTO character_collectbox_slots(character_id,account,box_index,slot_index,item_id) VALUES
                        ({first.Id},'collectbox_a',1,4,10001),
                        ({second.Id},'collectbox_a',1,4,10001),
                        ({second.Id},'collectbox_a',1,5,10002);
                    INSERT INTO character_collectbox_expirations(character_id,account,box_index,expires_at) VALUES
                        ({first.Id},'collectbox_a',1,200),({second.Id},'collectbox_a',1,500);
                    PRAGMA user_version=223;
                    """;
                cmd.ExecuteNonQuery();
            }
            using (var db = new SqliteConnection("Data Source=" + path + ";Pooling=False;Foreign Keys=True"))
            {
                db.Open();
                SqliteMigrations.Apply(db);
            }

            var shared = repo.List(accountA);
            That(shared.Length == 2 && shared.All(character => character.CollectBox.SelectedBox == 1 &&
                    character.CollectBox.Items.Length == 2 && character.CollectBox.Items.Any(item => item.ItemId == 10001) &&
                    character.CollectBox.Items.Any(item => item.ItemId == 10002) && character.CollectBox.Expiration(1) == 500),
                "v223旧角色收集记录迁移为账号并集，两角色读取同一箱，重复项去重且期限取最大值");

            var before = shared.Single(character => character.Id == second.Id);
            var after = before.CollectBox.Add(1, 6, 10003);
            var inventory = new InventoryPlan(before.Inventory, before.Inventory, "collectbox_account_share_test");
            repo.CommitCollectBox(accountA, new CollectBoxPlan(before, after, inventory));
            var reloaded = repo.List(accountA);
            That(reloaded.All(character => character.CollectBox.Items.Any(item => item.ItemId == 10003)),
                "一个角色提交收集后，同账号另一角色重载立即读到共享变化");
            var otherCharacters = repo.List(accountB);
            That(otherCharacters.Length == 2 && otherCharacters.All(character =>
                    character.CollectBox.Items.IsEmpty && character.CollectBox.SelectedBox == 0),
                "账号共享边界隔离，不泄漏到其他账号");

            // Conflicting legacy slots must abort the entire migration and retain old rows/version.
            using (var db = new SqliteConnection("Data Source=" + path + ";Pooling=False;Foreign Keys=True"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = $"""
                    INSERT INTO character_collectbox_slots(character_id,account,box_index,slot_index,item_id) VALUES
                        ({other1.Id},'collectbox_b',2,8,20001),
                        ({other2.Id},'collectbox_b',2,8,20002);
                    PRAGMA user_version=223;
                    """;
                cmd.ExecuteNonQuery();
            }
            bool conflictRejected = false;
            try
            {
                using var db = new SqliteConnection("Data Source=" + path + ";Pooling=False;Foreign Keys=True");
                db.Open();
                SqliteMigrations.Apply(db);
            }
            catch (InvalidDataException) { conflictRejected = true; }
            long versionAfterConflict;
            long oldConflictRows;
            using (var db = new SqliteConnection("Data Source=" + path + ";Pooling=False;Foreign Keys=True"))
            {
                db.Open(); using var cmd = db.CreateCommand();
                cmd.CommandText = "PRAGMA user_version";
                versionAfterConflict = Convert.ToInt64(cmd.ExecuteScalar());
                cmd.CommandText = "SELECT COUNT(*) FROM character_collectbox_slots WHERE account='collectbox_b'";
                oldConflictRows = Convert.ToInt64(cmd.ExecuteScalar());
            }
            That(conflictRejected && versionAfterConflict == 223 && oldConflictRows == 2,
                "旧角色物理槽冲突时拒绝迁移并回滚版本，原两条记录保留");
            Console.WriteLine("PASS 账号角色共享收集箱：旧数据迁移、合并去重、写入传播、账号隔离与冲突回滚");
        }
        finally
        {
            SqliteDatabaseBootstrap.ReleaseRuntimePool();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}

