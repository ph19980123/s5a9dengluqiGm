namespace DfoServer.Game.Raids;

// 客户端 01DC69B0：当前频道类型减 0x17 查 01DC6A18 字节表、再经 01DC69FC 跳表返回团本类型；
// CREATE_RAID 的 u8 类型（0216E16D）与 RaidCreateWindow 标题图（0216E94B：2→raid_areaimg_Fiend、3→raid_areaimg_Prey）都用它。
internal static class RaidTypes
{
    public const byte Default = 6;

    public static byte FromChannelType(int channelType) => channelType switch
    {
        0x17 or 0x19 => 0,
        0x20 => 1,
        0x2D => 2,
        0x32 => 3,
        0x3E => 4,
        0x3F => 5,
        _ => Default
    };

    // 「分队制」攻坚队：分队等价于一支普通队伍（官方594就是按同分队重建普通队伍）。
    // 只有安徒恩(0)/卢克(1)如此；超时空(2)/普雷(3)的参战单位是开战瞬间的实际普通队伍/左右空间队伍，
    // 分队字段不参与开战校验（AntonRaidStart 的 !fiendwar && !preyTeam），因此不支持「退队变单人」。
    internal static bool SquadBased(byte type) => type is 0 or 1;
    internal static bool SquadBased(RaidKind kind) => kind is RaidKind.Anton or RaidKind.Luke;
    // 只有已开战的分队制团才接受普通分队退出/重邀/自动分队；开战前分队由团长手动Assign。
    internal static bool SquadBased(RaidParty raid) => raid.Started is not null && SquadBased(raid.Type);
    internal static int SquadCount(int capacity) => (capacity + 3) / 4;
    // 聚合层只知道团本类型、拿不到脚本：[phase max] 的粗上限只用于拒绝"已到终局阶段"的晚加入。
    // 真正的阶段/终局判定在 AntonRaidBattle.JoinLate（Completed/PhaseExpired），这里宁紧勿松。
    internal static int PhaseMax(byte type) => type switch { 0 => 5, 1 => 2, 2 => 3, 3 => 2, _ => 1 };
}
