using System.Collections.Immutable;
using DfoServer.Game.Settings;

namespace DfoServer.Game.Session;

internal sealed record ClientSettingsReceipt(ClientSettingsSnapshot Settings, long Generation, long SelectionEpoch, ushort CharacterId, byte VisibilityFlags, byte HotkeyProfile, byte Level);

internal sealed partial class GameSession
{
    public (DfoServer.Game.Characters.Character? Character, ushort Error, bool Changed) ChangeEmotion(ClientSettingsService settings, ushort emotion) => owner.Execute(() =>
    {
        if (pendingRental is not null || HasPendingTownQuestCommit || Selected is not { } character || !Ready)
            return ((DfoServer.Game.Characters.Character?)null, (ushort)3, false);
        var saved = settings.SaveEmotion(owner, character, emotion);
        if (saved.Error != 0) return ((DfoServer.Game.Characters.Character?)null, saved.Error, false);
        bool visibleChanged = character.Emotion != emotion;
        if (visibleChanged) Selected = character with { Emotion = emotion };
        return (Selected, (ushort)0, saved.Changed || visibleChanged);
    });

    public bool SaveHotkeys(ClientSettingsService settings, ImmutableArray<byte> text) => owner.Execute(() =>
    {
        var character = Selected ?? throw new InvalidDataException("保存键位时没有选中角色");
        return settings.SaveHotkeys(owner, character.Id, HotkeySettingsRules.Profile(character.Job), text);
    });

    public bool SaveSeenNotice(ClientSettingsService settings, byte id) => owner.Execute(() =>
    {
        if (!Ready || Selected is null) throw new InvalidDataException("保存已看提示时没有就绪角色");
        return settings.SaveSeenNotice(owner, id);
    });

    // 首次展示后记账：入城初始化阶段 Ready 尚未置位，不能复用 SaveSeenNotice 的就绪检查。
    // 只接受当前 receipt 的账号代次、选角代次与角色，选角已变化时返回 false 且不写库。
    public bool MarkSeenNoticeShown(ClientSettingsService settings, ClientSettingsReceipt receipt, byte id) => owner.Execute(() =>
    {
        if (owner.Generation != receipt.Generation || SelectionEpoch != receipt.SelectionEpoch ||
            Selected is not { } character || character.Id != receipt.CharacterId)
            return false;
        return settings.SaveSeenNotice(owner, id);
    });

    public bool SaveQuickChat(ClientSettingsService settings, byte bank, ImmutableArray<byte> text) => owner.Execute(() =>
        settings.SaveQuickChat(owner, bank, text));

    public bool SaveChatEmoticons(ClientSettingsService settings, ImmutableArray<ChatEmoticonMacro> macros) => owner.Execute(() =>
    {
        if (Selected is null || !Ready) throw new InvalidDataException("保存聊天表情时没有选中角色");
        return settings.SaveChatEmoticons(owner, macros);
    });

    public bool SaveRecentEmoticons(ClientSettingsService settings, ImmutableArray<byte> entries) => owner.Execute(() =>
    {
        if (Selected is null || !Ready) throw new InvalidDataException("保存最近表情时没有选中角色");
        return settings.SaveRecentEmoticons(owner, entries);
    });

    public (DfoServer.GameWorld.Characters.ChatEmoticonEligibility Key, long Epoch)? ChatEmoticonEligibility(bool initializing = false) => owner.Execute(() =>
        (Ready || initializing) && Selected is { } character
            ? ((DfoServer.GameWorld.Characters.ChatEmoticonEligibility Key, long Epoch)?)
                (DfoServer.Game.Chat.ChatEmoticonRules.Eligibility(character,
                    (timeProvider ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds()), SelectionEpoch)
            : null);

    public bool SaveGameOptions(ClientSettingsService settings, ImmutableArray<byte> options) => owner.Execute(() =>
    {
        if (pendingRental is not null || HasPendingTownQuestCommit) return false;
        bool changed = settings.SaveGameOptions(owner, options, Selected?.Id);
        if (Selected is not null)
            LoadClientSettings(settings);
        return changed;
    });

    public bool SaveCharacterOptions(ClientSettingsService settings, ImmutableArray<byte> options) => owner.Execute(() =>
    {
        var character = Selected ?? throw new InvalidDataException("保存角色设置时没有选中角色");
        return settings.SaveCharacterOptions(owner, character.Id, options);
    });

    public ClientSettingsReceipt LoadClientSettings(ClientSettingsService settings) => owner.Execute(() =>
    {
        var character = Selected ?? throw new InvalidOperationException("回放角色设置时没有选中角色");
        var restored = ClientSettingsRules.Project(settings.Load(owner, character.Id));
        byte flags = ClientSettingsRules.VisibilityFlags(restored.GameOptions);
        if (pendingRental is null && !HasPendingTownQuestCommit && character.VisibilityFlags != flags)
            Selected = character with { VisibilityFlags = flags };
        return new ClientSettingsReceipt(restored, owner.Generation, SelectionEpoch, character.Id, flags, HotkeySettingsRules.Profile(character.Job), character.Level);
    });

    public bool CanPublishClientSettings(ClientSettingsReceipt receipt) => owner.Execute(() =>
        owner.Generation == receipt.Generation && SelectionEpoch == receipt.SelectionEpoch && Selected is { } character &&
        character.Id == receipt.CharacterId && character.VisibilityFlags == receipt.VisibilityFlags &&
        HotkeySettingsRules.Profile(character.Job) == receipt.HotkeyProfile && character.Level == receipt.Level);
}
