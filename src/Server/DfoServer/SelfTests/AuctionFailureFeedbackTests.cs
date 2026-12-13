using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auction;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Builders;
using DfoServer.Network.Handlers;
using DfoServer.Network.Projection;
using DfoServer.Network.Projection.Inventory;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

// 无PVF：真实规划、会话、SQLite和发送队列；代理只提供只读挂牌或提交拒绝，不改生产写入器。
internal static class AuctionFailureFeedbackTests
{
    const int Template = 10014751;
    static readonly Location Room = new(38, 1, 450, 234, 0);

    public static void Run()
    {
        int checks = Count;
        RunAsync().GetAwaiter().GetResult();
        Console.WriteLine($"PASS {Count - checks} auction rejection feedback assertions");
    }

    static async Task RunAsync()
    {
        await RegisterFailures();
        await CancelFailures();
        await BuyFailures();
        await GuardsAndDeferredNotices();
    }

    static async Task RegisterFailures()
    {
        await using (var f = new Fixture(locked: true))
            await f.Reject(183, RegisterBody(), "该道具无法上架，请检查绑定、锁定和交易限制。");
        await using (var f = new Fixture())
            await f.Reject(183, RegisterBody(int.MaxValue), "上架价格超出允许范围。");
        await using (var f = new Fixture())
        {
            f.Store.SellerCount = AuctionService.SellerListingCap;
            await f.Reject(183, RegisterBody(), "在售商品数量已达上限。");
        }
        await using (var f = new Fixture(gold: 0))
            await f.Reject(183, RegisterBody(), "金币不足，无法支付上架保证金。");
        await using (var f = new Fixture())
        {
            f.Store.RegisterError = AuctionRegisterError.StalePlan;
            await f.Reject(183, RegisterBody(), "背包中的道具状态已变化，请刷新后重试。", writes: 1);
        }
    }

    static async Task CancelFailures()
    {
        await using var f = new Fixture();
        f.Store.Listing = f.Listing(owned: true) with
        {
            ItemCount = 1000,
            ItemEntry = AuctionPackets.ItemEntrySnapshot(new(Template, ItemKind.Material, 1000))
        };
        await f.Reject(184, CancelBody(), "背包空间不足，无法取回道具。");
        f.Store.Listing = f.Listing(owned: true) with { ItemEntry = [] };
        await f.Reject(184, CancelBody(), "商品状态已变化，请刷新后重试。");
        f.Store.Listing = f.Listing(owned: true);
        f.Store.CancelError = AuctionCancelError.StalePlan;
        await f.Reject(184, CancelBody(), "商品状态已变化，请刷新后重试。", writes: 1);
        f.Store.Listing = null;
        await f.Reject(184, CancelBody(), null);
    }

    static async Task BuyFailures()
    {
        await using var f = new Fixture();
        f.Store.Listing = f.Listing(owned: true);
        await f.Reject(185, BuyBody(), "无法购买自己上架的物品。");
        f.Store.Listing = null;
        await f.Reject(185, BuyBody(), "拍卖行中不存在该物品。");
        foreach (int state in new[] { AuctionListingState.Sold, AuctionListingState.Cancelled, AuctionListingState.Expired })
        {
            f.Store.Listing = f.Listing() with { State = state };
            await f.Reject(185, BuyBody(), "拍卖行中不存在该物品。");
        }
        f.Store.Listing = f.Listing() with { ExpiresAtUnix = 1 };
        await f.Reject(185, BuyBody(), "拍卖行中不存在该物品。");
        f.Store.Listing = f.Listing() with { BuyoutPrice = 2_000_000 };
        await f.Reject(185, BuyBody(amount: 2_000_000), "金币不足，无法购买。");
        f.Store.Listing = f.Listing();
        await f.Reject(185, BuyBody(template: Template + 1), "商品信息无法使用，请刷新后重试。");
        f.Store.Listing = f.Listing() with { ItemEntry = [] };
        await f.Reject(185, BuyBody(), "商品信息无法使用，请刷新后重试。");
        f.Store.Listing = f.Listing();
        await f.Reject(185, BuyBody(amount: 1), null);
        f.Store.BuyError = AuctionBuyError.StalePlan;
        await f.Reject(185, BuyBody(), "商品状态已变化，请刷新后重试。", writes: 1);
        f.Store.BuyError = AuctionBuyError.RaceLost;
        await f.Reject(185, BuyBody(), "拍卖行中不存在该物品。", writes: 1);

        // 金币寄售mode1及拆购334沿用同一失败映射，不改成功体或原金额校验。
        f.Store.Listing = null;
        await f.Reject(185, GoldBody(), "金币寄售中不存在该物品。", requestMode: 1);
        await f.Reject(334, ApieceBody(), "拍卖行中不存在该物品。");
        f.Store.Listing = f.Listing();
        f.Store.BuyError = AuctionBuyError.StalePlan;
        await f.Reject(334, ApieceBody(), "商品状态已变化，请刷新后重试。", writes: 1);
    }

