using DfoServer.GameWorld.Channels;
using DfoServer.GameWorld.Towns;

namespace DfoServer.Game.Characters;

// 特殊区域与团队频道的落点按频道分组找 TownCatalog 里已有的门口；普通频道的房间出口按角色记住的返回地区（#740）。
// 坐标来自区域 [gate]、共享房间或相邻地区反推的 Entrance，以及已核对的初始返回点。
internal static class ChannelAreaLanding
{
    internal readonly record struct Decision(Location? Spot, string Reason);

    // 漩涡团队频道类型 0x2D = 45（CHANNEL_FIEND_WAR），普通超时空之战是独立的town115。
    // 团队频道卡片构建 017128D0 对 type 0x2D 按事件 2449 与任务 8672 筛选，不需要 RaidChannel 插件。
    internal const int FiendwarType = 0x2D;
    internal const byte FiendwarTown = 57, NormalFiendwarTown = 115;

    // 强者之路type55对应城镇65；初次选角仍进共享房间，出门使用65/1主城而非65/0地区房间。
    internal const int DplPveType = 55;
    internal const byte DplPveTown = 65;

    internal static bool AllowsFiendwarTown(ChannelEntry? channel, byte town) => town switch
    {
        FiendwarTown => channel?.Type == FiendwarType,
        NormalFiendwarTown => channel?.Type is null or OrdinaryType,
        _ => true
    };

    // 魔界大战频道类型：ARAD 频道类型名表 03EFBF1D 写入 CHANNEL_EVILDOM_WAR = 0x36（同表 CHANNEL_EVILDOM_WAR_CHALLENGE = 0x40）。
    internal const int EvildomWarType = 0x36;
    internal const int EvildomWarChallengeType = 0x40;
    internal const byte EvildomWarChallengeTown = 124;

    internal static bool AllowsEvildomWarChallengeTown(ChannelEntry? channel, byte town) =>
        town != EvildomWarChallengeTown || channel?.Type == EvildomWarChallengeType;

    internal const byte LegacyRetiredTown = 51;
    internal const byte CentralParkTown = 31;

    // 旧魔兽专属中央公园不能在普通频道恢复；旧存档与同进程换频道都使用这一边界。
    internal static bool LeavesRetiredTown(Location position) =>
        position.Town == LegacyRetiredTown;

    // 普雷·伊希斯攻坚战频道类型：ARAD 频道类型名表 03EFBE19 写入 CHANNEL_PREY_RAID = 0x32。页签分类 01EC58C6 经 vt+0x28（028FA400 含 0x32）放进团队页签；
    // 团队列表 017128D0 的 0x32 分支要（事件 414 在 EVENT_INFO 集合 或 当前频道 type 0x11/0x15）且任务 8935 完成且 Lv≥95 才列出。
    internal const int PreyRaidType = 0x32;
    internal const byte PreyRaidTown = 59;

    // 两个城镇只承载团队玩法；安徒恩战舰仍保留其既有普通城镇快照兼容，卢克32/3也有普通用途。
    internal static bool IsRaidOnlyTown(byte town) => town is FiendwarTown or PreyRaidTown;

    // 五陵频道类型：ARAD 频道类型名表 03EFBF9F 写入 CHANNEL_XIAN_VILLAGE = 0x38。外层白名单 028FB090 含 0x38，页签分类 vt+0x114（01EB5810，type==0x38）
    // 放进特殊区域页；原生 01EB5AF0 对 0x38 与普通 0x16 的谓词全部相同。配套 95JP 补丁额外比较五陵类型位，
    // 跨入或离开五陵不记录旧城镇快照，按普通选角进入共享赛丽亚房间，再由频道出口到 117/1。
    internal const int XianVillageType = 0x38;
    internal const byte XianVillageTown = 117;
    internal const int SpecialAreaType = 11;

    // 勇士对决：PVF etc/channel_info 名称键060 `勇士对决 - 自由`、061 `勇士对决 - 排位`；ARAD 类型名表 CHANNEL_DNFAOS_FREE = 0x3F、
    // CHANNEL_DNFAOS_RANK = 0x3E，外层白名单 028FB090 含两者，vt+0x74（{0x3E,0x3F}）放进特殊区域页；vt+0x28 团队页签谓词含两者。
    // 03B876C0 对这两类返回城镇 119（dnfaos.twn `混沌之村暴风雨`）。卡片过滤 017128D0 另查事件 2505/2506，本服未实现该玩法。
    internal const int DnfaosFreeType = 0x3F;
    internal const int DnfaosRankType = 0x3E;

