namespace DfoServer.Game.Auction;

// 拍卖行原生邮件提示的事件号（客户端 169 号通知的第二个字节）。
internal enum AuctionMailAction : byte
{
    Sold = 1,
    Bought = 2,
    Expired = 3,
    Cancelled = 5
}
