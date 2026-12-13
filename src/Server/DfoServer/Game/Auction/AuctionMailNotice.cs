using DfoServer.Game.Inventory.Models;

namespace DfoServer.Game.Auction;

// 拍卖邮件到达提示：Mode 0=物品类（成交/到期/取消退回），1=金币寄售本金。
internal sealed record AuctionMailNotice(byte Mode, AuctionMailAction Action, ItemCore Item);
