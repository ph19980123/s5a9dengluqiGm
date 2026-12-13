namespace DfoServer.Network.Builders;

internal static class RaidPackets
{
    // ACK664 CREATE_RAID：客户端处理器 02343D80（0234A07A 经 028F8C30 注册）。公共 ACK 前缀 success:u8；失败追加 error:u16（[ebp+0x10]）。
    // 失败码 → dstr：3→32059、7→32061、0x13→32060、0x29→32056、0x2E→32057、0x30→32058、0x9F→281、0xA6→72874、0xDD→69004、0xDC→69003、
    // 0x22→75475、1→67067、0xF6→25178、0x75→32129（0xD9/0xF7 带格式参数）；证据 evidence/raid-create-flow-static-20261021.txt。
    // 成功体 u32 团本 id 交 01DDC920 写 [062EF51C]+4；01DC72F0 再用它经 01DC7260 在 +0x4C 记录表里按记录 [+0]（0x24E/0x24F 的 u32 key）查找，
    // 所以成功前必须已有同 key 的团本记录（先发 0x24E）。01DDC920 在旧值已不是 -1 时直接返回，重复设置无副作用。
    // dstr 32060「抱歉， 当前状态下无法入场。」：服务端尚无团本实例时的中立拒绝。
    internal const ushort CreateUnavailable = 0x13;

    public static byte[] CreateFailure(ushort error = CreateUnavailable) => [0, (byte)error, (byte)(error >> 8)];

    // NOTI835 023AB84E/023AB85C/023AB86C 读 key:u32, unknown:u8, unknown:u16。自动 668 不使用尾部，写 0 只为对齐 7B，不表示已证业务值。
    public static byte[] DisconnInfo(uint key) => [(byte)key, (byte)(key >> 8), (byte)(key >> 16), (byte)(key >> 24), 0, 0, 0];

    public static byte[] CreateSuccess(uint key) => [1, (byte)key, (byte)(key >> 8), (byte)(key >> 16), (byte)(key >> 24)];

    // ACK665 LEAVE_RAID（02344640，0234A08D 注册）：成功读 u8 强退标志（非 0 弹 dstr 46791「已经强制退出攻坚队。」），
    // 之后关窗 0xAC/0xAE，01DD9150 经 01DD6BE0 删除"我的团本"记录并把 [062EF51C]+4 置 -1；不再读任何字段。
    public static readonly byte[] LeaveSuccess = [1, 0];

    // ACK666 START_RAID（023441F0，0234A0B3 注册）：结果≠0 不读字段；结果 0 读 u16 码：0x13→65066「当前状态下， 无法开始攻坚战。」、
    // 8→49075「只有攻坚队长才能开始。」、0x16→49077「攻坚队要求的最低人数不足， 无法开始。」（0x11/0xD9 另带 u32 n + n×u32，不用）。
    // 安徒恩提交后的成功只写公共01；其余未接入类型仍使用本版中立拒绝。
    internal const ushort StartUnavailable = 0x13, StartNotLeader = 8, StartTooFewMembers = 0x16;

    public static byte[] StartFailure(ushort error) => CreateFailure(error);

    // ACK667 SET_RAID_WAITING（023449F0，0234A0A0 注册）：成功不读字段；失败 u16 码：0x13→49080「已经加入了攻坚队。」、
    // 0x12→49081「已经添加到攻坚队的待机列表。」、0xDC→69003 每日、0xDD→69004 每周（次数上限，未接入）。
    internal const ushort WaitingInRaid = 0x13, WaitingAlready = 0x12;
    public static readonly byte[] WaitingSuccess = [1];

    // ACK670 MODIFY_RAID_INFO（0233CF90，注册表 0x29E）：成功不读字段；失败 u16 码：8→65095「只有攻坚队队长可以使用。」、
    // 0x13→32057「抱歉， 不存在该攻坚队。」、0x9F→281「包含无法使用的文字」并重开建队窗（不用）。
    internal const ushort ModifyNotLeader = 8, ModifyNoRaid = 0x13;
    public static readonly byte[] ModifySuccess = [1];

