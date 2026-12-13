using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Currency;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;
using DfoServer.Persistence;
using PvfLib;
using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class TalismanTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        TalismanInventoryTests.RunUnequipChecks();
        var catalog = resources.ItemResources.Items;
        var costs = catalog.TalismanRefineCosts();
        var (stone, legacyStone, campRunes, legacyRune) = Pick(catalog, resources.Archive, costs);
        int perRefine = costs.CountsByRarity[catalog.Get(stone).Rarity];


        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "talisman"), resources: resources);
        var repo = new CharacterRepository(fixture.Database);
        var owners = new AccountOwners();
        ushort character;
        using (var owner = owners.Acquire(fixture.Options.DevelopmentAccount, () => { }))
        {
            var role = repo.Create(owner, new("Talisman", resources.Towns.Room, resources.Towns.InitialReturn)
                { Job = 0, Level = 95, GrowType = 1, AcceptedStoryLevel = 1, Skills = resources.Characters.Get(0).Skills });
            character = role.Id;
            var service = new InventoryService(resources.ItemResources.Items, resources.ItemResources.GoldLimits,
                resources.ItemResources.EpicPieces);
            var granted = service.Grant(role, [new(stone, 1), new(legacyStone, 1),
                ..campRunes.Select(id => new InventoryReward(id, 3)), new(legacyRune, 2),
                new(costs.MaterialId, checked(perRefine * 3))]);
            That(granted.Accepted, "护石 TCP 夹具奖励全部进入库存");
            InventoryService.Commit(repo, owner, role, granted);
        }
        // 第二枚护石与第二枚符文改写成旧存档分类：普通背包格上的 Equipment/Consumable。
        long legacyStoneUid = Uid(legacyStone), legacyRuneUid = Uid(legacyRune);
        fixture.Sql("UPDATE character_inventory_slots SET list_type=0,slot_index=9 WHERE item_uid=$p0", legacyStoneUid);
        fixture.Sql("UPDATE character_inventory_items SET item_core=json_set(item_core,'$.Kind',1) WHERE item_uid=$p0", legacyStoneUid);
        fixture.Sql("UPDATE character_inventory_slots SET list_type=0,slot_index=65 WHERE item_uid=$p0", legacyRuneUid);
        fixture.Sql("UPDATE character_inventory_items SET item_core=json_set(item_core,'$.Kind',2) WHERE item_uid=$p0", legacyRuneUid);
        // 整理用例：把一枚符文预先放到符文页高位，登录后整理应把它回填到页首连续格。
        fixture.Sql("UPDATE character_inventory_slots SET slot_index=160 WHERE item_uid=$p0 AND list_type=46", Uid(campRunes[0]));
        long stoneUid = Uid(stone);
        long materialUid = Uid(costs.MaterialId);
        // 非零扩展高字节必须在真实随机重锻后保留。
        fixture.Sql("UPDATE character_inventory_items SET item_core=json_set(item_core,'$.Extension114.Value',$p0) WHERE item_uid=$p1",
            SocketColors() | 0xFE000000L, stoneUid);
        await fixture.StartAsync();
        long materialBefore = MaterialCount();
        long colorsBefore = SocketColors();
        long colors = colorsBefore;
        using (var peer = Open(fixture))
        {
            peer.Select();
            var body = peer.SpecialContainers[4].Body;
            That(body[0] == 46 && U16(body, 1) == 216 && body.Length == 3 + 216 * 123,
                "登录初始化容器46同样是216条全量");
            var slots = Enumerable.Range(0, 216).Where(slot => U32(body, 5 + slot * 123) != uint.MaxValue).ToArray();
            That(slots.Length == 8 && slots.Count(slot => slot is >= 0 and < 70) == 2 &&
                slots.Count(slot => slot is >= 70 and < 210) == 6,
                "旧护石与旧符文按真实模板迁入专用分页");
            That(Rows("list_type=0 AND slot_index IN (9,65)") == 0 && Kinds() == "11,11,14,14,14,14,14,14",
                "登录迁移提交后普通格清空且旧分类改写为护石/符文");

            var stoneRow = Occupied(stone);
            var legacyRow = Occupied(legacyStone);
            That(stoneRow.List == 46 && legacyRow.List == 46 &&
                stoneRow.Slot is >= 0 and < 70 && legacyRow.Slot is >= 0 and < 70 && stoneRow.Slot != legacyRow.Slot &&
                stoneRow.Id != legacyRow.Id && stoneRow.Uid != legacyRow.Uid,
                "夹具固定两枚不同护石占用护石页，两边都有物品");
            SwapOccupied(stoneRow, legacyRow, 1, "护石");
            var runeRow = Occupied(campRunes[0]);
            var otherRune = Occupied(campRunes[1]);
            That(runeRow.List == 46 && otherRune.List == 46 &&
                runeRow.Slot is >= 70 and < 210 && otherRune.Slot is >= 70 and < 210 && runeRow.Slot != otherRune.Slot &&
                runeRow.Id != otherRune.Id && runeRow.Count == 3 && otherRune.Count == 3 && runeRow.Uid != otherRune.Uid,
                "夹具固定两枚不同符文整堆占用符文页，互换不并堆");
            SwapOccupied(runeRow, otherRune, runeRow.Count, "符文");

            (short List, short Slot) stoneSlot = SlotOf(stone), materialSlot = SlotOf(costs.MaterialId);
            That(stoneSlot.List == 46 && materialSlot.List == 0, "夹具槽位分布在护石页与普通背包");

            peer.Send(1742, Refine(materialSlot.Slot, stoneSlot.Slot));
            var preload = FullTalisman(peer, "重锻回执前");
            That(U32(Row(preload, stoneSlot.Slot), 2) == (uint)stone, "重锻回执前整包携带已提交目标护石");
            peer.Expect(1, 1742, Refined(stone, (uint)stoneSlot.Slot));
            var consumed = peer.Expect(0, 14).Body;
            That(consumed[0] == 0 && U16(consumed, 1) == 1 && U16(consumed, 3) == (ushort)materialSlot.Slot &&
                U32(consumed, 9) == (uint)(perRefine * 2), "重锻回执后同步普通背包扣料的绝对剩余数量");
            // 随机重锻可能抽回原孔色：此时容器46无变化，不补发空整包，只由回执前预载覆盖。
            if (SocketColors() != colorsBefore)
            {
                var committed = FullTalisman(peer, "重锻回执后");
                That(committed.AsSpan().SequenceEqual(preload),
                    "重锻回执后的权威整包与回执前投影同一已提交实例，覆盖客户端预留");
            }
            peer.Barrier(packet => That(packet.Opcode is not 13, "重锻抽回原孔色时不再补发容器46整包"));
            colors = SocketColors();
            var face = new[] { (byte)colors, (byte)(colors >> 8), (byte)(colors >> 16) };
            That(MaterialCount() == materialBefore - perRefine && (colors >> 24) == (colorsBefore >> 24) &&
                face[0] < face[1] && face[1] < face[2] && face.All(color => color is >= 1 and <= 5),
                "重锻按品级扣料并按阵营编号升序生成三种孔色，扩展高字节保留");
            // 重锻孔色随机；五种阵营符文都在背包，挑与 210 孔同色的那枚验证装载，211 必然错色。
            var rune = campRunes.First(id => catalog.Rune(id)!.SocketColor == (byte)colors);
            That(catalog.Rune(rune)!.SkillIndex != catalog.Talisman(stone)!.SkillIndex,
                "同孔色异技能符文沿真实装载成功链验证，不恢复旧技能限制");
            (short List, short Slot) runeSlot = SlotOf(rune);
            That(runeSlot.List == 46, "符文槽落在护石页");

            peer.Send(19, Move(46, stoneSlot.Slot, stone, 1, 3, 34, 0));
            peer.Expect(1, 19, Ack(46, stoneSlot.Slot, 1, 3, 34));
            // 护石本体由ACK19在客户端本地搬移；服务端不向容器46发0–69护石槽，只保留Actor/Player属性刷新。
            var wearActor = peer.Expect(0, 2).Body;
            int appearance = 134 + NameWidth("Talisman");
            That(wearActor[133 + NameWidth("Talisman")] == 1 && wearActor[appearance] == 34 &&
                U32(wearActor, appearance + 1) == (uint)stone, "穿戴护石后Actor携带34号槽真实模板");
            var wearPlayer = peer.Expect(0, 2).Body;
            That(wearPlayer[126] == 1, "穿戴护石后本人Player装备数包含34号槽");
            NoTalismanFrame(peer, "穿戴护石不补容器46护石槽闪帧");
            That(Rows("list_type=3 AND slot_index=34") == 1, "护石穿戴到装备槽34并提交");

            peer.Send(1659, Equip(210, (ushort)runeSlot.Slot, rune));
            var socketPreload = TalismanDelta(peer, "装载回执前", 210);
            That(U32(socketPreload[210], 2) == (uint)rune && U32(socketPreload[210], 6) == 1,
                "装载回执前0x0691差量只投影210单枚已提交实例（effect=1，原生金闪，无获得文字）");
            peer.Expect(1, 1659, Equipped(210, rune));
            var loaded = TalismanDelta(peer, "装载回执后", runeSlot.Slot);
            That(U32(loaded[runeSlot.Slot], 6) == 2,
                "装载回执后只补源堆绝对余量，不重发210、不发216格整表");
            NoTalismanFrame(peer, "装载符文只发孔位与源堆两槽");
            That(Rows("list_type=46 AND slot_index=210") == 1 && StackCount(rune) == 2, "装载符文从堆叠分出一枚落到210");

            // 重放相同装载是原规则允许的替换：旧枚归还、再装一枚，总量不能减少。
            peer.Send(1659, Equip(210, (ushort)runeSlot.Slot, rune));
            var replayPreload = TalismanDelta(peer, "重放装载回执前", 210);
            That(U32(replayPreload[210], 2) == (uint)rune, "重放装载仍先投影提交后的210实例");
            peer.Expect(1, 1659, Equipped(210, rune));
            NoTalismanFrame(peer, "重放装载源堆数量不变，回执后不重复发46");
            That(Rows("list_type=46 AND slot_index=210") == 1 && StackCount(rune) == 2,
                "重放装载不重复扣除符文");

            var parentBeforeReturn = ItemAt(3, 34);
            var stackBeforeReturn = ItemAt(46, runeSlot.Slot);
            peer.Send(19, Move(3, (short)ItemSlotBoundService.TalismanEquipmentStart, stone, 1, 46, stoneSlot.Slot, 0));
            peer.Expect(1, 19, Ack(3, (short)ItemSlotBoundService.TalismanEquipmentStart, 1, 46, stoneSlot.Slot));
            var runeReturn = TalismanDelta(peer, "卸下带符文护石后", runeSlot.Slot, 210);
            That(U32(runeReturn[210], 2) == uint.MaxValue,
                "随护石卸下的已装符文孔210用空条目清空");
            That(U32(runeReturn[runeSlot.Slot], 2) == (uint)rune && U32(runeReturn[runeSlot.Slot], 6) == 3,
                "返还符文在差量中合回源堆三枚");
            peer.Expect(0, 2);
            peer.Expect(0, 2);
            NoTalismanFrame(peer, "护石本体卸下只走ACK19，容器46不发0–69槽");
            That(Rows("list_type=3 AND slot_index=34") == 0 &&
                Rows($"list_type=46 AND slot_index={stoneSlot.Slot}") == 1 &&
                Rows("list_type=46 AND slot_index=210") == 0 && StackCount(rune) == 3,
                "带已装符文的护石直接卸下并原子归还符文");
            That(ItemAt(46, stoneSlot.Slot) == parentBeforeReturn && ItemAt(46, runeSlot.Slot) ==
                (stackBeforeReturn.Uid, stackBeforeReturn.Core with { Value = 3 }),
                "护石UID与完整核心不变，符文合堆保留目标UID及除数量外的完整核心");

            // 直接卸下后重新穿戴，后续 TCP 用例继续覆盖孔位拒绝与专用卸除回包。
            peer.Send(19, Move(46, stoneSlot.Slot, stone, 1, 3, 34, 0));
            peer.Expect(1, 19, Ack(46, stoneSlot.Slot, 1, 3, 34));
            peer.Expect(0, 2);
            peer.Expect(0, 2);
            NoTalismanFrame(peer, "重新穿戴护石不补容器46护石槽");
            That(Rows("list_type=3 AND slot_index=34") == 1 &&
                Rows($"list_type=46 AND slot_index={stoneSlot.Slot}") == 0,
                "直接卸下后的护石可重新穿戴");
            peer.Send(1659, Equip(210, (ushort)runeSlot.Slot, rune));
            TalismanDelta(peer, "重新穿戴后装载符文回执前", 210);
            peer.Expect(1, 1659, Equipped(210, rune));
            TalismanDelta(peer, "重新穿戴后装载符文回执后", runeSlot.Slot);
            NoTalismanFrame(peer, "重新穿戴后装载符文只发实际变化槽");
            That(Rows("list_type=46 AND slot_index=210") == 1 && StackCount(rune) == 2,
                "重新穿戴后可再次装载符文");

            peer.Send(1659, Equip(211, (ushort)runeSlot.Slot, rune));
            peer.Expect(1, 1659, Failure(23));
            var restore = FullTalisman(peer, "拒绝装载后恢复");
            That(U32(Row(restore, 210), 2) == (uint)rune, "拒绝装载后210保持已装实例");
            Empty(restore, 211);
            peer.Barrier();
            That(Rows("list_type=46 AND slot_index=211") == 0 && StackCount(rune) == 2, "孔色不一致被拒绝且不扣材料");

            peer.Send(1660, Remove(210));
            var clearedPreload = TalismanDelta(peer, "卸除回执前", 210);
            That(U32(clearedPreload[210], 2) == uint.MaxValue, "卸除回执前0x0691差量只清空210孔位（空条目不闪）");
            peer.Expect(1, 1660, Removed(210));
            var clearedAgain = TalismanDelta(peer, "卸除回执后", runeSlot.Slot);
            That(U32(clearedAgain[runeSlot.Slot], 6) == 3, "卸除后只补源堆三枚绝对数量，不发216格整表");
            NoTalismanFrame(peer, "卸除符文只发孔位与源堆两槽");
            That(Rows("list_type=46 AND slot_index=210") == 0 && StackCount(rune) == 3, "卸除符文合回背包并清空装载位");

            peer.Send(1660, Remove(210));
            peer.Expect(1, 1660, Failure(23));
            var emptyReplay = FullTalisman(peer, "空孔重复卸除恢复");
            Empty(emptyReplay, 210);
            That(U16(emptyReplay, 1) == 216, "空孔重复卸除只拒绝并用容器46全量恢复，不重复归还符文");
            peer.Barrier();
            That(StackCount(rune) == 3 && Rows("list_type=46 AND slot_index=210") == 0,
                "空孔卸除重放保持三枚源堆与空孔");

            peer.Send(1659, new byte[7]);
            peer.Expect(1, 1659, Failure(23));
            peer.Barrier();

            var parkedRune = fixture.Query("""
                SELECT json_extract(i.item_core,'$.ItemId'), json_extract(i.item_core,'$.Value')
                FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid)
                WHERE s.character_id=$p0 AND s.list_type=46 AND s.slot_index=160
                """, peer.Id).Single();
            int parkedId = Convert.ToInt32(parkedRune[0]);
            int parkedCount = Convert.ToInt32(parkedRune[1]);
            peer.Send(19, Move(46, 160, parkedId, parkedCount, 46, 180, 0));
            peer.Expect(1, 19, Ack(46, 160, parkedCount, 46, 180));
            peer.Barrier(packet => That(packet.Opcode is not (13 or 14 or 1681),
                "符文同容器整堆移位只回ACK，不重置符文页也不标记新物品"));
            var spareStone = fixture.Query("""
                SELECT s.slot_index, json_extract(i.item_core,'$.ItemId')
                FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid)
                WHERE s.character_id=$p0 AND s.list_type=46 AND s.slot_index BETWEEN 0 AND 69
                """, peer.Id).Single();
            peer.Send(19, Move(46, Convert.ToInt16(spareStone[0]), Convert.ToInt32(spareStone[1]), 1, 46, 20, 0));
            peer.Expect(1, 19, Ack(46, Convert.ToInt16(spareStone[0]), 1, 46, 20));
            peer.Barrier(packet => That(packet.Opcode is not (13 or 14 or 1681),
                "护石同容器移位只回ACK，不发NOTI13以免重置图鉴筛选，也不标记新物品"));
            // 护石窗口整理：分类18=符文页。只发一次容器46全量，不再先用1681把已有符文标成新物品。
            peer.Send(20, Convert.FromHexString("06000000102E18122000"));
            peer.Expect(1, 20, [1, 4, 0, 0, 0, 8, 46, 16, 0]);
            var sortList = FullTalisman(peer, "整理符文页后");
            That(Enumerable.Range(70, 6).All(slot => U32(sortList, 5 + slot * 123) != uint.MaxValue),
                "整理成功后216条全量按新槽位重绘，六枚符文连续排到70–75且不标记新物品");
            peer.Barrier(packet => That(packet.Opcode is not (14 or 1681), "护石整理之后不再补差量"));
            peer.Barrier();
            That(Rows("list_type=46 AND slot_index=160") == 0 && Rows("list_type=46 AND slot_index BETWEEN 70 AND 79") == 6,
                "符文页整理把六枚符文连续回填到页首，高位空槽被收回");

            (short List, short Slot, long Uid, int Id, int Count) Occupied(int itemId)
            {
                var row = fixture.Query("""
                    SELECT s.list_type, s.slot_index, s.item_uid, json_extract(i.item_core,'$.ItemId'), json_extract(i.item_core,'$.Value')
                    FROM character_inventory_slots s JOIN character_inventory_items i USING(item_uid)
                    WHERE s.character_id=$p0 AND json_extract(i.item_core,'$.ItemId')=$p1
                    """, character, itemId).Single();
                return (Convert.ToInt16(row[0]), Convert.ToInt16(row[1]), Convert.ToInt64(row[2]),
                    Convert.ToInt32(row[3]), Convert.ToInt32(row[4]));
            }
            // 双占用互换的 ACK 数量固定为 1：同容器分支不读 movedCount。请求仍须带整堆数量，否则服务端拒绝并不会交换。
            void SwapOccupied((short List, short Slot, long Uid, int Id, int Count) left,
                (short List, short Slot, long Uid, int Id, int Count) right, int requestCount, string name)
            {
                peer.Send(19, Move(46, left.Slot, left.Id, requestCount, 46, right.Slot, right.Id));
                peer.Expect(1, 19, Ack(46, left.Slot, 1, 46, right.Slot));
                peer.Barrier(packet => That(packet.Opcode is not (13 or 14 or 1681),
                    $"{name}双占用互换只回ACK，不发13/14/1681"));
                var movedLeft = Occupied(left.Id);
                var movedRight = Occupied(right.Id);
                That(movedLeft.Slot == right.Slot && movedLeft.Uid == left.Uid && movedLeft.Count == left.Count &&
                    movedRight.Slot == left.Slot && movedRight.Uid == right.Uid && movedRight.Count == right.Count,
                    $"{name}互换后槽位对调，UID与数量不变");
                peer.Send(19, Move(46, right.Slot, left.Id, requestCount, 46, left.Slot, right.Id));
                peer.Expect(1, 19, Ack(46, right.Slot, 1, 46, left.Slot));
                peer.Barrier(packet => That(packet.Opcode is not (13 or 14 or 1681),
                    $"{name}换回原槽只回ACK，不发13/14/1681"));
                var backLeft = Occupied(left.Id);
                var backRight = Occupied(right.Id);
                That(backLeft.Slot == left.Slot && backLeft.Uid == left.Uid && backLeft.Count == left.Count &&
                    backRight.Slot == right.Slot && backRight.Uid == right.Uid && backRight.Count == right.Count,
                    $"{name}换回后UID与数量仍在原槽");
            }
        }
        using (var peer = Open(fixture))
        {
            peer.Select();
            var body = peer.SpecialContainers[4].Body;
            That(body[0] == 46 && U16(body, 1) == 216 && body.Length == 3 + 216 * 123 &&
                Enumerable.Range(0, 216).Count(slot => U32(body, 5 + slot * 123) != uint.MaxValue) == 7,
                "重连后护石页以216条全量恢复背包内七件，穿戴护石不再重复下发");
            That(Rows("list_type=3 AND slot_index=34") == 1 && Rows("list_type=46 AND slot_index=210") == 0 &&
                SocketColors() == colors, "重连保持穿戴、卸除结果与重锻孔色");
            peer.Barrier();
        }
        // 已断开测试连接后，将同一隔离夹具的目标源堆设为一枚，覆盖UID整件搬移与空格归还。
        int singleRune = campRunes.First(id => catalog.Rune(id)!.SocketColor == (byte)colors);
        long singleUid = Uid(singleRune);
        fixture.Sql("UPDATE character_inventory_items SET item_core=json_set(item_core,'$.Value',1) WHERE item_uid=$p0", singleUid);
        using (var peer = Open(fixture))
        {
            peer.Select();
            short sourceSlot = SlotOf(singleRune).Slot;
            peer.Send(1659, Equip(210, (ushort)sourceSlot, singleRune));
            var preOpen = TalismanDelta(peer, "单枚装载回执前", 210);
            That(U32(preOpen[210], 2) == (uint)singleRune && U32(preOpen[210], 6) == 1,
                "单枚装载回执前只投影210单枚实例");
            peer.Expect(1, 1659, Equipped(210, singleRune));
            var loaded = TalismanDelta(peer, "单枚装载回执后", sourceSlot);
            That(U32(loaded[sourceSlot], 2) == uint.MaxValue, "单枚装载后源格用空条目清空，不重发210");
            NoTalismanFrame(peer, "单枚装载只发源格清空");
            long installedCount = Convert.ToInt64(fixture.Query(
                "SELECT json_extract(item_core,'$.Value') FROM character_inventory_items WHERE item_uid=$p0", singleUid)[0][0]);
            That(SlotOf(singleRune).Slot == 210 && Uid(singleRune) == singleUid && installedCount == 1,
                "单枚装载保持原UID且只持有一个符文实例");
            peer.Send(1660, Remove(210));
            var clearPre = TalismanDelta(peer, "单枚卸除回执前", 210);
            That(U32(clearPre[210], 2) == uint.MaxValue, "单枚卸除回执前清空210");
            peer.Expect(1, 1660, Removed(210));
            var returnedBody = peer.Expect(0, 1681).Body;
            That(returnedBody[0] == 46 && U16(returnedBody, 1) == 1 && returnedBody.Length == 3 + 123,
                "单枚卸除回执后只补一个返还槽");
            short returnedSlot = (short)U16(returnedBody, 3);
            That(returnedSlot is >= 70 and < 210 && U32(returnedBody, 5) == (uint)singleRune &&
                U32(returnedBody, 9) == 1, "返还槽携带同一单枚实例");
            NoTalismanFrame(peer, "单枚卸除只发孔位与返还槽");
            That(SlotOf(singleRune).Slot is >= 70 and < 210 && Uid(singleRune) == singleUid && StackCount(singleRune) == 1,
                "卸除至空格后UID与单枚数量不变");
        }
        // 复用已停连的同一夹具：第二护石槽带三枚单实例，验证全部孔位静默返还、失败及重连。
        fixture.Sql("UPDATE character_inventory_slots SET slot_index=35 WHERE item_uid=$p0 AND list_type=3", stoneUid);
        var multiRunes = Enumerable.Range(0, 3).Select(index =>
            campRunes.Single(id => catalog.Rune(id)!.SocketColor == (byte)(colors >> (index * 8)))).ToArray();
        foreach (int runeId in multiRunes)
            fixture.Sql("UPDATE character_inventory_items SET item_core=json_set(item_core,'$.Value',1) WHERE item_uid=$p0", Uid(runeId));
        var parent35 = ItemAt(3, 35);
        var singleInstances = multiRunes.Select(id => ItemAt(46, SlotOf(id).Slot)).ToArray();
        var installedEntries = new byte[3][];
        short[] returnSlots;
        using (var peer = Open(fixture))
        {
            peer.Select();
            for (int index = 0; index < 3; index++)
            {
                ushort socket = (ushort)(213 + index);
                short runeSource = SlotOf(multiRunes[index]).Slot;
                peer.Send(1659, Equip(socket, (ushort)runeSource, multiRunes[index]));
                var installedPreload = TalismanDelta(peer, "三孔装载回执前", (short)socket);
                installedEntries[index] = installedPreload[(short)socket];
                peer.Expect(1, 1659, Equipped(socket, multiRunes[index]));
                var installedClear = TalismanDelta(peer, "三孔装载回执后", runeSource);
                That(U32(installedClear[runeSource], 2) == uint.MaxValue,
                    "三孔装载回执后只清空源格，不重发已装孔");
                NoTalismanFrame(peer, "三孔装载只发实际变化槽");
                That(ItemAt(46, (short)socket) == singleInstances[index], "三枚单实例分别装入213–215，UID及完整核心不变");
            }
            var occupied = fixture.Query("SELECT slot_index FROM character_inventory_slots WHERE character_id=$p0 AND list_type=46 AND slot_index BETWEEN 70 AND 209",
                character).Select(row => Convert.ToInt16(row[0])).ToHashSet();
            returnSlots = Enumerable.Range(70, 140).Select(slot => (short)slot).Where(slot => !occupied.Contains(slot)).Take(3).ToArray();
            That(returnSlots.Length == 3, "三枚符文返还空格由请求前独立库存确定");
            short replacementSlot = SlotOf(legacyStone).Slot;
            string beforeRejected = Snapshot();
            peer.Send(19, Move(46, replacementSlot, legacyStone, 1, 3, 35, stone));
            peer.Expect(1, 19, Rejected(46, 3));
            peer.Barrier(packet => That(packet.Opcode is not (13 or 14 or 1681), "带孔护石替换仍拒绝，不发成功资产差量"));
            That(Snapshot() == beforeRejected, "带孔替换拒绝保留三枚符文、父护石、revision及审计");
            fixture.Sql("CREATE TRIGGER fail_talisman_move BEFORE INSERT ON inventory_audit_log BEGIN SELECT RAISE(ABORT,'talisman move failure'); END");
            try
            {
                peer.Send(19, Move(3, 35, stone, 1, 46, 69, 0));
                peer.Closed();
                That(Snapshot() == beforeRejected, "卸下护石SQL失败无成功ACK或静默差量，三枚返还与父移动整笔回滚");
            }
            finally { fixture.Sql("DROP TRIGGER fail_talisman_move"); }
        }
        using (var peer = Open(fixture))
        {
            peer.Select();
            That(ItemAt(3, 35) == parent35 && Enumerable.Range(0, 3).All(index => ItemAt(46, (short)(213 + index)) == singleInstances[index]),
                "故障后重连恢复原父槽和全部已装实例，没有部分返还");
            // 空源反向请求仍是真实卸下；ACK保持请求顺序，容器46只差量发三枚返还符文与三个已装孔。
            peer.Send(19, Move(46, 69, 0, 1, 3, 35, stone));
            peer.Expect(1, 19, Ack(46, 69, 1, 3, 35));
            var returned = TalismanDelta(peer, "反向卸下带孔护石后",
                [.. returnSlots, 213, 214, 215]);
            That(U32(returned[213], 2) == uint.MaxValue && U32(returned[214], 2) == uint.MaxValue &&
                U32(returned[215], 2) == uint.MaxValue, "三个已装孔以空条目清空");
            peer.Expect(0, 2); peer.Expect(0, 2);
            NoTalismanFrame(peer, "反向卸下不补容器46护石槽或整表");
            That(ItemAt(46, 69) == parent35 && Rows("list_type=3 AND slot_index=35") == 0 &&
                Rows("list_type=46 AND slot_index BETWEEN 213 AND 215") == 0,
                "第二父槽卸下后父实例落到护石页末格，三孔全部清空");
            for (int index = 0; index < 3; index++)
                That(ItemAt(46, returnSlots[index]) == singleInstances[index] &&
                    returned[returnSlots[index]].AsSpan(2).SequenceEqual(installedEntries[index].AsSpan(2)),
                    "三枚符文空格返还各自保留UID与完整123B核心，不丢失已装孔的未知字段");

            // 空孔穿脱与替换仍成功；只退回既有护石，不把本次修复扩大成获取或专用装卸。
            peer.Send(19, Move(46, 69, stone, 1, 3, 35, 0));
            peer.Expect(1, 19, Ack(46, 69, 1, 3, 35));
            peer.Expect(0, 2); peer.Expect(0, 2); NoTalismanFrame(peer, "空孔穿戴不发容器46护石槽");
            short replacementSlot = SlotOf(legacyStone).Slot;
            var replacement = ItemAt(46, replacementSlot);
            peer.Send(19, Move(46, replacementSlot, legacyStone, 1, 3, 35, stone));
            peer.Expect(1, 19, Ack(46, replacementSlot, 1, 3, 35));
            peer.Expect(0, 2); peer.Expect(0, 2);
            NoTalismanFrame(peer, "空孔替换只走ACK19交换，不发容器46护石槽");
            That(ItemAt(46, replacementSlot) == parent35 && ItemAt(3, 35).Uid == replacement.Uid &&
                ItemAt(3, 35).Core == (replacement.Core with { SealFlag = ItemAt(3, 35).Core.SealFlag }),
                "替换双方UID及完整核心保留，穿戴只沿既有封装规则改变封装位");
            var emptyParent = ItemAt(3, 35);
            peer.Send(19, Move(3, 35, legacyStone, 1, 46, 69, 0));
            peer.Expect(1, 19, Ack(3, 35, 1, 46, 69));
            peer.Expect(0, 2); peer.Expect(0, 2);
            NoTalismanFrame(peer, "零符文护石卸下不发容器46护石槽");
            That(ItemAt(46, 69) == emptyParent, "零符文护石卸下保留UID与完整核心");
        }
        using (var peer = Open(fixture))
        {
            peer.Select();
            That(SlotOf(stone).List == 46 && SlotOf(legacyStone) == ((short)46, (short)69) &&
                Uid(stone) == stoneUid && Uid(legacyStone) == legacyStoneUid &&
                Enumerable.Range(0, 3).All(index => ItemAt(46, returnSlots[index]) == singleInstances[index]) &&
                Rows("list_type=46 AND slot_index BETWEEN 210 AND 215") == 0,
                "重连保持两枚护石与三枚返还符文的最终位置、UID和完整核心，无已装孔残留");
            peer.Barrier();
        }
        That(fixture.Query("PRAGMA integrity_check") is [["ok"]] && fixture.Query("PRAGMA foreign_key_check").Length == 0,
            "护石 TCP 夹具无外键或完整性异常");

        // 合成预载：三个互不相同的同品级符文格，前两格各一枚（引用一次即扣空），第三格三枚（引用一次留两枚）。
        // 客户端 0x067A 回执只清空合成窗格并重画、不写物品容器，所以回执前的差量必须把三个材料格与产物槽
        // 一起送到，否则材料会先画回背包再消失；扣空的格必须是清空条目，没扣完的格必须带提交后的剩余数量。
        var compoundCosts = catalog.TalismanCompoundCosts();
        var compoundMaterials = PvfScript.List(resources.Archive.ReadText("stackable/stackable.lst"))
            .Where(row => row.Value.StartsWith("rune/", StringComparison.OrdinalIgnoreCase))
            .Select(row => catalog.Rune(row.Key))
            .Where(definition => definition is not null && definition.AllowsUse(95, 0, 1) &&
                compoundCosts.TryGet(0, 0, definition.Grade, out _, out _, out _, out _))
            .GroupBy(definition => definition!.Grade)
            .Select(group => group.Select(definition => definition!.Item.Id).Distinct().Take(3).ToArray())
            .FirstOrDefault(ids => ids.Length == 3);
        That(compoundMaterials is not null, "匹配资源提供三种同品级可按普通规则合成的符文");
        var materials = compoundMaterials!;
        That(compoundCosts.TryGet(0, 0, catalog.Rune(materials[0])!.Grade,
                out int compoundCount, out int compoundGold, out _, out _) && compoundCount == 3,
            "匹配资源普通合成按三件结算材料与金币");
        await using (var compoundFixture = new TcpTestFixture(source, Path.Combine(root, "talisman-compound"), resources: resources))
        {
            var compoundRepo = new CharacterRepository(compoundFixture.Database);
            var compoundOwners = new AccountOwners();
            using var owner = compoundOwners.Acquire(compoundFixture.Options.DevelopmentAccount, () => { });
            var compoundService = new InventoryService(resources.ItemResources.Items, resources.ItemResources.GoldLimits,
                resources.ItemResources.EpicPieces);
            var role = compoundRepo.Create(owner, new("Compound", resources.Towns.Room, resources.Towns.InitialReturn)
                { Job = 0, Level = 95, GrowType = 1, AcceptedStoryLevel = 1, Skills = resources.Characters.Get(0).Skills });
            role = InventoryService.Commit(compoundRepo, owner, role,
                compoundService.Grant(role,
                    [.. materials.Select((id, index) => new InventoryReward(id, index == 2 ? compoundCount : 1))]));
            role = InventoryService.Commit(compoundRepo, owner, role,
                new CurrencyService(resources.ItemResources.GoldLimits).Grant(role, CurrencyKind.Gold, compoundGold));
            var compoundCharacter = role.Id;
            // 当前转职合成不升档；预备每个合法候选的普通堆，保证产物并入未参与扣料的已有堆。
            var mergePool = Enumerable.Range(0, 7)
                .Select(grade => (Grade: (byte)grade, Ids: catalog.RuneCandidates((byte)grade)
                    .Where(id => catalog.Rune(id)!.AllowsUse(95, 0, 1)).ToArray()))
                .First(row => row.Ids.Length is > 0 and < 140 &&
                    compoundCosts.TryGet(0, 1, row.Grade, out int count, out _, out _, out _) && count == 3);
            That(compoundCosts.TryGet(0, 1, mergePool.Grade, out _, out int mergeGold, out _, out _),
                "当前转职符文合成费用来自实际资源");
            var mergeRole = compoundRepo.Create(owner, new("RuneMerge", resources.Towns.Room, resources.Towns.InitialReturn)
                { Job = 0, Level = 95, GrowType = 1, AcceptedStoryLevel = 1, Skills = resources.Characters.Get(0).Skills });
            mergeRole = InventoryService.Commit(compoundRepo, owner, mergeRole,
                compoundService.Grant(mergeRole, mergePool.Ids.Select(id => new InventoryReward(id, 2)).ToArray()));
            var markedMaterial = new InventoryItem(0, default,
                InventoryRewardGrantService.Create(catalog.Get(mergePool.Ids[0]), 5) with { Extension119 = 0x5A });
            mergeRole = InventoryService.Commit(compoundRepo, owner, mergeRole,
                InventoryRewardGrantService.TryGrantItems(mergeRole, [markedMaterial], catalog,
                    resources.ItemResources.GoldLimits, resources.ItemResources.EpicPieces));
            mergeRole = InventoryService.Commit(compoundRepo, owner, mergeRole,
                new CurrencyService(resources.ItemResources.GoldLimits).Grant(mergeRole, CurrencyKind.Gold, checked(mergeGold * 2)));
            var mergeMaterial = mergeRole.Inventory.Items.Single(item => item.Core.Extension119 == 0x5A);
            var compoundStone = catalog.TalismanCandidates((byte)catalog.Get(stone).Rarity)
                .First(id => catalog.Talisman(id)!.AllowsUse(95, 0, 1));
            That(compoundCosts.TryGet(1, 1, catalog.Get(compoundStone).Rarity,
                    out int stoneCount, out int stoneGold, out _, out _) && stoneCount == 3,
                "当前转职护石合成按三枚独立实例结算");
            var stoneRole = compoundRepo.Create(owner, new("StoneMix", resources.Towns.Room, resources.Towns.InitialReturn)
                { Job = 0, Level = 95, GrowType = 1, AcceptedStoryLevel = 1, Skills = resources.Characters.Get(0).Skills });
            stoneRole = InventoryService.Commit(compoundRepo, owner, stoneRole,
                compoundService.Grant(stoneRole, Enumerable.Range(0, stoneCount).Select(_ => new InventoryReward(compoundStone, 1)).ToArray()));
            stoneRole = InventoryService.Commit(compoundRepo, owner, stoneRole,
                new CurrencyService(resources.ItemResources.GoldLimits).Grant(stoneRole, CurrencyKind.Gold, stoneGold));
            var stoneSources = stoneRole.Inventory.Items.Where(item => item.Position.List == InventoryListType.Talisman)
                .OrderBy(item => item.Position.Index).ToArray();
            await compoundFixture.StartAsync();
            using (var peer = Open(compoundFixture))
            {
                peer.Select();
                var page = peer.SpecialContainers[4].Body;
                var materialSlots = Enumerable.Range(0, 216).Where(slot => U32(page, 5 + slot * 123) != uint.MaxValue)
                    .Select(slot => (short)slot).ToArray();
                That(page[0] == 46 && U16(page, 1) == 216 && materialSlots.Length == 3,
                    "合成夹具的三枚符文登录后以216条全量落在护石页");
                That(materialSlots.All(slot => slot is >= 70 and < 210 &&
                        materials.Contains((int)U32(page, 5 + slot * 123))),
                    "三枚符文材料落在符文页");
                peer.Send(1658, Compound(0, 0, 0, materialSlots));
                var compoundPreload = FullTalisman(peer, "合成回执前");
                var compoundAck = peer.Expect(1, 1658);
                That(compoundAck.Body is [1, _, _, _, _, _, _, _], "合成成功回执带成功标志");
                short productSlot = (short)U16(compoundAck.Body, 1);
                uint product = U32(compoundAck.Body, 3);
                That(Enumerable.Range(0, 216).Where(slot => U32(compoundPreload, 5 + slot * 123) != uint.MaxValue)
                        .All(slot => materialSlots.Contains((short)slot) || slot == productSlot),
                    "合成整包只含三枚材料与产物，材料格不会画回背包");
                // 扣空的两格必须是清空条目；第三格留两枚。产物并入材料格时按回执槽位与合并后数量断言。
                That(materialSlots.Take(2).All(slot => slot == productSlot
                        ? U32(Row(compoundPreload, slot), 2) == product && U32(Row(compoundPreload, slot), 6) == 1
                        : U32(Row(compoundPreload, slot), 2) == uint.MaxValue) &&
                    (materialSlots[2] == productSlot
                        ? U32(Row(compoundPreload, materialSlots[2]), 2) == product &&
                            U32(Row(compoundPreload, materialSlots[2]), 6) == compoundCount
                        : U32(Row(compoundPreload, materialSlots[2]), 2) == (uint)materials[2] &&
                            U32(Row(compoundPreload, materialSlots[2]), 6) == compoundCount - 1),
                    "预载材料格按提交后状态下发：扣空为清空条目、未扣完保留剩余数量，产物槽携带回执同一实例");
                CompoundTail(peer, compoundPreload, compoundGold, 0);
                // 前两格扣空后不再有行；第三格留两枚，产物并入时合并为三枚，否则另占一行。
                That(compoundFixture.Query("PRAGMA integrity_check") is [["ok"]] &&
                    Convert.ToInt64(compoundFixture.Query(
                        "SELECT COUNT(*) FROM character_inventory_slots WHERE character_id=$p0 AND list_type=46 AND slot_index<210",
                        compoundCharacter)[0][0]) == (materialSlots[2] == productSlot ? 1 : 2) &&
                    Convert.ToInt64(compoundFixture.Query(
                        "SELECT json_extract(i.item_core,'$.Value') FROM character_inventory_slots s " +
                        "JOIN character_inventory_items i ON i.item_uid=s.item_uid " +
                        "WHERE s.character_id=$p0 AND s.list_type=46 AND s.slot_index=$p1",
                        compoundCharacter, materialSlots[2])[0][0]) ==
                        (materialSlots[2] == productSlot ? compoundCount : compoundCount - 1),
                    "合成夹具只留下产物与第三格的两枚余量，前两枚材料格释放");
            }

            var mergeSource = new[] { mergeMaterial.Position.Index, mergeMaterial.Position.Index, mergeMaterial.Position.Index };
            string beforeFailure;
            using (var peer = Open(compoundFixture))
            {
                peer.Select(mergeRole.Slot);
                beforeFailure = CompoundSnapshot();
                peer.Send(1658, Compound(0, 2, 0, mergeSource));
                peer.Expect(1, 1658, Failure(InventoryTalismanService.Rejection));
                var restore = FullTalisman(peer, "合成业务拒绝后恢复");
                That(U32(Row(restore, mergeMaterial.Position.Index), 6) == 5,
                    "合成业务拒绝在失败ACK后用216条全量恢复真实材料数量");
                peer.Barrier();
                That(CompoundSnapshot() == beforeFailure, "拒绝不改变库存、金币、revision或审计");
                compoundFixture.Sql("CREATE TRIGGER fail_compound_notice BEFORE INSERT ON inventory_audit_log BEGIN SELECT RAISE(ABORT,'compound failure'); END");
                try
                {
                    peer.Send(1658, Compound(0, 1, 0, mergeSource));
                    peer.Closed();
                    That(CompoundSnapshot() == beforeFailure, "合成SQL失败无预载或成功ACK，扣料、扣费与产物整笔回滚");
                }
                finally { compoundFixture.Sql("DROP TRIGGER fail_compound_notice"); }
            }
            byte[] merged;
            using (var peer = Open(compoundFixture))
            {
                peer.Select(mergeRole.Slot);
                That(CompoundItem(mergeRole.Id, mergeMaterial.Position.Index) == (mergeMaterial.Uid, mergeMaterial.Core),
                    "失败重连保留原材料完整核心与UID");
                var before = CompoundCounters(mergeRole.Id);
                peer.Send(1658, Compound(0, 1, 0, mergeSource));
                var preload = FullTalisman(peer, "符文合成回执前");
                var ack = peer.Expect(1, 1658).Body;
                That(ack is [1, _, _, _, _, _, _, 0], "当前转职符文成功回执不升档");
                short target = (short)U16(ack, 1);
                int id = (int)U32(ack, 3);
                var oldStack = mergeRole.Inventory.Items.Single(item => item.Position.Index == target &&
                    item.Position.List == InventoryListType.Talisman);
                That(target != mergeMaterial.Position.Index && oldStack.Core.ItemId == id && oldStack.Core.Count == 2 &&
                    CompoundItem(mergeRole.Id, target) == (oldStack.Uid, oldStack.Core with { Value = 3 }) &&
                    CompoundItem(mergeRole.Id, mergeMaterial.Position.Index) == (mergeMaterial.Uid, mergeMaterial.Core with { Value = 2 }),
                    "产物必并入未扣料的同模板堆加一，目标UID及其余完整核心、材料UID与余量守恒");
                That(Row(preload, target).AsSpan(2, 8).SequenceEqual(Build(writer =>
                    { writer.Write(id); writer.Write(3); })) &&
                    U32(Row(preload, mergeMaterial.Position.Index), 6) == 2 &&
                    Row(preload, mergeMaterial.Position.Index)[119] == 0x5A,
                    "整包预载携带真实加一后的目标与材料余量及扩展字段，不先静默吞掉增加");
                merged = CompoundTail(peer, preload, mergeGold, mergeGold);
                var after = CompoundCounters(mergeRole.Id);
                That(after.Gold == mergeGold && after.Revision == before.Revision + 1 &&
                    after.Items == before.Items + 2 && after.Currency == before.Currency + (mergeGold > 0 ? 1 : 0),
                    "合成成功只提交一版角色、两格库存审计及实际金币扣费审计");
            }
            byte[] stoneProduct;
            using (var peer = Open(compoundFixture))
            {
                peer.Select(mergeRole.Slot);
                That(Enumerable.Range(0, 216).Where(slot => U32(merged, 5 + slot * 123) != uint.MaxValue).All(slot =>
                    DeltaRow(peer.SpecialContainers[4].Body, (short)slot).AsSpan()
                        .SequenceEqual(Row(merged, (short)slot))),
                    "成功重连回放完整符文核心及余量，与提交后的216条整包逐字一致");
            }
            using (var peer = Open(compoundFixture))
            {
                peer.Select(stoneRole.Slot);
                peer.Send(1658, Compound(1, 1, 0, stoneSources.Select(item => item.Position.Index).ToArray()));
                var preload = FullTalisman(peer, "护石合成回执前");
                var ack = peer.Expect(1, 1658).Body;
                That(ack is [1, _, _, _, _, _, _, 0],
                    "非堆叠护石的216条材料与产物整包后才回成功ACK");
                short target = (short)U16(ack, 1);
                var productItem = CompoundItem(stoneRole.Id, target);
                That(productItem.Core.Kind == ItemKind.Talisman && productItem.Core.ItemId == (int)U32(ack, 3) &&
                    stoneSources.All(item => item.Uid != productItem.Uid) &&
                    stoneSources.All(item => item.Position.Index == target || U32(Row(preload, item.Position.Index), 2) == uint.MaxValue) &&
                    U32(Row(preload, target), 6) == productItem.Core.Value &&
                    U32(Row(preload, target), 114) == productItem.Core.Extension114.Value &&
                    Row(preload, target)[118] == productItem.Core.Extension114.Flag,
                    "护石使用真实新实例与完整品级种子，扣空源格清空；不把Value误作数量或由UID推断聊天次数");
                CompoundTail(peer, preload, stoneGold, 0);
                stoneProduct = Row(preload, target);
            }
            using (var peer = Open(compoundFixture))
            {
                peer.Select(stoneRole.Slot);
                That(U16(peer.SpecialContainers[4].Body, 1) == 216 &&
                    DeltaRow(peer.SpecialContainers[4].Body, (short)U16(stoneProduct, 0)).AsSpan().SequenceEqual(stoneProduct),
                    "护石产物重连后完整核心逐字回放，三枚旧实例已被消费");
            }

            (long Uid, ItemCore Core) CompoundItem(ushort id, short slot)
            {
                var row = compoundFixture.Query("SELECT i.item_uid,i.item_core FROM character_inventory_items i " +
                    "JOIN character_inventory_slots s USING(item_uid) WHERE s.character_id=$p0 AND s.list_type=46 AND s.slot_index=$p1", id, slot).Single();
                return (Convert.ToInt64(row[0]), JsonSerializer.Deserialize<ItemCore>((string)row[1])!);
            }
            string CompoundSnapshot() => JsonSerializer.Serialize(compoundFixture.Query("SELECT * FROM character_inventory_items ORDER BY item_uid")) +
                JsonSerializer.Serialize(compoundFixture.Query("SELECT * FROM character_inventory_slots ORDER BY item_uid")) +
                JsonSerializer.Serialize(compoundFixture.Query("SELECT id,gold,revision FROM characters ORDER BY id")) +
                JsonSerializer.Serialize(compoundFixture.Query("SELECT * FROM inventory_audit_log ORDER BY rowid")) +
                JsonSerializer.Serialize(compoundFixture.Query("SELECT * FROM currency_audit_log ORDER BY rowid"));
            (long Gold, long Revision, long Items, long Currency) CompoundCounters(ushort id)
            {
                var row = compoundFixture.Query("SELECT gold,revision," +
                    "(SELECT count(*) FROM inventory_audit_log WHERE character_id=$p0)," +
                    "(SELECT count(*) FROM currency_audit_log WHERE character_id=$p0) FROM characters WHERE id=$p0", id).Single();
                return (Convert.ToInt64(row[0]), Convert.ToInt64(row[1]), Convert.ToInt64(row[2]), Convert.ToInt64(row[3]));
            }
        }

        long Uid(int itemId) => Convert.ToInt64(fixture.Query(
            "SELECT s.item_uid FROM character_inventory_slots s JOIN character_inventory_items i ON i.item_uid=s.item_uid " +
            "WHERE s.character_id=$p0 AND json_extract(i.item_core,'$.ItemId')=$p1", character, itemId)[0][0]);
        (long Uid, ItemCore Core) ItemAt(short list, short slot)
        {
            var row = fixture.Query("SELECT i.item_uid,i.item_core FROM character_inventory_items i " +
                "JOIN character_inventory_slots s USING(item_uid) WHERE s.character_id=$p0 AND s.list_type=$p1 AND s.slot_index=$p2",
                character, list, slot).Single();
            return (Convert.ToInt64(row[0]), JsonSerializer.Deserialize<ItemCore>((string)row[1])!);
        }
        string Snapshot() => JsonSerializer.Serialize(fixture.Query("SELECT * FROM character_inventory_items ORDER BY item_uid")) +
            JsonSerializer.Serialize(fixture.Query("SELECT * FROM character_inventory_slots ORDER BY item_uid")) +
            JsonSerializer.Serialize(fixture.Query("SELECT count(*) FROM inventory_audit_log")) +
            JsonSerializer.Serialize(fixture.Query("SELECT revision FROM characters"));
        (short List, short Slot) SlotOf(int itemId)
        {
            var row = fixture.Query(
                "SELECT s.list_type,s.slot_index FROM character_inventory_slots s JOIN character_inventory_items i ON i.item_uid=s.item_uid " +
                "WHERE s.character_id=$p0 AND json_extract(i.item_core,'$.ItemId')=$p1 ORDER BY s.list_type,s.slot_index LIMIT 1",
                character, itemId)[0];
            return (Convert.ToInt16(row[0]), Convert.ToInt16(row[1]));
        }
        long Rows(string where) => Convert.ToInt64(fixture.Query(
            $"SELECT COUNT(*) FROM character_inventory_slots WHERE character_id=$p0 AND {where}", character)[0][0]);
        long StackCount(int itemId) => Convert.ToInt64(fixture.Query(
            "SELECT json_extract(i.item_core,'$.Value') FROM character_inventory_slots s JOIN character_inventory_items i ON i.item_uid=s.item_uid " +
            "WHERE s.character_id=$p0 AND s.list_type=46 AND json_extract(i.item_core,'$.ItemId')=$p1 AND s.slot_index<210",
            character, itemId)[0][0]);
        string Kinds() => string.Join(",", fixture.Query(
            "SELECT json_extract(i.item_core,'$.Kind') FROM character_inventory_slots s JOIN character_inventory_items i ON i.item_uid=s.item_uid " +
            "WHERE s.character_id=$p0 AND s.list_type=46 ORDER BY json_extract(i.item_core,'$.Kind')", character)
            .Select(row => Convert.ToInt64(row[0])).Order());
        long MaterialCount() => Convert.ToInt64(fixture.Query(
            "SELECT json_extract(item_core,'$.Value') FROM character_inventory_items WHERE item_uid=$p0", materialUid)[0][0]);
        long SocketColors() => Convert.ToInt64(fixture.Query(
            "SELECT json_extract(item_core,'$.Extension114.Value') FROM character_inventory_items WHERE item_uid=$p0", stoneUid)[0][0]);
    }

    static byte[] DeltaRow(byte[] body, short slot)
    {
        int index = Enumerable.Range(0, U16(body, 1)).Single(index => U16(body, 3 + index * 123) == slot);
        return body.AsSpan(3 + index * 123, 123).ToArray();
    }

    // 容器46整包0x000D只允许216条（登录/整理/开箱/拒绝/合成/重锻）：list:u8 + count:u16(=216) + 216条123B。
    // 符文装载/卸除与CMD19护石穿脱改断言 TalismanDelta 的0x0691实际变化槽。
    static byte[] FullTalisman(TcpPeer peer, string message = "")
    {
        var body = peer.Expect(0, 13).Body;
        That(body[0] == 46 && U16(body, 1) == 216 && body.Length == 3 + 216 * 123,
            "容器46必须是0x000D全量216条 " + message);
        That(Enumerable.Range(0, 216).All(slot => U16(body, 3 + slot * 123) == slot),
            "容器46全量槽位0–215连续 " + message);
        return body;
    }
    // 0x0691(1681) 容器46差量：list:u8 + count:u16 + 仅实际变化槽的123B条目（升序）。
    // 0x0691经023C08D0临时清0620A11E：不产生获得文字，effect=1仍写+0x3E4（图标闪）。
    static Dictionary<short, byte[]> TalismanDelta(TcpPeer peer, string message, params short[] slots)
    {
        var body = peer.Expect(0, 1681).Body;
        That(body[0] == 46 && U16(body, 1) == (ushort)slots.Length && body.Length == 3 + slots.Length * 123,
            "容器46差量必须用0x0691(1681)且只含实际变化槽 " + message);
        var rows = new Dictionary<short, byte[]>();
        for (int index = 0; index < slots.Length; index++)
        {
            That(U16(body, 3 + index * 123) == (ushort)slots[index],
                "容器46差量槽位升序且无遗漏 " + message);
            rows[slots[index]] = body.AsSpan(3 + index * 123, 123).ToArray();
        }
        return rows;
    }
    // 装备/时装等整列0x000D不在本用例断言范围；容器46只断言全量或差量。
    static byte[] Row(byte[] body, short slot) => body.AsSpan(3 + slot * 123, 123).ToArray();
    static void Empty(byte[] body, short slot) => That(U32(body, 5 + slot * 123) == uint.MaxValue,
        $"容器46槽{slot}空条目itemId=-1");
    static void NoTalismanFrame(TcpPeer peer, string message) =>
        peer.Barrier(packet => That(!(packet.Kind == 0 && packet.Opcode is 13 or 14 or 1681 &&
            packet.Body.Length > 3 && packet.Body[0] == 46), "容器46不应出现该帧：" + message));

    static byte[] CompoundTail(TcpPeer peer, byte[] preload, int cost, int remainingGold)
    {
        if (cost > 0)
        {
            var gold = peer.Expect(0, 14).Body;
            That(gold[0] == 0 && U16(gold, 1) == 1 && U32(gold, 9) == remainingGold,
                "合成ACK后金币仍用Main普通14发送真实余额");
        }
        // 合成只改容器46；ACK后权威同步必须是216条全量，且与回执前预载来自同一已提交状态。
        var final = FullTalisman(peer, "合成ACK后");
        That(final.AsSpan().SequenceEqual(preload), "ACK后216条权威整包与回执前预载逐字一致");
        peer.Barrier();
        return final;
    }

    static (int Stone, int LegacyStone, int[] CampRunes, int LegacyRune) Pick(ItemCatalog catalog, PvfArchive pvf, TalismanRefineCost costs)
    {
        const byte level = 95, job = 0, grow = 1;
        var stones = PvfScript.List(pvf.ReadText("equipment/equipment.lst"))
            .Where(row => row.Value.StartsWith("character/common/talisman/", StringComparison.OrdinalIgnoreCase))
            .Select(row => catalog.Talisman(row.Key))
            .Where(definition => definition is { IsPlaceholder: false } && definition.AllowsUse(level, job, grow) &&
                costs.CountsByRarity.ContainsKey(catalog.Get(definition.Item.Id).Rarity))
            .Select(definition => definition!.Item.Id).Distinct().ToArray();
        That(stones.Length >= 2, "匹配资源提供至少两枚可重锻的可用护石");
        var runes = PvfScript.List(pvf.ReadText("stackable/stackable.lst"))
            .Where(row => row.Value.StartsWith("rune/", StringComparison.OrdinalIgnoreCase))
            .Select(row => catalog.Rune(row.Key))
            .Where(definition => definition is not null && definition.AllowsUse(level, job, grow))
            .Select(definition => definition!.Item.Id).Distinct().ToArray();
        // 重锻后孔色随机，只有背包里备齐五色符文才能稳定挑出与目标孔同色的一枚。
        var campRunes = runes.Where(id => catalog.Rune(id)!.SkillIndex != catalog.Talisman(stones[0])!.SkillIndex)
            .GroupBy(id => catalog.Rune(id)!.Camp).Select(group => group.First()).ToArray();
        That(campRunes.Length == 5, "匹配资源提供五种阵营各一枚与护石不同技能的可用符文");
        return (stones[0], stones[1], campRunes, runes.First(id => !campRunes.Contains(id)));
    }

    static byte[] Equip(ushort target, ushort source, int itemId) => Build(writer =>
    {
        writer.Write(target);
        writer.Write(source);
        writer.Write(itemId);
    });
    static byte[] Remove(ushort target) => Build(writer => writer.Write(target));
    // 13B 表单前缀、族、模式、u32 件数、u32 规则、五个 i16 源引用（空位为 0xFFFF）。
    static byte[] Compound(byte family, byte mode, int rule, short[] slots) => Build(writer =>
    {
        writer.Write(new byte[13]);
        writer.Write(family);
        writer.Write(mode);
        writer.Write((uint)slots.Length);
        writer.Write(rule);
        for (int index = 0; index < 5; index++) writer.Write(index < slots.Length ? slots[index] : (short)-1);
    });
    static byte[] Refine(short materialSlot, short stoneSlot) => Build(writer =>
    {
        writer.Write(new byte[13]);
        writer.Write((int)materialSlot);
        writer.Write((int)stoneSlot);
    });
    static byte[] Equipped(ushort target, int itemId) => Build(writer =>
    {
        writer.Write((byte)1);
        writer.Write(target);
        writer.Write(itemId);
    });
    static byte[] Removed(ushort target) => Build(writer =>
    {
        writer.Write((byte)1);
        writer.Write(target);
    });
    static byte[] Refined(int itemId, uint target) => Build(writer =>
    {
        writer.Write((byte)1);
        writer.Write(itemId);
        writer.Write(target);
        writer.Write(0u);
    });
    static byte[] Failure(ushort error) => Build(writer =>
    {
        writer.Write((byte)0);
        writer.Write(error);
    });
    // ACK19 拒绝：成功标志0、错误码、源容器、目标容器。
    static byte[] Rejected(byte sourceList, byte destinationList) => Build(writer =>
    {
        writer.Write((byte)0);
        writer.Write((ushort)23);
        writer.Write(sourceList);
        writer.Write(destinationList);
    });
    static byte[] Move(byte fromList, short fromSlot, int fromId, int count, byte toList, short toSlot, int toId) => Build(writer =>
    {
        writer.Write(fromList); writer.Write(fromSlot); writer.Write(fromId); writer.Write(count);
        writer.Write(toList); writer.Write(toSlot); writer.Write(toId); writer.Write(0); writer.Write(-1); writer.Write((ushort)0);
    });
    static byte[] Ack(byte fromList, short fromSlot, int count, byte toList, short toSlot) => Build(writer =>
    {
        writer.Write((byte)1); writer.Write(fromList); writer.Write(fromSlot); writer.Write(count); writer.Write(toList); writer.Write(toSlot);
    });
}