    // 安徒恩频道类型 CHANNEL_ANTON_RAID = 0x17。ARAD 03B87FE0（经 02330FF0/02330DF0 读 ACK LOGIN 类型 +0x1010）给出当前频道的起始地点：
    // type 0x17 返回 (0x13=19, 0) 战舰，其余类型一律返回 (0x26=38, 1) 赛丽亚房间。调用方 00D20658（条件求值 00D1F8E0）与 015B26D1（015B2550 路由）
    // 按这一对坐标判断/引导角色回到频道起始地点。安徒恩按此直接落19/0；决斗地区另按PVP城镇合同直接进入10/0。
    internal const int AntonRaidType = 0x17;

    // 进入频道（选角或不保留快照的换频道）时是否直接落到频道地区；其余频道出生共享赛丽亚房间 38/1。
    // 团队/特殊频道直接落本频道自己的赛丽亚房间形态：卢克0x20→32/0(gate_jelva)、漩涡0x2D→57/0(gate_fiend)、
    // 普雷0x32→59/0(Gate_Prey，灰色墓地)、安徒恩0x17→19/0(gate_battleship)、魔界大战0x36→67/1(广场)、
    // 强者之路55→65/1、魔兽40→51/1。这些 Gate_Seria 变体房间与 38/1 共用同一套房间坐标系，
    // 但区域自带的 [gate] 是 474,234（比共享房间 450,234 偏右 24px），Gate_Prey 甚至没有 [gate]，
    // 所以落点坐标由 DecideArea 统一取共享房间的坐标（room-center），不能用区域自己的门口。
    // 三类准备场景与决斗地区不经共享房间，仍按各自既有合同直落：39→48/0、53→62/0（#947）、0x40→124/1（#1025）、PVP→10/0。
    internal static bool LandsInChannelTown(ChannelEntry channel) =>
        channel.Type is AntonRaidType or 0x20 or FiendwarType or PreyRaidType or EvildomWarType or DplPveType
            or BeastChannel.Type or 39 or 53 or EvildomWarChallengeType || IsPvpType(channel.Type);

    // 01EB55E0 调用 03EF95B0；决斗频道与普通频道的快照谓词不同，不能恢复普通城镇。
    internal static bool IsPvpType(int type) => type is 4 or 5 or 8 or 13 or 24;

    // 决斗地区城镇号：PVP 频道落点 10/0，存档的返回地区也可能记成 10。该城镇有普通地图连接，
    // 不能当普通地区解析返回；但仍是角色可停留的房间位置，不并入其他频道专属城镇。
    internal const byte PvpTown = 10;

    // 安徒恩频道的起始城镇：客户端 03B87FE0 对 type 0x17 返回 (19, 0)，换频道直接落在战舰房间 19/0。
    // 战舰城镇不是 IsChannelBoundTown（19/0 继承共享房间几何，19/1 另有通往 19/2 的门），但 19/0 是频道出生点，
    // 城镇里的街区不能写成共享房间的返回地区，否则普通频道的 1379 与出门城镇会变成战舰（#740 回归）。
    internal const byte AntonTown = 19;

    // 四团WAITING ROOM分别为19/2、32/4、57/2、59/2；57后续区域和普雷鸟背59/3至5属于原攻坚实例。
    // 卢克普通街区32/3不在此列。实例地区重登必须先回频道入口，再由原团重返恢复。
    internal static bool IsRaidInstanceArea(Location position) => position is
        { Town: 19, Area: 2 } or { Town: 32, Area: 4 } or { Town: 57, Area: >= 2 } or { Town: 59, Area: >= 2 and <= 5 };

    // 攻坚团同屏范围（CaptureRaidTownScope 的唯一入口）：只有候战区（57/2、59/2）与开战后的攻坚团实例区域
    // （57/2..、59/2..5）才按当前团身份隔离同屏。团本频道刚进频道时落地的赛丽亚房间形态（32/0、57/0、59/0、19/0
    // 这些 Gate_Seria 变体，按账号分房）、招募街区 57/1 与官方引导 57/33 一律保持公共场景：
    // 两人即使同团也各自独立，建团/入团/RefreshScopes 都不能把他们拉进同一屏。
    internal static bool InRaidScopeArea(Location position) => position.Town is (57 or 59) && position.Area is not (0 or 1 or 33);

