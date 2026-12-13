using DfoServer.Game.Party;

namespace DfoServer.Game.Dungeons;

// 共享实例为每名成员冻结的待结算报告；Result 只在全员提交完成后出现，发布后清空。
internal sealed record PartyDungeonSettlementWork(PartyMember Member, DungeonRunIdentity Identity,
    DungeonPlayReport Report, FormalDungeonSettlementResult? Result = null);
