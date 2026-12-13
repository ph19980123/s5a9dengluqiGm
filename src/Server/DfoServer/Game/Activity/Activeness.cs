using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Inventory.Models;

namespace DfoServer.Game.Activity;

internal interface IActivenessStore
{
    ActivenessSnapshot ReadActiveness(AccountOwners.Lease owner, ushort characterId, DateTimeOffset at);
    ActivenessClaimResult ClaimActiveness(AccountOwners.Lease owner, ushort characterId, int claim,
        int expectedDay, long expectedFingerprint, long expectedGeneration, DateTimeOffset at,
        ImmutableArray<InventoryItem> attachments, string mailText);
}

// 每日活跃度目录：8 项任务与 3 档奖励固定对应客户端 APS2 槽位；
// 名称、积分、目标与奖励道具来自 activeness.json（ActivenessConfig）。
internal sealed record ActivenessTask(ushort Id, ushort Target, ushort Points);

internal sealed record ActivenessReward(ushort Id, ushort Required, int HappyTokenItemId, int HappyTokens,
    int PotionId, int PotionCount, int InvitationId, int InvitationCount);

internal sealed record ActivenessSnapshot(int Day, long Fingerprint, ushort Points, byte Claimed,
    ImmutableArray<ushort> Progress);

internal enum ActivenessClaimStatus : ushort
{
    Ok = 0,
    Owner = 1,
    NotReady = 2,
    Stale = 3,
    Failed = 5,
}

internal sealed record ActivenessClaimResult(ActivenessSnapshot Snapshot, ActivenessClaimStatus Status = ActivenessClaimStatus.Ok,
    bool Replayed = false, uint MailId = 0);

internal static class ActivenessCatalog
{
    public const long Fingerprint = 0x5EED_AC71_5A3F_9C42;

    public static ImmutableArray<ActivenessTask> Tasks { get; } = BuildTasks();

    public static ImmutableArray<ActivenessReward> Rewards { get; } = BuildRewards();

    static ImmutableArray<ActivenessTask> BuildTasks() =>
        [.. ActivenessConfig.Tasks.Select(task =>
            new ActivenessTask((ushort)task.Id, (ushort)task.Target, (ushort)task.Points))];

    static ImmutableArray<ActivenessReward> BuildRewards() =>
        [.. ActivenessConfig.Rewards.Select(reward =>
        {
            var items = reward.Items;
            return new ActivenessReward((ushort)reward.Id, (ushort)reward.Required,
                items[0].ItemId, items[0].Count,
                items.Count > 1 ? items[1].ItemId : 0, items.Count > 1 ? items[1].Count : 0,
                items.Count > 2 ? items[2].ItemId : 0, items.Count > 2 ? items[2].Count : 0);
        })];

    // 每日 ResetHour 点（UTC+8）重置；返回值是 yyyymmdd。
    public static int Day(DateTimeOffset at)
    {
        var local = at.ToOffset(TimeSpan.FromHours(8)).AddHours(-ActivenessConfig.ResetHour);
        return local.Year * 10000 + local.Month * 100 + local.Day;
    }

    public static int TotalPoints => Tasks.Sum(task => (int)task.Points);

    public static ushort PointsFor(byte done)
    {
        int points = 0;
        for (int i = 0; i < Tasks.Length; i++)
            if ((done & (1 << i)) != 0) points += Tasks[i].Points;
        return checked((ushort)points);
    }
}
