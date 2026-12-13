using System.Collections.Immutable;

namespace DfoServer.Game.Raids;

internal sealed partial class AntonRaidBattle
{
    // 仅供1525的成员展示。不能代替安全位置、准入判断或战场Occupied事实。
    ImmutableDictionary<ushort, int> CaptureFiendwarWorldOccupants(ImmutableDictionary<ushort, int> positions)
    {
        if (fiendwarDefinition is not { Guide: false }) return ImmutableDictionary<ushort, int>.Empty;
        var occupants = ImmutableDictionary.CreateBuilder<ushort, int>();
        foreach (var row in positions)
            if (fiendwarPending.GetValueOrDefault(row.Key) is
                { Cancelled: false, Completed: false, Superseded: false, Target.Area: 30 or 31 } pending)
                occupants[row.Key] = pending.Target.Area;
        // Saved、过期或取消pending均可能早于真实退场；已安装Run成员仍占据原世界，逐人退出才释放。
        foreach (var row in fiendwarEncounters)
            if (row.Value.Area is 30 or 31 && dungeonRuns.TryGetValue(row.Key, out var run) && run.Installed)
                foreach (var actor in run.Active)
                    if (positions.ContainsKey(actor.Character)) occupants[actor.Character] = row.Value.Area;
        return occupants.ToImmutable();
    }
}
