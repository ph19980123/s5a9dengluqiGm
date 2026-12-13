using DfoServer.Game.Accounts;
using DfoServer.Game.Events;
using DfoServer.Game.Characters;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using PvfLib;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

// 换频道先进赛丽亚房间再出门到频道地区（安徒恩除外）；原生换频道进出卢克 0x20 / 安徒恩 0x17 / 超时空之战 0x2D / 魔界大战 0x36 / 普雷 0x32 的落点与快照（ARAD 01EB5AF0 谓词）：
// 普通与团队、四团跨类型、进出魔界大战不保留快照；同团仍执行原生谓词。
// 每次换频道后按客户端随后的same-area位置回放与移动核对服务端接受。
internal static partial class RaidChannelLandingTcpTests
{
    static readonly int[] RaidQuests = [12829, 2903, 8672, 8935, 3779, 4872, 4840, 3280];

    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        // 定向入口同时核对依赖相同落点规则的资源合同，防止旧跨团预期漏检。
        ChannelAreaLandingTests.Run(resources.Towns, resources.Archive);
        PreyChannelTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources);
        EvildomWarChannelTests.Run(resources.Towns, resources.Archive, resources.Characters, resources.ItemResources);
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "raid-channel-landing"), resources: resources);
        await fixture.StartAsync();
        var endpoints = ChannelTcpTests.Endpoints(fixture);
        var character = CreateRaider(fixture, resources, "RaidLand");
        var Switch = Switcher(fixture, resources, endpoints, character);

        byte normal = endpoints.Keys.Min();
        const string returnSql = "SELECT return_town,return_area,return_x,return_y,return_direction FROM characters WHERE id=$p0";
        const string positionSql = "SELECT town,area,x,y,direction FROM characters WHERE id=$p0";
        Switch(48, land: true, town: 48, "普通→帝国竞技场直接进入48/0准备场景");
        Switch(48, land: false, town: null, "帝国同频道重连保留正确准备场景");
        Switch(normal, land: true, town: 38, "帝国→普通仍回共享房间及原普通地区", area: 1, exit: 38);
        Switch(46, land: true, town: 62, "普通→再战魔界直接进入62/0准备场景");
        Switch(46, land: false, town: null, "再战同频道重连保留正确准备场景");
        fixture.Sql("UPDATE characters SET town=38,area=1,x=433,y=311 WHERE id=$p0", character.Id);
        Switch(46, land: true, town: 62, "同类型重连修复旧版共享房间落点");
        Switch(normal, land: true, town: 38, "再战→普通仍回共享房间及原普通地区", area: 1, exit: 38);
        string originalReturn = fixture.Snapshot(returnSql, character.Id);
        // 用户确认：团队/特殊频道直接进入本频道自己的赛丽亚房间形态（32/0、57/0、59/0、19/0 或广场 67/1），
        // 落点坐标统一取共享房间 38/1 的 450,234 站正中；普通频道仍出生共享房间 38/1。
        // 配套客户端额外隔离四团类型，即使原生团队页签谓词相同也重新解析目标频道落点。
        Switch(19, land: true, town: 19, "普通→安徒恩 19（0x17 直落战舰房间 19/0）");
        Switch(normal, land: true, town: 38, "安徒恩→普通（进赛丽亚房间，出门到艾尔文 38/0）", area: 1, exit: 38);
        Switch(20, land: true, town: 32, "普通→卢克 20（直落机场房间 32/0 正中）");
        Switch(19, land: true, town: 19, "卢克20→安徒恩19清除卢克快照并直落战舰19/0");
        Switch(normal, land: true, town: 38, "卢克→安徒恩→普通恢复原普通地区", area: 1, exit: 38);
        That(fixture.Snapshot(returnSql, character.Id) == originalReturn && fixture.Snapshot(positionSql, character.Id) == originalReturn,
            "用户复现链不再把卢克或安徒恩街区带回普通频道，普通返回五字段保持不变");
        Switch(20, land: true, town: 32, "再次进入卢克检查其他跨团边界");
        Switch(39, land: true, town: 57, "卢克20→漩涡39清除旧城镇快照，直落 57/0 房间正中");
        That(fixture.Snapshot(returnSql, character.Id) == originalReturn, "卢克→漩涡两次落点不污染普通返回五字段");
        Switch(normal, land: true, town: 38, "卢克→漩涡→普通出门恢复原普通地区", area: 1, exit: 38);
        That(fixture.Snapshot(returnSql, character.Id) == originalReturn && fixture.Snapshot(positionSql, character.Id) == originalReturn,
            "多跳切频道后普通房间出口位置与原返回五字段一致，不落回32/3");
        Switch(39, land: true, town: 57, "普通→漩涡恢复后续跨团检查");
        Switch(41, land: true, town: 67, "超时空之战 39→魔界大战 41（0x36 谓词不同，直落 67/1 广场）", area: 1);
        Switch(42, land: true, town: 59, "魔界大战 41→普雷 42（直落灰色墓地房间 59/0 正中）");
        Switch(39, land: true, town: 57, "普雷42→漩涡39清除快照并直落 57/0 房间");
        Switch(41, land: true, town: 67, "超时空之战 39→魔界大战 41（落 67/1 广场）", area: 1);
        string beforePreyReturn = fixture.Snapshot(returnSql, character.Id);
        Switch(42, land: true, town: 59, "魔界大战 41→普雷 42（59/0 房间本地门出门 59/1）", exit: 59);
        // 房间本地门沿用角色当前朝向（夹具刚发过 direction=5 的移动），位置仍是 59/1 的 1217,98。
        That(fixture.Snapshot(positionSql, character.Id) == "[[59,1,1217,98,5]]" &&
            fixture.Snapshot(returnSql, character.Id) == beforePreyReturn,
            "普雷 59/0 本地门保存 59/1 完整位置，原普通返回地区五字段不变；实际=" +
            fixture.Snapshot(positionSql, character.Id) + " return=" + fixture.Snapshot(returnSql, character.Id));
        Switch(19, land: true, town: 19, "普雷42→安徒恩19清除普雷快照并落19/0");
        Switch(normal, land: true, town: 38, "普雷→安徒恩→普通恢复原普通地区", area: 1, exit: 38);
        That(fixture.Snapshot(returnSql, character.Id) == originalReturn && fixture.Snapshot(positionSql, character.Id) == originalReturn,
            "四团多跳链结束仍保留原普通返回地区，普雷与安徒恩未产生同类污染");
        That(endpoints.TryGetValue(49, out int beastPort) && beastPort > 0,
            "真实监听目录保留已恢复的49魔兽频道及独立端口，登录类型和落点由revised-beast组覆盖");
        var ordinaryReturn = new Location(38,0,622,196,0);
        string expectedReturn = $"[[{ordinaryReturn.Town},{ordinaryReturn.Area},{ordinaryReturn.X},{ordinaryReturn.Y},{ordinaryReturn.Direction}]]";
        That(fixture.Snapshot(positionSql,character.Id) == expectedReturn && fixture.Snapshot(returnSql,character.Id) == expectedReturn,
            "普通频道1379及1426之后完整位置和返回五字段与实际资源分支的唯一预期一致");
        Switch(normal, land: false, town: null, $"普通频道重连仍保留已证返回地区{ordinaryReturn.Town}/{ordinaryReturn.Area}");
        That(fixture.Snapshot(positionSql,character.Id) == $"[[{ordinaryReturn.Town},{ordinaryReturn.Area},{ordinaryReturn.X+2},{ordinaryReturn.Y},5]]" &&
            fixture.Snapshot(returnSql,character.Id) == expectedReturn,
            "普通频道重连保留原位置、same-area回放及原有移动，仅当前位置按Move增加2并转向5，返回五字段不丢失");

        // 旧版已经丢失或污染普通来源时，真实换频道和1379/1426仍须回普通地区，不能在普通频道继续留59街区。
        foreach (bool missing in new[] { false, true })
        {
            Switch(42, land: true, town: 59, "旧存档回归：进入普雷房间 59/0", exit: 59);
            fixture.Sql(missing
                ? "UPDATE characters SET return_town=NULL,return_area=NULL,return_x=NULL,return_y=NULL,return_direction=NULL WHERE id=$p0"
                : "UPDATE characters SET return_town=59,return_area=1,return_x=1217,return_y=98,return_direction=0 WHERE id=$p0", character.Id);
            Switch(normal, land: true, town: 38, $"普雷旧存档{(missing ? "缺失" : "污染")}返回地区切普通频道后出房恢复默认地区", area: 1, exit: 38);
            That(fixture.Snapshot(positionSql, character.Id) == expectedReturn && fixture.Snapshot(returnSql, character.Id) == expectedReturn,
                "旧普雷位置与返回地区同时恢复普通门口全部五字段，不再将59写回普通返回记忆");
        }
    }

    // 安徒恩频道页依赖 EVENT_INFO 事件 181（0xB5）与任务 12829：时段全开时入城事件表必须带齐四张团本卡与安徒恩事件，频道目录列出 19。
    public static async Task RunEventsAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "raid-channel-events"), resources: resources);
        Directory.CreateDirectory(fixture.Options.DataDirectory);
        string allDay = string.Join(",", Enumerable.Range(1, 7).Select(day => $"{{\"weekday\":{day},\"start\":\"00:00\",\"end\":\"24:00\"}}"));
        File.WriteAllText(Path.Combine(fixture.Options.DataDirectory, "gm-raid-windows.json"),
            "{" + string.Join(",", new[] { "luke", "hyperspace", "prey", "anton" }.Select(raid => $"\"{raid}\":[{allDay}]")) + "}");
        await fixture.StartAsync();
        var endpoints = ChannelTcpTests.Endpoints(fixture);
        That(endpoints.ContainsKey(19) && endpoints.ContainsKey(20) && endpoints.ContainsKey(39) && endpoints.ContainsKey(41) && endpoints.ContainsKey(42),
            "频道目录列出安徒恩 19、卢克 20、超时空之战 39、魔界大战 41、普雷 42");
        var character = CreateRaider(fixture, resources, "RaidEvt");
        That(resources.Towns.IsRoom(new(19, 0, 0, 0), character.CompletedQuests.ToHashSet()),
            "安徒恩战舰入口19/0是房间图，普通选角也必须下发1379");
        foreach (byte channel in new byte[] { endpoints.Keys.Min(), 19 })
        {
            using var peer = Open(fixture, gamePort: endpoints[channel], channelNumber: channel);
            if (channel is 101 or 47 or 51 or 55)
                That(peer.LoginEndpoint[3] == (channel switch { 101 => 24, 47 => 8, 51 => 4, _ => 5 }),
                    "连续换频道LOGIN绑定实际选中频道类型");
            peer.ExpectedOpenEvents = [282, 2449, 414, 181, ServerEventService.NolanVisibilityId, ServerEventService.MileageShopId];
            // 共享房间38/1与安徒恩战舰入口19/0均为房间图，严格保留两边的1379→事件初始化包序。
            var entry = peer.Select(character.Slot, prepared: true);
            var location = entry.Single(packet => packet is { Kind: 0, Opcode: 24 }).Body;
            That(location[0] == (channel == 19 ? 19 : 38) && location[1] == (channel == 19 ? 0 : 1),
                $"频道 {channel} 普通选角绑定真实初始地区，事件初始化不改变落点");
            peer.Barrier();
            // 完整逐字段核对原八项活动、启用的零累计促销页及状态尾段；额外退役333或未知记录同样失败。
            CashShopTcpTests.AssertPromotionNativeEvents(peer.EventInfoPayload, 0, false, peer.ExpectedOpenEvents);
            That(peer.CompletedQuestHistory.Length > 0, $"频道 {channel} 下发已完成任务表");
            peer.Send(3, [1]); peer.Expect(1, 3, [1]); peer.Closed();
            fixture.Sql("UPDATE characters SET town=38,area=0,x=629,y=196 WHERE id=$p0", character.Id);
        }
    }

    // 换频道一次并核对落点/快照、same-area 回放与移动；land=true 时服务端必须按频道落点城镇入城，否则保留原位置。
    // area：落点区域（land=true 时用于判定落点是否房间图，决定 1379 是否出现）。
    // exit：入城后在赛丽亚房间发 CMD 1426 出门，核对 1379 携带的出门城镇与出门后城镇都是该频道地区。
    delegate void ChannelSwitch(byte channel, bool land, byte? town, string label, byte area = 0, byte? exit = null);

    static ChannelSwitch Switcher(TcpTestFixture fixture, TcpTestResources resources, Dictionary<byte, int> endpoints, Character character,
        uint? marriageScore = null)
    {
        var completed = DfoServer.Game.Quests.QuestEligibility.Completed(character);
        Location Position()
        {
            var row = fixture.Query("SELECT town,area,x,y FROM characters WHERE id=$p0", character.Id)[0];
            return new((byte)(long)row[0]!, (byte)(long)row[1]!, (ushort)(long)row[2]!, (ushort)(long)row[3]!);
        }
        string Where() => fixture.Snapshot("SELECT town,area,x,y FROM characters WHERE id=$p0", character.Id);
        byte Town() => (byte)(long)fixture.Query("SELECT town FROM characters WHERE id=$p0", character.Id)[0][0]!;
        return (channel, land, town, label, area, exit) =>
        {
            string before = Where();
            byte previous = Town();
            // 1379 只在入城位置是房间图时下发：保留快照看原位置，落点看频道落点区域。
            bool room = resources.Towns.IsRoom(land ? new Location(town!.Value, area, 0, 0) : Position(), completed);
            using var peer = Open(fixture, gamePort: endpoints[channel], channelNumber: channel);
            // 本夹具只有一名角色，TAG准备场景下发空编队目录，不虚造双角色。
            ushort[]? tagNotices = channel switch { 48 => [1403, 1400, 1632], 46 => [1677, 1678], _ => null };
            var packets = land
                ? peer.Select(character.Slot, prepared: true, nativeSwitch: true, room: room, tagEvildom: tagNotices)
                : peer.Select(character.Slot, prepared: true, resumeTown: true, room: room, tagEvildom: tagNotices);
            peer.Barrier();
            // 包序由 TcpPeer.Select 逐包核对：落点走普通选角序列，保留快照走换频道 1379/124/24 恢复序列。
            var actor = packets.Single(packet => packet is { Kind: 0, Opcode: 2 } && packet.Body[0] == 0).Body;
            That(actor[3] == 2 && actor[4] == channel && U16(actor, 121) == character.Id,
                "换频道后本人Actor绑定目标频道，位置快照保留不代表仍在旧频道");
            if (marriageScore is { } score)
                That(actor[28] == 4 && actor[29] == 1 && U32(actor, 30) == score && U32(peer.MarriageRoom, 0) == 1,
                    "进出团队频道及同类型重连同时保留已婚、婚戒、Actor装饰分及真实家具输入");
            var row = fixture.Query("SELECT town,area,x,y FROM characters WHERE id=$p0", character.Id)[0];
            byte t = (byte)(long)row[0]!, a = (byte)(long)row[1]!;
            ushort x = (ushort)(long)row[2]!, y = (ushort)(long)row[3]!;
            if (land)
                That(t == town, $"{label}：按频道落点城镇 {town} 入城（实际 {Where()}）");
            else
                That(Where() == before && t == previous, $"{label}：保留原城镇位置 {before}（实际 {Where()}）");
            var final = packets.Last(p => p is { Kind: 0, Opcode: 24 });
            That(final is { Kind: 0, Opcode: 24 } && final.Body[0] == t && final.Body[1] == a,
                $"{label}：最终 AREA_USERS 绑定服务端城镇 {t}/{a}");
            // 客户端入城后按自己所在城镇回放同图位置；服务端城镇与客户端一致时属于 same-area 零变化。
            peer.Send(36, Area(t, a, x, y, t, a)); peer.Barrier();
            That(Where() == $"[[{t},{a},{x},{y}]]", $"{label}：same-area 位置回放被接受且不改位置");
            ushort nx = (ushort)(x + 2);
            peer.Send(35, Move(nx, y)); peer.Barrier();
            That(Where() == $"[[{t},{a},{nx},{y}]]", $"{label}：换频道后可以继续在 {t}/{a} 移动（实际 {Where()}）");
            if (exit is byte exitTown)
            {
                // land=false 是保留快照的重连，位置不由频道落点决定；只有真实落点才核对目标区域。
                if (land) That(t == town && a == area, $"{label}：出门前在 {town}/{area}（实际 {Where()}）");
                var notice = packets.LastOrDefault(p => p is { Kind: 0, Opcode: 1379 });
                // 共享房间 38/1 的 1379 是频道出门城镇；频道自己的房间（32/0、57/0、59/0）沿用进入前的普通返回地区。
                uint returnTown = t == 38 && a == 1
                    ? exitTown
                    : checked((uint)(long)fixture.Query("SELECT return_town FROM characters WHERE id=$p0", character.Id)[0][0]!);
                That(notice is not null && U32(notice.Body) == returnTown,
                    $"{label}：1379 返回城镇 {returnTown}（实际 {(notice is null ? "无" : U32(notice.Body).ToString())}）");
                peer.Send(1426, []); peer.SendBarrier();
                var location = peer.Expect(0, 23).Body;
                peer.Expect(0, 24);
                var next = peer.Read();
                if (next is { Kind: 0, Opcode: 1379 }) next = peer.Read();
                That(next is { Kind: 1, Opcode: 1347 }, $"{label}：出门包序 23/24/(1379)/1347");
                That(location[2] == exitTown && Town() == exitTown, $"{label}：房间本地门出门到 {exitTown}（实际 {Where()}）");
                That(!resources.Towns.IsRoom(Position(), completed), $"{label}：一次出门直达街区，不能再进地区房间");
            }
            peer.Send(3, [1]); peer.Expect(1, 3, [1]); peer.Closed();
        };
    }

    // 特殊区域页频道：五陵 43 配合客户端补丁独立比较类型，跨五陵边界先进赛丽亚房间。
    public static async Task RunSpecialAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await PvpLandingAsync(source, root, resources);
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "special-channel-landing"), resources: resources);
        await fixture.StartAsync();
        var endpoints = ChannelTcpTests.Endpoints(fixture);
        var character = CreateRaider(fixture, resources, "SpecLand");
        // 哈林街道仍要求完成5936；往返夹具准备真实准入条件，不绕过地区门禁。
        fixture.Sql("INSERT OR IGNORE INTO character_completed_quests(character_id,quest_id) VALUES($p0,5936)", character.Id);
        character = character with { CompletedQuests = character.CompletedQuests.Append(5936).Distinct().ToArray() };
        var Switch = Switcher(fixture, resources, endpoints, character);
        byte normal = endpoints.Keys.Min();
        // 原频道编号与普通地区是不同身份：CH37可以从中央公园或哈林进入再战，返回仍须保留各自地区。
        foreach (byte district in new byte[] { 31, 54 })
        {
            var home = resources.Towns.ResolveRoomReturn(new(district, 1, 0, 0), null, character.Level,
                DfoServer.Game.Quests.QuestEligibility.Completed(character));
            That(home.Town == district, "再战往返夹具使用真实普通地区的房间出口");
            fixture.Sql("UPDATE characters SET town=$p1,area=$p2,x=$p3,y=$p4,return_town=$p1,return_area=$p2,return_x=$p3,return_y=$p4,return_direction=0 WHERE id=$p0",
                character.Id, home.Town, home.Area, home.X, home.Y);
            Switch(37, land: false, town: null, "再战前连接原普通频道37");
            string remembered = fixture.Snapshot("SELECT return_town,return_area,return_x,return_y,return_direction FROM characters WHERE id=$p0", character.Id);
            foreach (var special in new (byte Channel, byte Town)[] { (46, 62), (48, 48) })
            {
                // 上游共享初次落点策略：普通频道进入 46/48 直达准备场景 62/0、48/0，不经赛丽亚房间。
                Switch(special.Channel, land: true, town: special.Town, "普通频道37进入特殊准备场景", area: 0);
                That(fixture.Snapshot("SELECT return_town,return_area,return_x,return_y,return_direction FROM characters WHERE id=$p0", character.Id) == remembered,
                    "再战准备场景不覆盖进入前的普通地区及完整房间出口");
                Switch(37, land: true, town: 38, "再战退出回原频道37的赛丽亚房间再出门", area: 1, exit: district);
                That(fixture.Snapshot("SELECT town,area,x,y,direction FROM characters WHERE id=$p0", character.Id) == remembered,
                    "回原频道房间出门后完整位置等于进入特殊频道前的返回地区，不被频道主题或准备场景改写");
            }
        }
        // 普通街道不能当作五陵快照；先入共享房间，再按五陵出口到 117/1。
        Switch(43, land: true, town: 38, "普通街道→五陵 43（先进赛丽亚房间）", area: 1, exit: 117);
        // 魔界大战 0x36 的 vt+0x4C 与 0x38 不同：客户端不留快照，直落 67/1 广场。
        Switch(41, land: true, town: 67, "五陵 43→魔界大战 41（直落 67/1 广场）", area: 1);
        Switch(43, land: true, town: 38, "魔界大战 41→五陵 43（出门 117/1 入口图）", area: 1, exit: 117);
        // 有频道历史时不再按 117 非专属城镇误判为普通频道，离开五陵也进共享房间。
        Switch(normal, land: true, town: 38, "五陵 43→普通（恢复普通房间）", area: 1);
        Switch(43, land: true, town: 38, "普通房间→五陵 43（出门到五陵入口）", area: 1, exit: 117);
        Switch(normal, land: true, town: 38, "再次离开五陵", area: 1);
        foreach (byte channel in new byte[] { 23, 26, 24, 35 })
        {
            byte destination = channel == 23 ? (byte)38 : (byte)17;
            Switch(channel, land: true, town: 38, $"进入特殊频道{channel}", area: 1, exit: destination);
            That(fixture.Snapshot("SELECT town,area FROM characters WHERE id=$p0", character.Id) ==
                (channel == 23 ? "[[38,5]]" : channel == 24 ? "[[17,1]]" : "[[17,2]]"),
                "亡者峡谷、异界、远古及裂缝各自出口与资源入口一致");
        }
        Switch(35, land: true, town: 38, "同type11频道重连也重新入房", area: 1, exit: 17);
        Switch(47, land: true, town: 10, "特殊频道到决斗地区");
        Switch(24, land: true, town: 38, "决斗地区到远古频道一次出门到甲板", area: 1, exit: 17);
        Switch(47, land: true, town: 10, "远古到决斗地区");
        Switch(26, land: true, town: 38, "决斗地区到异界频道一次出门到船尾", area: 1, exit: 17);
        string savedReturn = fixture.Snapshot("SELECT return_town,return_area,return_x,return_y FROM characters WHERE id=$p0", character.Id);
        Switch(43, land: true, town: 38, "异界到五陵", area: 1, exit: 117);
        That(fixture.Snapshot("SELECT return_town,return_area,return_x,return_y FROM characters WHERE id=$p0", character.Id) == savedReturn,
            "五陵入场和出门均保留之前的普通返回地区");
        Switch(normal, land: true, town: 38, "五陵返回普通频道不再回五陵", area: 1, exit: 17);
        fixture.Sql("UPDATE characters SET town=38,area=1,x=450,y=234,return_town=117,return_area=1,return_x=1070,return_y=213 WHERE id=$p0", character.Id);
        Switch(normal, land: false, town: null, "普通房间重连修复旧五陵返回地区", exit: 38);
        // 勇士对决两种频道之间保留快照；普通或漩涡团队与勇士对决之间重新落点。
        Switch(44, land: true, town: 38, "普通→勇士对决-自由 44（出门 119）", area: 1, exit: 119);
        Switch(45, land: false, town: null, "勇士对决-自由 44→排位 45（同为团本页签）");
        Switch(39, land: true, town: 57, "勇士对决排位→漩涡39清除旧城镇快照，直落 57/0 房间");
        Switch(41, land: true, town: 67, "超时空之战 39→魔界大战 41（直落 67/1 广场）", area: 1);
        Switch(45, land: true, town: 38, "魔界大战 41→勇士对决-排位 45（出门 119）", area: 1, exit: 119);
    }

    // 五陵频道入城与城内走动：落点 117/1 chn_fiendwar_xian_start.map 回赛丽亚房间的门上（1070,213），
    // 沿 [town movable area] `340 341 100 50 117 2` 进五陵主城 117/2（云珂等 NPC 所在）。
    // 117/0 chn_Gate_xian.map 是 Common/Gate_Seria.map 桩图，下方门通往 1/1，客户端实测发 SET_USER_AREA 01 01 0000 0000 05 75 00…（坐标 0,0）；
    // 这条 0,0 落点解析（#613）仍按存档放在 117/0 的用例保留。
    public static async Task RunXianDoorAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "xian-village-door"), resources: resources);
        await fixture.StartAsync();
        var endpoints = ChannelTcpTests.Endpoints(fixture);
        var character = CreateRaider(fixture, resources, "XianDoor");
        var Switch = Switcher(fixture, resources, endpoints, character);
        var completed = DfoServer.Game.Quests.QuestEligibility.Completed(character);
        var towns = resources.Towns;
        // 117/0 chn_Gate_xian.map 的门：下方 `330 324 289 24 1 1`（银色村庄大街）与右侧 -2（返回地区），没有通往 117 其他区域的门。
        var xianGate = towns.Areas[(117, 0)].Map(completed);
        That(xianGate.IsRoom && xianGate.Links.Any(l => l.Gate.Door && l.Town == 1 && l.Area == 1) &&
            !xianGate.Links.Any(l => l.Gate.Door && l.Town == 117), "117/0 是房间图，门通往 1/1，不直连 117 其他区域");
        var gate = new Location(117, 0, 474, 234);
        var xianReturn = new Location(117, 1, 1070, 213);
        That(towns.Admission(gate, new(1, 1, 0, 0), 95, completed, xianReturn) == "ready",
            "117/0 下方门按地图放行到 1/1，不按房间返回地区拒绝: " + towns.Admission(gate, new(1, 1, 0, 0), 95, completed, xianReturn));
        That(towns.Admission(gate, new(8, 0, 0, 0), 95, completed, xianReturn) == "room-return-mismatch",
            "117/0 地图没有通往 8/0 的门，仍按房间返回地区拒绝: " + towns.Admission(gate, new(8, 0, 0, 0), 95, completed, xianReturn));
        That(towns.Admission(new(38, 1, 433, 311), new(1, 1, 0, 0), 95, completed, new(38, 0, 622, 196)) == "room-return-mismatch",
            "共享房间 38/1 仍只走返回地区");
        string Where() => fixture.Snapshot("SELECT town,area,x,y FROM characters WHERE id=$p0", character.Id);
        TcpPeer Enter()
        {
            Switch(41, land: true, town: 67, "进五陵前先离开普通谓词（魔界大战直落 67/1）", area: 1);
            Switch(43, land: true, town: 38, "进赛丽亚房间，出门落五陵 117/1", area: 1, exit: 117);
            var peer = Open(fixture, gamePort: endpoints[43], channelNumber: 43);
            // 117/1 入口图不是 Gate_Seria 房间图，重连恢复不发 1379，按非房间序列核对 124/24。
            peer.Select(character.Slot, prepared: true, resumeTown: true, room: false);
            peer.Barrier();
            That(Where().StartsWith("[[117,1,"), "五陵频道入城在 117/1 入口图 " + Where());
            return peer;
        }
        using (var peer = Enter())
        {
            string ordinaryReturn = fixture.Snapshot("SELECT return_town,return_area,return_x,return_y FROM characters WHERE id=$p0", character.Id);
            // 入口图 117/1 的 `340 341 100 50 117 2` 门：117/2 侧回门 `1478 345 100 50 117 1` 中心 1528,370。
            peer.Travel(117, 2, 1528, 370, 117, 1);
            That(Where() == "[[117,2,1528,370]]", "117/1 入口图进五陵主城 117/2 " + Where());
            peer.Travel(117, 1, 390, 366, 117, 2);
            peer.Travel(38, 1, 450, 234, 117, 1, returnTown: 117);
            That(fixture.Snapshot("SELECT return_town,return_area,return_x,return_y FROM characters WHERE id=$p0", character.Id) == ordinaryReturn,
                "五陵城内往返及步行回房均不覆盖进入前普通返回地区");
            peer.Send(3, [1]); peer.Expect(1, 3, [1]); peer.Closed();
        }
        // #613：把存档放到 117/0 桩图后再走下方门，客户端发 0,0，服务端按 PVF 入口解析落点。
        fixture.Sql("UPDATE characters SET town=117,area=0,x=474,y=234 WHERE id=$p0", character.Id);
        using (var peer = Open(fixture, gamePort: endpoints[43], channelNumber: 43))
        {
            peer.Select(character.Slot, prepared: true, resumeTown: true, room: true);
            peer.Barrier();
            That(Where().StartsWith("[[117,0,"), "存档在 117/0 时保留快照 " + Where());
            var arrival = resources.Towns.Entrance(new(117, 0, 474, 234), new(1, 1, 0, 0), completed)
                ?? throw new InvalidOperationException("FAIL: 1/1 没有可用入口");
            That(arrival is { Town: 1, Area: 1 } && resources.Towns.IsPosition(arrival, completed), "1/1 入口按 PVF 门口解析 " + arrival);
            peer.Send(36, Convert.FromHexString("01010000000005750000000000000000"));
            peer.SendBarrier();
            var location = peer.Expect(0, 23).Body;
            That(location[2] == 1 && location[3] == 1 && TcpPeer.U16(location, 4) == arrival.X && TcpPeer.U16(location, 6) == arrival.Y,
                $"117/0 下方门按地图进 1/1，0,0 改为入口 {arrival}");
            peer.Expect(0, 24);
            peer.Expect(1, 1347, [1]);
            That(Where() == $"[[1,1,{arrival.X},{arrival.Y}]]", "下方门出五陵门口后存档在 1/1 " + Where());
            peer.Send(35, Move((ushort)(arrival.X + 2), arrival.Y)); peer.Barrier();
            That(Where() == $"[[1,1,{arrival.X + 2},{arrival.Y}]]", "到 1/1 后可以继续移动 " + Where());
            peer.Send(3, [1]); peer.Expect(1, 3, [1]); peer.Closed();
        }
    }

    static Character CreateRaider(TcpTestFixture fixture, TcpTestResources resources, string name, Location? initialPosition = null, string? account = null)
    {
        var growth = SelfTestCatalogs.Growth(resources.Archive, resources.Learning);
        var position = initialPosition ?? new Location(38, 0, 629, 196);
        var done = new HashSet<int>(RaidQuests);
        done.UnionWith(resources.Towns.SpecialChannelQuests.Values);
        using var owner = new AccountOwners().Acquire(account ?? fixture.Options.DevelopmentAccount, () => { });
        var candidate = CharacterCreation.Prepare(name, resources.Characters.Get(0), position, position, resources.Learning.Get);
        var learning = SkillPointLedger.Synchronize(0, 0, 95, candidate.InitialLearning with
            { Experience = growth.GetLevelStartExperience(95) }, resources.Learning);
        return new CharacterRepository(fixture.Database).Create(owner, candidate with
            { Level = 95, AcceptedStoryLevel = 95, CompletedQuests = done.ToArray(), InitialLearning = learning });
    }
}
