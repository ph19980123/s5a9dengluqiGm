using System.Buffers.Binary;
using DfoServer.GameWorld.Raids;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using DfoServer.Network.Builders;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class RaidPanelTests
{
    internal static void RunCore()
    {
        var other = DfoServer.Network.Parsers.RaidRequests.OtherUser([2, 0x34, 0x12, 1, 39]);
        That(other == new DfoServer.Network.Parsers.RaidOtherUserRequest(2, 0x1234, 1, 39), "821保留完整目标定位与曾用名模式");
        Reject<InvalidDataException>(() => DfoServer.Network.Parsers.RaidRequests.OtherUser([2, 0x34, 0x12, 1]));
        Reject<InvalidDataException>(() => DfoServer.Network.Parsers.RaidRequests.OtherUser([2, 0x34, 0x12, 1, 39, 0]));
        var pvp = DfoServer.Network.Parsers.RaidRequests.OtherUser([2, 0x34, 0x12, 3, 10, 5, 0x78, 0x56, 0x34, 0x12]);
        That(pvp.Mode == 3 && pvp.RawView == 5 && pvp.RequestId == 0x12345678 && pvp.Character == 0x1234,
            "821决斗模式严格保留页面和非零关联号，不套其他资料模式");
        foreach (var invalid in new byte[][]
        {
            [2, 0x34, 0x12, 3, 10], [2, 0x34, 0x12, 3, 10, 0, 1, 0, 0, 0],
            [2, 0x34, 0x12, 3, 10, 6, 1, 0, 0, 0], [2, 0x34, 0x12, 3, 10, 5, 0, 0, 0, 0],
            [2, 0x34, 0x12, 1, 10, 5, 1, 0, 0, 0], [2, 0x34, 0x12, 3, 10, 5, 1, 0, 0, 0, 0]
        }) Reject<InvalidDataException>(() => DfoServer.Network.Parsers.RaidRequests.OtherUser(invalid));
        var score = new DfoServer.Game.Pvp.PvpRecordSnapshot(0x1234, 6, false, new(8, 3, 2, 6, 2, 2, 2, 3));
        var crossScore = RaidPvpRecordPackets.Build(2, 0x1234, 10, 5, 0x12345678, score);
        Bytes(crossScore[..14], [0x52, 0x56, 0x50, 0x31, 2, 0x34, 0x12, 10, 5, 0x78, 0x56, 0x34, 0x12, 1],
            "763完整RVP1头绑定远端角色、页面、请求号及实际结果");
        Bytes(crossScore[14..], PvpRecordPackets.Score(score)[1..], "763严格复用375公开33B且无本人尾部");
        That(crossScore.Length == 47, "跨频道公开成功体精确47B");
        var missingScore = RaidPvpRecordPackets.Build(2, 0x1234, 10, 5, 0x12345678, null);
        That(missingScore.Length == 14 && missingScore[13] == 0, "763失败14B不伪造零战绩成功");
        Reject<ArgumentException>(() => RaidPvpRecordPackets.Build(2, 0x1234, 10, 5, 1, score with { Self = true }));
        Reject<ArgumentException>(() => RaidPvpRecordPackets.Build(2, 0x1234, 10, 4, 1, score));
        Reject<ArgumentException>(() => RaidPvpRecordPackets.Build(2, 7, 10, 5, 1, score));
        Bytes(CharacterNameHistoryPackets.RaidList([new("旧名", 0x12345678)], 2, 39, 0x1234),
            [39, 2, 0x34, 0x12, 1, 4, 0, 0, 0, 0xBE, 0xC9, 0xC3, 0xFB, 2, 0x78, 0x56, 0x34, 0x12],
            "761消费4字节头后完整读取真实旧名、服索引和时间，不套736的裸行表");
        Bytes(CharacterNameHistoryPackets.RaidList([], 2, 39, 0x1234), [39, 2, 0x34, 0x12, 0], "761空历史明确清窗");
        Bytes(TitlePackets.RaidBook(new([]), 2, 39, 0x1234),
            [39, 2, 0x34, 0x12, 1, 5, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0,
                2, 0, 0, 0, 0, 3, 0, 0, 0, 0, 4, 0, 0, 0, 0],
            "762用定位头和u8类别批量发送全部五种空表，不套358的i32类别头");
        var titleItem = new InventoryItem(1, DfoServer.Game.Titles.TitleBookService.Slot(4, 3), new(26071, ItemKind.Equipment, 1));
        var raidBook = TitlePackets.RaidBook(new([titleItem]), 2, 39, 0x1234);
        That(raidBook.Length == 65 && raidBook[26] == 4 && BinaryPrimitives.ReadInt32LittleEndian(raidBook.AsSpan(27)) == 1 &&
            BinaryPrimitives.ReadUInt16LittleEndian(raidBook.AsSpan(31)) == 3 &&
            BinaryPrimitives.ReadInt32LittleEndian(raidBook.AsSpan(33)) == 26071,
            "762末类非空行保持u16槽位与34字节原生称号行，五类不截断");
        That(DfoServer.Network.Parsers.RaidRequests.Search([1]).Closed, "833原生关闭模式只有单字节，不冒充新查询");
        Reject<InvalidDataException>(() => DfoServer.Network.Parsers.RaidRequests.Search([1, 0]));
        var user = DfoServer.Network.Parsers.RaidRequests.CheckUser([2, 0x34, 0x12, 39]);
        That(user == new DfoServer.Network.Parsers.RaidUserRequest(2, 0x1234, 39), "891角色定位保留原生server/character/channel顺序");
        Reject<InvalidDataException>(() => DfoServer.Network.Parsers.RaidRequests.CheckUser([2, 0, 0]));
        That(DfoServer.Network.Parsers.RaidRequests.MemberState([1]) && !DfoServer.Network.Parsers.RaidRequests.MemberState([0]),
            "825仅接受本人活动状态布尔值");
        Reject<InvalidDataException>(() => DfoServer.Network.Parsers.RaidRequests.MemberState([2]));
        Reject<InvalidDataException>(() => DfoServer.Network.Parsers.RaidRequests.MemberState([0, 0]));
        Bytes(RaidPackets.CheckedUser(null), new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, "在线未入团查询成功但不伪造团编号或成员");
        var boundary = new DateTimeOffset(2026, 11, 3, 6, 0, 0, TimeSpan.FromHours(8));
        var before = DfoServer.Game.Raids.RaidClearCounts.Periods(boundary.AddSeconds(-1));
        var after = DfoServer.Game.Raids.RaidClearCounts.Periods(boundary);
        That(before[2].Week == 20261027 && after[2].Week == 20261103 &&
            before[0].Week == after[0].Week && after[2].DayStart - before[2].DayStart == 86400,
            "漩涡周二06点同时重置日周，其他团本不跟随错误重置");
        var custom = new DfoServer.Game.Raids.RaidWeeklyCycle(DayOfWeek.Saturday, new(6, 0), TimeSpan.FromHours(8));
        That(DfoServer.Game.Raids.RaidClearCounts.Periods(boundary, custom)[1].Week == custom.Key(boundary),
            "卢克次数显示使用实际开战策略周期");
        var strings = new List<string>();
        RaidDefinition Parse(params object[] source)
        {
            PvfToken Token(object value)
            {
                if (value is int number) return new(0, number);
                strings.Add((string)value); return new(3, strings.Count - 1);
            }
            return RaidCatalog.Parse(3, "synthetic/raid.etc", new object[]
                { "[raid member max]", 12, "[raid start minimum member]", 1, "[phase max]", 2 }
                .Concat(source).Select(Token).ToArray(), index => strings[index])!;
        }
        var valid = Parse("[entry cost]", 100, 2, "[/entry cost]", "[single entry cost]", 200, 1, "[/single entry cost]");
        That(valid.Cost(false) == new RaidCost(100, 2) && valid.Cost(true) == new RaidCost(200, 1),
            "普通与引导费用独立解析，不依赖战斗资源装配");
        foreach (var source in new object[][]
        {
            ["[entry cost]", 100, 1], ["[entry cost]", 100, 0, "[/entry cost]"],
            ["[entry cost]", 100, 1, 2, "[/entry cost]"],
            ["[entry cost]", 100, 1, "[/entry cost]", "[entry cost]", 200, 1, "[/entry cost]"],
            ["[entry cost]", 100, 1, "[/entry cost]", 7],
            ["[entry cost]", 100, 1, "[/entry cost]", "[/entry cost]"],
            ["[phase]", "[entry cost]", 100, 1, "[/entry cost]", "[/phase]"]
        }) That(Parse(source).EntryCost is null, "缺闭合、非法数量、多列或重复费用不可投影就绪");
        That(Parse("[entry cost]", 100, 1, "[/entry cost]").Cost(true) is null, "缺引导票声明不回退为普通票");
        foreach (byte type in new byte[] { 0, 1, 2, 3 })
        {
            (ushort Character, byte[] Name, byte Squad)[] members = [(7, "leader"u8.ToArray(), 1), (9, "mate"u8.ToArray(), 2)];
            var plain = RaidPackets.Information(1, 123, [], type, 7, members[0].Name, members);
            var counted = RaidPackets.Information(1, 123, [], type, 7, members[0].Name, members,
                clearCounts: new Dictionary<ushort, byte> { [7] = 9, [9] = 255 });
            var expected = plain.ToArray(); expected[7 + 17 + 6] = 9; expected[7 + 59 + 17 + 4] = 255;
            Bytes(counted, expected, "四团原生成员包只改变已证通关字节，其余宽度和未知零值不变");
            var counts = ReadClears(counted);
            That(counts[7] == 9 && counts[9] == 255, "独立读包保留个人计数而非全团图数");
            var secondPhase = RaidPackets.Information(2, 123, "panel"u8.ToArray(), type, 7, members[0].Name, members,
                state: 2, phase: 1, clearCounts: counts);
            That(ReadRecordState(secondPhase, 6) == (2, 1) && ReadClears(secondPhase).OrderBy(row => row.Key).SequenceEqual(counts.OrderBy(row => row.Key)),
                "四团mode2完整消费实时阶段、队长块及成员计数，不沿用mode1固定偏移");
        }
        foreach (byte modeType in new byte[] { 0, 1, 2, 3 })
        foreach (bool guide in new[] { false, true })
        foreach (bool canStart in new[] { false, true })
        {
            byte[] title = "panel"u8.ToArray(), name = "leader"u8.ToArray();
            (ushort Character, byte[] Name, byte Squad)[] members = [(7, name, 0)];
            var records = new[]
            {
                (RaidPackets.RaidList(123, title, modeType, 7, name, canStart: canStart, guide: guide), 4),
                (RaidPackets.UpdateRecord(123, title, modeType, 7, name, canStart: canStart, guide: guide), 8),
                (RaidPackets.Information(0, 123, title, modeType, 7, name, members, canStart: canStart, guide: guide), 6),
                (RaidPackets.Information(2, 123, title, modeType, 7, name, members, canStart: canStart, guide: guide), 6),
                (RaidPackets.SearchResults(1, 0, [(123, title, modeType, 7, name, 0, canStart, 1, 7)], guide ? new HashSet<uint> { 123 } : null), 12),
                (RaidPackets.RaidListBatch([(123, title, modeType, 7, name, 0, canStart, 7)], guide ? new HashSet<uint> { 123 } : null), 4)
            };
            foreach (var (body, offset) in records)
                That(ReadGuideFlag(body, offset) == guide, "四团列表、更新、信息、目录及搜索只投影实际模式，完整编队或可开战不改变DC");
        }
        // §15：参考服 756 正文（D:\dnf95-capture-raid2.pcap，174B；团名 RAIDAB、团长 test1 Lv95、9 件穿戴）逐字节回归。
        // 记录里的队长块 +0x29 起是「评分 + 装备外观摘要」，缺这段时客户端整行解析失败——搜不到自己的团、邀请按钮不亮、
        // 同意申请报「对方已退出游戏」。样本里 +0x17=2、+0x1B=40、+0x1D=1、评分=0 与 9×(u32 槽位,u32 物品编号)。
        (uint Slot, uint ItemId)[] worn = [(0, 0x183B7695), (1, 0x183B9D64), (2, 0x183BC450), (3, 0x183AB329),
            (4, 0x183ADA1B), (5, 0x183B4F4C), (6, 0x183B011A), (7, 0x183B2820), (9, 0x17EFC703)];
        Bytes(RaidPackets.SearchResults(1, 0,
                [(0x02280005u, "RAIDAB"u8.ToArray(), (byte)3, (ushort)1, "test1"u8.ToArray(), (byte)1, false, (byte)1, (byte)7)],
                leaderPreyPositions: new Dictionary<uint, byte> { [0x02280005u] = 0x0B },
                captains: new Dictionary<uint, RaidPackets.RaidCaptain> { [0x02280005u] = new(3, 0, 95, worn) },
                leaderPreyLocations: new Dictionary<uint, ushort> { [0x02280005u] = 1 }),
            Convert.FromHexString("0100000000000000010000000500280206000000524149444142030000000000000000000000000000" +
                "07010000050000007465737431030001005F0000000000000200000028000100000000000000000B0100000000000900" +
                "00000000000095763B1801000000649D3B180200000050C43B180300000029B33A18040000001BDA3A18050000004C4F" +
                "3B18060000001A013B180700000020283B180900000003C7EF170000000000000000000100"),
            "756与参考服174B逐字节一致：队长等级/职业、评分与装备外观摘要补齐，人数尾不移动");
        // 同一角色的 109B 样本只有 1 件光环：装备数变化时行宽按 8B/条伸缩，其余字段位置不变。
        Bytes(RaidPackets.SearchResults(1, 0,
                [(0x02280004u, "test1"u8.ToArray(), (byte)3, (ushort)1, "test1"u8.ToArray(), (byte)1, false, (byte)1, (byte)7)],
                leaderPreyPositions: new Dictionary<uint, byte> { [0x02280004u] = 0x0B },
                captains: new Dictionary<uint, RaidPackets.RaidCaptain> { [0x02280004u] = new(3, 0, 95, [(9, 0x17EFC703)]) }),
            Convert.FromHexString("0100000000000000010000000400280205000000746573743103000000000000000000000000000007010000" +
                "050000007465737431030001005F0000000000000200000028000100000000000000000B000000000000010000000900" +
                "000003C7EF170000000000000000000100"),
            "756单件穿戴行与参考服109B一致，装备条目数与尾部宽度独立");
        foreach (byte type in new byte[] { 0, 1, 2, 3 })
        foreach (byte roles in Enumerable.Range(1, 7).Select(value => (byte)value))
        {
            byte[] title = "recruit"u8.ToArray(), name = "leader"u8.ToArray();
            (ushort Character, byte[] Name, byte Squad)[] members = [(7, name, 0)];
            var records = new[]
            {
                (RaidPackets.RaidList(123, title, type, 7, name, recruitRoles: roles), 4),
                (RaidPackets.UpdateRecord(123, title, type, 7, name, recruitRoles: roles), 8),
                (RaidPackets.Information(2, 123, title, type, 7, name, members, recruitRoles: roles), 6),
                (RaidPackets.Information(0, 123, title, type, 7, name, members, recruitRoles: roles), 6),
                (RaidPackets.RaidListBatch([(123, title, type, 7, name, 0, false, roles)]), 4),
                (RaidPackets.SearchResults(1, 0, [(123, title, type, 7, name, 0, false, 1, roles)]), 12)
            };
            foreach (var (body, offset) in records)
            {
                That(ReadRecruitRoles(body, offset) == roles, "四团全部记录入口保留七种合法招募组合");
                int at = offset + 23 + title.Length;
                That(body.AsSpan(at - 7, 7).IndexOfAnyExcept((byte)0) == -1,
                    "招募位为记录末尾E4，前七个未知字节保持0且不挪动队长块");
            }
        }
    }

    internal static byte ReadRecruitRoles(byte[] body, int recordOffset)
    {
        int titleLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(recordOffset + 4)));
        int at = checked(recordOffset + 23 + titleLength);
        That(body.Length > at && body[at] is >= 1 and <= 7, "原生团记录招募对象非空且仅含已证低三位");
        return body[at];
    }

    internal static bool ReadGuideFlag(byte[] body, int recordOffset)
    {
        int titleLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(recordOffset + 4)));
        int at = checked(recordOffset + 15 + titleLength);
        That(body.Length > at && body[at] <= 1, "原生团记录模式位宽度与位置有效");
        return body[at] == 1;
    }

    internal static Dictionary<byte, (uint Daily, uint Weekly)> ReadWeeklyClears(byte[] body)
    {
        That(body.Length > 0 && body[0] == 4 && body.Length == 41, "四类团本次数保留完整原生行宽");
        var result = new Dictionary<byte, (uint, uint)>();
        for (int index = 0; index < body[0]; index++)
        {
            int offset = 1 + index * 10;
            That(body[offset] < 4 && body[offset + 9] == 0, "次数类型有效且未猜造引导子表");
            That(result.TryAdd(body[offset], (BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(offset + 1)),
                BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(offset + 5)))), "次数表类型不能重复");
        }
        return result;
    }

    internal static Dictionary<ushort, bool> ReadMemberStates(byte[] body)
    {
        That(body.Length >= 4, "成员状态快照保留u32数量");
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(body);
        That(count <= byte.MaxValue && body.Length == 4 + count * 3, "成员状态快照完整消费每个u16角色及布尔值");
        var result = new Dictionary<ushort, bool>();
        for (int at = 4; at < body.Length; at += 3)
        {
            That(body[at + 2] <= 1 && result.TryAdd(BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(at)), body[at + 2] == 1),
                "活动状态不能重复成员或猜造标记");
        }
        return result;
    }

    internal static Dictionary<ushort, byte> ReadClears(byte[] body)
    {
        That(body.Length >= 7 && body[0] == 1 && body[1] is 1 or 2, "成员更新使用原生1361成功mode1或mode2");
        var result = new Dictionary<ushort, byte>();
        int at = 6;
        if (body[1] == 2)
        {
            That(BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at)) == BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(2)),
                "mode2记录与查询头指向同一攻坚队");
            int titleLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 4)));
            at = checked(at + 24 + titleLength);
            int leaderNameLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 3)));
            at = checked(at + 53 + leaderNameLength);
        }
        int count = body[at++];
        for (int index = 0; index < count; index++)
        {
            int nameLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 3)));
            result.Add(BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(at)), body[at + 17 + nameLength]);
            at += 53 + nameLength;
        }
        That(at == body.Length, "成员计数读取完整消费包体，不跨入下一成员或留下尾字节");
        return result;
    }

    internal static (byte State, byte Phase) ReadRecordState(byte[] body, int recordOffset)
    {
        int titleLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(recordOffset + 4)));
        int at = checked(recordOffset + 9 + titleLength);
        That(body.Length > at + 1, "完整团记录保留状态和阶段字节");
        return (body[at], body[at + 1]);
    }

    internal static void RunResources(PvfArchive pvf)
    {
        var catalog = RaidCatalog.Load(pvf);
        foreach (var (type, item, guide) in new[] { (0, 10096296, 0), (1, 10159649, 0), (2, 10306760, 10309054), (3, 10308560, 10309342) })
        {
            var definition = catalog.Find((byte)type)!;
            That(definition.Cost(false) == new RaidCost(item, 1) && definition.Resources is null,
                "四团真实普通票费无需加载战斗资源：" + type);
            That(definition.Cost(true) == (guide == 0 ? null : new RaidCost(guide, 1)),
                "四团真实引导票声明独立于普通票：" + type);
        }
    }
}
