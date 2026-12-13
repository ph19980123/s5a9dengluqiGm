using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class DatabaseSchemaTests
{
    static void TutorialReadFlagsUpgrade(string root)
    {
        root = Path.Combine(root, "tutorial-read-flags");
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "game.db");
        _ = new CharacterRepository(path);
        using (var db = Open(path))
            Execute(db, "DROP TABLE character_tutorial_read_flags; PRAGMA user_version=215");
        _ = new CharacterRepository(path);
        using (var db = Open(path))
        {
            Check(Query(db, "PRAGMA user_version") is long version && version == SqliteMigrations.CurrentVersion &&
                Query(db, "SELECT count(*) FROM character_tutorial_read_flags") is 0L,
                "v216只新增空已读教程索引表，不为存量角色补101");
            Reject<SqliteException>(() => Execute(db, "INSERT INTO character_tutorial_read_flags VALUES(1,'old',101)"),
                "已读教程索引必须归属真实角色");
            Execute(db, """
                INSERT INTO characters(account,slot,name,revision,town,area,x,y,direction,level,gold)
                VALUES('old',0,'OldFlag',7,38,1,450,234,0,1,123)
                """);
            Execute(db, "INSERT INTO character_tutorial_read_flags VALUES(1,'old',101)");
            Reject<SqliteException>(() => Execute(db, "INSERT INTO character_tutorial_read_flags VALUES(1,'old',102)"),
                "已读教程索引上限101，102越界");
            Reject<SqliteException>(() => Execute(db, "INSERT INTO character_tutorial_read_flags VALUES(1,'other',31)"),
                "已读教程索引不能归属另一账号");
            Check(Query(db, "PRAGMA integrity_check") is "ok" &&
                Query(db, "SELECT count(*) FROM pragma_foreign_key_check") is 0L, "已读教程索引表完整性和外键正确");
        }
        string saved = Snapshot(path);
        _ = new CharacterRepository(path);
        Check(Snapshot(path) == saved, "已读教程索引增量升级重开幂等，不修改旧角色");
    }
}