    static async Task GuardsAndDeferredNotices()
    {
        await using (var f = new Fixture())
        {
            foreach (ushort opcode in new ushort[] { 183, 184, 185 })
                await f.Reject(opcode, [], null);
            await f.Reject(185, [1], null, requestMode: 1);
            // 使用正式选图上下文验证非Town门禁；不能只伪造Dungeon/Settlement的Phase。
            EnterDungeonSelection(f.Session);
            await f.Reject(183, RegisterBody(), null);
            await f.Reject(184, CancelBody(), null);
            await f.Reject(185, BuyBody(), null);
            await f.Reject(334, ApieceBody(), null);
            f.Session.ReturnToRoster();
            await f.Reject(183, RegisterBody(), null);
            await f.Reject(184, CancelBody(), null);
            await f.Reject(185, BuyBody(), null);
            await f.Reject(334, ApieceBody(), null);
        }
        await using (var f = new Fixture())
        {
            f.Store.Listing = null;
            await f.Reject(185, BuyBody(), null, afterAck: () => EnterDungeonSelection(f.Session));
        }
        await using (var f = new Fixture(locked: true))
            await f.Reject(183, RegisterBody(), null, afterAck: () =>
            {
                f.Session.ReturnToRoster();
                f.Session.Select(0);
                f.Session.MarkReady();
            });
        await using (var f = new Fixture())
        {
            // 非定案334抓包桩及特殊拍卖637/993不随普通拍卖一起变更。
            await f.NoReply(334, []);
            await f.Reject(637, [], null, code: 210);
            await f.Reject(993, [], null, code: 210);
        }
    }

    static void EnterDungeonSelection(GameSession session)
    {
        var selected = session.Selected;
        var receipt = session.BeginDungeonSelection();
        That(receipt is not null && session.Ready && session.Phase == SessionPhase.MapSelect &&
            session.CurrentDungeonSelection is not null && session.GetState() == UserState.DungeonSelect &&
            ReferenceEquals(selected, session.Selected),
            $"非Town夹具沿真实选图入口保留角色快照；ready={session.Ready}, phase={session.Phase}, " +
            $"epoch={session.SelectionEpoch}, selection={session.CurrentDungeonSelection?.Id}");
    }

    static byte[] RegisterBody(int price = 17_000)
    {
        var body = new byte[AuctionRegisterRequest.BodySize];
        body[2] = 121;
        BitConverter.GetBytes(Template).CopyTo(body, 4);
        BitConverter.GetBytes(1).CopyTo(body, 8);
        BitConverter.GetBytes(-1).CopyTo(body, 12);
        BitConverter.GetBytes(price).CopyTo(body, 16);
        BitConverter.GetBytes(price).CopyTo(body, 20);
        BitConverter.GetBytes(24).CopyTo(body, 24);
        return body;
    }

    static byte[] CancelBody()
    {
        var body = new byte[AuctionCancelRequest.BodySize];
        BitConverter.GetBytes(1).CopyTo(body, 1);
        return body;
    }

    static byte[] BuyBody(int amount = 17_000, int template = Template)
    {
        var body = new byte[AuctionBuyRequest.BodySize];
        BitConverter.GetBytes(amount).CopyTo(body, AuctionBuyRequest.AmountOffset);
        BitConverter.GetBytes(1).CopyTo(body, AuctionBuyRequest.ListingIdOffset);
        BitConverter.GetBytes(template).CopyTo(body, AuctionBuyRequest.ItemTemplateIdOffset);
        return body;
    }

    static byte[] GoldBody()
    {
        var body = new byte[13];
        body[0] = 1;
        BitConverter.GetBytes(17_000).CopyTo(body, 1);
        BitConverter.GetBytes(1).CopyTo(body, 5);
        return body;
    }

