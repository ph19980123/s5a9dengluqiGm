namespace DfoServer.Game.Chat;

// 02E38E00选择输入上下文，02E2E470写入CMD17/424；TypeN表示只确认了线值，未确认业务含义。
internal enum ChatRequestType : byte
{
    Whisper = 1,
    Party = 2,
    Normal = 3,
    Context5 = 5,
    Guild = 6,
    Named7 = 7,
    Context8 = 8,
    Context9 = 9,
    ServerMegaphone = 11,
    Item898Megaphone = 12,
    ChannelMegaphone = 13,
    Official1120Megaphone = 14,
    Item2660655Megaphone = 15,
    OneToOne = 36,
    SelectedMegaphone37 = 37,
    NamedReply39 = 39,
    OneToOneReply = 40,
    WhisperReply = 41,
    // 原服务端角色ID私聊兼容入口；未发现本版生产者，不能当作原生名字私聊。
    LegacyCharacterWhisper = 46,
    NormalContext48 = 48,
    NormalContext49 = 49,
    // 同心喇叭（道具10002758）。PVF stackable/event/chn_wedding_system_2014/chn_stk_megaphone_echo_couple.stk：
    // “夫妻专属频道喇叭…使用后可以向所在的游戏频道发送喊话信息。(使用1次)”，按频道喇叭扣费，不是1120无限道具。
    SelectedMegaphone53 = 53,
    // 攻坚队频道的另一线值 0x37：同一攻坚团里两个客户端分别发 0x37/0x38
    // （D:\dnf95-capture-chat4.pcap 108.7s 一条 0x38、131.9s 一条 0x37），两者正文都不带名字目标段。
    RaidChat55 = 55,
    // 攻坚队频道发言（参考服抓包：C2S type 0x38，正文不带名字目标段）。
    RaidChat = 56,
    Item10000844Megaphone = 59,
    Item10151255Megaphone = 60,
    Named64 = 64,
    NamedReply66 = 66
}
// 下行显示类型与请求类型分开；消费入口023D0BA0、023B0210、023A3AE0、02E31740。
internal enum ChatMessageType : byte
{
    Whisper = 1,
    Party = 2,
    Normal = 3,
    Guild = 6,
    ServerMegaphone = 11,
    Item898Megaphone = 12,
    ChannelMegaphone = 13,
    Official1120Megaphone = 14,
    Item2660655Megaphone = 15,
    OneToOne = 36,
    WhisperReply = 41,
    NormalHyperlink47 = 47,
    NormalContext48 = 48,
    NormalContext49 = 49,
    // 53只是同心喇叭的**请求**线值；本客户端没有“53显示type”的0x000C分支：
    // 0x0076 的 type 必须写频道喇叭13，否则整行会落到「普通」页签（实机A/B，见 MegaphonePackets.TypeOf）。
    SelectedMegaphone53 = 53,
    // 攻坚队频道 0x37 线值的下行显示type；参考服把 0x37/0x38 各自原样回投（chat4 抓包 115.3s/138.5s）。
    RaidChat55 = 55,
    // 攻坚队频道显示类型 0x38；悄悄话回投给发送方时用 0x3D(61)，名字格填对方。
    RaidChat = 56,
    Item10000844Megaphone = 59,
    Item10151255Megaphone = 60,
    WhisperEcho = 61,
    Named64 = 64
}
