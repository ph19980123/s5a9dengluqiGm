using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal static class DazzlementTowerSchema
{
    internal const string Table = "account_dazzlement_tower_bindings";
    internal const string Definition = """
        CREATE TABLE account_dazzlement_tower_bindings(
          account TEXT NOT NULL,
          slot INTEGER NOT NULL CHECK(typeof(slot)='integer' AND slot BETWEEN 1 AND 5),
          week INTEGER NOT NULL CHECK(typeof(week)='integer' AND week BETWEEN 10000101 AND 99991231),
          character_id INTEGER UNIQUE REFERENCES characters(id) ON DELETE SET NULL,
          last_entry_day INTEGER NOT NULL CHECK(typeof(last_entry_day)='integer' AND last_entry_day>=0),
          PRIMARY KEY(account,slot)
        );
        """;

    internal const string ProgressTable = "character_dazzlement_tower_progress";
    internal const string ProgressDefinition = """
        CREATE TABLE character_dazzlement_tower_progress(
          character_id INTEGER PRIMARY KEY REFERENCES characters(id),
          account TEXT NOT NULL,
          week INTEGER NOT NULL CHECK(typeof(week)='integer' AND week BETWEEN 10000101 AND 99991231),
          cleared_floors INTEGER NOT NULL CHECK(typeof(cleared_floors)='integer' AND cleared_floors>=0),
          basic_reward_count INTEGER NOT NULL CHECK(typeof(basic_reward_count)='integer' AND basic_reward_count>=0),
          basic_reward_claimed INTEGER NOT NULL CHECK(basic_reward_claimed IN(0,1)),
          slots_json TEXT NOT NULL,
          stash_json TEXT NOT NULL
        );
        """;

    internal const string ClearTable = "character_dazzlement_tower_clears";
    internal const string ClearDefinition = """
        CREATE TABLE character_dazzlement_tower_clears(
          character_id INTEGER NOT NULL REFERENCES characters(id),
          instance_id TEXT NOT NULL,
          account TEXT NOT NULL,
          event_id TEXT NOT NULL,
          task_attempt INTEGER NOT NULL,
          week INTEGER NOT NULL CHECK(typeof(week)='integer' AND week BETWEEN 10000101 AND 99991231),
          game_day INTEGER NOT NULL CHECK(typeof(game_day)='integer' AND game_day>=0),
          floor INTEGER NOT NULL CHECK(typeof(floor)='integer' AND floor>=1),
          dungeon_id INTEGER NOT NULL CHECK(typeof(dungeon_id)='integer' AND dungeon_id>0),
          basic_reward_count INTEGER NOT NULL CHECK(typeof(basic_reward_count)='integer' AND basic_reward_count>=0),
          unlocked_slot INTEGER NOT NULL CHECK(typeof(unlocked_slot)='integer' AND unlocked_slot BETWEEN 0 AND 3),
          drops_json TEXT NOT NULL,
          PRIMARY KEY(character_id,instance_id)
        );
        """;

    // 公网基线 a7203a7 的 v218 已按固定 7 层建出，006b017 才改成按专表 max layer 放宽。
    // v219 只识别这两个已发布形状：旧库原地放宽 CHECK，行布局、外键和已有进度都不动。
    internal const string V218ProgressDefinition = """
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

    internal const string V218ClearDefinition = """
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

    internal static void Upgrade(SqliteConnection db, SqliteTransaction tx)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT sql FROM sqlite_schema WHERE type='table' AND name=$table";
        query.Parameters.AddWithValue("$table", Table);
        var actual = query.ExecuteScalar();
        if (actual is null) SqliteMigrations.Execute(db, tx, Definition);
        else if (actual is not string sql || SqliteMigrations.NormalizeTable(sql, Table) != SqliteMigrations.NormalizeTable(Definition, Table))
            throw new InvalidDataException("眩惑之塔绑定结构不兼容");
    }

    internal static void UpgradeProgress(SqliteConnection db, SqliteTransaction tx)
    {
        // v218 首次建表用当前结构；已有 v218 旧表时留给 v219 原地放宽，不在这里按未知结构重建。
        EnsureTable(db, tx, ProgressTable, ProgressDefinition, "眩惑之塔角色进度结构不兼容", V218ProgressDefinition);
        EnsureTable(db, tx, ClearTable, ClearDefinition, "眩惑之塔通关回执结构不兼容", V218ClearDefinition);
    }

    // v219：公网已应用的 v218 把层数固定在 7 层，专表 max layer 更大时写入会被 CHECK 拒绝。
    internal static void UpgradeLayerLimit(SqliteConnection db, SqliteTransaction tx)
    {
        RelaxFloorLimit(db, tx, ProgressTable, V218ProgressDefinition, ProgressDefinition,
            "cleared_floors BETWEEN 0 AND 7", "cleared_floors>=0", "眩惑之塔角色进度不是已发布的 v218 结构");
        RelaxFloorLimit(db, tx, ClearTable, V218ClearDefinition, ClearDefinition,
            "floor BETWEEN 1 AND 7", "floor>=1", "眩惑之塔通关回执不是已发布的 v218 结构");
    }

    static void RelaxFloorLimit(SqliteConnection db, SqliteTransaction tx, string table, string legacy,
        string current, string legacyLimit, string currentLimit, string mismatchMessage)
    {
        string? actual = TableSql(db, tx, table);
        if (actual is null)
        {
            // v218 若只建出一半，缺失表没有任何行可保留，按当前结构补建；已有表绝不重建。
            SqliteMigrations.Execute(db, tx, current);
            actual = TableSql(db, tx, table) ?? throw new InvalidDataException(mismatchMessage);
        }
        string normalized = SqliteMigrations.NormalizeTable(actual, table);
        if (normalized == SqliteMigrations.NormalizeTable(current, table)) return;
        if (normalized != SqliteMigrations.NormalizeTable(legacy, table)) throw new InvalidDataException(mismatchMessage);
        // 只放宽已知 CHECK，保留行、外键和 max rowid；与迁移事务同提交。
        SqliteMigrations.ReplaceTableConstraint(db, tx, table, legacyLimit, currentLimit);
        string updated = TableSql(db, tx, table) ?? throw new InvalidDataException(mismatchMessage);
        if (SqliteMigrations.NormalizeTable(updated, table) != SqliteMigrations.NormalizeTable(current, table))
            throw new InvalidDataException(mismatchMessage);
    }

    static string? TableSql(SqliteConnection db, SqliteTransaction tx, string table)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT sql FROM sqlite_schema WHERE type='table' AND name=$table";
        query.Parameters.AddWithValue("$table", table);
        return query.ExecuteScalar() as string;
    }

    static void EnsureTable(SqliteConnection db, SqliteTransaction tx, string table, string definition,
        string mismatchMessage, params string[] compatible)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT sql FROM sqlite_schema WHERE type='table' AND name=$table";
        query.Parameters.AddWithValue("$table", table);
        var actual = query.ExecuteScalar();
        if (actual is null) SqliteMigrations.Execute(db, tx, definition);
        else if (actual is not string sql || !Compatible(sql, table, definition, compatible))
            throw new InvalidDataException(mismatchMessage);
    }

    static bool Compatible(string sql, string table, string definition, string[] compatible)
    {
        string normalized = SqliteMigrations.NormalizeTable(sql, table);
        return normalized == SqliteMigrations.NormalizeTable(definition, table) ||
            compatible.Any(candidate => normalized == SqliteMigrations.NormalizeTable(candidate, table));
    }
}
