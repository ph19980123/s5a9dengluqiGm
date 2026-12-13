using DfoServer.GameWorld.Raids;

namespace DfoServer.Game.Raids;

internal sealed record PreyLandingIdentity(Guid Instance, int Phase, long Generation, int FromArea);
internal sealed record PreyLandingCandidate(PreyLandingIdentity Arrival, int Dungeon, byte Side);

internal sealed partial class AntonRaidBattle
{
    internal PreyLandingIdentity? CapturePreyLandingArrival(AntonRaidBattleView view)
    {
        lock (gate)
        {
            if (Kind != RaidKind.Prey || view.Instance != Instance || view.Phase != current.Phase ||
                current.State != AntonRaidBattleState.Fighting || current.PhaseExpired || current.ClockFaulted ||
                pendingTransition is not null || TerminalRequested(current) || LukePhaseDueLocked() ||
                current.Symbols.GetValueOrDefault("[prepare raid]") != 1) return null;
            var timer = new RaidTimer(current.Phase + 1, 1000);
            long generation = current.TimerGenerations.GetValueOrDefault(timer);
            int from = current.Symbols.GetValueOrDefault("[slenikon from area]");
            int first = current.Phase == 0 ? 301 : 317, last = current.Phase == 0 ? 316 : 320;
            if (generation <= 0 || !current.Timers.ContainsKey(timer) || from < first || from > last ||
                view.TimerGenerations.GetValueOrDefault(timer) != generation ||
                view.Symbols.GetValueOrDefault("[slenikon from area]") != from) return null;
            return new(Instance, current.Phase, generation, from);
        }
    }

    internal PreyLandingCandidate? CapturePreyLanding(AntonRaidBattleView view, byte side)
    {
        lock (gate)
        {
            if (side is not (4 or 5) || CapturePreyLandingArrival(view) is not { } arrival) return null;
            int dungeon = current.Symbols.GetValueOrDefault($"[area_{arrival.FromArea - 300}]");
            if (!AllowsPreyEntryFromSide(dungeon, side) || !AllowsPreyEntry(dungeon)) return null;
            return new(arrival, dungeon, side);
        }
    }

    internal bool AllowsPreyEntryFromSide(int dungeon, byte side)
    {
        lock (gate)
        {
            if (Kind != RaidKind.Prey || side is not (4 or 5)) return false;
            var definition = script.Phases[current.Phase].Dungeons.SingleOrDefault(row => row.Id == dungeon);
            // 一阶段右侧防御，二阶段右侧本体；其余据点均从船尾左侧降落。
            return definition is not null && (PreyDungeonType(definition) == (current.Phase == 0 ? 5 : 6)) == (side == 5);
        }
    }

    internal bool IsPreyLandingCurrent(PreyLandingCandidate landing)
    {
        lock (gate) return CapturePreyLanding(current, landing.Side) == landing;
    }

    // 到站只有一个事件源：船的移动计时器到期后执行[slenikon]，同一候选提交里写from/to/arrival。
    // 该次提交的revision才是「到站发布」；之后的revision（区域变化、每秒船体掉血）都不再是到站。
    long preyArrivalRevision = -1, preyArrivalPublishedRevision = -1;
    AntonRaidBattleView? preyArrivalPublication;

    // 由CommitBattleCandidate在候选提交内调用；只认from area真正前进的那一次提交。
    void MarkPreyArrivalLocked(AntonRaidBattleView before, AntonRaidBattleView candidate)
    {
        if (Kind != RaidKind.Prey ||
            before.Symbols.GetValueOrDefault("[slenikon from area]") == candidate.Symbols.GetValueOrDefault("[slenikon from area]")) return;
        preyArrivalRevision = before.Revision + 1;
    }

    // 只在承载到站提交的这一次Publish上为true；同一view的重复Publish仍算到站发布。
    // 调用方持gate；客户端与参考服都只在15秒到期那一刻收到28/29，中途换区不会产生到站。
    internal bool IsPreyArrivalPublication(AntonRaidBattleView view)
    {
        lock (gate) return Kind == RaidKind.Prey && ReferenceEquals(current, view) && ReferenceEquals(preyArrivalPublication, view);
    }
}
