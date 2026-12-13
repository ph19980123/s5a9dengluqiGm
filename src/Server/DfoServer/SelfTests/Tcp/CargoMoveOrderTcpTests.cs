using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;
using DfoServer.Network.Projection.Inventory;
using DfoServer.Persistence;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

// Isolated candidate regression; this does not simulate native-client item lifetime or prove usability.
internal static class CargoMoveOrderTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        OrderingGuards();
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "cargo-move-order"), resources: resources);
        var owners = new AccountOwners();
        var repo = new CharacterRepository(fixture.Database);
        const int a = 10015167, b = 490006072, c = 10094768;
        var initial = new Dictionary<int, (long Uid, string Core)>();
        var gear = resources.Characters.Get(0).Equipment.Select(item => item.Template)
            .Where(item => item.Kind == ItemKind.Equipment && !item.IsQuickSlotEquipment)
            .DistinctBy(item => item.Id).Take(2).ToArray();
        That(gear.Length == 2, "two distinct real PVF starter equipment templates");
        var gear0 = InventoryRewardGrantService.Create(gear[0], quality: 123456789);
        var gear1 = InventoryRewardGrantService.Create(gear[1], quality: 234567891);
        That(InventoryCargoService.AllowsInsert(gear0, InventoryListType.PersonalCargo, gear[0]) &&
            InventoryCargoService.AllowsInsert(gear1, InventoryListType.PersonalCargo, gear[1]), "both swap fixtures allow personal cargo");
        var e0 = gear0.ItemId; var e1 = gear1.ItemId;
        using (var owner = owners.Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var current = repo.Create(owner, new("CargoOrder", resources.Towns.Room, resources.Towns.InitialReturn)
                { Level = 90, AcceptedStoryLevel = 1 });
            ItemCore Core(int id, int count)
            {
                var template = resources.ItemResources.Items.Get(id);
                var core = InventoryRewardGrantService.Create(template);
                That(core.IsStackable && template.StackLimit >= count, "real PVF stack fixture " + id);
                return core with { Value = count };
            }
            var after = current.Inventory with
            {
                AccountCargo = current.Inventory.AccountCargo with { Capacity = 8 },
                Items = [new(0, new(InventoryListType.AccountCargo, 0), Core(a, 10)),
                    new(0, new(InventoryListType.Main, 65), Core(b, 3)),
                    new(0, new(InventoryListType.PersonalCargo, 0), Core(c, 5)),
                    new(0, new(InventoryListType.PersonalCargo, 1), gear0),
                    new(0, new(InventoryListType.Main, 9), gear1)]
            };
            current = repo.CommitInventory(owner, current, new(current.Inventory, after, "cargo_order_fixture"));
            foreach (var item in current.Inventory.Items)
                initial.Add(item.Core.ItemId, (item.Uid, JsonSerializer.Serialize(item.Core)));
        }
        await fixture.StartAsync();
        using (var peer = Open(fixture))
        {
            peer.Select(); peer.Barrier();
            Move(12, 0, a, 10, 0, 66, 0, 10);
            Delta(12, 0, -1, 0); Delta(0, 66, a, 10); peer.Barrier();
            Move(0, 66, a, 10, 12, 0, 0, 10);
            Delta(0, 66, -1, 0); Delta(12, 0, a, 10); peer.Barrier();
            Move(12, 0, a, 1, 0, 66, 0, 1);
            Delta(12, 0, a, 9); Delta(0, 66, a, 1); peer.Barrier();
            // Automatic merge: ACK and projection use actual slot 0, not requested empty slot 7.
            Move(0, 66, a, 1, 12, 7, 0, 1, 0);
            Delta(0, 66, -1, 0); Delta(12, 0, a, 10); peer.Barrier();
            // Stacks aimed at unlike occupied slots are redirected; use non-stacks for a true cross-container swap.
            // The exact target id, not an empty/slot echo, preserves the real occupied destination.
            Move(2, 1, e0, 1, 0, 9, e1, 1);
            Delta(2, 1, -1, 0); Delta(2, 1, e1, gear1.Value);
            Delta(0, 9, -1, 0); Delta(0, 9, e0, gear0.Value); peer.Barrier();
            Move(0, 9, e0, 1, 2, 1, e1, 1);
            Delta(0, 9, -1, 0); Delta(0, 9, e1, gear1.Value);
            Delta(2, 1, -1, 0); Delta(2, 1, e0, gear0.Value); peer.Barrier();
            // Empty-source non-stack requests retain their original ACK direction but publish the actual source first.
            Move(0, 10, 0, 1, 2, 1, e0, 1);
            Delta(2, 1, -1, 0); Delta(0, 10, e0, gear0.Value); peer.Barrier();
            Move(0, 10, e0, 1, 2, 1, 0, 1);
            Delta(0, 10, -1, 0); Delta(2, 1, e0, gear0.Value); peer.Barrier();
            // Quick-bar equipment remains on the existing Main13-before-cargo path, not the ordinary delta path.
            Move(2, 1, e0, 1, 0, 3, 0, 1);
            That(peer.Expect(0, 13).Body[0] == 0, "quick-bar withdrawal retains Main full-list first");
            Delta(2, 1, -1, 0); peer.Barrier();
            Move(0, 3, e0, 1, 2, 1, 0, 1);
            Delta(0, 3, -1, 0);
            That(peer.Expect(0, 13).Body[0] == 0, "quick-bar deposit retains Main full-list before cargo");
            Delta(2, 1, e0, gear0.Value); peer.Barrier();
            // Both cargo-to-cargo directions retain source-first publication.
            Move(2, 0, c, 5, 12, 1, 0, 5);
            Delta(2, 0, -1, 0); Delta(12, 1, c, 5); peer.Barrier();
            Move(12, 1, c, 5, 2, 0, 0, 5);
            Delta(12, 1, -1, 0); Delta(2, 0, c, 5); peer.Barrier();
            Move(0, 65, b, 3, 12, 1, 0, 3);
            Delta(0, 65, -1, 0); Delta(12, 1, b, 3); peer.Barrier();
            // Same-container swap is still ACK-only; no extra noti14/1681 is introduced.
            Move(12, 0, a, 10, 12, 1, b, 1);
            peer.Barrier(packet => That(packet.Opcode is not (14 or 1681), "same-cargo swap remains ACK-only"));
            Move(12, 1, a, 10, 12, 0, b, 1);
            peer.Barrier(packet => That(packet.Opcode is not (14 or 1681), "same-cargo reverse swap remains ACK-only"));

            void Move(byte from, short slot, int id, int count, byte to, short target, int targetId, int ackCount, short? actualTarget = null)
            {
                peer.Send(19, Build(w => { w.Write(from); w.Write(slot); w.Write(id); w.Write(count);
                    w.Write(to); w.Write(target); w.Write(targetId); w.Write(0); w.Write(-1); w.Write((byte)0); w.Write((byte)0); }));
                peer.Expect(1, 19, Build(w => { w.Write((byte)1); w.Write(from); w.Write(slot); w.Write(ackCount);
                    w.Write(to); w.Write(actualTarget ?? target); }));
            }
            void Delta(byte list, short slot, int id, int count)
            {
                var body = peer.Expect(0, 14).Body;
                That(body.Length == 126 && body[0] == list && U16(body, 1) == 1 && U16(body, 3) == slot &&
                    U32(body, 5) == unchecked((uint)id), $"source-order 123-byte delta list={list} slot={slot} id={id}");
                if (id != -1) That(U32(body, 9) == count, "projected stack count " + id);
            }
        }
        using (var owner = owners.Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var final = repo.LoadCharacter(owner, 0).Inventory;
            foreach (var (id, before) in initial)
            {
                var item = final.Items.Single(item => item.Core.ItemId == id);
                That(item.Uid == before.Uid && JsonSerializer.Serialize(item.Core) == before.Core,
                    "whole/split/merge/swap preserve original UID and complete Core " + id);
            }
            That(final.Items.Length == 5, "no duplication or leftover split UID");
        }
    }

    static void OrderingGuards()
    {
        InventorySlot Slot(InventoryListType list) => new(list, 0);
        var before = new InventorySnapshot([new(1, Slot(InventoryListType.AccountCargo), new(3299, ItemKind.Material, 10))]);
        InventoryResult Result(InventoryListType from, InventoryListType to, string reason = "move_item") =>
            new(true, 0, new(before, before, reason), 1, Slot(from), Slot(to));
        void Check(InventoryResult result, InventoryListType[] actual, InventoryListType[] expected, string message) =>
            That(InventoryProjection.ChangedListOrder(result, actual).SequenceEqual(expected), message);
        Check(Result(InventoryListType.AccountCargo, InventoryListType.Main), [InventoryListType.Main, InventoryListType.AccountCargo, InventoryListType.Main],
            [InventoryListType.AccountCargo, InventoryListType.Main], "cargo source-first and deduplicated");
        Check(Result(InventoryListType.Main, InventoryListType.AccountCargo), [InventoryListType.Main, InventoryListType.AccountCargo],
            [InventoryListType.AccountCargo, InventoryListType.Main], "empty-source reversed ACK uses actual occupied source");
        Check(Result(InventoryListType.AccountCargo, InventoryListType.Main, "grant_item"), [InventoryListType.AccountCargo, InventoryListType.Main],
            [InventoryListType.Main, InventoryListType.AccountCargo], "non-move unchanged");
        Check(Result(InventoryListType.AccountCargo, InventoryListType.AccountCargo), [InventoryListType.AccountCargo],
            [InventoryListType.AccountCargo], "same-container unchanged");
        Check(Result(InventoryListType.AccountCargo, InventoryListType.Main), [InventoryListType.AccountCargo],
            [InventoryListType.AccountCargo], "already-filtered Main expansion remains filtered");
        Check(Result(InventoryListType.AccountCargo, InventoryListType.Main), [InventoryListType.Main, InventoryListType.Equipment, InventoryListType.AccountCargo],
            [InventoryListType.Main, InventoryListType.Equipment, InventoryListType.AccountCargo], "unexpected additional visual list unchanged");
        foreach (var visual in new[] { InventoryListType.Equipment, InventoryListType.Avatar, InventoryListType.Pet,
            InventoryListType.GuildMedal, InventoryListType.Talisman })
            Check(Result(InventoryListType.AccountCargo, visual), [InventoryListType.AccountCargo, visual],
                new[] { InventoryListType.AccountCargo, visual }.Order().ToArray(), "visual/non-cargo endpoint unchanged " + visual);
        That(InventoryProjection.ChangedListOrder(Result(InventoryListType.AccountCargo, InventoryListType.Main),
            [InventoryListType.AccountCargo, InventoryListType.Main], preserveExistingOrder: true)
            .SequenceEqual(new[] { InventoryListType.Main, InventoryListType.AccountCargo }), "quick equipment preserves existing order");
        var missing = new InventoryResult(true, 0, new(before, before, "move_item"));
        Check(missing, [InventoryListType.AccountCargo, InventoryListType.Main], [InventoryListType.Main, InventoryListType.AccountCargo], "missing normalized endpoints unchanged");
        Check(Result(InventoryListType.AccountCargo, InventoryListType.Main) with { Accepted = false },
            [InventoryListType.AccountCargo, InventoryListType.Main], [InventoryListType.Main, InventoryListType.AccountCargo], "rejected operation unchanged");
    }
}
