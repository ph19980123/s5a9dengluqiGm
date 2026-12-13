namespace DfoServer.Network.Builders;

// 2019 愚人节城镇跳跃（官方 ENUM_NOTIPACKET_DOODLE_JUMP 0x06AB）：
// 客户端处理器 0x00973A50 固定读 4 字节，把 u16 存场景对象 +8、第 3 字节存 +0xC、第 4 字节存 +0xD，
// 并只用第 3 字节经 setter 0x02A8C5E0 写全局 0x06317CF9；第 1、4 字节不参与可跳判定。
// 因此正文为 `u16 x; u8 townJump; u8 y`，x/y 取官方示例里的 0，townJump=1 表示当前场景开启。
internal static class TownJumpPackets
{
    internal static byte[] Notice(bool enabled) => [0, 0, enabled ? (byte)1 : (byte)0, 0];
}