    // 普通区域频道类型：channel.txt 的 21 个普通区域入口。选角出生共享房间，房间出口只认角色记住的返回地区（#740）；
    // 频道分组只决定特殊区域与团队频道的落点。与 Docs/模块/城镇.md 第 4 条“普通房间出口必须匹配持久返回地区”一致。
    internal const int OrdinaryType = 22;

    // 普通频道的赛丽亚房间出口是否只按角色记住的返回地区：在哪个城镇下线就回哪个城镇，不被频道分组改写成主题城（#740）。
    internal static bool RoomExitUsesRememberedDistrict(ChannelEntry channel) => channel.Type == OrdinaryType;

    // 赛丽亚房间出门的频道地区：用户确认“频道切换应该是到赛利亚房间，然后再出门才是对应的地区”。
    // 只对特殊区域与团队频道生效；普通频道与无频道按角色记住的返回地区出门（RoomExitUsesRememberedDistrict）。
    // 只对共享房间 towns.Room 生效（区域房间仍走自身门），频道无已证落点或条件不足时返回 null，按存档返回地区出门。
    internal static Location? RoomExit(TownCatalog towns, ChannelEntry? channel, Location position, int level, IReadOnlySet<int> completed)
    {
        if (BeastChannel.IsEntry(channel) && towns.IsRoom(position, completed) &&
            (position.Town == BeastChannel.Town || position.Town == towns.Room.Town && position.Area == towns.Room.Area))
            return DecideArea(towns, BeastChannel.Town, 1, level, completed).Spot;
        if (channel is null || RoomExitUsesRememberedDistrict(channel) || LandsInChannelTown(channel) ||
            position.Town != towns.Room.Town || position.Area != towns.Room.Area)
            return null;
        var landing = Place(towns, channel, level, completed);
        if (landing is null || !towns.IsRoom(landing, completed)) return landing;
        // 频道候选可能本身就是地区房间（如圣者之鸣号17/0、卢克32/0）。共享房间出门须直达街区，不能再进一层房间。
        var outside = towns.DefaultReturn(landing, completed);
        return outside is not null && outside.Town == landing.Town && !towns.IsRoom(outside, completed) &&
            towns.DestinationAdmission(outside, level, completed) == "ready" && towns.IsPosition(outside, completed)
            ? outside : null;
    }

    // 已知旧频道类型时直接按01EB5AF0已证的团队页、魔界大战、再战魔界与强者之路谓词比较。
    internal static bool SameSnapshotPredicates(int previousType, int nextType) =>
        previousType != SpecialAreaType && nextType != SpecialAreaType &&
        SnapshotPredicates(previousType) == SnapshotPredicates(nextType);

    // ARAD 01EB5AF0 逐项比较新旧频道的类型谓词（读频道脚本类型 +8，不读 ACK LOGIN 写入的 +0x1010）。除vt+0x14的PVP位外，还区分以下谓词：
    // vt+0x28（01EB5720 → 028FA400，type ∈ {0x17,0x19,0x20,0x2D,0x32,0x3E,0x3F}，即团队页签类型）、vt+0x30（type==0x28）、vt+0x4C（type==0x36）、vt+0x38（type==0x35）及vt+0x48（type==0x37）。
    // 谓词都一致时客户端记录换频道快照并按快照留在原城镇；任一项不同则不记快照，ACK4 按服务端城镇入城。
    // 普通(22)与团队类型互换不记快照；配套客户端额外隔离四团本类型，跨团不能复用旧城镇。
    // 魔界大战 0x36 与其余任何类型互换都不记快照。
    static readonly int[] RaidTabTypes = [0x17, 0x19, 0x20, FiendwarType, PreyRaidType, 0x3E, 0x3F];

