using System.Globalization;
using System.Text;
using DfoServer.Game.Accounts;
using DfoServer.Game.BattlePass;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Models;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    internal const string AccountStatsSchema = """
        CREATE TABLE IF NOT EXISTS account_stats_daily(
          account TEXT NOT NULL, character_id INTEGER NOT NULL, character_name TEXT NOT NULL,
          day TEXT NOT NULL, metric TEXT NOT NULL, source TEXT NOT NULL, amount INTEGER NOT NULL CHECK(amount>0),
          PRIMARY KEY(account,character_id,day,metric,source));
        CREATE TABLE IF NOT EXISTS account_stats_receipts(
          account TEXT NOT NULL, event_id TEXT NOT NULL, PRIMARY KEY(account,event_id));
        """;

    static string StatsDay(DateTimeOffset at) => at.ToOffset(TimeSpan.FromHours(8)).AddHours(-6)
        .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static void AddAccountStat(SqliteConnection db, SqliteTransaction tx, string account, ushort id,
        string metric, long amount, string source, string? receipt = null, DateTimeOffset? at = null)
    {
        if (amount <= 0) return;
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$account", account);
        if (receipt is not null)
        {
            command.Parameters.AddWithValue("$event", receipt);
            command.CommandText = "INSERT INTO account_stats_receipts VALUES($account,$event) ON CONFLICT DO NOTHING";
            if (command.ExecuteNonQuery() == 0) return;
        }
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$day", StatsDay(at ?? DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$metric", metric);
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$amount", amount);
        command.CommandText = """
            INSERT INTO account_stats_daily(account,character_id,character_name,day,metric,source,amount)
            SELECT account,id,name,$day,$metric,$source,$amount FROM characters WHERE account=$account AND id=$id
            ON CONFLICT(account,character_id,day,metric,source) DO UPDATE SET
              amount=account_stats_daily.amount+excluded.amount,character_name=excluded.character_name
            """;
        if (command.ExecuteNonQuery() != 1) throw new InvalidDataException("统计角色身份不存在");
    }

    void RecordAccountStatsEquipment(SqliteConnection db, SqliteTransaction tx, AccountOwners.Lease owner,
        ushort characterId, InventoryItem item, string source)
    {
        if (item.Core.Kind != DfoServer.GameWorld.Items.ItemKind.Equipment || rewardItems is null) return;
        // 统计不阻断既有资产事务，也不在写锁内读PVF或猜测未预载装备的品质。
        if (!rewardItems.TryGetLoaded(item.Core.ItemId, out var template)) return;
        string? metric = template.Rarity switch { 3 => "unique", 4 => "epic", 6 => "legendary", _ => null };
        if (metric is not null)
            AddAccountStat(db, tx, owner.Account, characterId, metric, 1, source,
                FormattableString.Invariant($"equipment:{item.Uid}"));
    }

    static void RecordAccountStatsAbyss(SqliteConnection db, SqliteTransaction tx, string account,
        SinglePlayerDungeonRun run, PreparedDungeonDeath prepared)
    {
        // 直接准备权威完成事实，不依赖战令是否启用。
        var fact = BattlePassHellCosmoCompletion.Prepare(run, prepared, TimeProvider.System);
        if (fact is null) return;
        AddAccountStat(db, tx, account, prepared.Death.Identity.CharacterId, "abyss", 1,
            fact.SourceKind, "abyss:" + fact.SourceId);
        ApplyActiveness(db, tx, account, prepared.Death.Identity.CharacterId, 1, 1, fact.PlannedAt);
    }

    public string ReadAccountStats(AccountOwners.Lease owner, ushort selectedId, byte period, bool characterOnly) =>
        ReadAccountStats(owner, selectedId, period, characterOnly, DateTimeOffset.UtcNow);

    internal string ReadAccountStats(AccountOwners.Lease owner, ushort selectedId, byte period, bool characterOnly, DateTimeOffset at) => owner.Execute(() =>
    {
        if (period > 2) throw new InvalidDataException("统计周期无效");
        using var db = database.Open();
        using var tx = db.BeginRead();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$account", owner.Account);
        command.Parameters.AddWithValue("$id", selectedId);
        command.CommandText = "SELECT name FROM characters WHERE account=$account AND id=$id";
        string currentName = command.ExecuteScalar() as string ?? throw new InvalidDataException("统计角色不属于当前账号");
        string adventureName = "";
        try
        {
            command.CommandText = "SELECT CASE WHEN name_initialized=1 THEN name ELSE '' END FROM account_adventures WHERE account=$account";
            adventureName = command.ExecuteScalar() as string ?? "";
        }
        catch (SqliteException)
        {
            adventureName = "";
        }
        var day = DateOnly.ParseExact(StatsDay(at), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var from = period == 1 ? day.AddDays(-(((int)day.DayOfWeek + 6) % 7)) : period == 0 ? day : new DateOnly(1, 1, 1);
        command.Parameters.AddWithValue("$from", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$through", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$all", period == 2 ? 1 : 0);
        command.Parameters.AddWithValue("$role", characterOnly ? 1 : 0);
        DateOnly? firstRecorded = null;
        if (period == 2)
        {
            command.CommandText = """
                SELECT min(day) FROM account_stats_daily
                WHERE account=$account AND ($role=0 OR character_id=$id) AND day<=$through
                """;
            if (command.ExecuteScalar() is string first &&
                DateOnly.TryParseExact(first, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                firstRecorded = parsed;
        }

        static string Clean(string text) => text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        string Filter = "account=$account AND ($role=0 OR character_id=$id) AND day<=$through AND ($all=1 OR day>=$from)";

        var totals = new Dictionary<string, long>();
        command.CommandText = $"SELECT metric,sum(amount) FROM account_stats_daily WHERE {Filter} GROUP BY metric";
        using (var reader = command.ExecuteReader())
            while (reader.Read()) totals[reader.GetString(0)] = reader.GetInt64(1);

        var rows = new List<(string Name, long[] Values)>();
        command.CommandText = $"""
            SELECT character_name,
              sum(CASE WHEN metric='fatigue' THEN amount ELSE 0 END),
              sum(CASE WHEN metric='abyss' THEN amount ELSE 0 END),
              sum(CASE WHEN metric='epic' THEN amount ELSE 0 END),
              sum(CASE WHEN metric='unique' THEN amount ELSE 0 END),
              sum(CASE WHEN metric='legendary' THEN amount ELSE 0 END)
            FROM account_stats_daily WHERE {Filter}
            GROUP BY character_id,character_name ORDER BY character_name
            """;
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                rows.Add((reader.GetString(0), [reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
                    reader.GetInt64(4), reader.GetInt64(5)]));

        var sources = new List<(string Name, long Amount)>();
        command.CommandText = $"SELECT source,sum(amount) FROM account_stats_daily WHERE {Filter} AND metric='epic' GROUP BY source ORDER BY sum(amount) DESC";
        using (var reader = command.ExecuteReader())
            while (reader.Read()) sources.Add((reader.GetString(0), reader.GetInt64(1)));

        var gold = new List<(string Metric, string Source, long Amount)>();
        command.CommandText = $"SELECT metric,source,sum(amount) FROM account_stats_daily WHERE {Filter} AND metric IN ('gold_in','gold_out') GROUP BY metric,source ORDER BY metric,source";
        using (var reader = command.ExecuteReader())
            while (reader.Read()) gold.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));

        string range = period switch
        {
            0 => $"今日 {day:yyyy-MM-dd}",
            1 => $"本周 {from:yyyy-MM-dd}~{day:yyyy-MM-dd}",
            _ => firstRecorded is { } start ? $"累计 自 {start:yyyy-MM-dd} 起" : "累计 暂无记录",
        };
        var text = new StringBuilder("ASR1\n");
        text.Append("account\t").Append(Clean(owner.Account)).Append('\n');
        text.Append("adventure\t").Append(Clean(adventureName)).Append('\n');
        text.Append("current\t").Append(Clean(currentName)).Append('\n');
        text.Append("range\t").Append(range).Append('\n');
        text.Append("total\t").Append(totals.GetValueOrDefault("fatigue")).Append('\t')
            .Append(totals.GetValueOrDefault("abyss")).Append('\t').Append(totals.GetValueOrDefault("epic"))
            .Append('\t').Append(totals.GetValueOrDefault("unique")).Append('\t')
            .Append(totals.GetValueOrDefault("legendary")).Append('\n');
        foreach (var row in rows)
        {
            text.Append("char\t").Append(Clean(row.Name));
            foreach (long value in row.Values) text.Append('\t').Append(value);
            text.Append('\n');
        }
        foreach (var source in sources)
            text.Append("source\t").Append(Clean(source.Name)).Append('\t').Append(source.Amount).Append('\n');
        text.Append("gold_scope\tinventory_transactions\n");
        foreach (var row in gold)
            text.Append("gold\t").Append(row.Metric == "gold_in" ? "收入：" : "支出：")
                .Append(Clean(row.Source)).Append('\t').Append(row.Amount).Append('\n');
        return text.ToString();
    });
}
