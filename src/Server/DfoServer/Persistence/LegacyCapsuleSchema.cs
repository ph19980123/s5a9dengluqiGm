using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal static class LegacyCapsuleSchema
{
    public const string ReserveColumn = "legacy_capsule_reserve INTEGER NOT NULL DEFAULT 0 CHECK(typeof(legacy_capsule_reserve)='integer' AND legacy_capsule_reserve>=0)";
    public const string Ledger = """
        CREATE TABLE account_legacy_capsule_credits(
          source_namespace TEXT NOT NULL CHECK(length(source_namespace)>0),
          source_sha256 TEXT NOT NULL CHECK(length(source_sha256)=64 AND source_sha256 NOT GLOB '*[^0-9a-f]*'),
          source_account TEXT NOT NULL CHECK(length(source_account)>0),
          account TEXT NOT NULL REFERENCES account_adventures(account),
          source_experience INTEGER NOT NULL CHECK(typeof(source_experience)='integer' AND source_experience>=0),
          scale INTEGER NOT NULL CHECK(scale=10),
          credited_experience INTEGER NOT NULL CHECK(typeof(credited_experience)='integer' AND credited_experience>=0 AND credited_experience=source_experience*scale),
          before_revision INTEGER NOT NULL CHECK(before_revision>=0),
          revision INTEGER NOT NULL CHECK(revision=before_revision+1),
          created_at INTEGER NOT NULL CHECK(created_at>=0),
          PRIMARY KEY(source_namespace,source_account),
          UNIQUE(source_sha256,account),
          UNIQUE(source_namespace,account)
        );
        CREATE TRIGGER legacy_capsule_credit_no_update BEFORE UPDATE ON account_legacy_capsule_credits
        BEGIN SELECT RAISE(ABORT,'legacy capsule credit is permanent'); END;
        CREATE TRIGGER legacy_capsule_credit_no_delete BEFORE DELETE ON account_legacy_capsule_credits
        BEGIN SELECT RAISE(ABORT,'legacy capsule credit is permanent'); END;
        """;

    public static void Upgrade(SqliteConnection db, SqliteTransaction tx)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "SELECT sql FROM sqlite_schema WHERE type='table' AND name='account_adventures'";
        string accountSql = (string?)command.ExecuteScalar() ?? throw new InvalidDataException("Missing adventure table");
        command.CommandText = "SELECT count(*) FROM pragma_table_info('account_adventures') WHERE name='legacy_capsule_reserve'";
        if (Convert.ToInt64(command.ExecuteScalar()) == 0)
        {
            command.CommandText = "ALTER TABLE account_adventures ADD COLUMN " + ReserveColumn;
            command.ExecuteNonQuery();
        }
        else if (!Normalize(accountSql).Contains(Normalize(ReserveColumn), StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected existing legacy capsule reserve schema");
        command.CommandText = "SELECT sql FROM sqlite_schema WHERE type='table' AND name='account_legacy_capsule_credits'";
        if (command.ExecuteScalar() is null)
        {
            command.CommandText = Ledger; command.ExecuteNonQuery();
        }
        else
        {
            // Synthetic downgrade fixtures may already contain the exact new schema. Never swallow mismatches.
            var parts = Ledger.Split("\nCREATE TRIGGER", StringSplitOptions.None);
            Validate("table", "account_legacy_capsule_credits", parts[0]);
            Validate("trigger", "legacy_capsule_credit_no_update", "CREATE TRIGGER" + parts[1]);
            Validate("trigger", "legacy_capsule_credit_no_delete", "CREATE TRIGGER" + parts[2]);
        }
        void Validate(string type, string name, string expected)
        {
            command.CommandText = "SELECT sql FROM sqlite_schema WHERE type=$type AND name=$name";
            command.Parameters.Clear(); command.Parameters.AddWithValue("$type", type); command.Parameters.AddWithValue("$name", name);
            if (command.ExecuteScalar() is not string actual || Normalize(actual) != Normalize(expected))
                throw new InvalidDataException("Unexpected existing legacy capsule schema: " + name);
        }
    }

    static string Normalize(string sql) => string.Join(" ", sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).TrimEnd(';');
}