    // 有落点城镇的谓词频道；服务端不保存旧频道，按存档城镇推断旧频道类型。
    static readonly (int Type, string Group)[] PredicateChannels =
        [(0x17, "[raid]"), (0x20, "[luke_raid]"), (FiendwarType, "[fiendwar]"), (EvildomWarType, "[evildom_war]"), (PreyRaidType, "[prey]"),
         (DnfaosFreeType, "[dnfaos_free]"), (DnfaosRankType, "[dnfaos_rank]"), (53, "[evildom_gathering]"), (39, "[tag_tournament]"),
         (DplPveType, ""), (XianVillageType, "[xian_village]"), (EvildomWarChallengeType, "[evildom_war_challenge]"),
         (4, "[pvp]"), (5, "[pvp]"), (8, "[pvp]"), (24, "[pvp]")];

    // 01EB5BCD..5C0B另比较vt+38，01EB5780正是type53；跨入/离开再战不能复用旧城镇快照。
    // 01EB8C02将真实虚表绑定为054946AC；01EB5790比较type39帝国竞技场，对应vt+0x34；再战53为+0x38、魔界大战54为+0x4C。
    // 01EB5800比较type55强者之路，对应vt+0x48；01EB5DE9..5E1B双向比较此位，跨入或离开55不保留快照。
    // 五陵和四团本类型由配套客户端补丁比较；其余各项仍对应原生谓词，同类型保留原生快照行为。
    // 01EB5840/vt+0x78独立比较0x40，普通魔界大战的vt+0x4C不能替代它。
    static (bool RaidTab, bool Evildom, bool TagEvildom, bool ImperialArena, bool DplPve, bool XianVillage, bool Pvp, bool EvildomChallenge, bool Beast, int RaidType) SnapshotPredicates(int type) =>
        (RaidTabTypes.Contains(type), type == EvildomWarType, type == 53, type == 39, type == DplPveType, type == XianVillageType, IsPvpType(type), type == EvildomWarChallengeType, type == BeastChannel.Type,
            type is AntonRaidType or 0x20 or FiendwarType or PreyRaidType ? type : 0);

    public static Location? Place(TownCatalog towns, ChannelEntry channel, int level, IReadOnlySet<int> completed) =>
        Decide(towns, channel, level, completed).Spot;

    internal static Decision Decide(TownCatalog towns, ChannelEntry channel, int level, IReadOnlySet<int> completed)
    {
        if (Target(channel.Type, channel.Group) is not var (town, area))
            return new(null, "no-proven-town");
        if (channel.Type == FiendwarType && level < 95) return new(null, "admission-level-required");
        // etc/enterablespecialchannel.etc 按频道键写入场任务；只对与分组同名的键生效（当前 fiendwar=8672、prey=8935）。
        if (towns.SpecialChannelQuests.TryGetValue(GroupName(channel.Group), out int channelQuest) && !completed.Contains(channelQuest))
            return new(null, "channel-quest-required");
        return DecideArea(towns, town, area, level, completed);
    }

