using System.Buffers.Binary;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.CollectBox;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class CollectBoxTests
{
    const string CatalogText = """
        [collect box info]
        [index] 2
        [base expiration date] `2029-01-01`
        [max expiration date] `2030-12-31 23:59:59`
        [extend item] 5001 30 5002 60
        [item position info]
        2 2
        101 -5
        0 0
        -1 -1
        104 1
        [/collect box info]
        [collect box info]
        [index] 3
        [item position info]
        1 1
        201 7
        [/collect box info]
        """;



    public static void RunCore()
    {
        int before = Count;
        var catalog = new CollectBoxCatalog(CatalogText);
        var first = catalog.Get(2);
        That(catalog.Entries.Length == 2 && first is { Rows: 2, SlotsPerRow: 2 } &&
            first.Slots.Select(slot => slot.ItemId).SequenceEqual([101, 0, -1, 104]) &&
            first.Slots[0].Metadata == -5 && first.Extensions.SequenceEqual(
                [new CollectBoxExtensionDefinition(5001, 30), new CollectBoxExtensionDefinition(5002, 60)]),
            "收集箱目录保留物理占位、附属值与续期数量");
        long baseline = new DateTimeOffset(2029, 1, 1, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeSeconds();
        That(first.BaseExpiration == baseline && first.TrySlot(104, out var configured) && configured.PhysicalSlot == 3 &&
            !first.TrySlot(0, out _), "收集箱日期按UTC+8解析且只索引正模板");
        Reject<InvalidDataException>(() => new CollectBoxCatalog(CatalogText.Replace("104 1", "101 1")),
            "同箱重复模板拒绝");
        Reject<InvalidDataException>(() => new CollectBoxCatalog(CatalogText.Replace("2 2", "200 2")),
            "客户端u8数量以上槽位拒绝");

        var state = CollectBoxState.Empty.Select(2).Add(2, 3, 104).Extend(2, baseline + 100);
        That(state.SelectedBox == 2 && state.Contains(2, 104) && state.Expiration(2) == baseline + 100,
            "选择、模板槽与期限使用同一不可变角色状态");
        state = state.Remove(2, 3, 104);
        That(!state.Contains(2, 104), "取出只删除精确物理槽");

        Bytes(CollectBoxPackets.Select(2, Accept()), [2, 2], "SELECT成功ACK使用客户端双box字段");
        Bytes(CollectBoxPackets.Mutation(CollectBoxResult.Reject(0x17)), [0, 0x17, 0], "变更失败ACK为零和u16错误");
        Bytes(CollectBoxPackets.Extension(new(2, 7, 5001), Accept()), [1, 2, 0x89, 0x13, 0, 0],
            "续期成功ACK回显box与item");
        var active = CollectBoxPackets.State(first, CollectBoxState.Empty.Select(2).Add(2, 3, 104), 2, baseline - 10);
        That(active.Length == 12 && active[0] == 2 && active[1] == 1 &&
            BinaryPrimitives.ReadUInt32LittleEndian(active.AsSpan(2)) == 0 && active[6] == 1 && active[7] == 1 &&
            BinaryPrimitives.ReadInt32LittleEndian(active.AsSpan(8)) == 104,
            "历史截止日期的收集箱按永久状态编码并保留真实珠列表");
        var expired = CollectBoxPackets.State(first, CollectBoxState.Empty, 3, first.MaximumExpiration!.Value + 1);
        That(expired[1] == 0 && BinaryPrimitives.ReadUInt32LittleEndian(expired.AsSpan(2)) == 0 && expired[6] == 1,
            "跨过PVF历史截止日仍发送永久位，不再把收集箱编码成过期");
        var permanent = CollectBoxPackets.State(catalog.Get(3), CollectBoxState.Empty, 3, baseline);
        That(permanent[1] == 1 && BinaryPrimitives.ReadUInt32LittleEndian(permanent.AsSpan(2)) == 0 &&
            permanent[6] == 1, "无期限箱使用永久标志");

        var noDateCatalog = new CollectBoxCatalog(CatalogText.Replace("[base expiration date] `2029-01-01`", "")
            .Replace("[max expiration date] `2030-12-31 23:59:59`", ""));
        var noDates = noDateCatalog.Get(2);
        var oldPermanent = CollectBoxPackets.State(noDates, state, 2, baseline + 1000);
        That(noDates.Extensions.Length == 2 && noDates.ResolveExpiration(baseline) is null &&
            oldPermanent[6] == 1 && BinaryPrimitives.ReadUInt32LittleEndian(oldPermanent.AsSpan(2)) == 0,
            "删除两日期后即使保留续期物品及历史期限也按永久发送");
        var permanentCharacter = new Character(1, 0, "Permanent", 1, new(1, 1, 0, 0, 0), null) with { CollectBox = state };
        var rejectedExtension = new CollectBoxService(noDateCatalog, null!, null!).Extend(permanentCharacter,
            new(2, 0, 5001), DateTimeOffset.FromUnixTimeSeconds(baseline));
        That(!rejectedExtension.Accepted && rejectedExtension.Error == CollectBoxService.ErrorMissing && rejectedExtension.Plan is null,
            "永久箱拒绝续期且不产生扣券计划");

        That(CollectBoxRequests.Select([2]) == 2 &&
            CollectBoxRequests.Add([2, 0, 7, 0, 104, 0, 0, 0]) == new CollectBoxAddRequest(2, 7, 104) &&
            CollectBoxRequests.Remove([2, 104, 0, 0, 0]) == new CollectBoxRemoveRequest(2, 104) &&
            CollectBoxRequests.Extend([2, 0, 7, 0, 0x89, 0x13, 0, 0]) == new CollectBoxExtendRequest(2, 7, 5001),
            "四条请求严格按S5A9字段解析");
        Reject<InvalidDataException>(() => CollectBoxRequests.Select([]), "SELECT畸形长度拒绝");
        Reject<InvalidDataException>(() => CollectBoxRequests.Add([2, 1, 7, 0, 104, 0, 0, 0]), "ADD保留位非零拒绝");
        Reject<InvalidDataException>(() => CollectBoxRequests.Remove([2, 0, 0, 0, 0]), "REMOVE非正模板拒绝");
        Console.WriteLine($"PASS {Count - before} 宝珠收集箱目录、状态与精确wire断言");

        static CollectBoxResult Accept()
        {
            var character = new Character(1, 0, "CollectWire", 1, new(1, 1, 0, 0, 0), null);
            var inventory = new InventoryPlan(character.Inventory, character.Inventory, "collectbox_test");
            return CollectBoxResult.Accept(new(character, character.CollectBox, inventory));
        }
    }

    public static void RunResources(TownCatalog towns, ItemResources resources)
    {
        var boxes = resources.CollectBoxes;
        That(boxes.Entries.Length == 8 && boxes.Entries.Sum(box => box.Slots.Count(slot => slot.ItemId > 0)) == 84,
            "当前累计PVF八个收集箱及84个有效物品格完整，永久化不等于资源缺失");
        long oldDeadline = DateTimeOffset.FromUnixTimeSeconds(1).ToUnixTimeSeconds();
        That(boxes.Entries.All(box => box.ResolveExpiration(oldDeadline) is null &&
                CollectBoxPackets.State(box, CollectBoxState.Empty.Extend(box.Index, oldDeadline), 0, oldDeadline + 1)[6] == 1),
            "实际PVF中全部八个历史收集箱均忽略PVF日期和存档期限并发送永久标志");
        if (boxes.Entries.All(box => box.BaseExpiration is null && box.MaximumExpiration is null))
        {
            That(boxes.Entries.All(box => box.ResolveExpiration(1) is null), "当前八箱删除日期后忽略历史存档期限");
            var first = boxes.Entries.First(box => !box.Extensions.IsEmpty);
            // 生产目录保持永久；仅以真实格子和券模板构造有期限夹具，保留续期事务及回滚合同。
            boxes = new CollectBoxCatalog($"""
                [collect box info]
                [index] {first.Index}
                [base expiration date] `2029-01-01`
                [max expiration date] `2030-12-31 23:59:59`
                [extend item] {string.Join(' ', first.Extensions.SelectMany(row => new[] { row.ItemId, row.RequiredCount }))}
                [item position info]
                {first.Rows} {first.SlotsPerRow} {string.Join(' ', first.Slots.SelectMany(row => new[] { row.ItemId, row.Metadata }))}
                [/collect box info]
                """, resources.Items.Get);
        }
        RunTimedResources(towns, resources, boxes);
    }

    static void RunTimedResources(TownCatalog towns, ItemResources resources, CollectBoxCatalog boxes)
    {
        int before = Count;
        var box = boxes.Entries.FirstOrDefault(entry =>
            entry.Slots.Any(slot => slot.ItemId > 0) && entry.Extensions.Length > 0 &&
            entry.BaseExpiration is { } baseline &&
            (entry.MaximumExpiration is null || entry.MaximumExpiration > baseline) &&
            entry.Slots.Any(slot => slot.ItemId > 0 &&
                entry.Extensions.Any(extension => extension.ItemId != slot.ItemId)))
            ?? throw new InvalidDataException("当前PVF没有可执行一次续期的宝珠收集箱");
        var slot = box.Slots.First(row => row.ItemId > 0 &&
            box.Extensions.Any(extension => extension.ItemId != row.ItemId));
        var extension = box.Extensions.First(row => row.ItemId != slot.ItemId);
        var itemTemplate = resources.Items.Get(slot.ItemId);
        var extensionTemplate = resources.Items.Get(extension.ItemId);
        long nowSeconds = Math.Max(1, box.BaseExpiration!.Value - 3600);
        var now = DateTimeOffset.FromUnixTimeSeconds(nowSeconds);

        var draft = new Character(1, 0, "CollectDraft", 0, towns.Room, towns.InitialReturn);
        draft = Grant(draft, itemTemplate, Math.Min(2, itemTemplate.StackLimit), now, resources.EpicPieces);
        draft = Grant(draft, extensionTemplate, extension.RequiredCount, now, resources.EpicPieces);
        string root = Path.Combine(Path.GetTempPath(), "S5A9-collectbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "game.db");
            var repository = new CharacterRepository(path);
            using (var db = Open(path))
                Execute(db, "INSERT INTO accounts(account_id,salt,password_hash,iterations) VALUES('collectbox',x'01',x'02',1)");
            using var owner = new AccountOwners().Acquire("collectbox", () => { });
            var current = repository.Create(owner, new("CollectRole", towns.Room, towns.InitialReturn)
            {
                Inventory = draft.Inventory
            });
            var service = new CollectBoxService(boxes, resources.Items, resources.EpicPieces);

            current = repository.CommitCollectBox(owner, service.Select(current, box.Index).Plan!);
            var source = current.Inventory.Items.Single(item => item.Core.ItemId == slot.ItemId);
            int sourceBefore = source.Core.Count;
            var addRequest = new CollectBoxAddRequest(box.Index, checked((ushort)source.Position.Index), slot.ItemId);
            long historicalDeadline = box.MaximumExpiration ?? box.BaseExpiration.Value;
            var historicalAdd = service.Add(current, addRequest,
                DateTimeOffset.FromUnixTimeSeconds(checked(historicalDeadline + 1)));
            That(historicalAdd.Accepted, "历史活动期限只影响客户端状态，不阻断参考端允许的宝珠放入");

            var add = service.Add(current, addRequest, now);
            var addPlan = add.Plan ?? throw new InvalidDataException("放入成功却缺少原子提交规划");
            That(add.Accepted && addPlan.Inventory.Reason == "collectbox_add", "放入规划复用库存扣减并使用独立审计原因");
            current = repository.CommitCollectBox(owner, addPlan);
            That(current.CollectBox.Contains(box.Index, slot.ItemId) &&
                (current.Inventory.Find(source.Position)?.Core.Count ?? 0) == sourceBefore - 1,
                "放入原子提交模板槽与真实来源数量");
            That(service.Add(current, new(box.Index, checked((ushort)source.Position.Index), slot.ItemId), now).Error ==
                CollectBoxService.ErrorAlreadyStored, "重复放入使用客户端白名单错误");

            var remove = service.Remove(current, new(box.Index, slot.ItemId), now);
            That(remove.Accepted, "取出可合并或分配标准背包槽");
            using (var db = Open(path))
                Execute(db, "CREATE TRIGGER fail_collectbox_state BEFORE INSERT ON account_collectbox_state BEGIN SELECT RAISE(ABORT,'collectbox rollback'); END");
            var rollback = current;
            Reject<SqliteException>(() => repository.CommitCollectBox(owner, remove.Plan!), "收集箱晚期状态写失败");
            current = repository.LoadCharacter(owner, rollback.Slot);
            That(current.Revision == rollback.Revision && current.CollectBox.Same(rollback.CollectBox) &&
                current.Inventory.Items.SequenceEqual(rollback.Inventory.Items), "取出发放、UID、审计、revision与箱状态整笔回滚");
            using (var db = Open(path))
                Execute(db, "DROP TRIGGER fail_collectbox_state");
            current = repository.CommitCollectBox(owner, remove.Plan!);
            That(!current.CollectBox.Contains(box.Index, slot.ItemId) &&
                current.Inventory.Items.Single(item => item.Core.ItemId == slot.ItemId).Core.Count == sourceBefore,
                "取出成功归还一件模板物品");

            var ticket = current.Inventory.Items.Single(item => item.Core.ItemId == extension.ItemId);
            int ticketBefore = ticket.Core.Count;
            var extend = service.Extend(current,
                new(box.Index, checked((ushort)ticket.Position.Index), extension.ItemId), now);
            That(extend.Error == CollectBoxService.ErrorMissing && !extend.Accepted && extend.Plan is null,
                "常驻箱续期一律拒绝且不产生提交规划");
            That(repository.LoadCharacter(owner, current.Slot).Inventory.Items
                    .Single(item => item.Core.ItemId == extension.ItemId).Core.Count == ticketBefore,
                "拒绝续期不消耗续期券");

            var finalSource = current.Inventory.Items.Single(item => item.Core.ItemId == slot.ItemId);
            var finalAdd = service.Add(current,
                new(box.Index, checked((ushort)finalSource.Position.Index), slot.ItemId), now);
            current = repository.CommitCollectBox(owner,
                finalAdd.Plan ?? throw new InvalidDataException("删除回归准备收集箱槽位失败"));
            repository.Delete(owner, repository.LoadDeletionTarget(owner, current.Slot));
            using (var db = Open(path))
                That(Scalar(db, "SELECT count(*) FROM characters") == 0 &&
                    Scalar(db, "SELECT count(*) FROM account_collectbox_state") == 1 &&
                    Scalar(db, "SELECT count(*) FROM account_collectbox_slots") == 1 &&
                    Scalar(db, "SELECT count(*) FROM account_collectbox_expirations") == 0,
                    "角色删除清空角色行，账号级收集箱按共享设计保留且不随角色级联");
        }
        finally
        {
            TestFiles.DeleteDirectory(root, true);
        }
        Console.WriteLine($"PASS {Count - before} 宝珠收集箱真实物品模板、限时夹具事务与持久化断言");
    }

    static Character Grant(Character character, ItemTemplate template, int count, DateTimeOffset now, EpicPieceCatalog pieces)
    {
        var result = InventoryRewardGrantService.TryGrantCore(character,
            InventoryRewardGrantService.Create(template, count, now, shopExpiration: true), template, pieces, now);
        if (!result.Accepted)
            throw new InvalidDataException("测试物品不能进入普通背包: " + template.Id);
        return character with { Inventory = result.Plan!.After };
    }

    static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            ForeignKeys = true,
            Pooling = false
        }.ToString());
        db.Open();
        return db;
    }

    static void Execute(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    static long Scalar(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }
}
