using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

// 删号是 GM 的显式动作：先数角色存档，force=false 时只汇报不落刀；确认后在单事务里把
// 账号、角色以及所有不带 ON DELETE CASCADE 的引用行一起清掉，避免留下悬空外键。
internal static class AccountDeletionRepository
{
    internal sealed record Outcome(int Characters, bool Deleted);

    internal static Outcome? Delete(SqliteGameDatabase database, string accountId, bool force)
    {
        using var db = database.Open();
        using var write = db.BeginWrite("AccountDeletionRepository.Delete");
        using var tx = write.Transaction;

        if (!Exists(db, tx, accountId)) return null;

        var characterIds = CharacterIds(db, tx, accountId);
        if (characterIds.Count > 0 && !force) return new Outcome(characterIds.Count, false);

        // schema 里只有一部分子表带 CASCADE；其余按外键元数据逐张先清，再删父行。
        foreach (var (table, from, parent, onDelete) in ForeignKeys(db, tx))
        {
            if (onDelete == "CASCADE" || table == parent) continue;
            if (parent == "accounts")
            {
                using var command = db.CreateCommand();
                command.Transaction = tx;
                command.CommandText = "DELETE FROM \"" + table + "\" WHERE \"" + from + "\"=$account";
                command.Parameters.AddWithValue("$account", accountId);
                command.ExecuteNonQuery();
            }
            else if (parent == "characters" && characterIds.Count > 0)
            {
                foreach (long id in characterIds)
                {
                    using var command = db.CreateCommand();
                    command.Transaction = tx;
                    command.CommandText = "DELETE FROM \"" + table + "\" WHERE \"" + from + "\"=$id";
                    command.Parameters.AddWithValue("$id", id);
                    command.ExecuteNonQuery();
                }
            }
        }

        if (characterIds.Count > 0)
        {
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "DELETE FROM characters WHERE account=$account";
            command.Parameters.AddWithValue("$account", accountId);
            command.ExecuteNonQuery();
        }

        using (var command = db.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = "DELETE FROM accounts WHERE account_id=$account";
            command.Parameters.AddWithValue("$account", accountId);
            command.ExecuteNonQuery();
        }

        tx.Commit();
        return new Outcome(characterIds.Count, true);
    }

    static bool Exists(SqliteConnection db, SqliteTransaction tx, string accountId)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT 1 FROM accounts WHERE account_id=$account";
        command.Parameters.AddWithValue("$account", accountId);
        return command.ExecuteScalar() is not null;
    }

    static List<long> CharacterIds(SqliteConnection db, SqliteTransaction tx, string accountId)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT id FROM characters WHERE account=$account ORDER BY id";
        command.Parameters.AddWithValue("$account", accountId);
        var ids = new List<long>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    // 一次读全库外键：表名、引用列、父表、删除动作。
    static List<(string Table, string From, string Parent, string OnDelete)> ForeignKeys(SqliteConnection db, SqliteTransaction tx)
    {
        var tables = new List<string>();
        using (var command = db.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            using var reader = command.ExecuteReader();
            while (reader.Read()) tables.Add(reader.GetString(0));
        }

        var keys = new List<(string, string, string, string)>();
        foreach (string table in tables)
        {
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "PRAGMA foreign_key_list(\"" + table.Replace("\"", "\"\"") + "\")";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                string parent = reader.GetString(2);
                if (parent is not ("accounts" or "characters")) continue;
                keys.Add((table, reader.GetString(3), parent, reader.GetString(6).ToUpperInvariant()));
            }
        }

        return keys;
    }
}
