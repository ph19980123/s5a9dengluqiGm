using System.Collections.Immutable;
using DfoServer.GameWorld.Raids;

namespace DfoServer.Game.Raids;

// 开战人数与显式进图能力；PVF 的类型、容量、阶段、费用和资源门禁保持权威。
internal sealed record RaidStartSettings
{
    // 上游 #18：团本开战最低人数默认 1，允许一人开战；显式 null 恢复各团本 PVF 官方人数。
    public const int DefaultStartMinimum = 1;
    public int? StartMinimumOverride { get; init; } = DefaultStartMinimum;
    public bool AntonFormalEntryEnabled { get; init; }
    // 打开资源状态、正式奖励和本服秒制SET/RESERVE；不发送未知计时wire或随机孵化目标。
    public bool AntonPhaseProgressEnabled { get; init; }
    public bool AntonRejoinEnabled { get; init; }

    public RaidCatalog Apply(RaidCatalog catalog)
    {
        if (StartMinimumOverride is not { } minimum) return catalog;
        if (minimum < 1 || catalog.Definitions.Count > 0 && catalog.Definitions.Values.Max(raid => raid.MemberMax) < minimum)
            throw new InvalidDataException("StartMinimumOverride 必须在 1 至最大攻坚队人数上限之间；null 表示按各团本 PVF 官方人数");
        // 容量不足的团本沿用 PVF 官方人数：把下限设回安徒恩官方 10 人时不会锁死上限 8 人的卢克/超时空。
        return new(catalog.Definitions.ToImmutableDictionary(row => row.Key,
            row => row.Value with { StartMinimum = minimum <= row.Value.MemberMax ? minimum : row.Value.StartMinimum }));
    }
}
