namespace DfoServer.Game.Party;

// IPv4 保存原始四字节的小端值；端口在领域内统一使用主机字节序。
// Endpoint 可为空：只用来提醒「这个在线角色该装 Actor」，此时不写端点包（好友菜单只缺端点不缺 Actor）。
internal sealed record PartyEndpoint(byte Nat, uint InnerAddress, uint OuterAddress, ushort Port, uint Mtu);
// Stamina 为 11 包每项末字节：队伍面板HP/MP共用的真实虚弱百分比（10–100），由调用方按成员各自取值。
internal sealed record PartyEndpointRow(ushort Actor, PartyEndpoint? Endpoint, uint Account, byte Stamina);
