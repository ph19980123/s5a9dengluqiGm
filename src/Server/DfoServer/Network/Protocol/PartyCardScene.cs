using DfoServer.Game.Dungeons;

namespace DfoServer.Network.Protocol;

// 记录本连接当前归属的组队结算场景及首次 35 的本人正文；翻牌事件用它按最新全员牌面重投影。
internal sealed record PartyCardScene(PartyDungeonInstance Instance, FormalDungeonReceipt Receipt, byte[] Body);
