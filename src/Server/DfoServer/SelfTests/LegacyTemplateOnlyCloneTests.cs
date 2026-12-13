using System.Collections.Immutable;
using System.Text.Json;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;

namespace DfoServer;

// Isolated regression harness. Only the importer may create the marked state.
internal static class LegacyTemplateOnlyCloneTests
{
    public static int RunCore()
    {
        int checks = 0;
        void Check(bool condition, string message)
        {
            checks++;
            if (!condition) throw new InvalidOperationException(message);
        }
        var catalog = new ItemCatalog(null!, new Dictionary<int, string>(), new Dictionary<int, string>(), 0);
        catalog.PrefillTemplates(new[] { Template(103, 3), Template(104, 4), Template(203, 3, true),
            Template(303, 3) with { Kind = ItemKind.Equipment },
            Template(403, 3, true) with { BorrowAvatarAppearance = false } }.ToDictionary(t => t.Id));
        var legacy = new AvatarDetail { ClearAvatarId = 103, LegacyTemplateOnlyClone = true,
            Color1 = 7, Color2 = 8, ExpireTime = 2000000000, Socket0 = new(2, 888) };
        legacy.Validate();
        var worn = Avatar(11, new(InventoryListType.Equipment, 3), 203, legacy);
        var role = Role([worn]);
        var beforeJson = JsonSerializer.Serialize(worn);
        for (int i = 0; i < 3; i++)
        {
            var cleanup = InventoryCloneAppearanceService.PlanCleanup(role, catalog, 1000).Plan!;
            Check(!cleanup.Changed && JsonSerializer.Serialize(cleanup.After.Items[0]) == beforeJson,
                "Legacy template-only imported instance must survive repeated login cleanup unchanged");
            role = role with { Inventory = cleanup.After };
        }
        Check(role.Inventory.Items.Length == 1 && role.Inventory.Items[0].Uid == 11 &&
            role.Inventory.Items[0].Avatar!.ClearAvatarSourceUid == 0, "No original instance or fake UID may be created");
        var json = JsonSerializer.Serialize(legacy);
        Check(json.Contains("\"LegacyTemplateOnlyClone\":true", StringComparison.Ordinal), "True marker must persist");
        Check(JsonSerializer.Deserialize<AvatarDetail>(json) == legacy, "Marked JSON must roundtrip exactly");
        Check(!JsonSerializer.Serialize(new AvatarDetail()).Contains("LegacyTemplateOnlyClone", StringComparison.Ordinal),
            "False marker must not change ordinary JSON");
        Check(!JsonSerializer.Deserialize<AvatarDetail>("{\"ClearAvatarId\":103}")!.LegacyTemplateOnlyClone,
            "Old JSON without marker must remain ordinary");
        var ordinary = worn with { Avatar = legacy with { LegacyTemplateOnlyClone = false } };
        var cleared = InventoryCloneAppearanceService.PlanCleanup(Role([ordinary]), catalog, 1000).Plan!.After.Items[0];
        Check(cleared.Avatar == InventoryCloneAppearanceService.Clear(ordinary.Avatar!), "Ordinary orphan must still clear");
        var source = Avatar(12, new(InventoryListType.Avatar, 0), 103, new() { Color1 = 9, Color2 = 10 });
        ordinary = ordinary with { Avatar = ordinary.Avatar! with { ClearAvatarSourceUid = source.Uid } };
        Check(!InventoryCloneAppearanceService.PlanCleanup(Role([ordinary, source]), catalog, 1000).Plan!.Changed,
            "Normal owned-source clone must remain intact");
        foreach (var invalid in new[] {
            legacy with { ClearAvatarId = 999 }, legacy with { ClearAvatarId = 104 },
            legacy with { ClearAvatarId = 303 }, legacy with { ClearAvatarId = 0 },
            legacy with { ClearAvatarSourceUid = source.Uid } })
        {
            var item = worn with { Avatar = invalid };
            var result = InventoryCloneAppearanceService.PlanCleanup(Role([item, source]), catalog, 1000).Plan!.After.Find(worn.Position)!;
            Check(result.Avatar == InventoryCloneAppearanceService.Clear(invalid),
                "Invalid template, slot, kind or contradictory marker must fail closed");
            Check(result.Uid == worn.Uid && result.Core == worn.Core && result.Avatar!.ExpireTime == legacy.ExpireTime &&
                result.Avatar.Socket0 == legacy.Socket0, "Cleanup must not alter core, UID, expiry or sockets");
        }
        foreach (int id in new[] { 103, 303, 403, 999 })
        {
            var item = worn with { Core = worn.Core with { ItemId = id } };
            Check(InventoryCloneAppearanceService.PlanCleanup(Role([item]), catalog, 1000).Plan!.After.Items[0].Avatar ==
                InventoryCloneAppearanceService.Clear(legacy), "Marker on invalid base template must clear");
        }
        foreach (string invalidJson in new[] {
            "{\"LegacyTemplateOnlyClone\":true,\"ClearAvatarId\":0}",
            "{\"ClearAvatarId\":103,\"ClearAvatarSourceUid\":12,\"LegacyTemplateOnlyClone\":true}",
            "{\"LegacyTemplateOnlyClone\":true,\"ClearAvatarSourceUid\":12,\"ClearAvatarId\":103}" })
        {
            bool rejected = false;
            try { JsonSerializer.Deserialize<AvatarDetail>(invalidJson)!.Validate(); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected, "Validate must reject contradictory state independently of JSON property order");
        }
        var destination = new InventorySlot(InventoryListType.Avatar, 1);
        var moved = Move(Role([worn]), worn.Position, destination, catalog);
        Check(moved.Plan!.After.Find(destination)!.Avatar == InventoryCloneAppearanceService.Clear(legacy),
            "Unequipping must clear the migration marker and borrowed appearance");
        var bagLegacy = worn with { Position = destination };
        var wornSource = source with { Position = worn.Position };
        moved = Move(Role([bagLegacy, wornSource]), bagLegacy.Position, wornSource.Position, catalog);
        var rebound = moved.Plan!.After.Find(worn.Position)!;
        Check(rebound.Avatar is { LegacyTemplateOnlyClone: false, ClearAvatarId: 103, ClearAvatarSourceUid: 12, Color1: 9, Color2: 10 },
            "Replacing an ordinary appearance must restore real-source binding and clear marker");
        Check(!InventoryCloneAppearanceService.PlanCleanup(Role(moved.Plan.After.Items), catalog, 1000).Plan!.Changed,
            "Rebound clone must survive login using actual original UID");
        var fresh = Avatar(13, destination, 203, new());
        moved = Move(Role([worn, fresh]), fresh.Position, worn.Position, catalog);
        Check(moved.Plan!.After.Items.All(i => i.Avatar is { LegacyTemplateOnlyClone: false, ClearAvatarId: 0, ClearAvatarSourceUid: 0 }),
            "A fresh clone replacing legacy clone must not inherit or temporarily display orphan appearance");
        var nativeState = Role([worn, source]);
        var part = new AvatarPresetPart(3, worn.Uid, 203, 103, 19, 20,
            [legacy.Socket0, legacy.Socket1, legacy.Socket2, legacy.Socket3, legacy.Socket4], source.Uid);
        nativeState = nativeState with { Inventory = nativeState.Inventory with {
            AvatarPresets = AvatarPresetState.Empty.With(new(0, "", [part])) } };
        var preset = new AvatarPresetService(catalog).PlanSelect(nativeState, 0);
        Check(preset.Accepted && preset.Plan!.After.Find(worn.Position)!.Avatar is {
            LegacyTemplateOnlyClone: false, ClearAvatarSourceUid: 12, Color1: 19, Color2: 20 },
            "A preset rebound to valid owned source must clear marker");
        var legacyOnlyPreset = Role([worn]);
        legacyOnlyPreset = legacyOnlyPreset with { Inventory = legacyOnlyPreset.Inventory with {
            AvatarPresets = AvatarPresetState.Empty.With(new(0, "", [part with { ClearAvatarSourceUid = 0 }])) } };
        preset = new AvatarPresetService(catalog).PlanSelect(legacyOnlyPreset, 0);
        Check(preset.Accepted && preset.Plan!.After.Find(worn.Position)!.Avatar == InventoryCloneAppearanceService.Clear(legacy),
            "Explicitly reapplying a preset without an owned original clears legacy appearance; login alone does not");
        Console.WriteLine($"PASS {checks} legacy template-only clone assertions");
        return checks;
    }