    // 指定区域的落点判定（目录、PVF 等级/任务准入、门口可站），不含频道分组映射与频道入场任务。
    internal static Decision DecideArea(TownCatalog towns, byte town, byte area, int level, IReadOnlySet<int> completed)
    {
        if (!towns.Areas.TryGetValue((town, area), out var definition))
            return new(null, "town-not-in-catalog");
        var probe = new Location(town, area, 0, 0);
        string admission = towns.DestinationAdmission(probe, level, completed);
        if (admission != "ready")
            return new(null, "admission-" + admission);
        // 频道城镇的赛丽亚房间特异形态（Gate_Seria 变体：卢克32/0、漩涡57/0、普雷59/0、安徒恩19/0、圣者之鸣号17/0、
        // 魔兽51/0、五陵117/0 等）与共享房间共用同一套房间坐标系：它们都 [import script] Common/Gate_Seria.map，
        // 可走区含同一条 362 152 155 220，(450,234) 在其中。区域自己的 [gate] 是 474,234（偏右 24px），
        // Gate_Prey 甚至没有 [gate]（会退到门口矩形）。因此房间形态由目标区域 id 决定、落点坐标统一复用共享房间
        // towns.Room 的 x/y，让角色站在房间正中；只有确实可站时才采用，仍保持原有的可站核对。
        if (definition.Map(completed).IsRoom)
        {
            var center = towns.Room with { Town = town, Area = area };
            if (towns.IsPosition(center, completed))
                return new(center, "room-center");
        }
        if (definition.Gate is { } gate && towns.IsPosition(gate, completed))
            return new(gate, "area-gate");
        if (towns.Entrance(towns.Room, probe, completed) is { } entrance && towns.IsPosition(entrance, completed))
            return new(entrance, "room-entrance");
        if (towns.InitialReturn.Town == town && towns.InitialReturn.Area == area && towns.IsPosition(towns.InitialReturn, completed))
            return new(towns.InitialReturn, "initial-return");
        var map = definition.Map(completed);
        foreach (var link in map.Links.Where(link => link.Gate.Door).OrderBy(link => link.Town == town ? 0 : 1).ThenBy(link => link.Town).ThenBy(link => link.Area))
        {
            if (towns.Entrance(new(link.Town, link.Area, 0, 0), probe, completed) is { } door && towns.IsPosition(door, completed))
                return new(door, "neighbor-door");
            // 邻居是房间式区域时，它对回的门常是零尺寸标记（67/1 回 67/0 的 581,138 不在门矩形 581,139 内），
            // Entrance 的“标记优先”给不出可站落点，循环会越到更远的邻居而落错位置。只在这一条明确的房间邻居上
            // 改取本区一侧门矩形中心；TownCatalog.Entrance 与普通地图的门口判定不受影响（Issue #833）。
            if (towns.IsRoom(new(link.Town, link.Area, 0, 0), completed))
            {
                int x = link.Gate.X + link.Gate.Width / 2, y = link.Gate.Y + link.Gate.Height / 2;
                if (x is >= 0 and <= ushort.MaxValue && y is >= 0 and <= ushort.MaxValue)
                {
                    var center = new Location(town, area, (ushort)x, (ushort)y);
                    if (towns.IsPosition(center, completed))
                        return new(center, "room-door-center");
                }
            }
        }
        // 频道专属区域可能既没有 [gate]，也没有通往共享房间的门；此时按地图首块可走矩形中心落点。
        if (towns.Spawn(probe, completed) is { } spawn)
            return new(spawn, "map-spawn");
        return new(null, "no-standable-door");
    }

    // 原生换频道是否保留本地城镇快照。ARAD 01714512/01715512 只在 01EB5AF0(新频道) 为真时调用 02906330 记录快照，
    // 01EB5AF0 要求新旧频道在 vt+0x14/0x28/0x30/0x34/0x38/0x3C/0x40/0x44/0x48/0x4C/0x60/0x64/0x6C/0x78 上逐项一致；此处建模已证的频道差异。
    // 不记快照时 023E11AF 的 124 恢复也因 028FB500 为假而跳过，ACK4 直接按服务端城镇入城，应走普通选角落点和包序。
    // 服务端不保存旧频道：存档位于某谓词频道的落点城镇即视为旧频道可能是该类型；落点城镇不是频道专属城镇时（安徒恩 19 等）
    // 旧频道也可能是普通频道。只要任一候选旧类型与新频道谓词一致就按保留快照处理——服务端保留原位置而客户端实际入服务端城镇只是
    // 不换城，反过来服务端改落点而客户端按快照留在原城，会让客户端随后按原城请求移动被 route-not-in-pvf/room-return-mismatch 拒绝。
    internal static bool ClientKeepsTownSnapshot(TownCatalog? towns, ChannelEntry? channel, Location position)
    {
        if (position.Town == BeastChannel.Town || BeastChannel.IsEntry(channel))
            // 与客户端type40清快照规则配套，每次选角/换频道均重新进入共享房间。
            return false;
        if (IsRaidInstanceArea(position)) return false;
        if (channel is null)
            return position.Town != EvildomWarChallengeTown;
        if (channel.Type == SpecialAreaType) return false;
        if (!AllowsFiendwarTown(channel, position.Town)) return false;
        if (!AllowsEvildomWarChallengeTown(channel, position.Town)) return false;
        if (channel.Type == FiendwarType && position.Town != FiendwarTown) return false;
        // 决斗城镇有普通地图连接，不能据此把它当作普通频道快照；没有频道历史时按实际地区区分。
        if (IsPvpType(channel.Type)) return position.Town == 10;
        if (position.Town == 10) return false;
        var candidates = PredicateChannels.Where(bound => Target(bound.Type, bound.Group) is var (town, _) && position.Town == town)
            .Select(bound => SnapshotPredicates(bound.Type)).ToList();
        if (!IsRaidOnlyTown(position.Town) &&
            (candidates.Count == 0 || towns is null || !IsChannelBoundTown(towns, position.Town)))
            candidates.Add(SnapshotPredicates(OrdinaryType));
        return candidates.Contains(SnapshotPredicates(channel.Type));
    }