    // NOTI591 op1（023C88F0）：只读key/op，删除招募记录。
    public static byte[] RemoveRecord(uint key) => Build(writer => { writer.Write(key); writer.Write(1u); });

    // NOTI 0x24F RAID_MODIFY op2（023C8937）：u32 key, u32 2, 整条记录（01DD08E0，与 0x24E 记录同形、无尾 u8）；只更新已有记录，不存在即丢弃。
    public static byte[] UpdateRecord(uint key, byte[] title, byte raidType, ushort leader, byte[] leaderName, byte leaderSquad = 0,
        byte state = 0, byte phase = 0, bool canStart = false, bool guide = false, byte recruitRoles = 7, byte leaderPreyPosition = 0,
        ushort leaderPreyLocation = 0, RaidCaptain? captain = null) => Build(writer =>
    {
        writer.Write(key);
        writer.Write(2u);
        WriteRecord(writer, key, title, raidType, leader, leaderName, leaderSquad, state, phase, canStart, guide, recruitRoles, leaderPreyPosition,
            leaderPreyLocation, captain);
    });

    // ACK658 RAID_ENTRY_COST_INFO（0233C3E0，0234A067 注册）：成功直接返回，不读字段；失败才走 01DC6600。
    public static readonly byte[] EntryCostSuccess = [1];

    // 0239B460：i32行数，u16角色、u8状态、i16库存数量；01DDB5ED的状态2停止库存变化探测。
    public static byte[] EntryCosts(IReadOnlyList<DfoServer.Game.Raids.RaidCostStatus> rows) => Build(writer =>
    {
        writer.Write(rows.Count);
        foreach (var row in rows) { writer.Write(row.Character); writer.Write(row.State); writer.Write(row.Count); }
    });

    // 参考服建团/同意申请后紧跟的 0256：i32 人数 + 每人 (u16 角色, u8 状态, i16 数量)。
    // 抓包样本：建团 9B（1 人、状态与数量 0），同意后 14B（2 人）。本服暂不扣票，数量写 0。
    public static byte[] EntryCostRows(IReadOnlyList<ushort> characters) => Build(writer =>
    {
        writer.Write(characters.Count);
        foreach (var character in characters) { writer.Write(character); writer.Write((byte)0); writer.Write((short)0); }
    });

    // 02396E08..02396E59：两个u8，分别安装记录+28/+30；phase0的state2进入安徒恩首阶段启动演出。
    public static byte[] Started(byte phase) => [2, phase];

    // 字符串线格式（03BE25F0）：u32 字节长 + L 字节；L==0 或 >= 上限时客户端不消费字节并用缺省文本（dstr 669「没有名字」）。
    public const int TextLimit = 0x100;

