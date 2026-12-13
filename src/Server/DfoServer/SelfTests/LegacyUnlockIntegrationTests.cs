using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Builders.Inventory;
using DfoServer.Network.Handlers.Inventory;
using DfoServer.Network.Projection;
using DfoServer.Network.Projection.Inventory;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using DfoServer.Testing.Inventory;
using Microsoft.Data.Sqlite;
using PvfLib;

namespace UnlockProbe;
internal static class Entry
{
    const int Deadline = 1796040815;
    const int Now = Deadline - 100;
    static readonly InventorySlot Cargo = new(InventoryListType.PersonalCargo, 63);
    static readonly ItemCore Pending = new(415072, ItemKind.Equipment, 23)
    { EquipmentLockId = 7, LegacyEquipmentUnlockAt = Deadline, SortLockFlag = 1, Attr = 5, EnchantCardId = 123, Rune = 17 };
    static readonly List<object> Checks = [];
    static readonly ConcurrentQueue<object> Wires = new();
    static string root = "";
    static ItemResources resources = null!;
    static TownCatalog towns = null!;
    static CharacterCatalog characters = null!;
    static void Check(bool yes, string name)
    {
        Checks.Add(new { name, passed = yes });
        Console.WriteLine((yes ? "PASS " : "FAIL ") + name);
        if (!yes) throw new InvalidDataException(name);
    }
    static void Reject(Action work, string name)
    {
        Exception? caught = null;
        try { work(); } catch (Exception ex) { caught = ex; }
        Check(caught is not null, name);
    }
    public static async Task<int> Run(string[] args)
    {
        root = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(root);
        string source = args[1], pvfPath = args[2];
        string native = Path.Combine(source, "bin/Release/net10.0/runtimes/win-x64/native/e_sqlite3.dll");
        NativeLibrary.SetDllImportResolver(typeof(SQLitePCL.SQLite3Provider_e_sqlite3).Assembly,
            (name, _, _) => name == "e_sqlite3" ? NativeLibrary.Load(native) : IntPtr.Zero);
        bool passed = false;
        try
        {
            ModelAndPlan();
            using var pvf = PvfArchive.Open(pvfPath);
            resources = new ItemResources(pvf);
            towns = TownCatalog.Load(pvf);
            characters = CharacterCatalog.Load(pvf, resources.Items);
            Check(resources.Items.Get(Pending.ItemId).Kind == ItemKind.Equipment, "C4 catalog identifies future item 415072 as equipment");
            await LoginAndMovement();
            await HandlerAndCancel();
            await CancelRace();
            await OnlineTimer();
            await TimerRetry();
            await CapacityRestore();
            await BeforeCommand();
            InventoryLockTests.Run(towns, characters, resources, Check, Reject);
            passed = true;
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally
        {
            File.WriteAllText(Path.Combine(root, "test-results.json"), JsonSerializer.Serialize(new
            {
                passed, checks = Checks, wires = Wires, offlineOnly = true, productionConnections = 0,
                exactClientObserved = false, candidateAssembly = typeof(Entry).Assembly.Location,
                candidateSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(Entry).Assembly.Location))).ToLowerInvariant(),
                pvfSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(pvfPath))).ToLowerInvariant(),
                fixedUtcSeconds = Now, deadlineUtcSeconds = Deadline,
                evidenceScope = "Actual compiled candidate C# plans, repository, command handler, projection, timer; in-memory sender packet observations, no native game client"
            }, new JsonSerializerOptions { WriteIndented = true }));
            SqliteConnection.ClearAllPools();
        }
    }
    static void ModelAndPlan()
    {
        Pending.Validate();
        string json = JsonSerializer.Serialize(Pending);
        var round = JsonSerializer.Deserialize<ItemCore>(json)!;
        Check(round == Pending && round.LegacyEquipmentUnlockRemaining(Now) == 100, "future +100 JSON roundtrip preserves absolute deadline and all fields");
        var old = Pending with { LegacyEquipmentUnlockAt = 0 };
        byte[] EncodeCore(ItemCore core)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            ItemListProtocolWriter.Write(writer, Cargo.Index, core);
            return stream.ToArray();
        }
        var pendingCoreWire = EncodeCore(Pending);
        Check(pendingCoreWire.Length == ItemListProtocolWriter.EntrySize && pendingCoreWire.SequenceEqual(EncodeCore(old)),
            "deadline is server JSON state only; existing fixed-width item wire stays byte-identical");
        string oldJson = JsonSerializer.Serialize(old);
        Check(!oldJson.Contains("LegacyEquipmentUnlockAt") && JsonSerializer.Deserialize<ItemCore>(oldJson) == old, "legacy-free JSON omits new zero field, old payload remains compatible");
        foreach (var bad in new[] { Pending with { LegacyEquipmentUnlockAt = -1 }, Pending with { EquipmentLockId = 0 }, Pending with { Kind = ItemKind.Material } })
            Reject(() => JsonSerializer.Deserialize<ItemCore>(JsonSerializer.Serialize(bad))!.Validate(), "contradictory JSON rejected: " + bad.LegacyEquipmentUnlockAt + "/" + bad.EquipmentLockId + "/" + bad.Kind);
        foreach (var token in new[] { "2147483648", "1.5", "\"1796040815\"", "null" })
            Reject(() => JsonSerializer.Deserialize<ItemCore>(json.Replace("\"LegacyEquipmentUnlockAt\":1796040815", "\"LegacyEquipmentUnlockAt\":" + token)), "non-int32 JSON deadline rejected: " + token);
        var item = new InventoryItem(17, Cargo, Pending);
        var snapshot = new InventorySnapshot([item]) { CargoCapacity = 264 };
        for (int second = Now; second < Deadline; second++)
        {
            var unchanged = InventoryExpiryService.Plan(snapshot, second);
            if (unchanged.Plan!.Changed) throw new Exception("premature unlock " + second);
        }
        Check(true, "no premature unlock at any of the 100 pre-deadline seconds");
        var repeat = InventoryLockService.Plan(snapshot, Cargo, InventoryLockOperation.EquipmentUnlock, null!, Now);
        Check(repeat.Accepted && !repeat.Plan!.Changed && repeat.Plan.After.Find(Cargo)!.Core == Pending, "repeat future unlock cannot bypass or restart countdown");
        Hex(InventoryLockPackets.Ack(Cargo, InventoryLockOperation.EquipmentUnlock, repeat, Now), "01023F0064000000", "future ACK +100");
        Hex(InventoryLockPackets.Locked([item], Now), "0100023F000264000000", "future NOTI state2 +100");
        Hex(InventoryLockPackets.Locked([item with { Core = old }], Now), "0100023F0001", "ordinary NOTI state1 unchanged");
        var expired = InventoryExpiryService.Plan(snapshot, Deadline);
        var after = expired.Plan!.After.Find(Cargo)!;
        Check(expired.Plan.Changed && after == item with { Core = Pending with { EquipmentLockId = 0, LegacyEquipmentUnlockAt = 0 } }, "exact boundary clears only lock and deadline, preserving UID position payload");
        Check(!InventoryExpiryService.Plan(expired.Plan.After, Deadline + 1).Plan!.Changed, "second expiry sweep idempotent");
        Check(!InventoryLockService.Plan(snapshot, Cargo, InventoryLockOperation.CancelUnlock, null!, Deadline).Accepted, "late cancel cannot turn due pending unlock into permanent lock");
        Check(InventoryLockService.Plan(snapshot, Cargo, InventoryLockOperation.EquipmentUnlock, null!, Deadline).Plan!.After.Find(Cargo)!.Core.EquipmentLockId == 0, "direct unlock plan at boundary clears due legacy lock");
        var removal = InventoryExpiryService.Plan(snapshot with { Items = [item with { Core = Pending with { ExpireTime = Deadline } }] }, Deadline);
        Check(removal.Plan!.After.Items.IsEmpty, "item expiration wins over unlock maintenance");
        var normal = InventoryLockService.Plan(snapshot with { Items = [item with { Core = old }] }, Cargo, InventoryLockOperation.EquipmentUnlock, null!, Now);
        Check(normal.Accepted && normal.Plan!.After.Find(Cargo)!.Core.EquipmentLockId == 0, "ordinary unlock still immediate");
        Hex(InventoryLockPackets.Ack(new(InventoryListType.Equipment, 12), InventoryLockOperation.EquipmentUnlock, new(true, 0), Now), "01030C0000000000", "ordinary ACK unchanged");
        Hex(InventoryLockPackets.Ack(Cargo, InventoryLockOperation.EquipmentUnlock, InventoryResult.Reject(19), Now), "00130000000000", "failed unlock ACK fixed width");
        Hex(InventoryLockPackets.Ack(Cargo, InventoryLockOperation.SortLock, InventoryResult.Reject(21), Now), "00150000", "failed sort ACK unchanged");
    }
    static void Hex(byte[] actual, string expected, string name)
    {
        string hex = Convert.ToHexString(actual); Wires.Enqueue(new { name, hex }); Check(hex == expected, name);
    }
    static async Task LoginAndMovement()
    {
        await using (var future = new Fixture("login-future", Now, Pending))
        {
            Check(future.Core == Pending, "login preserves future legacy countdown");
            Check(future.Repository.List(future.Owner).Single().Inventory.Find(Cargo)!.Core == Pending, "repository JSON reload preserves future deadline");
            var move = InventoryMoveService.Plan(future.Session.Selected!, new(Cargo, Pending.ItemId, 1,
                new(InventoryListType.Main, 20), 0, 0, -1, 0, 0), resources.Items, Now);
            Check(move.Accepted && move.Plan!.After.Find(new(InventoryListType.Main, 20)) is { } moved &&
                moved.Uid == future.Item.Uid && moved.Core == Pending with { SortLockFlag = 0 }, "moving pending equipment preserves UID deadline and safety lock");
            await InventoryProjection.RestoreLocksAsync(future.Context, future.Session.Selected!.Inventory, [Cargo]);
            await future.Sender.DrainAsync();
            Hex(future.Frames.Last(row => row.Opcode == (ushort)NotiPacketType.ITEM_LOCK_LIST).Body, "0100023F000264000000", "login lock restore emits state2 +100");
        }
        await using (var due = new Fixture("login-exact", Deadline, Pending))
            Check(due.Core == Pending with { EquipmentLockId = 0, LegacyEquipmentUnlockAt = 0 } && due.Repository.List(due.Owner).Single().Inventory.Find(Cargo)!.Core == due.Core, "login at exact deadline commits unlocked state before publish");
        await using (var expired = new Fixture("login-expired", Deadline + 1000, Pending))
            Check(expired.Core.EquipmentLockId == 0 && expired.Core.LegacyEquipmentUnlockAt == 0, "offline-expired login cannot retain a permanent lock");
    }
    static async Task HandlerAndCancel()
    {
        await using var f = new Fixture("handler-cancel", Now, Pending);
        long rev = f.Session.Selected!.Revision;
        await f.Command(CmdPacketType.REQUEST_ITEM_UNLOCK);
        Check(f.Core == Pending && f.Session.Selected!.Revision == rev, "handler future repeat unlock does not commit or shorten deadline");
        Hex(f.Frames.Last(row => row.Kind == 1).Body, "01023F0064000000", "handler future ACK");
        Hex(f.Frames.Last(row => row.Kind == 0).Body, "0100023F000264000000", "handler future NOTI");
        Check(!f.Frames.Any(row => row.Opcode == (ushort)NotiPacketType.ITEM_UNLOCK && row.Kind == 0), "handler never emits ITEM_UNLOCK for still-pending equipment");
        await f.Command(CmdPacketType.REQUEST_ITEM_UNLOCK_CANCEL);
        Check(f.Core == Pending with { LegacyEquipmentUnlockAt = 0 }, "early cancel clears deadline but keeps safety lock and payload");
        Hex(f.Frames.Last(row => row.Kind == 0).Body, "0100023F0001", "cancel NOTI reverts to state1");
        f.Clock.Advance(TimeSpan.FromSeconds(100));
        Check(!f.Session.ExpireInventory().Plan!.Changed && f.Core.EquipmentLockId == 7, "cancelled request does not auto-unlock later");
        await f.Command(CmdPacketType.REQUEST_ITEM_UNLOCK);
        Check(f.Core.EquipmentLockId == 0 && f.Core.LegacyEquipmentUnlockAt == 0, "ordinary immediate unlock still works after cancel");
        Hex(f.Frames.Last(row => row.Kind == 0).Body, "023F00", "ordinary handler ITEM_UNLOCK unchanged");
        await f.Command(CmdPacketType.REQUEST_ITEM_UNLOCK_CANCEL);
        Check(f.Core.EquipmentLockId == 0 && f.Frames.Last(row => row.Kind == 1).Body[0] == 0, "cancel cannot resurrect already-unlocked equipment");
    }
    static async Task CancelRace()
    {
        await using var f = new Fixture("cancel-race", Now, Pending);
        var before = f.Session.Selected!;
        var planned = f.Service.Lock(before, Cargo, InventoryLockOperation.CancelUnlock);
        Check(planned.Plan!.CharacterPrecondition is not null, "cancel plan carries original deadline commit qualification");
        f.Clock.Advance(TimeSpan.FromSeconds(100));
        Reject(() => f.Repository.CommitInventory(f.Owner, before, planned.Plan!), "cancel planned before but committed at deadline is rejected");
        Check(f.Repository.List(f.Owner).Single().Inventory.Find(Cargo)!.Core == Pending, "rejected late cancel leaves persisted payload unchanged");
        Check(f.Session.ExpireInventory().Accepted && f.Core.EquipmentLockId == 0, "late cancel rejection still allows normal expiry commit");
    }
    static async Task OnlineTimer()
    {
        await using var f = new Fixture("online", Now, Pending with { LegacyEquipmentUnlockAt = Deadline + 100 });
        await using var day = new ServiceDayProjection(f.Context, f.Log, f.Town, f.Clock, f.Projection);
        await day.RefreshAsync();
        await f.Clock.WaitForOneShotTimerAsync(DateTimeOffset.FromUnixTimeSeconds(Deadline + 100));
        var change = f.Session.MutateInventory(c => new(true, 0, new(c.Inventory,
            c.Inventory with { Items = c.Inventory.Items.Replace(f.Item, f.Item with { Core = Pending }) }, "fixture_earlier_deadline")));
        Check(change.Accepted, "earlier deadline fixture committed after initial timer registration");
        await day.RefreshAsync();
        await f.Clock.WaitForOneShotTimerAsync(DateTimeOffset.FromUnixTimeSeconds(Deadline));
        Check(f.Session.NextLegacyEquipmentUnlockWake(f.Clock.GetUtcNow()).ToUnixTimeSeconds() == Deadline, "timer refresh reschedules when earlier deadline appears");
        f.Clock.Advance(TimeSpan.FromSeconds(99));
        Check(f.Core.EquipmentLockId == 7, "online timer does not unlock one second early");
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await f.Unlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await f.Sender.DrainAsync();
        Check(f.Core.EquipmentLockId == 0 && f.Core.LegacyEquipmentUnlockAt == 0, "online exact-deadline wake commits unlock without incoming command");
        Hex(f.Frames.Last(row => row.Kind == 0 && row.Opcode == (ushort)NotiPacketType.ITEM_UNLOCK).Body, "023F00", "online expiry emits committed ITEM_UNLOCK");
        Check(f.Repository.List(f.Owner).Single().Inventory.Find(Cargo)!.Core == f.Core, "online expiry persisted and reload is unlocked");
    }
    static async Task TimerRetry()
    {
        await using var f = new Fixture("timer-retry", Now, Pending);
        Check(f.Session.BeginDungeonSelection() is not null && f.Session.Phase == SessionPhase.MapSelect,
            "map-select fixture rejects inventory expiry without blocking day maintenance");
        await using var day = new ServiceDayProjection(f.Context, f.Log, f.Town, f.Clock, f.Projection);
        await day.RefreshAsync();
        await f.Clock.WaitForOneShotTimerAsync(DateTimeOffset.FromUnixTimeSeconds(Deadline));
        f.Clock.Advance(TimeSpan.FromSeconds(100));
        await f.Clock.WaitForOneShotTimerAsync(DateTimeOffset.FromUnixTimeSeconds(Deadline + 1));
        Check(f.Core.EquipmentLockId == 7 && !f.Unlocked.Task.IsCompleted,
            "temporarily forbidden expiry holds lock and schedules one-second retry instead of spinning");
        Check(f.Session.ReturnFromDungeonSelection(false) is not null && f.Session.Phase == SessionPhase.Town,
            "retry fixture returns to mutation-safe town");
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        await f.Unlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await f.Sender.DrainAsync();
        Check(f.Core.EquipmentLockId == 0 && f.Core.LegacyEquipmentUnlockAt == 0,
            "bounded retry unlocks on first safe opportunity without incoming inventory command");
    }
    static async Task CapacityRestore()
    {
        await using var f = new Fixture("capacity-restore", Now, Pending);
        var lowered = f.Session.MutateInventory(c => new(true, 0, new(c.Inventory,
            c.Inventory with { CargoCapacity = 256 }, "fixture_capacity_256")));
        Check(lowered.Accepted, "capacity-restore fixture keeps pending item at legal slot");
        var raised = f.Session.MutateInventory(c => new(true, 0, new(c.Inventory,
            c.Inventory with { CargoCapacity = 264 }, "fixture_capacity_264")));
        var publication = new InventoryProjection.CashShopCapacityPublication(raised.Plan!);
        Check(raised.Receipt is not null && await f.Projection.RefreshCashShopCapacitiesAsync(
            f.Context, raised.Plan!, raised.Receipt!, publication), "confirmed capacity path restores locks under commit receipt guard");
        await f.Sender.DrainAsync();
        Hex(f.Frames.Last(row => row.Opcode == (ushort)NotiPacketType.ITEM_LOCK_LIST).Body,
            "0100023F000264000000", "capacity full-list restore retains pending state2 countdown");
    }
    static async Task BeforeCommand()
    {
        await using var f = new Fixture("before-command", Now, Pending);
        await using var day = new ServiceDayProjection(f.Context, f.Log, f.Town, f.Clock, f.Projection);
        f.Clock.Advance(TimeSpan.FromSeconds(100));
        await f.Context.CommandGate.WaitAsync();
        try { Check(await day.PublishAsync(), "before-command service maintenance succeeds at boundary"); }
        finally { f.Context.CommandGate.Release(); }
        await f.Command(CmdPacketType.REQUEST_ITEM_UNLOCK_CANCEL);
        var frames = f.Frames.ToArray();
        Check(f.Core.EquipmentLockId == 0 && frames.Last(row => row.Kind == 1).Body[0] == 0, "before-command expiry prevents deadline-boundary cancel resurrection");
        Check(Array.FindIndex(frames, row => row.Kind == 0 && row.Opcode == (ushort)NotiPacketType.ITEM_UNLOCK) <
            Array.FindIndex(frames, row => row.Kind == 1 && row.Opcode == (ushort)CmdPacketType.REQUEST_ITEM_UNLOCK_CANCEL), "before-command committed unlock projection precedes command ACK");
    }
    sealed record Frame(byte Kind, ushort Opcode, byte[] Body);
    sealed class Fixture : IAsyncDisposable
    {
        public CharacterRepository Repository { get; }
        public AccountOwners.Lease Owner { get; }
        public DailyBoosterTestClock Clock { get; }
        public GameSession Session { get; }
        public InventoryService Service { get; }
        public GameConnectionSender Sender { get; }
        public GameConnectionContext Context { get; }
        public InventoryProjection Projection { get; }
        public TownProjection Town { get; }
        public ServerLog Log { get; }
        public ConcurrentQueue<Frame> Frames { get; } = new();
        public TaskCompletionSource Unlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public InventoryItem Item => Session.Selected!.Inventory.Find(Cargo)!;
        public ItemCore Core => Item.Core;
        readonly CancellationTokenSource stop = new();
        readonly MemoryStream output = new();
        readonly GameCommandRegistry registry = new();
        public Fixture(string name, int now, ItemCore core)
        {
            string path = Path.Combine(root, name + "-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path);
            Repository = new CharacterRepository(Path.Combine(path, "game.db"));
            Owner = new AccountOwners().Acquire("unlock-" + name, () => { });
            Clock = new DailyBoosterTestClock(DateTimeOffset.FromUnixTimeSeconds(now));
            Repository.Create(Owner, new NewCharacter("UnlockProbe", towns.Room, towns.InitialReturn)
            { Level = 95, Inventory = new([new(0, Cargo, core)]) { CargoCapacity = 264 } });
            Session = new GameSession(Repository, towns, Owner, timeProvider: Clock);
            Session.Select(0); Session.MarkReady();
            Service = new InventoryService(resources.Items, resources.GoldLimits, resources.EpicPieces, clock: Clock);
            Sender = new GameConnectionSender(Owner, output, stop, 0, (kind, opcode, _, body, _) =>
            {
                Frames.Enqueue(new(kind, opcode, body.ToArray()));
                Wires.Enqueue(new { scenario = name, kind, opcode, hex = Convert.ToHexString(body.Span) });
                if (kind == 0 && opcode == (ushort)NotiPacketType.ITEM_UNLOCK) Unlocked.TrySetResult();
            });
            Context = new GameConnectionContext(new(1, IPAddress.Loopback, output, stop), Owner, Session, Sender);
            Town = new TownProjection(towns, null!, null, null!, clock: Clock);
            Projection = new InventoryProjection(new CharacterStatComputer(characters), Town, resources.EpicPieces);
            Log = new ServerLog(path);
            new InventoryHandler(Service, Projection).Register(registry); registry.Seal();
        }
        public async Task Command(CmdPacketType opcode)
        {
            Check(await registry.DispatchAsync(Context, new Packet(1, (ushort)opcode, [2, 63, 0])) == CommandResult.Handled, "dispatch " + opcode);
            await Sender.DrainAsync();
        }
        public async ValueTask DisposeAsync()
        {
            await Sender.DisposeAsync(); Session.End(); Owner.Dispose(); Log.Dispose(); stop.Dispose(); output.Dispose();
        }
    }
}