    // 只能经频道进入的城镇：本城区域的门口都不出城，其他城镇和赛丽亚房间传送门也不进来（最后防线 115 另写 [disable save point]）。
    // 这类落点不覆盖原返回地区，离开频道后仍按原地区回到普通城镇。
    internal static bool IsChannelBoundTown(TownCatalog towns, byte town)
    {
        if (town == BeastChannel.Town) return true;
        var own = towns.Areas.Values.Where(area => area.Town == town).ToArray();
        static IEnumerable<Link> Links(TownArea area) => area.Phases.Prepend(area.Default).SelectMany(map => map.Links);
        return own.Length > 0 && own.All(area => Links(area).All(link => link.Town == town)) &&
            towns.Areas.Values.Where(area => area.Town != town).All(area => Links(area).All(link => link.Town != town)) &&
            towns.RoomPortals.All(portal => portal.Town != town);
    }

    // 帝国竞技场48、再战魔界62的出口由客户端触发“返回之前频道”，资源里的出城连接不能当作普通街区连接。
    // 两个准备场景与频道专属城镇一样保留进入前的普通返回地区。
    // 共享房间的返回地区只能落在普通地区：频道起始城镇（只能经频道进入的城镇与安徒恩直达战舰）的街区不参与，
    // 进入或城内切图一律沿用进入前的返回地区，避免战舰 19/1 被当成普通频道赛丽亚房间的出口（#740 回归）。
    internal static bool PreservesRoomReturn(TownCatalog towns, byte town) =>
        town is AntonTown or LegacyRetiredTown or PvpTown or XianVillageTown or EvildomWarChallengeTown or 48 or 62 ||
        IsRaidOnlyTown(town) || IsChannelBoundTown(towns, town);

    // 卢克频道与普通频道共用32/3入口：团队频道进出该城镇不能覆盖普通返回地区，普通频道仍允许记住32/3。
    internal static bool PreservesRoomReturn(TownCatalog towns, Location position, int? channelType = null) =>
        channelType == 32 && position.Town == 32 || IsRaidInstanceArea(position) || PreservesRoomReturn(towns, position.Town);

    // 选角与城镇切图共用同一返回地区清理规则。旧存档中的团本街区不能继续被当作普通房间出口；
    // 只有共享普通用途的卢克32/3保留合法记忆，丢失的普通来源由共享房间默认地区恢复。
    internal static Location? OrdinaryRoomReturn(Location? saved) => saved is
        { Town: AntonTown or XianVillageTown or FiendwarTown or PreyRaidTown or EvildomWarChallengeTown } ||
        saved is not null && IsRaidInstanceArea(saved) ? null : saved;

    static string GroupName(string group) => group.Trim().TrimStart('[').TrimEnd(']');

