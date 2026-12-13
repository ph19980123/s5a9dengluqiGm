using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class DatabaseSchemaTests
{
    // 与公网基线 a7203a7 已发布的 v218 DDL 逐字一致（层数固定 7 层）。
    // 内联而不用 DazzlementTowerSchema.V218ProgressDefinition，保证测试约束的是线上真实结构。
    const string PublishedV218Progress = """
        CREATE TABLE character_dazzlement_tower_progress(
          character_id INTEGER PRIMARY KEY REFERENCES characters(id),
          account TEXT NOT NULL,
          week INTEGER NOT NULL CHECK(typeof(week)='integer' AND week BETWEEN 10000101 AND 99991231),
          cleared_floors INTEGER NOT NULL CHECK(typeof(cleared_floors)='integer' AND cleared_floors BETWEEN 0 AND 7),
          basic_reward_count INTEGER NOT NULL CHECK(typeof(basic_reward_count)='integer' AND basic_reward_count>=0),
          basic_reward_claimed INTEGER NOT NULL CHECK(basic_reward_claimed IN(0,1)),
          slots_json TEXT NOT NULL,
          stash_json TEXT NOT NULL
        );
        """;

    const string PublishedV218Clear = """
        CREATE TABLE character_dazzlement_tower_clears(
          character_id INTEGER NOT NULL REFERENCES characters(id),
          instance_id TEXT NOT NULL,
          account TEXT NOT NULL,
          event_id TEXT NOT NULL,
          task_attempt INTEGER NOT NULL,
          week INTEGER NOT NULL CHECK(typeof(week)='integer' AND week BETWEEN 10000101 AND 99991231),
          game_day INTEGER NOT NULL CHECK(typeof(game_day)='integer' AND game_day>=0),
          floor INTEGER NOT NULL CHECK(typeof(floor)='integer' AND floor BETWEEN 1 AND 7),
          dungeon_id INTEGER NOT NULL CHECK(typeof(dungeon_id)='integer' AND dungeon_id>0),
          basic_reward_count INTEGER NOT NULL CHECK(typeof(basic_reward_count)='integer' AND basic_reward_count>=0),
          unlocked_slot INTEGER NOT NULL CHECK(typeof(unlocked_slot)='integer' AND unlocked_slot BETWEEN 0 AND 3),
          drops_json TEXT NOT NULL,
          PRIMARY KEY(character_id,instance_id)
        );
        """;

    const string LayerLimitAccount = """
        INSERT INTO accounts(account_id,salt,password_hash,iterations) VALUES('dazzle-layer',X'01020304',X'05060708',1);
        INSERT INTO characters(account,slot,name,revision,town,area,x,y,direction,gold) VALUES('dazzle-layer',0,'DazzleLayer',7,38,1,450,234,0,456);
        """;

    const string LayerLimitProgress = "INSERT INTO character_dazzlement_tower_progress" +
        "(character_id,account,week,cleared_floors,basic_reward_count,basic_reward_claimed,slots_json,stash_json) " +
        "VALUES(1,'dazzle-layer',20261126,3,2,0,'[]','[]')";

    const string LayerLimitClear = "INSERT INTO character_dazzlement_tower_clears" +
        "(character_id,instance_id,account,event_id,task_attempt,week,game_day,floor,dungeon_id,basic_reward_count,unlocked_slot,drops_json) " +
        "VALUES(1,'0123456789abcdef0123456789abcdef','dazzle-layer','event-1',1,20261126,20261126,3,7601,2,0,'[]')";

    const string HighFloorClear = "INSERT INTO character_dazzlement_tower_clears" +
        "(character_id,instance_id,account,event_id,task_attempt,week,game_day,floor,dungeon_id,basic_reward_count,unlocked_slot,drops_json) " +
        "VALUES(1,'fedcba9876543210fedcba9876543210','dazzle-layer','event-9',2,20261126,20261126,9,7601,2,1,'[]')";

    internal static void DazzlementTowerLayerLimitUpgrade(string root)
    {
        Directory.CreateDirectory(root);

        // 新库：直接按专表 max layer 建出，允许 7 层以上。
        string fresh = Path.Combine(root, "fresh.db");
        _ = new CharacterRepository(fresh);
        using (var db = Open(fresh))
        {
            Check(TableMatches(db, DazzlementTowerSchema.ProgressTable, DazzlementTowerSchema.ProgressDefinition) &&
                TableMatches(db, DazzlementTowerSchema.ClearTable, DazzlementTowerSchema.ClearDefinition),
                "新库眩惑进度与通关回执按专表上限建出");
            Execute(db, LayerLimitAccount);
            Execute(db, LayerLimitProgress.Replace(",3,2,0,", ",9,2,0,", StringComparison.Ordinal));
            Execute(db, HighFloorClear);
            Check(Query(db, "SELECT cleared_floors FROM character_dazzlement_tower_progress") is 9L &&
                Query(db, "SELECT count(*) FROM character_dazzlement_tower_clears WHERE floor=9") is 1L,
                "新库允许写入专表 max layer 超过 7 的层数");
        }

        // 公网已发布 v218：旧表已有进度与回执，v219 放大层数上限但不丢数据。
        string upgrade = Path.Combine(root, "upgrade.db");
        _ = new CharacterRepository(upgrade);
        using (var db = Open(upgrade))
        {
            Execute(db, LayerLimitAccount);
            RewindDazzlementToV218(db, PublishedV218Progress, PublishedV218Clear);
        }
        _ = new CharacterRepository(upgrade);
        using (var db = Open(upgrade))
        {
            Check(Query(db, "PRAGMA user_version") is long version && version == SqliteMigrations.CurrentVersion &&
                TableMatches(db, DazzlementTowerSchema.ProgressTable, DazzlementTowerSchema.ProgressDefinition) &&
                TableMatches(db, DazzlementTowerSchema.ClearTable, DazzlementTowerSchema.ClearDefinition),
                "v218 旧库升级到当前版本并按专表上限放宽层数 CHECK");
            Check(Query(db, "SELECT week||':'||cleared_floors||':'||basic_reward_count FROM character_dazzlement_tower_progress") is "20261126:3:2" &&
                Query(db, "SELECT floor||':'||unlocked_slot FROM character_dazzlement_tower_clears") is "3:0",
                "放宽层数保留公网已部署的进度与通关回执");
            Execute(db, "UPDATE character_dazzlement_tower_progress SET cleared_floors=9");
            Execute(db, HighFloorClear);
            Check(Query(db, "SELECT cleared_floors FROM character_dazzlement_tower_progress") is 9L &&
                Query(db, "SELECT count(*) FROM character_dazzlement_tower_clears WHERE floor=9") is 1L,
                "升级后允许写入 7 层以上的进度与通关回执");
            Reject<SqliteException>(() => Execute(db, "UPDATE character_dazzlement_tower_progress SET cleared_floors=-1"),
                "放宽后仍拒绝负层数进度");
            Reject<SqliteException>(() => Execute(db, "UPDATE character_dazzlement_tower_clears SET floor=0"),
                "放宽后仍拒绝零层通关回执");
            Check(Query(db, "PRAGMA integrity_check") is "ok" && Query(db, "SELECT count(*) FROM pragma_foreign_key_check") is 0L,
                "放宽层数不改完整性、外键与行布局");
        }
        string saved = Snapshot(upgrade);
        _ = new CharacterRepository(upgrade);
        Check(Snapshot(upgrade) == saved, "重复启动不再改写已放宽的层数表");

        // 版本号停在 v217 但表已是 v218 形状：重放 v218 不拒绝，逐级由 v219 放宽。
        string rewound = Path.Combine(root, "rewound-217.db");
        _ = new CharacterRepository(rewound);
        using (var db = Open(rewound))
        {
            Execute(db, LayerLimitAccount);
            RewindDazzlementToV218(db, PublishedV218Progress, PublishedV218Clear);
            Execute(db, "PRAGMA user_version=217");
        }
        _ = new CharacterRepository(rewound);
        using (var db = Open(rewound))
        {
            Check(Query(db, "PRAGMA user_version") is long version && version == SqliteMigrations.CurrentVersion &&
                TableMatches(db, DazzlementTowerSchema.ProgressTable, DazzlementTowerSchema.ProgressDefinition) &&
                Query(db, "SELECT cleared_floors FROM character_dazzlement_tower_progress") is 3L,
                "v217 版本号重放 v218 旧表后仍由 v219 放宽并保留进度");
        }

        // v218 只建出一半：缺失的表按当前结构补建，已有表不重建。
        string partial = Path.Combine(root, "partial.db");
        _ = new CharacterRepository(partial);
        using (var db = Open(partial))
        {
            Execute(db, LayerLimitAccount);
            RewindDazzlementToV218(db, PublishedV218Progress, clears: null);
        }
        _ = new CharacterRepository(partial);
        using (var db = Open(partial))
        {
            Check(Query(db, "PRAGMA user_version") is long version && version == SqliteMigrations.CurrentVersion &&
                TableMatches(db, DazzlementTowerSchema.ClearTable, DazzlementTowerSchema.ClearDefinition) &&
                Query(db, "SELECT count(*) FROM character_dazzlement_tower_clears") is 0L &&
                Query(db, "SELECT cleared_floors FROM character_dazzlement_tower_progress") is 3L,
                "v218 缺失的通关回执表按当前结构补建，已有进度原样保留");
        }

        // 未知形状（例：层数上限被改成 8）必须拒绝并整笔回滚，不能静默改写。
        string unknown = Path.Combine(root, "unknown.db");
        _ = new CharacterRepository(unknown);
        using (var db = Open(unknown))
        {
            Execute(db, LayerLimitAccount);
            RewindDazzlementToV218(db,
                PublishedV218Progress.Replace("cleared_floors BETWEEN 0 AND 7", "cleared_floors BETWEEN 0 AND 8", StringComparison.Ordinal),
                PublishedV218Clear);
        }
        string before = Snapshot(unknown);
        RejectDatabase(() => new CharacterRepository(unknown));
        Check(Snapshot(unknown) == before, "未知层数结构拒绝启动并整笔回滚，保留原库");
    }

    // 只在独立连接上把当前库还原为公网 v218 已发布形状、版本号和一行进度/回执。
    static void RewindDazzlementToV218(SqliteConnection db, string progress, string? clears)
    {
        Execute(db, "DROP TABLE IF EXISTS character_dazzlement_tower_clears; DROP TABLE IF EXISTS character_dazzlement_tower_progress");
        Execute(db, progress);
        Execute(db, LayerLimitProgress);
        if (clears is not null)
        {
            Execute(db, clears);
            Execute(db, LayerLimitClear);
        }
        Execute(db, "PRAGMA user_version=218");
    }

    static bool TableMatches(SqliteConnection db, string table, string definition) =>
        Query(db, "SELECT sql FROM sqlite_schema WHERE type='table' AND name='" + table + "'") is string sql &&
        SqliteMigrations.NormalizeTable(sql, table) == SqliteMigrations.NormalizeTable(definition, table);
}
