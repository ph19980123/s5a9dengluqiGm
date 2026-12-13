using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;

namespace DfoServer.Infrastructure;

// RemoveAvatarIds：mode=avatar 时可携带，语义是「先从时装栏移除这些编号，再按 AvatarIds 添加」；
// 与 mode=avatar-remove 的区别只是同一请求里能顺带加，删除范围完全一样（仅 Inventory 里的 ItemKind.Avatar）。
internal sealed record GmAppearanceChange(string Account, string Name, int CharacterId, long Revision, string Mode,
    int[]? WeaponIds, int[]? AvatarIds, bool? Confirm, int[]? RemoveAvatarIds = null);

// 模型检索和去重归独立工具；服务端仅校验本次有限编号并经原库存事务提交。
internal sealed class GmAppearanceManagement(ICharacterRepository repository, AccountOwners owners, ItemCatalog items,
    SkinStorageCatalog skins, GoldLimitCatalog goldLimits, EpicPieceCatalog pieces)
{
    internal static bool ValidMode(string mode) => mode is "job" or "extra" or "avatar" or "avatar-remove" or "expand" or "reset" or "all" or "partyFrames" or "emoticons";
    internal object Read(string account, string name)
    {
        using var owner = Acquire(account);
        return View(Load(owner, name));
    }

    // 入参校验（与库存/名册无关，纯格式与语义），自测直接覆盖这里的每条规则。
    internal static string? InvalidChange(GmAppearanceChange change)
    {
        if (!ValidMode(change.Mode) || change.CharacterId is < 1 or > ushort.MaxValue || change.Revision < 0 ||
            change.WeaponIds is null || change.AvatarIds is null || change.WeaponIds.Length > 16000 || change.AvatarIds.Length > 16000 ||
            change.WeaponIds.Any(id => id <= 0) || change.AvatarIds.Any(id => id <= 0) ||
            change.WeaponIds.Distinct().Count() != change.WeaponIds.Length || change.AvatarIds.Distinct().Count() != change.AvatarIds.Length)
            return "外观模式、角色身份或外观编号无效";
        int[] removeIds = change.RemoveAvatarIds ?? [];
        if (removeIds.Length > 16000 || removeIds.Any(id => id <= 0) || removeIds.Distinct().Count() != removeIds.Length)
            return "要移除的装扮编号无效";
        if (removeIds.Length > 0 && change.Mode is not ("avatar" or "avatar-remove"))
            return "removeAvatarIds 只能在 mode=avatar 或 avatar-remove 时使用";
        return null;
    }

    // 本次请求要"从时装栏移除"的编号集合：mode=avatar-remove 认 AvatarIds（老口径）与 RemoveAvatarIds 的并集，
    // mode=avatar 只认 RemoveAvatarIds。抽出来是为了自测能直接断言语义，不必碰数据库。
    internal static int[] DropIds(GmAppearanceChange change)
    {
        int[] removeIds = change.RemoveAvatarIds ?? [];
        if (change.Mode is not ("avatar" or "avatar-remove")) return [];
        int[] avatarIds = change.AvatarIds ?? [];
        return change.Mode is "avatar-remove" ? [.. avatarIds, .. removeIds] : removeIds;
    }

    internal object Write(GmAppearanceChange change)
    {
        if (InvalidChange(change) is { } reason) throw new ArgumentException(reason);
        int[] removeIds = change.RemoveAvatarIds ?? [];
        int[] weaponIds = change.WeaponIds ?? [];
        int[] avatarIds = change.AvatarIds ?? [];
        using var owner = Acquire(change.Account);
        var character = Load(owner, change.Name);
        if (character.Id != change.CharacterId || character.Revision != change.Revision)
            throw new InvalidOperationException("角色身份或存档版本已变化，请重新读取");
        var before = character.Inventory;
        var state = before.Skins;
        bool weapons = change.Mode is "job" or "reset" or "all";
        bool addAvatars = change.Mode is "avatar" or "all";
        // 移除集合：mode=avatar 走 RemoveAvatarIds（可与添加同请求），mode=avatar-remove 沿用 AvatarIds（老口径）。
        // mode=avatar-remove 老口径用 avatarIds 表示要移除的编号；removeAvatarIds 在该模式下同样有效，
        // 两个来源取并集（以前只认 avatarIds，前端若传 removeAvatarIds 会静默 0 移除，看起来像"没生效"）。
        int[] dropIds = DropIds(change);
        bool removeAvatars = dropIds.Length > 0 && (change.Mode is "avatar" or "avatar-remove");
        bool avatars = addAvatars || removeAvatars;
        if (!weapons && weaponIds.Length != 0 || !addAvatars && avatarIds.Length != 0)
            throw new ArgumentException("所选操作不能携带其他类别的编号");
        if (weapons)
        {
            foreach (int id in weaponIds)
                if (!skins.Weapons.ContainsKey(id) || !items.Contains(id) || !InventorySkinStorageService.SupportsCharacter(character, items.Get(id)))
                    throw new InvalidDataException("武器外观编号不存在或不适用当前职业");
            var owned = change.Mode == "reset" ? weaponIds.Concat(state.Selected > 0 ? [state.Selected] : []) : state.Owned.Concat(weaponIds);
            state = state with { Owned = owned.Distinct().ToImmutableArray() };
            state = state with { Recent = state.Recent.Where(row => row.Key.Type != 4 || state.Owned.Contains(row.Key.SkinId)).ToImmutableArray() };
        }
        if (change.Mode is "job" or "reset" or "extra" or "all")
            state = state with { DamageFonts = Add(state.DamageFonts, skins.DamageFonts.Where(id => id > 1), false),
                Cutscenes = Add(state.Cutscenes, skins.Cutscenes.Where(id => id != 30000), false) };
        if (change.Mode == "partyFrames")
            state = state with { PartyFrames = Add(state.PartyFrames, skins.PartyFrames.Where(id => id != 20000), true) };
        if (change.Mode == "emoticons") state = state with { Emoticons = Add(state.Emoticons, skins.Emoticons, true) };
        state.Validate(before.AccountSkins);
        var after = before with { Skins = state, AvatarExpansion = change.Mode is "expand" or "all" ? (ushort)315 : before.AvatarExpansion };
        int granted = 0, skipped = 0, removed = 0;
        // 时装移除：只从「时装栏」拿掉指定编号的装扮，其它列表（装备中/背包）不动。
        // 幂等：要移除的编号本来就不在栏里时 removed=0，不报错（重复调用同一请求结果稳定）。
        if (removeAvatars)
        {
            var drop = dropIds.ToHashSet();
            var kept = before.Items.Where(item => !(item.Position.List == InventoryListType.Avatar &&
                item.Core.Kind == ItemKind.Avatar && drop.Contains(item.Core.ItemId))).ToImmutableArray();
            removed = before.Items.Length - kept.Length;
            after = after with { Items = kept };
        }
        if (addAvatars)
        {
            foreach (int id in avatarIds)
                if (!items.Contains(id) || items.Get(id) is not { Kind: ItemKind.Avatar, EquipmentSlot: >= 0 and <= 10 } avatar ||
                    character.Job >= 16 || (avatar.Jobs & (1 << character.Job)) == 0)
                    throw new InvalidDataException("装扮编号不存在或不适用当前职业");
            var existing = before.Items.Where(item => item.Core.Kind == ItemKind.Avatar).Select(item => item.Core.ItemId).ToHashSet();
            int used = before.Items.Count(item => item.Position.List == InventoryListType.Avatar);
            int room = Math.Max(0, Math.Min(390 - used, 105 + after.AvatarExpansion - used));
            var wanted = avatarIds.Where(id => !existing.Contains(id)).ToArray();
            var rewards = wanted.Take(room).Select(id => new InventoryReward(id, 1)).ToList();
            granted = rewards.Count;skipped = wanted.Length - granted;
            const int auraGift = 490004995;
            if (!before.Items.Any(item => item.Core.ItemId == auraGift))
            {
                if (!items.Contains(auraGift) || items.Get(auraGift).Kind != ItemKind.Consumable) throw new InvalidDataException("当前资源缺少转职光环礼盒");
                var gift = InventoryRewardGrantService.TryGrantBatch(character with { Inventory = after }, [new(auraGift, 1)], items, goldLimits, pieces);
                if (gift.Accepted) rewards.Add(new(auraGift, 1));
            }
            if (rewards.Count > 0)
            {
                var grant = InventoryRewardGrantService.TryGrantBatch(character with { Inventory = after }, rewards, items, goldLimits, pieces, ignoreUsablePeriod: true);
                if (!grant.Accepted) throw new InvalidOperationException("装扮或礼盒放置失败，本次外观修改未提交");
                after = grant.Plan!.After;
            }
        }
        var plan = new InventoryPlan(before, after, "gm_appearance", new(character));
        if (!plan.Changed) return View(character, false, granted, skipped, removed);
        var saved = repository.Save(owner, character, character.Position, character.Return, plan);
        return View(saved, true, granted, skipped, removed);
    }
    AccountOwners.Lease Acquire(string account)
    {
        if (!owners.TryAcquire(account, static () => { }, DuplicateLoginPolicy.Reject, out var owner, out _))
            throw new InvalidOperationException("账号在线或正在处理其他操作，请退出整个账号后再解锁外观");
        return owner!;
    }
    Character Load(AccountOwners.Lease owner, string name)
    {
        var role = repository.ListRoster(owner).SingleOrDefault(row => string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("账号下不存在该角色");
        return repository.LoadCharacter(owner, role.Slot);
    }
    static ImmutableArray<SkinOwnership> Add(ImmutableArray<SkinOwnership> before, IEnumerable<int> ids, bool permanent)
    {
        var known = ids.Where(id => id > 0).ToHashSet();
        return before.Where(row => !permanent || !known.Contains(row.SkinId))
            .Concat(known.Where(id => permanent || !before.Any(row => row.SkinId == id)).Order().Select(id => new SkinOwnership(id, 0))).ToImmutableArray();
    }
    static object View(Character character, bool changed = false, int granted = 0, int skipped = 0, int removed = 0) => new
    {
        characterId = character.Id, character.Name, character.Revision, character.Job,
        ownedWeapons = character.Inventory.Skins.Owned, selectedWeapon = character.Inventory.Skins.Selected,
        ownedAvatars = character.Inventory.Items.Where(item => item.Core.Kind == ItemKind.Avatar).Select(item => item.Core.ItemId).Distinct(),
        avatarCapacity = 105 + character.Inventory.AvatarExpansion, changed, granted, skippedAvatars = skipped, removedAvatars = removed,
        // 0–11 号是装扮位、12 号是武器：试衣间靠它显示「当前穿着」，tryOn 未覆盖的部位沿用这里的物品。
        equipment = character.Inventory.Items
            .Where(item => item.Position.List == InventoryListType.Equipment && item.Position.Index is >= 0 and <= 12)
            .OrderBy(item => item.Position.Index)
            .Select(item => new { slot = item.Position.Index, id = item.Core.ItemId, kind = (int)item.Core.Kind, clear = item.Avatar?.ClearAvatarId ?? 0 }),
        wornAvatars = character.Inventory.Items
            .Where(item => item.Position.List == InventoryListType.Equipment && item.Position.Index is >= 0 and <= 11 && item.Core.Kind == ItemKind.Avatar)
            .OrderBy(item => item.Position.Index)
            .Select(item => new { slot = item.Position.Index, id = item.Core.ItemId }),
        damageFonts = character.Inventory.Skins.DamageFonts.Length, cutscenes = character.Inventory.Skins.Cutscenes.Length,
        partyFrames = character.Inventory.Skins.PartyFrames.Length, emoticons = character.Inventory.Skins.Emoticons.Length
    };
}