    // 成员块（01DCF570，记录 +0x38 与成员表 +0xC8 每项 0x8C 字节）读序：
    // u16 +0x00 角色号（START_RAID 01DC7Cxx 要求队长块 +0x00 == 0643A52C；0643A52C 由 ACK4 SELECT_CHARACTER 023415C0 第 9 字节 u16 写入，
    //   服务端 TownPackets.Select 写的是 Character.Id）；成员窗口 02177872/0217788A 也只按这个 u16 找角色对象取等级/名字/职业。
    // u8 +0x04；str(0x100) +0x08（缺省 dstr 669「没有名字」，写角色名）；u8 +0x28；u8 +0x2C；u8 +0x2D；u8 +0x2E；u32 +0x30；u8 +0x34；u8 +0x35；
    // u8 +0x38；u32 +0x3C；u16 +0x40；u32 X；u8 丢弃；str(0x11) +0x44；u8 +0x64；u16 +0x66；u32 +0x68；u32 m + m×(u32,u32)；
    // u8 +0x80；u32 +0x84；u8 +0x81；u16 +0x88；u8 +0x8A。
    // 02178237读取+0x38并以7AFA格式显示个人当前阶段通关数；其余未证字段保持0。
    public static void WriteMember(BinaryWriter writer, ushort character, byte[] name, byte squad = 0, byte clearCount = 0, byte preyPosition = 0,
        ushort preyLocation = 0, IReadOnlyDictionary<(ushort Character, int Dungeon), uint>? preyRetryDeadlines = null,
        RaidCaptain? captain = null, bool withEquipment = false)
    {
        // 记录/名册里的成员块在参考服是「带装备外观」的 130B（9 件穿戴时）；我们原来只写 57B（装备条目数 0）。
        // 建团时只有一个团长块，暴露不出来；同意申请时第一次出现"非团长成员块"，按短布局写会让客户端读串位。
        // withEquipment=true 时把职业/等级/装备摘要一起写进去，布局与队长块一致。
        writer.Write(character);
        writer.Write((byte)0);
        WriteText(writer, name, TextLimit);
        writer.Write(captain?.Job ?? (byte)0);    // +0x28
        writer.Write(captain?.Grow ?? (byte)0);   // +0x2C
        writer.Write(squad);                      // +0x2D 由0216CCBD/021747xx按界面分队比较
        writer.Write((byte)0);
        writer.Write(captain?.Level ?? (byte)0);  // +0x30 等级，客户端按 u8 读
        writer.Write(new byte[3]);
        writer.Write((ushort)0);             // +0x34 +0x35
        writer.Write(clearCount);            // +0x38，原生u8通关数
        writer.Write(0u);                    // +0x3C
        writer.Write((ushort)0);             // +0x40
        writer.Write(0u);                    // X
        writer.Write((byte)0);               // 丢弃
        writer.Write(0u);                    // str(0x11) +0x44，L=0
        writer.Write(preyPosition);          // +0x64，普雷分队*10+座次，0表示未编队。
        writer.Write(preyLocation);          // +0x66，原生u16当前地点，与+0x64编队位置独立。
        writer.Write(0u);                    // +0x68
        if (withEquipment)
        {
            var equipment = captain?.Equipment;
            writer.Write(checked((uint)(equipment?.Count ?? 0))); // +0x6C 装备条目数
            if (equipment is not null)
                foreach (var row in equipment) { writer.Write(row.Slot); writer.Write(row.ItemId); }
        }
        else
        {
            var retries = preyRetryDeadlines?.Where(row => row.Key.Character == character).OrderBy(row => row.Key.Dungeon).ToArray();
            writer.Write(checked((uint)(retries?.Length ?? 0))); // +0x6C，每个副本的绝对服务器秒到期时刻。
            if (retries is not null)
                foreach (var retry in retries) { writer.Write(checked((uint)retry.Key.Dungeon)); writer.Write(retry.Value); }
        }
        writer.Write((byte)0);               // +0x80
        writer.Write(0u);                    // +0x84
        writer.Write((byte)0);               // +0x81
        writer.Write((ushort)0);             // +0x88
        writer.Write((byte)0);               // +0x8A
    }

    // 队长块的职业/等级与「评分 + 装备外观摘要」。参考服 756（D:\dnf95-capture-raid2.pcap，174B）逐字节对照：
    // 成员块 53B 固定字段里 +0x0C=job、+0x0D=grow、+0x0E=squad、+0x10=level（u8，后三字节 0）、
    // +0x29=评分 u32、+0x2D=装备条目数 u32，随后条目数×(u32 槽位, u32 物品编号)，最后 9B 尾部。
    // 名册成员块（591）已按零值 58B 验收，故队长块单独写，不复用 WriteMember。
    internal readonly record struct RaidCaptain(byte Job, byte Grow, byte Level,
        IReadOnlyList<(uint Slot, uint ItemId)>? Equipment = null, uint Score = 0);

