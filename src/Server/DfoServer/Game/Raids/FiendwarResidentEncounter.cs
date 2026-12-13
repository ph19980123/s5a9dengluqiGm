using DfoServer.Game.Party;

namespace DfoServer.Game.Raids;

// 区域续战（222 的 resident encounter）：某一区域里已经有队伍在打，成员重新站进该区域时
// 要把这场"已经开始"的遭遇接回去，并沿用战役原来的截止时间。
// SameAttempt 只认"同一场战斗 + 同一协调者 + 同一目标 + 同一批成员"，用来挡住战况刷新造成的重复请求；
// SameRequest 另外要求仍是同一个团与同一个 Party 快照，用于幂等发布。
internal sealed record FiendwarResidentEncounter(RaidParty Raid, RaidParty Members, AntonRaidBattle Battle,
    RaidActor Coordinator, FiendwarDungeonTarget Target, PartySnapshot? Party, DateTimeOffset Deadline)
{
    internal bool SameAttempt(FiendwarResidentEncounter other) =>
        ReferenceEquals(Battle, other.Battle) && Coordinator == other.Coordinator && Target == other.Target &&
        Members.Members.Length == other.Members.Members.Length &&
        Members.Members.All(member => other.Members.Members.Any(row => row.Actor == member.Actor));

    internal bool SameRequest(FiendwarResidentEncounter other) =>
        SameAttempt(other) && ReferenceEquals(Raid, other.Raid) && ReferenceEquals(Party, other.Party);
}
