using System.Collections.Immutable;
using DfoServer.Game.Accounts;

namespace DfoServer.Game.Settings;

internal sealed class ClientSettingsService(IClientSettingsStore store, DfoServer.GameWorld.Characters.CharacterEmotionCatalog? emotions = null,
    DfoServer.GameWorld.Quests.TitleCatalog? titles = null, DfoServer.GameWorld.Items.NpcFavorCatalog? npcs = null)
{
    // 客户端 0x01377AD0 把材质转换指南的 UI id 0x34A 映射为已看枚举 0x30(48)。
    // 本版弹框只有 confirm（关闭），客户端不会自己记录；服务端仅在首次入城记账，不回放 440
    // （官方抓包 0 次），客户端集合保持为空。
    public const byte TextureGuideNoticeId = 48;

    public bool SaveSeenNotice(AccountOwners.Lease owner, byte id)
    {
        if (id >= 128) throw new InvalidDataException("提示编号超出客户端已看集合范围");
        return store.SaveSeenNotice(owner, id);
    }
    public const int GameOptionLength = 204;
    public const int CharacterOptionLength = 512;
    public const int QuickChatLength = 300;
    public const int RecentEmoticonLength = 18 * sizeof(uint);
    public bool SaveNpcBookmarks(AccountOwners.Lease owner, ushort characterId, ImmutableArray<byte> entries)
    {
        ValidateNpcBookmarks(entries);
        return store.SaveNpcBookmarks(owner, characterId, entries);
    }
    public bool CanBookmark(int id) => npcs?.Contains(id) == true;
    internal static void ValidateNpcBookmarks(ImmutableArray<byte> entries)
    {
        if (entries.IsDefault || entries.Length > 4096 || entries.Length % 4 != 0)
            throw new InvalidDataException("人物辞典收藏长度无效");
        var ids = new HashSet<int>();
        for (int at = 0; at < entries.Length; at += 4)
        {
            int id = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(entries.AsSpan()[at..]);
            if (id <= 0 || !ids.Add(id)) throw new InvalidDataException("人物辞典收藏编号无效或重复");
        }
    }
    public bool? SaveCloneTitle(AccountOwners.Lease owner, ushort characterId, uint itemId, long? expiresAt = null) =>
        store.SaveCloneTitle(owner, characterId, itemId, expiresAt);
    public (ushort Error, bool Changed) SaveEmotion(AccountOwners.Lease owner, DfoServer.Game.Characters.Character character, ushort emotion)
    {
        ushort error = EmotionSelectionRules.Error(emotions, titles, character, emotion);
        return error == 0 ? ((ushort)0, store.SaveEmotion(owner, character.Id, emotion)) : (error, false);
    }

    public ClientSettingsSnapshot Load(AccountOwners.Lease owner, ushort characterId)
    {
        var saved = store.Load(owner, characterId);
        if (!saved.Hotkeys.IsDefault) HotkeySettingsRules.Validate(saved.Hotkeys);
        if (!saved.RecentEmoticons.IsDefault) ValidateRecentEmoticons(saved.RecentEmoticons);
        if (!saved.QuestNotify.IsDefault) QuestNotifyRules.Validate(saved.QuestNotify);
        if (!saved.NpcBookmarks.IsDefault) ValidateNpcBookmarks(saved.NpcBookmarks);
        return saved;
    }
    public bool SaveQuestNotify(AccountOwners.Lease owner, ushort characterId, ImmutableArray<byte> entries)
    {
        QuestNotifyRules.Validate(entries);
        return store.SaveQuestNotify(owner, characterId, entries);
    }
    public bool SaveHotkeys(AccountOwners.Lease owner, ushort characterId, byte profile, ImmutableArray<byte> text)
    {
        if (profile > 1) throw new InvalidDataException("键位配置类型无效");
        HotkeySettingsRules.Validate(text);
        return store.SaveHotkeys(owner, characterId, profile, text);
    }
    public bool SaveGameOptions(AccountOwners.Lease owner, ImmutableArray<byte> payload, ushort? characterId = null)
    {
        Validate(payload, GameOptionLength);
        if (!characterId.HasValue)
            return store.SaveGameOptions(owner, payload);
        return owner.Execute(() =>
        {
            var saved = store.Load(owner, characterId.Value);
            var characterOptions = ClientSettingsRules.ForCharacterSave(payload, saved.CharacterOptions);
            return store.SaveGameOptions(owner, payload, characterId, characterOptions);
        });
    }
    public bool SaveCharacterOptions(AccountOwners.Lease owner, ushort characterId, ImmutableArray<byte> payload)
    {
        Validate(payload, CharacterOptionLength);
        return store.SaveCharacterOptions(owner, characterId, payload);
    }
    public bool SaveQuickChat(AccountOwners.Lease owner, byte bank, ImmutableArray<byte> text)
    {
        // 两个银行独立保存；客户端每次提交完整300B原文，服务端不做编码解释。
        if (bank > 1) throw new InvalidDataException("快捷聊天银行编号无效");
        Validate(text, QuickChatLength);
        return store.SaveQuickChat(owner, bank, text);
    }

    public bool SaveChatEmoticons(AccountOwners.Lease owner, ImmutableArray<ChatEmoticonMacro> macros) =>
        store.SaveChatEmoticons(owner, macros);

    public bool SaveRecentEmoticons(AccountOwners.Lease owner, ImmutableArray<byte> entries)
    {
        ValidateRecentEmoticons(entries);
        return store.SaveRecentEmoticons(owner, entries);
    }

    public static void ValidateRecentEmoticons(ImmutableArray<byte> entries)
    {
        Validate(entries, RecentEmoticonLength);
        for (int offset = 0; offset < entries.Length; offset += sizeof(uint))
            if (System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(entries.AsSpan()[offset..]) > short.MaxValue)
                throw new InvalidDataException("最近表情编号超出当前名册读宽");
    }

    static void Validate(ImmutableArray<byte> payload, int length)
    {
        if (payload.IsDefault || payload.Length != length)
            throw new InvalidDataException("客户端设置长度无效");
    }
}