    // 记录（01DD08E0）：u32 key；str(0x100) 标题 +0x04；u8 +0x24 团本类型（01DDADC0 按 raid.lst 下标取脚本与 PHASE NAME）；
    // u8 +0x28；u8 +0x30 阶段下标（-1 当 0）；u32 +0x34；u8 +0xDC +0xDE +0xDF +0xE0 +0xE1 +0xE2 +0xE3 +0xE5 +0xE4；队长成员块 +0x38。
    // +0xE4低三位为输出/协同/辅助招募掩码，0216E580→0216E330回填勾选；未知字节保持0。
    public static void WriteRecord(BinaryWriter writer, uint key, byte[] title, byte raidType, ushort leader, byte[] leaderName, byte leaderSquad = 0,
        byte state = 0, byte phase = 0, bool canStart = false, bool guide = false, byte recruitRoles = 7, byte leaderPreyPosition = 0,
        ushort leaderPreyLocation = 0, RaidCaptain? captain = null)
    {
        writer.Write(key);
        WriteText(writer, title, TextLimit);
        writer.Write(raidType);
        writer.Write(state);                 // +0x28
        writer.Write(phase);                 // +0x30
        writer.Write(0u);                    // +0x34
        // +DC是CREATE_RAID +210的单人/引导模式；601会据此覆盖阶段，不得写入开战能力。
        // canStart仅保留内部构包调用兼容；人数检查由现有客户端补丁和服务端启动服务分别承担。
        writer.Write(guide ? (byte)1 : (byte)0);
        writer.Write(new byte[7]);           // +0xDE +0xDF +0xE0 +0xE1 +0xE2 +0xE3 +0xE5
        writer.Write(recruitRoles);         // +0xE4
        WriteLeader(writer, leader, leaderName, leaderSquad, leaderPreyPosition, leaderPreyLocation, captain);
    }

    // 记录里的队长块。字段宽度与顺序同 01DCF570 的成员块，只有 +0x29 起换成评分与装备摘要：
    // 参考服样本恒写 +0x17=2、+0x1B=40、+0x1D=1（四个样本同一角色，语义未闭合），与名册的零值不同。
    static void WriteLeader(BinaryWriter writer, ushort character, byte[] name, byte squad, byte preyPosition, ushort preyLocation,
        RaidCaptain? captain)
    {
        writer.Write(character);
        writer.Write((byte)0);
        WriteText(writer, name, TextLimit);
        writer.Write(captain?.Job ?? (byte)0);    // +0x0C 职业
        writer.Write(captain?.Grow ?? (byte)0);   // +0x0D 转职
        writer.Write(squad);                      // +0x0E 分队（同 WriteMember 的 +0x2D 语义）
        writer.Write((byte)0);
        writer.Write(captain?.Level ?? (byte)0);  // +0x10 等级，客户端按 u8 读
        writer.Write(new byte[3]);
        writer.Write((ushort)0);                  // +0x14
        writer.Write((byte)0);                    // +0x16 当前阶段通关数
        writer.Write(2u);                         // +0x17 参考服 756/24F 样本恒为2，含义未证
        writer.Write((ushort)40);                 // +0x1B 参考服样本恒为40，含义未证
        writer.Write(1u);                         // +0x1D 参考服队长行恒为1，含义未证
        writer.Write((byte)0);                    // +0x21
        writer.Write(0u);                         // +0x22
        writer.Write(preyPosition);               // +0x26 普雷分队*10+座次
        writer.Write(preyLocation);               // +0x27 普雷地点（2=攻坚团城镇内）
        writer.Write(captain?.Score ?? 0u);       // +0x29 评分，参考服样本均为0
        var equipment = captain?.Equipment;
        writer.Write(checked((uint)(equipment?.Count ?? 0))); // +0x2D 装备条目数
        if (equipment is not null)
            foreach (var row in equipment) { writer.Write(row.Slot); writer.Write(row.ItemId); }
        writer.Write((byte)0);                    // 尾部 9B 与名册成员块一致
        writer.Write(0u);
        writer.Write((byte)0);
        writer.Write((ushort)0);
        writer.Write((byte)0);
    }

