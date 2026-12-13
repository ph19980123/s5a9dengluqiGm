using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Activity;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Mailbox;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IActivenessStore
{
    internal const string ActivenessSchema = """
        CREATE TABLE IF NOT EXISTS character_daily_activity(
          account TEXT NOT NULL,
          character_id INTEGER NOT NULL,
          day INTEGER NOT NULL,
          points INTEGER NOT NULL DEFAULT 0 CHECK(points>=0),
          done INTEGER NOT NULL DEFAULT 0 CHECK(done BETWEEN 0 AND 255),
          claimed INTEGER NOT NULL DEFAULT 0 CHECK(claimed BETWEEN 0 AND 7),
          progress_1 INTEGER NOT NULL DEFAULT 0 CHECK(progress_1>=0),
          progress_2 INTEGER NOT NULL DEFAULT 0 CHECK(progress_2>=0),
          progress_3 INTEGER NOT NULL DEFAULT 0 CHECK(progress_3>=0),
          progress_4 INTEGER NOT NULL DEFAULT 0 CHECK(progress_4>=0),
          progress_5 INTEGER NOT NULL DEFAULT 0 CHECK(progress_5>=0),
          progress_6 INTEGER NOT NULL DEFAULT 0 CHECK(progress_6>=0),
          progress_7 INTEGER NOT NULL DEFAULT 0 CHECK(progress_7>=0),
          progress_8 INTEGER NOT NULL DEFAULT 0 CHECK(progress_8>=0),
          updated_at INTEGER NOT NULL DEFAULT 0,
          PRIMARY KEY(account,character_id));
        """;

    sealed class ActivityRow
    {
        public int Day;
        public int Points;
        public int Done;
        public int Claimed;
        public readonly int[] Progress = new int[8];

        public ActivenessSnapshot Snapshot() => new(Day, ActivenessCatalog.Fingerprint, checked((ushort)Points),
            checked((byte)Claimed), [.. Progress.Select(value => checked((ushort)value))]);
    }

    static ActivityRow NewActivityRow(int day)
    {
        var row = new ActivityRow { Day = day };
        return row;
    }

    static ActivityRow? ReadActivityRow(SqliteConnection db, SqliteTransaction? tx, string account, ushort characterId)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$account", account);
        command.Parameters.AddWithValue("$id", characterId);
        command.CommandText = """
            SELECT day,points,done,claimed,progress_1,progress_2,progress_3,progress_4,
                   progress_5,progress_6,progress_7,progress_8
            FROM character_daily_activity WHERE account=$account AND character_id=$id
            """;
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var row = new ActivityRow
        {
            Day = reader.GetInt32(0),
            Points = reader.GetInt32(1),
            Done = reader.GetInt32(2),
            Claimed = reader.GetInt32(3),
        };
        for (int i = 0; i < 8; i++) row.Progress[i] = reader.GetInt32(4 + i);
        if (row.Day <= 0 || row.Points < 0 || row.Done is < 0 or > 255 || row.Claimed is < 0 or > 7)
            throw new InvalidDataException("活跃度状态越界");
        // 目录可由 activeness.json 调整：进度夹到当前目标，完成位与积分按当前目录重算。
        int done = 0;
        for (int i = 0; i < 8; i++)
        {
            if (row.Progress[i] < 0) throw new InvalidDataException("活跃度任务进度越界");
            int target = ActivenessCatalog.Tasks[i].Target;
            if (row.Progress[i] > target) row.Progress[i] = target;
            if (row.Progress[i] >= target) done |= 1 << i;
        }
        row.Done = done;
        row.Points = ActivenessCatalog.PointsFor((byte)row.Done);
        return row;
    }

    static void UpsertActivityRow(SqliteConnection db, SqliteTransaction tx, string account, ushort characterId,
        ActivityRow row, DateTimeOffset at)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$account", account);
        command.Parameters.AddWithValue("$id", characterId);
        command.Parameters.AddWithValue("$day", row.Day);
        command.Parameters.AddWithValue("$points", row.Points);
        command.Parameters.AddWithValue("$done", row.Done);
        command.Parameters.AddWithValue("$claimed", row.Claimed);
        for (int i = 0; i < 8; i++) command.Parameters.AddWithValue("$p" + (i + 1), row.Progress[i]);
        command.Parameters.AddWithValue("$at", at.ToUnixTimeSeconds());
        command.CommandText = """
            INSERT INTO character_daily_activity(account,character_id,day,points,done,claimed,
              progress_1,progress_2,progress_3,progress_4,progress_5,progress_6,progress_7,progress_8,updated_at)
            VALUES($account,$id,$day,$points,$done,$claimed,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$at)
            ON CONFLICT(account,character_id) DO UPDATE SET
              day=excluded.day,points=excluded.points,done=excluded.done,claimed=excluded.claimed,
              progress_1=excluded.progress_1,progress_2=excluded.progress_2,progress_3=excluded.progress_3,
              progress_4=excluded.progress_4,progress_5=excluded.progress_5,progress_6=excluded.progress_6,
              progress_7=excluded.progress_7,progress_8=excluded.progress_8,updated_at=excluded.updated_at
            """;
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("活跃度状态写入未命中");
    }

    // 与掉落/疲劳/结算共用同一个事务；只记已确认的权威事件，不接受客户端上报。
    // 副本结算的任务映射：魔界裂缝316、艾肯5097/5098、史诗之路400000097/098，异次元裂缝读入口标记。
    // 「异次元裂缝」标记由结算调用方按 DungeonCatalog 冻结的副本定义传入（DfoServer.GameWorld 不在此层可达）。
    internal static void ApplyActivenessClear(SqliteConnection db, SqliteTransaction tx, string account, ushort characterId,
        DfoServer.Game.Dungeons.SinglePlayerDungeonRun run, bool crackOfDimension, string receipt, DateTimeOffset at)
    {
        var entry = run.Entry;
        if (entry.IsPractice || entry.IsTrainingRoom || entry.IsTutorial || entry.IsClassExperience ||
            entry.IsQuestReplay || entry.RaidEntry is not null) return;
        int task = run.DungeonId switch
        {
            316 => 2,
            5097 or 5098 => 3,
            400000097 or 400000098 => 8,
            _ => crackOfDimension ? 7 : 0,
        };
        if (task == 0) return;
        ApplyActiveness(db, tx, account, characterId, task, 1, at);
        string metric = task switch { 2 => "crack", 3 => "ekern", 7 => "dimension", 8 => "epicroad", _ => "" };
        if (metric.Length != 0)
            AddAccountStat(db, tx, account, characterId, metric, 1, "dungeon:" + run.DungeonId, "activity:" + receipt);
    }

    internal static void ApplyActiveness(SqliteConnection db, SqliteTransaction tx, string account, ushort characterId,
        int taskId, int amount, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(account) || characterId == 0 || taskId is < 1 or > 8 || amount <= 0) return;
        int day = ActivenessCatalog.Day(at);
        var row = ReadActivityRow(db, tx, account, characterId) ?? NewActivityRow(day);
        if (row.Day != day)
        {
            row = NewActivityRow(day);
        }
        int index = taskId - 1;
        var task = ActivenessCatalog.Tasks[index];
        if (row.Progress[index] >= task.Target) return;
        int progress = Math.Min(task.Target, row.Progress[index] + amount);
        row.Progress[index] = progress;
        int mask = 1 << index;
        if (progress >= task.Target && (row.Done & mask) == 0)
        {
            row.Done |= mask;
            row.Points = ActivenessCatalog.PointsFor((byte)row.Done);
        }
        UpsertActivityRow(db, tx, account, characterId, row, at);
    }

    public ActivenessSnapshot ReadActiveness(AccountOwners.Lease owner, ushort characterId, DateTimeOffset at)
    {
        using var db = database.Open();
        using var tx = db.BeginRead();
        int day = ActivenessCatalog.Day(at);
        var row = ReadActivityRow(db, tx, owner.Account, characterId) ?? NewActivityRow(day);
        if (row.Day != day) row = NewActivityRow(day);
        return row.Snapshot();
    }

    public ActivenessClaimResult ClaimActiveness(AccountOwners.Lease owner, ushort characterId, int claim,
        int expectedDay, long expectedFingerprint, long expectedGeneration, DateTimeOffset at,
        ImmutableArray<InventoryItem> attachments, string mailText)
    {
        if (claim is < 1 or > 3) return new(NewActivityRow(ActivenessCatalog.Day(at)).Snapshot(), ActivenessClaimStatus.Failed);
        int day = ActivenessCatalog.Day(at);
        if (expectedDay != day || expectedFingerprint != ActivenessCatalog.Fingerprint)
            return new(NewActivityRow(day).Snapshot(), ActivenessClaimStatus.Stale);
        if (expectedGeneration < 0 || (ulong)expectedGeneration != (ulong)owner.Generation)
            return new(NewActivityRow(day).Snapshot(), ActivenessClaimStatus.Owner);
        using var db = database.Open();
        using var write = db.BeginWrite("CharacterRepository.ClaimActiveness");
        using var tx = write.Transaction;
        var row = ReadActivityRow(db, tx, owner.Account, characterId);
        if (row is null || row.Day != day)
            return new((row ?? NewActivityRow(day)).Snapshot(), ActivenessClaimStatus.Stale);
        var snapshot = row.Snapshot();
        int mask = 1 << (claim - 1);
        if ((row.Claimed & mask) != 0)
            return new(snapshot, ActivenessClaimStatus.Ok, Replayed: true);
        var reward = ActivenessCatalog.Rewards[claim - 1];
        if (row.Points < reward.Required)
            return new(snapshot, ActivenessClaimStatus.NotReady);
        if (attachments.IsDefaultOrEmpty)
            return new(snapshot, ActivenessClaimStatus.Failed);
        var recipient = FindMailRecipientById(db, tx, characterId);
        if (recipient is null || recipient.Account != owner.Account)
            return new(snapshot, ActivenessClaimStatus.Failed);
        row.Claimed |= mask;
        UpsertActivityRow(db, tx, owner.Account, characterId, row, at);
        var delivery = new MailboxDelivery($"private_activity:{day}:{reward.Id}:{characterId}",
            recipient, "每日活跃度", mailText, 0, attachments, at.ToUnixTimeSeconds());
        var (error, mailId) = DeliverMailInTransaction(db, tx, delivery);
        if (error != MailboxError.None)
            return new(snapshot, ActivenessClaimStatus.Failed);
        tx.Commit();
        return new(row.Snapshot(), ActivenessClaimStatus.Ok, false, mailId);
    }
}
