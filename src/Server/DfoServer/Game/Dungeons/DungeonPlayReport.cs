using System.Collections.Immutable;

namespace DfoServer.Game.Dungeons;

// 一次组队结果上报的原始正文与已解析身份；正文必须原样交给各成员账本，不能重新拼装。
internal sealed record DungeonPlayReport(ushort Actor, byte Rank, byte MaximumRank,
    ImmutableArray<ushort> Members, byte[] Body);