    // NOTI 0x24F op0（参考服建团/名册变更专用）：key + u32 0 + 整条记录 + u8 人数 + 人数个成员块。
    // 抓包 dnf95-raidflow-20261118-150159：建团时只发这一帧（300B，两人 430B）再回 ACK664，全程没有 0x24E；
    // 成员加入/开战也用 op0 重投。缺了它客户端不建立本地团记录，表现就是建团窗口不出。
    public static byte[] Install(uint key, byte[] title, byte raidType, ushort leader, byte[] leaderName, byte leaderSquad = 0,
        byte state = 0, byte phase = 0, bool canStart = false, bool guide = false, byte recruitRoles = 7, byte leaderPreyPosition = 0,
        ushort leaderPreyLocation = 0, RaidCaptain? captain = null,
        IReadOnlyList<(ushort Character, byte[] Name, byte Squad)>? members = null,
        IReadOnlyDictionary<ushort, byte>? clearCounts = null, IReadOnlyDictionary<ushort, byte>? preyPositions = null,
        IReadOnlyDictionary<ushort, ushort>? preyLocations = null,
        IReadOnlyDictionary<(ushort Character, int Dungeon), uint>? preyRetryDeadlines = null,
        IReadOnlyDictionary<ushort, RaidCaptain>? captains = null) => Build(writer =>
    {
        writer.Write(key);
        writer.Write(0u);
        WriteRecord(writer, key, title, raidType, leader, leaderName, leaderSquad, state, phase, canStart, guide, recruitRoles,
            leaderPreyPosition, leaderPreyLocation, captain);
        WriteMembers(writer, members ?? [], clearCounts, preyPositions, preyLocations, preyRetryDeadlines, captains);
    });

    // NOTI 0x24E RAID_LIST（023CAE20）：u32 n；n × { 记录 ; u8 人数 → 记录+0xC4 }；重复 key 不覆盖旧记录。
    // 行尾这个 u8 是**团内人数**（023CAEA9 `mov [esi+0xC4], dl`）；写 0 会让客户端「参加攻坚队」在
    // 01DDCC40 的 `members == 0` 处静默 return（不弹字、不发 C2S10），只有从列表里点申请才走另一条路。
    public static byte[] RaidList(uint key, byte[] title, byte raidType, ushort leader, byte[] leaderName, byte leaderSquad = 0,
        byte state = 0, byte phase = 0, bool canStart = false, bool guide = false, byte recruitRoles = 7, byte leaderPreyPosition = 0,
        ushort leaderPreyLocation = 0, RaidCaptain? captain = null, byte members = 0) => Build(writer =>
    {
        writer.Write(1u);
        WriteRecord(writer, key, title, raidType, leader, leaderName, leaderSquad, state, phase, canStart, guide, recruitRoles, leaderPreyPosition,
            leaderPreyLocation, captain);
        writer.Write(members);
    });

    // NOTI 0x24F RAID_MODIFY op3（023C897B）：u32 key, u32 3, u8 M, M × 成员块（01DD7420）。key 频道/服务器与当前一致时
    // 01DDC920(key) 设为我的团本并 2E23A40 开窗（实机 23:07 M=0 已开窗），随后 01DD4780(1) 刷新。
    public static byte[] OpenWithMembers(uint key, IReadOnlyList<(ushort Character, byte[] Name)> members) => Build(writer =>
    {
        if (members.Count > byte.MaxValue) throw new InvalidDataException("成员数超过 u8");
        writer.Write(key);
        writer.Write(3u);
        writer.Write((byte)members.Count);
        foreach (var (character, name) in members) WriteMember(writer, character, name);
    });