    public static int RunMigratedItems(string pvfPath, string planPath)
    {
        using var pvf = PvfLib.PvfArchive.Open(pvfPath);
        var equipment = PvfLib.PvfScript.List(pvf.ReadText("equipment/equipment.lst"));
        var stackable = PvfLib.PvfScript.List(pvf.ReadText("stackable/stackable.lst"));
        var catalog = new ItemCatalog(pvf, equipment, stackable, 0);
        using var plan = JsonDocument.Parse(File.ReadAllText(planPath));
        int count = 0;
        foreach (var entry in plan.RootElement.GetProperty("items").EnumerateArray())
        {
            var core = entry.GetProperty("core").Deserialize<ItemCore>()!;
            var detail = entry.GetProperty("special_detail").GetProperty("detail").Deserialize<AvatarDetail>()!;
            var rowDetail = entry.GetProperty("target_rows").EnumerateArray().Single(r =>
                r.GetProperty("table").GetString() == "inventory_avatar_details").GetProperty("row");
            var storedDetail = JsonSerializer.Deserialize<AvatarDetail>(rowDetail.GetProperty("detail").GetString()!)!;
            if (storedDetail != detail || rowDetail.GetProperty("item_uid").GetInt64() != entry.GetProperty("target_uid").GetInt64())
                throw new InvalidDataException("SQL avatar detail and native candidate disagree");
            core.Validate(); storedDetail.Validate();
            if (!detail.LegacyTemplateOnlyClone || detail.ClearAvatarSourceUid != 0 || detail.ClearAvatarId <= 0)
                throw new InvalidDataException("Candidate is not an exact imported template-only clone");
            var position = entry.GetProperty("target_position");
            var item = new InventoryItem(entry.GetProperty("target_uid").GetInt64(),
                new((InventoryListType)position.GetProperty("list_type").GetInt32(), position.GetProperty("slot_index").GetInt16()), core) { Avatar = detail };
            var roundtrip = JsonSerializer.Deserialize<InventoryItem>(JsonSerializer.Serialize(item))!;
            roundtrip.Core.Validate(); roundtrip.Avatar!.Validate();
            var role = Role([roundtrip]);
            for (int login = 0; login < 3; login++)
            {
                var cleanup = InventoryCloneAppearanceService.PlanCleanup(role, catalog, 1000).Plan!;
                if (cleanup.Changed || cleanup.After.Items.Length != 1 || JsonSerializer.Serialize(cleanup.After.Items[0]) != JsonSerializer.Serialize(item))
                    throw new InvalidDataException("Real C4 migrated clone does not survive login unchanged");
                role = role with { Inventory = cleanup.After };
            }
            if (role.Inventory.Items[0].Avatar!.ClearAvatarSourceUid != 0)
                throw new InvalidDataException("Candidate fabricated a source UID");
            count++;
        }
        if (count != 2) throw new InvalidDataException("Expected the two audited source clones");
        Console.WriteLine($"PASS {count} migrated clones with real C4 templates, JSON and repeated login cleanup");
        return count;
    }

    static InventoryResult Move(Character role, InventorySlot from, InventorySlot to, ItemCatalog catalog)
    {
        var result = InventoryMoveService.Plan(role, new(from, role.Inventory.Find(from)!.Core.ItemId, 1,
            to, role.Inventory.Find(to)?.Core.ItemId ?? 0, 0, -1, 0, 0), catalog, 1000);
        if (!result.Accepted) throw new InvalidOperationException("Expected accepted avatar move");
        return result;
    }
    static ItemTemplate Template(int id, byte slot, bool clone = false) =>
        new(id, ItemKind.Avatar, slot, 1, 0, 1, 0, 0, 0, "[trade]", ushort.MaxValue, 0, "avatar")
        { CloneAvatar = clone, BorrowAvatarAppearance = true };
    static InventoryItem Avatar(long uid, InventorySlot slot, int id, AvatarDetail detail) =>
        new(uid, slot, new(id, ItemKind.Avatar, checked((int)uid))) { Avatar = detail };
    static Character Role(ImmutableArray<InventoryItem> items) =>
        new(1, 0, "ClearAvatar", 0, new(1, 0, 1, 1), null) { Level = 60, EquipmentSlotFlags = 8, Inventory = new(items) };
}