    static byte[] ApieceBody()
    {
        var body = new byte[AuctionBuyApieceRequest.BodySize];
        BitConverter.GetBytes(17_000).CopyTo(body, AuctionBuyApieceRequest.AmountOffset);
        BitConverter.GetBytes(1).CopyTo(body, AuctionBuyApieceRequest.CountOffset);
        BitConverter.GetBytes(1).CopyTo(body, AuctionBuyApieceRequest.ListingIdOffset);
        BitConverter.GetBytes(Template).CopyTo(body, AuctionBuyApieceRequest.ItemTemplateIdOffset);
        return body;
    }

    sealed class Fixture : IAsyncDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "S5A9-auction-feedback-" + Guid.NewGuid().ToString("N"));
        readonly string path;
        readonly AccountOwners.Lease owner;
        readonly ServerLog log;
        readonly MemoryStream stream = new();
        readonly CancellationTokenSource stop = new();
        readonly GameConnectionSender sender;
        readonly GameCommandRegistry commands = new();
        readonly GameConnectionContext context;
        readonly List<(byte Kind, ushort Opcode, byte[] Body, string Action)> frames = [];
        Action? afterAck;
        public GameSession Session { get; }
        public AuctionFeedbackStoreProxy Store { get; }

        public Fixture(bool locked = false, uint gold = 1_000_000)
        {
            Directory.CreateDirectory(root);
            path = Path.Combine(root, "game.db");
            owner = new AccountOwners().Acquire("auction-feedback", () => { });
            var repository = new CharacterRepository(path);
            var towns = new TownCatalog(new Dictionary<(byte, byte), TownArea>(), Room, Room,
                new TownDock(0, [], []), [], new Dictionary<uint, uint[]>());
            repository.Create(owner, new("Feedback", Room, null)
            {
                Level = 95,
                Inventory = new([
                    new(0, new(InventoryListType.Main, 121), new ItemCore(Template, ItemKind.Material, 5)
                        { SortLockFlag = locked ? (byte)1 : (byte)0 })
                ], Gold: gold)
            });
            Session = new(repository, towns, owner);
            Session.Select(0);
            Session.MarkReady();
            var catalog = new ItemCatalog(null!, null!, null!, 0);
            catalog.PrefillTemplates(new Dictionary<int, ItemTemplate>
            {
                [Template] = new(Template, ItemKind.Material, 0, 1, 0, 999, 1, 0, 1, "[free]", 65535, 0, "粗布腰带随机礼盒")
            });
            var store = DispatchProxy.Create<IAuctionListingStore, AuctionFeedbackStoreProxy>();
            Store = (AuctionFeedbackStoreProxy)(object)store;
            Store.Target = repository;
            var pieces = new EpicPieceCatalog("[piece list]\n60000 70001\n[/piece list]");
            var auctions = new AuctionService(store, new AuctionCategoryResolver(catalog), catalog, pieces,
                AuctionPackets.ItemEntrySnapshot, AuctionPackets.ItemCoreFromEntry);
            var stats = new CharacterStatComputer(new CharacterCatalog(new Dictionary<byte, CharacterProfile>()));
            var projection = new InventoryProjection(stats, new TownProjection(towns, stats, null, pieces), pieces);
            log = new(Path.Combine(root, "Logs"));
            new AuctionHandler(catalog, auctions, projection,
                static () => AuctionProbeSettings.Disabled, static () => AuctionProbeSettings.Disabled,
                static _ => AuctionProbeSettings.Disabled, log, new OnlineSessionDirectory()).Register(commands);
            commands.Seal();
            sender = new(owner, stream, stop, 0, (kind, opcode, _, body, action) =>
            {
                frames.Add((kind, opcode, body.ToArray(), action));
                if (kind == 1)
                {
                    var callback = afterAck;
                    afterAck = null;
                    callback?.Invoke();
                }
            });
            context = new(new(1, IPAddress.Loopback, stream, stop), owner, Session, sender);
        }

        public AuctionListing Listing(bool owned = false) => new(1, owned ? Session.Selected!.Id : null, "Seller",
            Template, (byte)ItemKind.Material, 1, AuctionPackets.ItemEntrySnapshot(new(Template, ItemKind.Material, 1)),
            17_000, 17_000, 0, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 86_400);

        public async Task Reject(ushort opcode, byte[] body, string? notice, int writes = 0, byte requestMode = 0,
            byte code = 126, Action? afterAck = null)
        {
            frames.Clear();
            Store.Writes = 0;
            var before = Session.Selected;
            string database = AuctionBuyTests.Dump(path);
            this.afterAck = afterAck;
            var result = await commands.DispatchAsync(context, new Packet(1, opcode, body));
            string actual = $"result={result}, requestMode={requestMode}, request={Convert.ToHexString(body)}, " +
                $"ready={Session.Ready}, phase={Session.Phase}, epoch={Session.SelectionEpoch}, " +
                $"writes={Store.Writes}, sameSelected={ReferenceEquals(before, Session.Selected)}, frames=[{FrameTrace()}]";
            That(result == CommandResult.Handled && frames.Count == (notice is null ? 1 : 2),
                $"{opcode}: 失败只发ACK以及可选Information提示；expectedFrames={(notice is null ? 1 : 2)}, actual={actual}");
            // 公共失败前缀为success:u8 + error:u16LE；126/210不附带mode，金市mode1也不能把高字节写成1。
            byte[] expectedAck = [0, code, 0];
            That(frames[0].Kind == 1 && frames[0].Opcode == opcode && frames[0].Body.SequenceEqual(expectedAck),
                $"{opcode}: 失败ACK保留原u16错误码布局；expected={Convert.ToHexString(expectedAck)}, actual={actual}");
            if (notice is not null)
            {
                var frame = frames[1];
                byte[] encoded = CharacterName.Encoding.GetBytes(notice);
                That(frame.Kind == 0 && frame.Opcode == 502 && frame.Body.Length == encoded.Length + 5 &&
                    frame.Body[0] == 0 && BitConverter.ToInt32(frame.Body, 1) == encoded.Length &&
                    frame.Body.AsSpan(5).SequenceEqual(encoded),
                    $"{opcode}: ACK之后发送精确CP936 Information文本且无额外通知；expectedText={notice}, actual={actual}");
                That(frame.Action == (opcode is 185 or 334 ? "auction_buy_prompt" : "auction_rejection_prompt"),
                    $"{opcode}: 保留购买提示动作名或使用独立拒绝提示动作名；actual={actual}");
            }
            That(Store.Writes == writes && (afterAck is not null || ReferenceEquals(before, Session.Selected)),
                $"{opcode}: 拒绝不安装在线快照，仅预期提交分支进入仓储；expectedWrites={writes}, actual={actual}");
            That(AuctionBuyTests.Dump(path) == database,
                $"{opcode}: 整库逐表无变化，包括钱、槽、挂牌、邮件与审计；actual={actual}");
        }

        string FrameTrace() => string.Join("; ", frames.Select(frame =>
            $"kind={frame.Kind}/opcode={frame.Opcode}/body={Convert.ToHexString(frame.Body)}/action={frame.Action}"));

        public async Task NoReply(ushort opcode, byte[] body)
        {
            frames.Clear();
            string database = AuctionBuyTests.Dump(path);
            await commands.DispatchAsync(context, new Packet(1, opcode, body));
            That(frames.Count == 0 && AuctionBuyTests.Dump(path) == database,
                $"非定案334请求保持只抓包、不发应答、不改库；request={Convert.ToHexString(body)}, frames=[{FrameTrace()}]");
        }

        public async ValueTask DisposeAsync()
        {
            await sender.DisposeAsync();
            log.Dispose();
            stream.Dispose();
            stop.Dispose();
            owner.Dispose();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }
}