    public static byte[] OpenWithSquads(uint key, IReadOnlyList<(ushort Character, byte[] Name, byte Squad)> members,
        IReadOnlyDictionary<ushort, byte>? clearCounts = null, IReadOnlyDictionary<ushort, byte>? preyPositions = null,
        IReadOnlyDictionary<(ushort Character, int Dungeon), uint>? preyRetryDeadlines = null,
        IReadOnlyDictionary<ushort, ushort>? preyLocations = null,
        IReadOnlyDictionary<ushort, RaidCaptain>? captains = null) => Build(writer =>
    {
        writer.Write(key); writer.Write(3u);
        WriteMembers(writer, members, clearCounts, preyPositions, preyLocations, preyRetryDeadlines, captains);
    });

    public static byte[] RaidListBatch(IReadOnlyList<(uint Key, byte[] Title, byte Type, ushort Leader, byte[] Name, byte Squad, bool CanStart, byte RecruitRoles)> rows,
        IReadOnlySet<uint>? guides = null, IReadOnlyDictionary<uint, byte>? leaderPreyPositions = null,
        IReadOnlyDictionary<uint, RaidCaptain>? captains = null, IReadOnlyDictionary<uint, ushort>? leaderPreyLocations = null) => Build(writer =>
    {
        writer.Write((uint)rows.Count);
        foreach (var row in rows)
        {
            WriteRecord(writer, row.Key, row.Title, row.Type, row.Leader, row.Name, row.Squad, canStart: row.CanStart, guide: guides?.Contains(row.Key) == true,
                recruitRoles: row.RecruitRoles, leaderPreyPosition: leaderPreyPositions?.GetValueOrDefault(row.Key) ?? 0,
                leaderPreyLocation: leaderPreyLocations?.GetValueOrDefault(row.Key) ?? 0, captain: captains?.GetValueOrDefault(row.Key));
            writer.Write((byte)0);
        }
    });

    // NOTI756/023CAEF0：三个u32，随后逐条完整记录、u8人数及人数个u8；尾无额外正文。
    // 记录里必须带队长等级/职业与「评分 + 装备外观摘要」：参考服 174B 样本（团名 RAIDAB、Lv95、9件穿戴）逐字节对齐，
    // 缺这段时客户端整行解析失败，表现为搜不到自己的团、邀请按钮不亮、同意申请报「对方已退出游戏」。
    // states 与 591/op2 使用同一投影（RaidProjection.DisplayState）：记录 +0x28 就是客户端画
    // 「招募中/进行中/已结束」的那个字段（`01DD08E0` 解析、`0F01` 之后的列表行按它取状态），
    // 756 不写它时已开战的团只能显示成 state0。参考服 ref9 1053.710 开战即用 591/op2 写 state1。
    public static byte[] SearchResults(uint total, uint offset,
        IReadOnlyList<(uint Key, byte[] Title, byte Type, ushort Leader, byte[] Name, byte Squad, bool CanStart, byte Members, byte RecruitRoles)> rows,
        IReadOnlySet<uint>? guides = null, IReadOnlyDictionary<uint, byte>? leaderPreyPositions = null,
        IReadOnlyDictionary<uint, RaidCaptain>? captains = null, IReadOnlyDictionary<uint, ushort>? leaderPreyLocations = null,
        IReadOnlyDictionary<uint, byte>? states = null) => Build(writer =>
    {
        writer.Write(total); writer.Write(offset); writer.Write((uint)rows.Count);
        foreach (var row in rows)
        {
            WriteRecord(writer, row.Key, row.Title, row.Type, row.Leader, row.Name, row.Squad,
                state: states?.GetValueOrDefault(row.Key) ?? 0, canStart: row.CanStart, guide: guides?.Contains(row.Key) == true,
                recruitRoles: row.RecruitRoles, leaderPreyPosition: leaderPreyPositions?.GetValueOrDefault(row.Key) ?? 0,
                leaderPreyLocation: leaderPreyLocations?.GetValueOrDefault(row.Key) ?? 0, captain: captains?.GetValueOrDefault(row.Key));
            writer.Write(row.Members);
            writer.Write(new byte[row.Members]); // 逐成员附加状态尚未恢复，保持未知零值，不冒充准备或通关资格。
        }
    });