    // 频道 10（[granfloris]）是主游戏入口，普通名册选角仍按角色与入城合同出生共享房间 38/1，不在这里落点。
    // 分组对应的是带 [dungeon gate] 的区域，或 channeluiinfo 城镇号已在目录中的特殊类型。没有这两者的分组不落点。
    static (byte Town, byte Area)? Target(int type, string group)
    {
        // 03B876C0的0x40独立返回124；门口由124自己的目录求取，分组不能让它退回54的67。
        if (type == EvildomWarChallengeType)
            return (EvildomWarChallengeTown, 1);
        if (type == DplPveType)
            return (DplPveTown, 1);
        var name = GroupName(group);
        if (BeastChannel.IsEntry(type, group)) return (BeastChannel.Town, 1);
        if (type == BeastChannel.Type || name.Equals("beast", StringComparison.OrdinalIgnoreCase)) return null;
        if (type == 23)
            return (19, 0);
        if (IsPvpType(type))
            return (10, 0);
        if (type == 18)
            return (15, 0);
        if (type == 26)
            return (17, 0);
        if (type == 11)
            // 异界沿原船尾；远古与圣者之鸣号频道一致，先落赛丽亚房间 17/0，出门经甲板 17/1、船头 17/3 走到镇魂曲大厅 17/5。
            // 不直接落 17/5：17/5 自身只有回船头与本地 -1 -1 副本门两行，直接落点会跳过赛丽亚房间。
            return name switch { "impossible" or "crack" => (17, 2), "ancient" => (17, 0), "deathtower" => (38, 5), _ => null };
        // 再战频道直接进入准备场景；仍由当前PVF校验落点，不依赖共享房间出门。
        // 当前PVF town62 Stadium.twn 区域0及map的enter tagdungeon入口；等级/任务继续由Decide校验。
        if (type == 53)
            return (62, 0);
        // ARAD 03EFBB3E/43绑定CHANNEL_DNF_TAG_TOURNAMENT=39；正式PVF城镇48及贝雅特丽齐商店。
        if (type == 39)
            return (48, 0);
        return name switch
        {
            "elven_guard" => (38, 0),
            "sky_catle" => (40, 3),
            "behemoth" => (40, 4),
            "Alfhlyra" => (41, 2),
            "Noirpera" => (42, 3),
            "Charnak" => (43, 1),
            "north_myre" => (39, 5),
            "metro" => (30, 2),
            "timedoor" => (12, 0),
            "powerstation" => (14, 2),
            "Abnoba" => (46, 6),
            "Meltdown" => (46, 5),
            "FallsToTheSky" => (46, 4),
            // 0区固定为Before图；正式街道1区按任务切换地图，才能保留6356完成后的乔斯拉。
            "harlem" or "east harlem" => (54, 1),
            "luke_raid" => (32, 0),
            "sainthorn" => (17, 0),
            // 原生03B876C0对0x2D返回57；57/1摆放可创建攻坚队的624，57/2为625候战。
            // 普通115/1的400000039仅有仓库，DGN400000016不属于漩涡团队。
            "fiendwar" when type == FiendwarType => (FiendwarTown, 0),
            // 魔界大战：任务 talisman_00「[护石]未知的石头」写“该任务只能在魔界大战频道完成”，交任务 NPC 100000149 莫妮卡只摆在
            // town 67 TheEvildomWar_P.twn（艾尔丁纪念馆）区域 1；67 没有其他城镇或传送门进入，三个区域 need level 95、无任务。
            // 区域 0 的 [gate] 474 234 是独立标签，TownCatalog 不读；67/0 又导入 gate_seria.map 是房间式区域，
            // 落进去客户端还要再走一次门才进广场（Issue #833）。因此落点改为 67/1，由 Decide 取 67/0 一侧 656,154 的门口中心。
            "evildom_war" => (67, 1),
            // 普雷·伊希斯攻坚战：etc/raid/prey/prey.etc [WAITING ROOM] 59 2；town 59 Prey_raid.twn（灰色墓地）区域 0..5 均 need level 95，
            // 区域 0 为 Gate_Prey.map（与 67/0 同为门口图）。59/0 与 59/2 均经 PreyChannelTests 资源测试可站，按用户决定取 59/0。
            "prey" => (PreyRaidTown, 0),
            // 五陵：town.lst 117 chn_Teaching_xian.twn 的 [name] 为`五陵`，与名称键 chn_channel_info_055=`五陵` 同名。
            // 区域 0 的 [gate] 474 234 落在 chn_Gate_xian.map——它是 Common/Gate_Seria.map 桩图，唯一出门通往 1/1（银色村庄大街），
            // 进不了 117 其他区域，所以不能当落点。区域 1 chn_fiendwar_xian_start.map（need level 17）是五陵入口图：
            // [town movable area] 里 1045 163 50 100 38 1 回赛丽亚房间、340 341 100 50 117 2 进五陵主城（NPC 云珂等在 117/2）。
            // ui/warpgate/warpgate.xui 的五陵入口同样写 townIndex 117 areaIndex 1（clearQuest 8927）。117 区域 4 连入遗迹城镇，不是频道专属城镇。
            "xian_village" => (117, 1),
            // 勇士对决：town.lst 119 dnfaos.twn；区域 0 的 Gate_dnfaos.map 在 Script.pvf 里不存在（Decide 报 admission-map-resource-missing），
            // 改取区域 1（need level 95），经 Decide 得邻门落点 270,148。
            "dnfaos_free" or "dnfaos_rank" => (119, 1),
            _ => null
        };
    }
}
