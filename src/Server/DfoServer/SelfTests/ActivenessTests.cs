using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Activity;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class ActivenessTests
{
    public static void RunCore()
    {
        int start = Count;
        string root = Path.Combine(Path.GetTempPath(), "activeness-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "game.db");
            var repository = new CharacterRepository(path);
            var owners = new AccountOwners();
            using var owner = owners.Acquire("activity-owner", () => { });
            var character = repository.Create(owner, new("ActivityRole", new(1, 0, 10, 10), null));
            using var db = new SqliteConnection("Data Source=" + path + ";Pooling=False");
            db.Open();
            long Query(string sql)
            {
                using var command = db.CreateCommand();
                command.CommandText = sql;
                return Convert.ToInt64(command.ExecuteScalar());
            }
            void Apply(int task, int amount, DateTimeOffset at)
            {
                using var tx = db.BeginTransaction();
                CharacterRepository.ApplyActiveness(db, tx, owner.Account, character.Id, task, amount, at);
                tx.Commit();
            }
            ImmutableArray<InventoryItem> Attachment() =>
                [new(0, new(InventoryListType.Main, 0), new(990027401, ItemKind.Material, 1))];

            That(Query("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='character_daily_activity'") == 1,
                "迁移创建每日活跃度表");
            var beforeSix = DateTimeOffset.Parse("2026-12-05T05:59:00+08:00");
            var dayStart = DateTimeOffset.Parse("2026-12-05T06:00:00+08:00");
            Apply(6, 30, beforeSix);
            var early = repository.ReadActiveness(owner, character.Id, beforeSix);
            That(early.Day == 20261204 && early.Progress[5] == 30 && early.Points == 0,
                "06点前计入前一活跃日且疲劳进度保留");
            var reset = repository.ReadActiveness(owner, character.Id, dayStart);
            That(reset.Day == 20261205 && reset.Progress.All(value => value == 0) && reset.Points == 0,
                "06点切换活跃日并清零进度");
            Apply(1, 1, dayStart);
            Apply(3, 1, dayStart);
            var state = repository.ReadActiveness(owner, character.Id, dayStart);
            That(state.Points == 60 && state.Progress[0] == 1 && state.Progress[2] == 1 &&
                ActivenessCatalog.PointsFor(0b101) == 60, "任务完成位与积分由固定目录计算");
            Apply(3, 1, dayStart);
            That(Query("SELECT points FROM character_daily_activity") == 60, "重复完成任务不重复加分");

            var first = repository.ClaimActiveness(owner, character.Id, 1, state.Day, state.Fingerprint,
                owner.Generation, dayStart, Attachment(), "test activity mail");
            That(first.Status == ActivenessClaimStatus.Ok && !first.Replayed && first.MailId != 0 &&
                (first.Snapshot.Claimed & 1) != 0 && Query("SELECT count(*) FROM mailbox_messages") == 1,
                "第一档领取在同一事务内更新领取位并投递邮件");
            var replay = repository.ClaimActiveness(owner, character.Id, 1, state.Day, state.Fingerprint,
                owner.Generation, dayStart, Attachment(), "test activity mail");
            That(replay.Status == ActivenessClaimStatus.Ok && replay.Replayed &&
                Query("SELECT count(*) FROM mailbox_messages") == 1, "重复领取返回重放且不重复发邮件");
            var stale = repository.ClaimActiveness(owner, character.Id, 2, early.Day, state.Fingerprint,
                owner.Generation, dayStart, Attachment(), "stale");
            That(stale.Status == ActivenessClaimStatus.Stale && Query("SELECT count(*) FROM mailbox_messages") == 1,
                "旧活跃日领取被拒绝且不投递");
            var notReady = repository.ClaimActiveness(owner, character.Id, 3, state.Day, state.Fingerprint,
                owner.Generation, dayStart, Attachment(), "not-ready");
            That(notReady.Status == ActivenessClaimStatus.NotReady && Query("SELECT count(*) FROM mailbox_messages") == 1,
                "积分不足拒绝领取");
            var badGeneration = repository.ClaimActiveness(owner, character.Id, 2, state.Day, state.Fingerprint,
                owner.Generation + 1, dayStart, Attachment(), "bad-generation");
            That(badGeneration.Status == ActivenessClaimStatus.Owner, "角色代次不一致拒绝领取");

            Apply(2, 1, dayStart);
            Apply(4, 1, dayStart);
            Apply(5, 1, dayStart);
            Apply(6, 100, dayStart);
            Apply(7, 1, dayStart);
            Apply(8, 1, dayStart);
            var full = repository.ReadActiveness(owner, character.Id, dayStart);
            That(full.Points == ActivenessCatalog.TotalPoints && full.Day == state.Day, "八项任务共220点");
            var second = repository.ClaimActiveness(owner, character.Id, 2, full.Day, full.Fingerprint,
                owner.Generation, dayStart, Attachment(), "second");
            var third = repository.ClaimActiveness(owner, character.Id, 3, full.Day, full.Fingerprint,
                owner.Generation, dayStart, Attachment(), "third");
            That(second.Status == ActivenessClaimStatus.Ok && third.Status == ActivenessClaimStatus.Ok &&
                Query("SELECT claimed FROM character_daily_activity") == 7 && Query("SELECT count(*) FROM mailbox_messages") == 3,
                "三档领取全部提交且领取位为7");

            var snapshot = repository.ReadActiveness(owner, character.Id, dayStart);
            byte[] body = ActivenessService.Encode(snapshot, character.Id, (ulong)owner.Generation, 0x12345678,
                ActivenessClaimStatus.Ok, false);
            That(body.Length == 184 && body.AsSpan(0, 4).SequenceEqual("APS2"u8) &&
                BitConverter.ToUInt16(body, 6) == 184 && BitConverter.ToUInt16(body, 12) == full.Points &&
                BitConverter.ToUInt16(body, 14) == 100 && body[16] == 7 &&
                BitConverter.ToUInt32(body, 40) == 0x12345678 &&
                BitConverter.ToUInt16(body, 48) == 1 && BitConverter.ToUInt16(body, 54) == 1 &&
                BitConverter.ToUInt16(body, 50 + 5 * 8) == 100,
                "APS2 184字节布局、任务目标和领取位");
            var encoded = ActivenessService.Encode(snapshot, character.Id, (ulong)owner.Generation, 7,
                ActivenessClaimStatus.NotReady, true);
            That(BitConverter.ToUInt16(encoded, 8) == 2 && BitConverter.ToUInt32(encoded, 44) == 1,
                "APS2 状态与重放标记");
        }
        finally
        {
            SqliteDatabaseBootstrap.ReleaseRuntimePool();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
        Console.WriteLine($"PASS ActivenessTests ({Count - start} checks): daily reset, task points, claims, mail, APS2");
    }
}