    // 02349A20成功：mode0读记录，mode1读成员，mode2两者；21失败仍读mode/key。
    public static byte[] Information(byte mode, uint key, byte[] title, byte type, ushort leader, byte[] name,
        IReadOnlyList<(ushort Character, byte[] Name, byte Squad)> members, byte state = 0, byte phase = 0, bool canStart = false, bool guide = false,
        IReadOnlyDictionary<ushort, byte>? clearCounts = null, byte recruitRoles = 7, IReadOnlyDictionary<ushort, byte>? preyPositions = null,
        IReadOnlyDictionary<ushort, ushort>? preyLocations = null,
        IReadOnlyDictionary<(ushort Character, int Dungeon), uint>? preyRetryDeadlines = null, RaidCaptain? captain = null) => Build(writer =>
    {
        if (mode > 2) throw new InvalidDataException("团本查询mode错误");
        writer.Write((byte)1); writer.Write(mode); writer.Write(key);
        if (mode is 0 or 2) WriteRecord(writer, key, title, type, leader, name, members.Single(m => m.Character == leader).Squad, state, phase, canStart, guide, recruitRoles,
            preyPositions?.GetValueOrDefault(leader) ?? 0, preyLocations?.GetValueOrDefault(leader) ?? 0, captain);
        if (mode is 1 or 2) WriteMembers(writer, members, clearCounts, preyPositions, preyLocations, preyRetryDeadlines);
    });

    public static byte[] InformationFailure(byte mode, uint key) => Build(writer =>
    {
        writer.Write((byte)0); writer.Write((ushort)21); writer.Write(mode); writer.Write(key);
    });

    // captains 提供时按「带装备外观」的成员块写（与参考服 op0/op3 一致：9 件穿戴 = 130B/人）。
    static void WriteMembers(BinaryWriter writer, IReadOnlyList<(ushort Character, byte[] Name, byte Squad)> members,
        IReadOnlyDictionary<ushort, byte>? clearCounts = null, IReadOnlyDictionary<ushort, byte>? preyPositions = null,
        IReadOnlyDictionary<ushort, ushort>? preyLocations = null,
        IReadOnlyDictionary<(ushort Character, int Dungeon), uint>? preyRetryDeadlines = null,
        IReadOnlyDictionary<ushort, RaidCaptain>? captains = null)
    {
        writer.Write(checked((byte)members.Count));
        foreach (var member in members) WriteMember(writer, member.Character, member.Name, member.Squad,
            clearCounts?.GetValueOrDefault(member.Character) ?? 0, preyPositions?.GetValueOrDefault(member.Character) ?? 0,
            preyLocations?.GetValueOrDefault(member.Character) ?? 0, preyRetryDeadlines,
            captains is null ? null : captains.GetValueOrDefault(member.Character), withEquipment: captains is not null);
    }

    // 023A1070/023A12D0：服务器和频道取本地全局，不在本消息中重复写入。
    // 逐项格式由 023A1070 的循环确定：u16 角色、u8 类型（存 +4），再读 schema 0x62EE384、0x62EE378 各一字节（存 +8/+9）。
    // 只写 u16+u8 会让客户端把下一项的字节当成这两个字段并在最后越包读取（2026-11-26 实机闪退）。
    // 这两个 schema 字段在我们的待机记录里没有对应状态源（RaidWaiting 只有角色和类型），按参考实现保留 0。
    public static byte[] WaitingList(IReadOnlyList<(ushort Character, byte Type)> members) => Build(writer =>
    {
        writer.Write(checked((ushort)members.Count));
        foreach (var member in members)
        { writer.Write(member.Character); writer.Write(member.Type); writer.Write((byte)0); writer.Write((byte)0); }
    });

    public static byte[] WaitingChanged(ushort character, byte type, bool added) => Build(writer =>
    {
        writer.Write(added ? (byte)0 : (byte)1); writer.Write(character);
        if (added) writer.Write(type);
    });