internal class AuctionFeedbackStoreProxy : DispatchProxy
{
    internal IAuctionListingStore? Target;
    internal AuctionListing? Listing;
    internal int SellerCount;
    internal int Writes;
    internal AuctionRegisterError RegisterError = AuctionRegisterError.StalePlan;
    internal AuctionCancelError CancelError = AuctionCancelError.StalePlan;
    internal AuctionBuyError BuyError = AuctionBuyError.StalePlan;

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method is null || Target is null) throw new InvalidOperationException("auction feedback proxy not armed");
        switch (method.Name)
        {
            case nameof(IAuctionListingStore.LoadListing): return Listing;
            case nameof(IAuctionListingStore.CountSellerListings): return SellerCount;
            case nameof(IAuctionListingStore.RegisterListing):
                Writes++;
                return AuctionListingRegisterResult.Reject(RegisterError);
            case nameof(IAuctionListingStore.CancelListing):
                Writes++;
                return AuctionListingCancelResult.Reject(CancelError);
            case nameof(IAuctionListingStore.BuyListing):
                Writes++;
                return AuctionListingBuyResult.Reject(BuyError);
        }
        try { return method.Invoke(Target, args); }
        catch (TargetInvocationException error)
        {
            ExceptionDispatchInfo.Capture(error.InnerException ?? error).Throw();
            throw;
        }
    }
}
