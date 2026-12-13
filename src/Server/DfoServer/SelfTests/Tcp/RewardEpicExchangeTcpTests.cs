using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;
using DfoServer.Infrastructure;
using DfoServer.Persistence;
using DfoServer.Testing.Inventory;

namespace DfoServer.Testing;

// CMD 1572 REWARD_EPIC_EXCHANGE：mode=0 且目标=0 是「保留原装备」——幂等成功、不扣源、不发材料、不写审计。
// 对照 2.2.2 的 RewardEpicExchangeTcpTests：保留、重复保留、审计拦截、材料兑换、武器自选、锁定/过期/仓库/错目标拒绝。
internal static class RewardEpicExchangeTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        EpicExchangeTests.Run(resources.Towns, resources.Characters, resources.ItemResources);
        var itemResources = resources.ItemResources;
        var items = itemResources.Items;
        var config = itemResources.EpicExchanges;
        int materialId = config.Groups[0].RewardItemIds[1];
        int lockedId = config.Groups[0].RewardItemIds[2];
        int expiredId = config.Groups[0].RewardItemIds[3];
        int cargoId = config.Groups[0].RewardItemIds[4];
        int weaponId = itemResources.Boosters.Get(10308715).Selection!.Categories.SelectMany(category => category.Rewards).First().ItemId;
        TestCheck.That(new[] { 100050817, materialId, lockedId, expiredId, cargoId, weaponId, 10308715 }.Distinct().Count() == 7,
            "奖励交换夹具的源、材料和武器编号互不重叠");
        var fixture = new TcpTestFixture(source, Path.Combine(root, "reward-epic-exchange"), gm: false, resources);
        long keepUid;
        string keepCoreJson;
        try
        {
            var repository = new CharacterRepository(fixture.Database);
            using (var owner = new AccountOwners().Acquire(fixture.Options.DevelopmentAccount, () => { }))
            {
                var core = InventoryRewardGrantService.Create(items.Get(100050817), 1, null, 0, 0) with
                {
                    Attr = 7,
                    Durability = 41,
                    AmplifyType = 1,
                    AmplifyValue = 12,
                    GenuineUpgrade = 3,
                    EnchantUpgrade = 2,
                    Extension119 = 21,
                    EmblemSocketCount = 1,
                    Emblem1 = 100,
                    Rune = 3,
                    Random0 = new RandomOption(1, 2, 3),
                    DisjointForbidden = true,
                    DestructionSoulForbidden = true,
                    EpicExchangeOrigin = new EpicExchangeOrigin(1, 10308715)
                };
                core.Validate();
                repository.Create(owner, new NewCharacter("RewardEpic", resources.Towns.Room, resources.Towns.InitialReturn)
                {
                    Job = 15,
                    AcceptedStoryLevel = 1u,
                    Skills = resources.Characters.Get(15).Skills,
                    Inventory = new InventorySnapshot(ImmutableCollectionsMarshal.AsImmutableArray(new[]
                    {
                        new InventoryItem(0L, Bag(9), core),
                        new InventoryItem(0L, Bag(10), InventoryRewardGrantService.Create(items.Get(materialId), 1, null, 0, 0)),
                        new InventoryItem(0L, Bag(11), InventoryRewardGrantService.Create(items.Get(lockedId), 1, null, 0, 0) with
                        {
                            EquipmentLockId = 1
                        }),
                        new InventoryItem(0L, Bag(12), InventoryRewardGrantService.Create(items.Get(expiredId), 1, null, 0, 0) with
                        {
                            ExpireTime = 1
                        }),
                        new InventoryItem(0L, new InventorySlot(InventoryListType.PersonalCargo, 0), InventoryRewardGrantService.Create(items.Get(cargoId), 1, null, 0, 0)),
                        new InventoryItem(0L, Bag(65), new ItemCore(10308715, items.Get(10308715).Kind, 1))
                    }), 24)
                });
            }
            var row = fixture.Query("SELECT i.item_uid, i.item_core, s.list_type, s.slot_index\nFROM character_inventory_items i\nJOIN character_inventory_slots s ON s.item_uid=i.item_uid\nWHERE json_extract(i.item_core,'$.ItemId')=$p0", 100050817).Single();
            keepUid = Convert.ToInt64(row[0]);
            keepCoreJson = (string)row[1];
            TestCheck.That(Convert.ToInt32(row[2]) == 0 && Convert.ToInt32(row[3]) == 9, "保留源位于主背包槽位 9");
            await fixture.StartAsync();
            (byte, ushort)[] inventoryNotices = [(0, 251)];
            string text;
            using (var peer = TcpPeer.Open(fixture, "10000", null, null, 10))
            {
                peer.Select(0, prepared: false, inventoryNotices, null, null, expertContract: false, null, null, resumeTown: false, room: true,
                    premiumContracts: false, 105, null, null, null, null, null, null, null, null, premiumPcRoom: false, null, null, null, null, null, 0);
                peer.Barrier(null);
                text = Snapshot();
                Send(peer, 100050817, 0, 0);
                TestCheck.That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[1] { 1 }), "保留装备的成功 ACK 只有 01");
                peer.Barrier(null);
                TestCheck.That(Snapshot() == text && SameKeep(), "保留不改原装备、审计、revision 和 UID 序列");
                Send(peer, 100050817, 0, 0);
                TestCheck.That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[1] { 1 }), "重复原生保留仍然成功");
                peer.Barrier(null);
                TestCheck.That(Snapshot() == text && Rows(100050817) == 1, "重复保留不复制、不重建源装备");
                fixture.Sql("CREATE TRIGGER fail_reward_epic BEFORE INSERT ON inventory_audit_log BEGIN SELECT RAISE(ABORT,'reward epic rollback'); END");
                Send(peer, 100050817, 0, 0);
                TestCheck.That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[1] { 1 }), "审计写入被拦截时保留仍然成功");
                peer.Barrier(null);
                TestCheck.That(Snapshot() == text, "保留路径没有插入库存审计");
                Send(peer, materialId, 1, 0);
                peer.Closed();
                TestCheck.That(Snapshot() == text, "材料兑换事务失败时不消耗源也不发放材料");
            }
            fixture.Sql("DROP TRIGGER fail_reward_epic");
            string text2;
            using (var peer = TcpPeer.Open(fixture, "10000", null, null, 10))
            {
                peer.Select(0, prepared: false, inventoryNotices, null, null, expertContract: false, null, null, resumeTown: false, room: true,
                    premiumContracts: false, 105, null, null, null, null, null, null, null, null, premiumPcRoom: false, null, null, null, null, null, 0);
                peer.Barrier(null);
                TestCheck.That(Snapshot() == text && SameKeep(), "回滚后重连仍是原来的源装备");
                Send(peer, materialId, 1, 0);
                TestCheck.That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[1] { 1 }), "mode1 且目标 0 的材料兑换成功");
                Drain(peer);
                TestCheck.That(Rows(materialId) == 0L && Material(10306750) == 48 && SameKeep() && Rows(100050817) == 1,
                    "材料兑换只消耗对应源并发放 48 个 10306750，保留装备不变");
                Send(peer, 10308715, 0, weaponId);
                TestCheck.That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[1] { 1 }), "mode0 选择另一件武器成功");
                Drain(peer);
                TestCheck.That(Rows(10308715) == 0L && Rows(weaponId) == 1 && SameKeep(), "武器选择消耗礼盒并保留原装备");
                text2 = Snapshot();
                Send(peer, lockedId, 0, 0);
                TestCheck.That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[3] { 0, 4, 0 }), "锁定源拒绝");
                Send(peer, expiredId, 0, 0);
                TestCheck.That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[3] { 0, 4, 0 }), "过期源拒绝");
                Send(peer, cargoId, 1, 0);
                TestCheck.That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[3] { 0, 4, 0 }), "仓库中的源不能兑换");
                Send(peer, 100050817, 0, 10400);
                TestCheck.That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[3] { 0, 4, 0 }), "错误装备目标拒绝");
                Send(peer, config.Groups[1].RewardItemIds[0], 0, 0);
                TestCheck.That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[3] { 0, 4, 0 }), "背包中不存在的奖励编号拒绝");
                peer.Barrier(null);
                TestCheck.That(Snapshot() == text2 && SameKeep() && Material(10306750) == 48 && Rows(weaponId) == 1,
                    "拒绝不回滚已经提交的材料与武器，也不改保留装备");
                Send(peer, 100050817, 0, 0);
                TestCheck.That(peer.Expect(1, 1572).Body.SequenceEqual(new byte[1] { 1 }), "材料与武器提交后再次保留仍然不新建");
                peer.Barrier(null);
                TestCheck.That(Snapshot() == text2 && Rows(100050817) == 1, "再次保留不增加 UID");
                text2 = Snapshot();
            }
            using (var peer = TcpPeer.Open(fixture, "10000", null, null, 10))
            {
                peer.Select(0, prepared: false, inventoryNotices, null, null, expertContract: false, null, null, resumeTown: false, room: true,
                    premiumContracts: false, 105, null, null, null, null, null, null, null, null, premiumPcRoom: false, null, null, null, null, null, 0);
                peer.Barrier(null);
                TestCheck.That(Snapshot() == text2 && SameKeep() && Rows(100050817) == 1 && Material(10306750) == 48 && Rows(weaponId) == 1,
                    "重连后保留装备、材料余额和所选武器都还在");
                peer.Send(1572, new byte[8]);
                peer.Closed();
                TestCheck.That(Snapshot() == text2, "截断的九字节请求关闭连接且不改资产");
            }
            await fixture.StopAsync();
            var integrity = fixture.Query("PRAGMA integrity_check");
            TestCheck.That(integrity is { Length: 1 } && integrity[0] is [string ok] && ok == "ok" &&
                fixture.Query("PRAGMA foreign_key_check").Length == 0, "奖励史诗交换 TCP 数据库完整性");
        }
        finally
        {
            if (fixture != null) await fixture.DisposeAsync();
        }

        long Material(int itemId)
        {
            long account = Convert.ToInt64(fixture.Query("SELECT COALESCE(SUM(balance),0) FROM account_material_balances WHERE item_id=$p0", itemId)[0][0]);
            long inBag = Convert.ToInt64(fixture.Query("SELECT COALESCE(SUM(json_extract(item_core,'$.Value')),0) FROM character_inventory_items WHERE json_extract(item_core,'$.ItemId')=$p0", itemId)[0][0]);
            return account + inBag;
        }

        long Rows(int itemId) =>
            Convert.ToInt64(fixture.Query("SELECT count(*) FROM character_inventory_items WHERE json_extract(item_core,'$.ItemId')=$p0", itemId)[0][0]);

        bool SameKeep()
        {
            var row = fixture.Query("SELECT i.item_core, s.list_type, s.slot_index\nFROM character_inventory_items i\nJOIN character_inventory_slots s ON s.item_uid=i.item_uid\nWHERE i.item_uid=$p0", keepUid).Single();
            return (string)row[0] == keepCoreJson && Convert.ToInt32(row[1]) == 0 && Convert.ToInt32(row[2]) == 9;
        }

        string Snapshot() =>
            JsonSerializer.Serialize(fixture.Query("SELECT revision FROM characters")) +
            JsonSerializer.Serialize(fixture.Query("SELECT i.item_uid, s.list_type, s.slot_index, i.item_core\nFROM character_inventory_items i\nJOIN character_inventory_slots s ON s.item_uid=i.item_uid\nORDER BY i.item_uid")) +
            JsonSerializer.Serialize(fixture.Query("SELECT item_id,balance FROM account_material_balances ORDER BY item_id")) +
            JsonSerializer.Serialize(fixture.Query("SELECT count(*) FROM inventory_audit_log")) +
            JsonSerializer.Serialize(fixture.Query("SELECT count(*) FROM account_material_audit")) +
            JsonSerializer.Serialize(fixture.Query("SELECT seq FROM sqlite_sequence WHERE name='character_inventory_items'"));
    }

    static InventorySlot Bag(short slot) => new(InventoryListType.Main, slot);

    static void Send(TcpPeer peer, int source, byte mode, int target)
    {
        byte[] body = new byte[9];
        BinaryPrimitives.WriteInt32LittleEndian(body, source);
        body[4] = mode;
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(5), target);
        peer.Send(1572, body);
    }

    static void Drain(TcpPeer peer) =>
        peer.Barrier(packet =>
        {
            ushort opcode = packet.Opcode;
            TestCheck.That(opcode is 14 or 563 or 1460 or 1461, "提交后的通知只应是背包差量或账号材料，实际 opcode=" + opcode);
        });
}
