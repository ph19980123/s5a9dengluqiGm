using DfoServer.Game.Characters;
using DfoServer.GameWorld.Channels;
using DfoServer.Game.Adventure;
using DfoServer.GameWorld.Adventure;
using System.Collections.Immutable;

namespace DfoServer.Game.Session;

internal sealed record PublicCharacterSnapshot(Character Character, ChannelIdentity Channel, SessionPhase Phase,
    int AdventureLevel, string AdventureName, bool PremiumPcRoom, Func<bool> IsCurrent, Func<bool> IsUnchanged)
{
    public DfoServer.Game.Pvp.PvpDisplayGrade PvpGrade { get; init; }
    public bool ArenaSkills { get; init; }
    public ushort ReturningAdventurerType { get; init; }
    public CharacterLearningState? ArenaLearning { get; init; }
    // 本人客户端已经收到并本地执行的原生BUFF；公开资料按同一列表补四维，不做第二套来源解释。
    public ImmutableArray<DfoServer.Game.Guild.GuildBenefit> GuildBenefits { get; init; } = [];
    // 网吧特权BUFF ID只在本人确实持有网吧身份时非零。
    public uint PcRoomBuffId { get; init; }
    public Character SkillCharacter => ArenaSkills ? Character with {Learning=ArenaLearning ?? DfoServer.Game.Pvp.PvpTrainingSkills.ArenaSource(Character)} : Character;
}

internal sealed partial class GameSession
{
    // 最后一次有效的城镇频道（进副本后 ChannelEntry 为空时回填给公会/好友快照）。
    ChannelIdentity lastKnownChannel;

    internal (AdventureSnapshot Snapshot, ChannelIdentity Channel, Func<bool> IsCurrent)? PublicAdventure(ushort id, AdventureCatalog catalog)
    {
        try
        {
            return owner.Execute<(AdventureSnapshot, ChannelIdentity, Func<bool>)?>(() =>
            {
                if (!Ready || Selected?.Id != id || ChannelEntry is not { } entry) return null;
                long epoch = SelectionEpoch;
                var channel = entry.Identity;
                var snapshot = ReadAdventure(catalog, DateTimeOffset.UtcNow);
                return (snapshot, channel, () => owner.IsCurrent && Ready && SelectionEpoch == epoch && Selected?.Id == id &&
                    ChannelEntry?.Identity == channel);
            });
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return null; }
    }

    internal PublicCharacterSnapshot? PublicCharacter(ushort characterId)
    {
        try
        {
            return owner.Execute(() =>
            {
                if (!Ready || Selected is not { } character || character.Id != characterId) return null;
                // 记住最后一次有效的城镇频道：进副本后 ChannelEntry 为空，快照频道会退化成 default，
                // 公会面板据此把在副本里的成员算成「离线」（连自己看自己也离线）。
                // 副本阶段回填这个频道，公会显示保持在线（冒险团那边本来就是好的）。
                if (ChannelEntry is { } live) lastKnownChannel = live.Identity;
                var effectiveChannel = ChannelEntry?.Identity ?? lastKnownChannel;
                long epoch = SelectionEpoch;
                var phase = Phase;
                ushort returningType = ReturningAdventurerType;
                // 发布在请求者账号锁内检查：只读目标的失效标记，不再获取目标账号锁。
                bool Current() => owner.IsCurrent && Ready && SelectionEpoch == epoch && Selected?.Id == characterId &&
                    ReturningAdventurerType == returningType;
                bool Unchanged() => Current() && Phase == phase && ReferenceEquals(Selected, character);
                return new PublicCharacterSnapshot(character, effectiveChannel, Phase,
                    ReadAdventureLevel(), ReadAdventureName(), PremiumPcRoom, Current, Unchanged)
                    {PvpGrade=ReadPvpGrade(character), ReturningAdventurerType=returningType,
                        ArenaSkills=UsesArenaSkills,ArenaLearning=UsesArenaSkills ? ReadSkillLearning(character) : null,
                        GuildBenefits=[.. projectedGuildBenefits],
                        PcRoomBuffId=PremiumPcRoom ? PcRoomBuffId : 0};
            });
        }
        catch (InvalidOperationException error) when (error.Message == "Stale account generation")
        {
            return null;
        }
    }
}