    // 非PVP场景的 mode10/mode15：参考服抓包
    //   mode=10 申请：NOTI7 17B = character u16 + mode + peer u32 + 疲劳 u16 + 复活币 u16 + 客户端自带 u16 + 抗魔 u32
    //   mode=15 邀请：NOTI7  9B = character u16 + mode + peer u32 + u16 0xFFFF
    // NOTI8 只消费共同 7B 前缀，不带尾部。
    public static byte[] Peer(ushort character, uint peer, bool invite, ushort fatigue = 0, ushort reviveCoins = 0,
        ushort extra = 0, uint antiMagic = 0, byte mode = 10) => Build(writer =>
    {
        writer.Write(character); writer.Write(mode); writer.Write(peer);
        if (!invite) return;
        if (mode == 15) { writer.Write((ushort)0xFFFF); return; }
        writer.Write(fatigue); writer.Write(reviveCoins); writer.Write(extra); writer.Write(antiMagic);
    });

    static void WriteText(BinaryWriter writer, byte[] text, int limit)
    {
        if (text.Length >= limit) throw new InvalidDataException("团本字符串超过客户端上限");
        writer.Write((uint)text.Length);
        writer.Write(text);
    }

    static byte[] Build(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream)) write(writer);
        return stream.ToArray();
    }

    public readonly record struct WeeklyClear(byte RaidType, uint DailyUsed, uint WeeklyUsed);

    // ACK891的0233CEC0读取key/团长/成员数及三个未使用尾字节；01DDCC40用成员数比较团容量。
    public static byte[] CheckedUser(DfoServer.Game.Raids.RaidParty? party) => Build(writer =>
    {
        writer.Write((byte)1);
        writer.Write(party?.Key ?? 0u);
        writer.Write(party?.Leader ?? (ushort)0);
        writer.Write(checked((byte)(party?.Members.Length ?? 0)));
        writer.Write(new byte[3]);
    });

    // 023B5840、023ADD80：单成员增量与完整活动状态快照。
    public static byte[] MemberState(ushort character, bool inactive) => Build(writer =>
    { writer.Write(character); writer.Write(inactive ? (byte)1 : (byte)0); });

    public static byte[] MemberStates(DfoServer.Game.Raids.RaidParty party) => Build(writer =>
    {
        writer.Write((uint)party.Members.Length);
        foreach (var member in party.Members.OrderBy(member => member.Slot))
        { writer.Write(member.Actor.Character); writer.Write(member.Inactive ? (byte)1 : (byte)0); }
    });

    // NOTI 0x5A6 RAID_WEEKLY_CLEAR_INFO（ARAD 01DD61C0）：先清空团本管理器 [062EF51C]+0x234 表，再读
    //   u8 n；n × { u8 团本类型, u32 a, u32 b, u8 m；m × { u8, u32, u32 } }，按类型写入 {a, b, 子表}。
    // 01DCBE90(type, 0/1) 取 a/b（缺项返回 -1）；01711690 显示每日 (1-a)/1、每周 (WEEKLY CLEAR COUNT-b)/WEEKLY CLEAR COUNT，
    // 所以 a/b 是已用次数。缺项时 -1 显示成 2/1 与 3/2。子表 m 的含义未证明，固定写 0。
    public static byte[] WeeklyClearInfo(IReadOnlyList<WeeklyClear> rows)
    {
        if (rows.Count > byte.MaxValue || rows.Select(row => row.RaidType).Distinct().Count() != rows.Count)
            throw new InvalidDataException("团本周通关表行数或类型无效");
        var body = new byte[1 + rows.Count * 10];
        body[0] = (byte)rows.Count;
        for (int index = 0; index < rows.Count; index++)
        {
            int offset = 1 + index * 10;
            body[offset] = rows[index].RaidType;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(offset + 1), rows[index].DailyUsed);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(offset + 5), rows[index].WeeklyUsed);
            body[offset + 9] = 0;
        }
        return body;
    }
}
