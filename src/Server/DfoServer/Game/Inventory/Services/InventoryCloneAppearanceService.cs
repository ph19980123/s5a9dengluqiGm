using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Inventory.Services;

internal static class InventoryCloneAppearanceService
{
    // 只解除借用的外观和染色，期限、能力、徽章及物品实例均保留。
    internal static AvatarDetail Clear(AvatarDetail avatar) => avatar with
        { ClearAvatarId = 0, ClearAvatarSourceUid = 0, LegacyTemplateOnlyClone = false, Color1 = 0, Color2 = 0 };

    public static bool ShouldClearCloneTitle(uint cloneTitleItemId, InventorySnapshot inventory, ItemCatalog catalog) =>
        cloneTitleItemId != 0 &&
        (cloneTitleItemId > int.MaxValue ||
         catalog.TryGet((int)cloneTitleItemId, out var source) && source.CannotBeCloneTitle ||
         inventory.Find(new(InventoryListType.Equipment, 13)) is { } worn &&
         catalog.TryGet(worn.Core.ItemId, out var wornTemplate) && wornTemplate.CannotBeHiddenByCloneTitle);

    public static uint? CloneTitleAfter(Character character, InventorySnapshot after, ItemCatalog catalog) =>
        ShouldClearCloneTitle(character.CloneTitleItemId, after, catalog) ? 0u : null;

    // 这里只接受完整库存；名册的Equipment-only快照仍沿上面的模板/穿戴限制检查。
    public static InventoryResult WithOrphanCloneTitleCleanup(Character character, InventoryResult result, long utcSeconds)
    {
        if (!result.Accepted || result.Plan is not { } plan || character.CloneTitleItemId == 0 ||
            plan.CloneTitleItemIdAfter == 0 || plan.After.Items.Any(item =>
                item.Core.ItemId == character.CloneTitleItemId && item.Core.Kind == ItemKind.Equipment &&
                !item.Core.IsRental && !item.IsExpired(utcSeconds) &&
                (item.Position.List is >= InventoryListType.TitleGeneral and <= InventoryListType.TitleEvent ||
                 item.Position.List == InventoryListType.Main || item.Position is { List: InventoryListType.Equipment, Index: 13 })))
            return result;
        return result with { Plan = plan.WithAfter(plan.After, precondition: plan.CharacterPrecondition ?? new(character),
            cloneTitleItemIdAfter: 0) };
    }

    public static InventoryResult PlanCleanup(Character character, ItemCatalog catalog, long? utcSeconds = null)
    {
        long now = utcSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var before = character.Inventory;
        var index = new InventoryIndex(before);
        var changed = false;
        var items = before.Items.Select(item =>
        {
            if (item.Avatar is { LegacyTemplateOnlyClone: true } legacy)
            {
                // Source Go saves only the borrowed template. This import-only state never fabricates an owned UID.
                if (item.Core.Kind == ItemKind.Avatar && legacy.ClearAvatarId > 0 && legacy.ClearAvatarSourceUid == 0 &&
                    catalog.TryGet(item.Core.ItemId, out var cloneTemplate) &&
                    cloneTemplate is { Kind: ItemKind.Avatar, CloneAvatar: true, BorrowAvatarAppearance: true } &&
                    catalog.TryGet(legacy.ClearAvatarId, out var appearanceTemplate) &&
                    appearanceTemplate.Kind == ItemKind.Avatar && appearanceTemplate.EquipmentSlot == cloneTemplate.EquipmentSlot)
                    return item;
                changed = true;
                return item with { Avatar = Clear(legacy) };
            }
            if (item.Avatar is not { } avatar || avatar.ClearAvatarId == 0 && avatar.ClearAvatarSourceUid == 0 ||
                catalog.Get(item.Core.ItemId) is not { CloneAvatar: true, BorrowAvatarAppearance: true })
                return item;
            var source = avatar.ClearAvatarSourceUid > 0 ? index.FindUid(avatar.ClearAvatarSourceUid) : null;
            if (avatar.ClearAvatarId > 0 && source is { Avatar: not null, Position.List: InventoryListType.Avatar } &&
                source.Uid != item.Uid && source.Core.ItemId == avatar.ClearAvatarId && !source.IsExpired(now))
                return item;
            changed = true;
            return item with { Avatar = Clear(avatar) };
        }).ToImmutableArray();
        var after = changed ? before with { Items = items } : before;
        // 同步当前橱窗，避免客户端仍显示清理前的穿戴快照。
        var result = AvatarPresetService.SyncActive(new(true, 0,
            new(before, after, "clone_avatar_source_cleanup", new(character))
            {
                CloneTitleItemIdAfter = CloneTitleAfter(character, after, catalog)
            }));
        return WithOrphanCloneTitleCleanup(character, result, now);
    }
}
