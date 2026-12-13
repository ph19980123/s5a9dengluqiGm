namespace DfoServer.Game.Raids;

internal sealed partial class AntonRaidBattle
{
    // 区域续战的前置：该成员要回到"已经开始的那场遭遇"里，因此这个区域必须真的是空闲前置状态——
    // 没有待定交接、没有人正在换区/迁入、没有另一场遭遇正在这个区域打、自己也没有已安装的副本 Run。
    // 任一不满足就说明这一区域正在被别人占用或状态已变，不能续战。
    internal bool CanEnterFiendwarResidentEncounter(RaidActor actor, int area)
    {
        lock (gate)
        {
            return CanEnterFiendwarEncounter(actor) &&
                current.FiendwarPositions.GetValueOrDefault(actor.Character, -1) == area &&
                !fiendwarPending.ContainsKey(actor.Character) &&
                !fiendwarAreaTravels.Contains(area) &&
                !fiendwarMovements.ContainsKey(actor.Character) &&
                !fiendwarMovements.Values.Any(move => move.Destination == area) &&
                !fiendwarPending.Values.Any(pending => pending.Target.Area == area) &&
                !fiendwarEncounters.Values.Any(encounter => encounter.Area == area) &&
                !dungeonRuns.Values.Any(run => run.Active.Contains(actor));
        }
    }

    // 领奖结束后本人能否独立离开候战区：全团已成功清场（未失败、未过期），本人已回到基础区域、
    // 没有在打的 Run/待定/迁入，并且本阶段该确认的奖励都已确认（或因资格不符而无需确认）。
    internal bool CanExitFiendwarWaiting(RaidActor actor)
    {
        lock (gate)
        {
            bool fail;
            if (Kind == RaidKind.Fiendwar && actor.IsCurrent && members.ContainsKey(actor) &&
                current.Fiendwar is { Cleared: true, Failed: false } && !current.ClockFaulted)
                fail = current.PhaseExpired;
            else fail = true;
            // 清场后应处于领奖/终局态；还停在战斗中说明状态没收口，不能放人。
            if (!fail) fail = current.State is not (AntonRaidBattleState.Reward or AntonRaidBattleState.Completed);
            if (fail || pendingTransition is not null ||
                current.FiendwarPositions.GetValueOrDefault(actor.Character, -1) != FiendwarBaseArea ||
                dungeonRuns.Values.Any(run => run.Active.Contains(actor)) || fiendwarPending.ContainsKey(actor.Character) ||
                fiendwarMovements.ContainsKey(actor.Character) || !lukePhaseCommits.ContainsKey(current.Phase) ||
                LukeEligibility(actor.Character, current.Phase) is not { } eligibility) return false;
            return eligibility.Eligible
                ? !eligibility.Offers.IsEmpty &&
                    eligibility.Offers.All(offer => rewards.Contains((actor.Character, current.Phase, offer.Kind)))
                : fiendwarMovieElapsed || lukeMovieCompleted.Contains((current.Phase, actor.Character));
        }
    }
}
