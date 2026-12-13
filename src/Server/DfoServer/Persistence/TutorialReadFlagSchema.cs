using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

// 角色级「已读教程/引导索引」位集合（0..101）。
// 客户端在 0x03B32D50 解析选角 ACK4 的教程表（prefix:u8,count:u8,index:u8*count）时先清空
// 0x646BD60 的 102 字节，再逐项置位，合法索引上限 101（0x65）。
// 服务端在 C2S 143 收到 [0][101][1]（材质转换指南）时落库，下一次选角 ACK4 回灌，
// 不新增账号级结构，也不改写训练检查点 30/31/36/38 的既有语义。
internal static class TutorialReadFlagSchema
{
    internal const string Definition = """
        CREATE TABLE IF NOT EXISTS character_tutorial_read_flags(
            character_id INTEGER NOT NULL,
            account TEXT NOT NULL,
            flag_index INTEGER NOT NULL CHECK(flag_index BETWEEN 0 AND 101),
            PRIMARY KEY(character_id,flag_index),
            FOREIGN KEY(character_id,account) REFERENCES characters(id,account) ON DELETE CASCADE
        );
        """;

    internal static void Upgrade(SqliteConnection db, SqliteTransaction tx) =>
        SqliteMigrations.Execute(db, tx, Definition);

    internal static void Validate(SqliteConnection db, SqliteTransaction tx)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT sql FROM sqlite_schema WHERE type='table' AND name='character_tutorial_read_flags'";
        if (command.ExecuteScalar() is not string sql) throw new InvalidDataException("缺少角色已读教程索引表");
        string compact = string.Concat(sql.Where(value => !char.IsWhiteSpace(value)));
        if (!compact.Contains("CHECK(flag_indexBETWEEN0AND101)", StringComparison.OrdinalIgnoreCase) ||
            !compact.Contains("PRIMARYKEY(character_id,flag_index)", StringComparison.OrdinalIgnoreCase) ||
            !compact.Contains("FOREIGNKEY(character_id,account)REFERENCEScharacters(id,account)", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("角色已读教程索引表的约束或外键不是已确认结构");
    }
}
