using System.Net;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using DfoServer.Game.BattlePass;
using DfoServer.Game.Events;
using DfoServer.GameWorld.BattlePass;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Session;
using DfoServer.Game.Town;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Handlers;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using DfoServer.Testing;

namespace DfoServer;

internal static class TownTravelPublicationTests
{
    public static async Task RunAsync(TownCatalog towns, CharacterCatalog characters, ItemResources items)
    {
        int before = TestCheck.Count;
        var computer = new CharacterStatComputer(characters);
        string root = Path.Combine(Path.GetTempPath(), "S5A9-travel-publication-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await NormalAsync();
            await AreaUsersAsync();
            foreach (bool reselect in new[] { true, false })
            foreach (bool beforeClear in new[] { true, false })
                await InterruptedAsync(reselect, beforeClear);
        }
        finally { TestFiles.DeleteDirectory(root, recursive: true); }
        Console.WriteLine($"PASS {TestCheck.Count - before} town travel publication assertions");

        async Task NormalAsync()
        {
            var repository = new CharacterRepository(Path.Combine(root, "normal.db"));
            var owners = new AccountOwners();
            using var owner = owners.Acquire("normal-travel", () => { });
            repository.Create(owner, new("NormalTravel", towns.Room, towns.InitialReturn));
            var session = new GameSession(repository, towns, owner);
            session.Select(0);
            session.MarkReady();
            var presence = new TownPresence(towns);
            var projection = new TownProjection(towns, computer, presence, items.EpicPieces);
            using var stop = new CancellationTokenSource();
            using var stream = new MemoryStream();
            var sent = new List<string>();
            await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, action) => sent.Add(action));
            var context = new GameConnectionContext(new(1, IPAddress.Loopback, stream, stop), owner, session, sender);
            projection.Join(context);
            TestCheck.That(session.LeaveRoom(out var receipt), "普通出房产生回执");
            await projection.TravelAsync(context, receipt!);
            TestCheck.That(sent.SequenceEqual(["area", "transition"]) && presence.Count == 1, "出房只发布23/24并加入实际提交场景");
            projection.Move(context);
            sent.Clear();
            var outside = session.Selected!;
            TestCheck.That(session.Travel(new(towns.Room.Town, towns.Room.Area, towns.Room.X, towns.Room.Y, 5,
                outside.Position.Town, outside.Position.Area, 0), out var returned), "有坐标回房产生回执");
            await projection.TravelAsync(context, returned!);
            TestCheck.That(sent.SequenceEqual(["area", "transition", "room_return_town"]) && presence.Count == 1,
                "入房保留23/24/1379顺序，不追加选角124");
            TestCheck.That(repository.LoadCharacter(owner, 0).Revision == returned!.Character.Revision &&
                session.CanPublishTravel(returned), "发布不会再次提交旅行或改变回执");
            session.ReturnToRoster(); session.Select(0); session.MarkReady(); projection.Join(context);
            sent.Clear();
            await projection.TravelAsync(context, returned, auraTeleport: true);
            TestCheck.That(sent.Count == 0 && presence.Count == 1,
                "旧选角回执不发送出发、到达或切图，也不移除新会话成员");
            projection.Remove(context);
        }

        async Task InterruptedAsync(bool reselect, bool beforeClear)
        {
            var repository = new CharacterRepository(Path.Combine(root, $"interrupt-{reselect}-{beforeClear}.db"));
            var owners = new AccountOwners();
            using var owner = owners.Acquire("interrupted-travel", () => { });
            repository.Create(owner, new("QueuedTravel", towns.Room, towns.InitialReturn));
            var session = new GameSession(repository, towns, owner);
            session.Select(0);
            session.MarkReady();
            var presence = new TownPresence(towns);
            var projection = new TownProjection(towns, computer, presence, items.EpicPieces);
            using var log = new ServerLog(root);
            var commands = new GameCommandRegistry();
            new TownHandler(projection, log).Register(commands);
            commands.Seal();
            using var stop = new CancellationTokenSource();
            using var stream = new HeldOutput();
            var sent = new List<string>();
            await using var sender = new GameConnectionSender(owner, stream, stop, 0, (_, _, _, _, action) => sent.Add(action));
            var context = new GameConnectionContext(new(2, IPAddress.Loopback, stream, stop), owner, session, sender);
            projection.Join(context);
            long epoch = session.SelectionEpoch;
            long revision = session.Selected!.Revision;
            Task first = beforeClear ? sender.Send(1, 0, [], "held") : Task.CompletedTask;
            if (beforeClear)
                await stream.Started.WaitAsync(TimeSpan.FromSeconds(5));
            var publication = commands.DispatchAsync(context, new(1, (ushort)CmdPacketType.PREV_VILLAGE, []));
            TownTravelReceipt? receipt = null;
            try
            {
                if (!beforeClear)
                    await stream.Started.WaitAsync(TimeSpan.FromSeconds(5));
                receipt = new(session.Selected!, owner.Generation, epoch);
                TestCheck.That(receipt.Character.Revision == revision + 1 && receipt.Character.Position == towns.InitialReturn &&
                    repository.LoadCharacter(owner, 0).Position == towns.InitialReturn && !publication.IsCompleted, "等待清场/网络期间位置已先提交");
                TestCheck.That(presence.Count == 0, "旅行等待期间已离开原成员集合");
                if (reselect)
                {
                    session.ReturnToRoster();
                    session.Select(0);
                    session.MarkReady();
                    projection.Join(context);
                }
                else
                {
                    session.UpdateProgress(new(CharacterProgressField.Level, owner.Account, receipt.Character.Name, 2, 0));
                    TestCheck.That(session.Selected!.Revision == receipt.Character.Revision, "GM替换快照保持revision");
                }
            }
            finally { stream.Release(); }
            await first.WaitAsync(TimeSpan.FromSeconds(5));
            if (reselect)
            {
                TestCheck.That(await publication.WaitAsync(TimeSpan.FromSeconds(5)) == CommandResult.Handled, "新epoch跳过旧切图结果");
                TestCheck.That(presence.Count == 1 && !stop.IsCancellationRequested, "旧结果不移除或重新加入新角色成员");
                projection.Move(context);
                await projection.TravelAsync(context, receipt!);
                TestCheck.That(presence.Count == 1, "已经过期的回执在清场前即被拦截");
            }
            else
            {
                bool failed = false;
                try { await publication.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (InvalidOperationException) { failed = true; }
                TestCheck.That(failed && stop.IsCancellationRequested && presence.Count == 0, "同选角快照变化终止发送连接，不以不完整切图继续运行");
                var saved = repository.LoadCharacter(owner, 0);
                TestCheck.That(saved.Level == 2 && saved.Position == towns.InitialReturn && saved.Revision == receipt!.Character.Revision,
                    "发布失败保留已提交位置和GM更新，供重登恢复");
            }
            TestCheck.That(sent.SequenceEqual(beforeClear ? ["held"] : ["area"]),
                "原回执失效后不混发后续包；已经开始写入的首帧保留在途边界");
            projection.Remove(context);
        }

        // 进区24必须列出目标区域全部在场者：2人/3人/其他人不在本区/对方离开后count同步减少。
        async Task AreaUsersAsync()
        {
            string dir = Path.Combine(root, "area-users");
            Directory.CreateDirectory(dir);
            var repository = new CharacterRepository(Path.Combine(dir, "game.db"));
            var owners = new AccountOwners();
            var presence = new TownPresence(towns);
            using var log = new ServerLog(Path.Combine(dir, "logs"));
            var projection = new TownProjection(towns, computer, presence, items.EpicPieces, log: log);
            using var bCancel = new CancellationTokenSource();
            using var cCancel = new CancellationTokenSource();
            using var dCancel = new CancellationTokenSource();
            using var bOwner = owners.Acquire("area-user-b", () => bCancel.Cancel());
            using var cOwner = owners.Acquire("area-user-c", () => cCancel.Cancel());
            using var dOwner = owners.Acquire("area-user-d", () => dCancel.Cancel());
            repository.Create(bOwner, new("AreaUserB", towns.Room, towns.InitialReturn));
            repository.Create(cOwner, new("AreaUserC", towns.Room, towns.InitialReturn));
            repository.Create(dOwner, new("AreaUserD", towns.Room, towns.InitialReturn));
            var bSession = new GameSession(repository, towns, bOwner);
            var cSession = new GameSession(repository, towns, cOwner);
            var dSession = new GameSession(repository, towns, dOwner);
            bSession.Select(0); bSession.MarkReady();
            cSession.Select(0); cSession.MarkReady();
            dSession.Select(0); dSession.MarkReady();
            // 新角色选角落在赛丽亚房间；B/C出门到目标街区，D留在房间作为“别的区域”的对照。
            TestCheck.That(bSession.LeaveRoom(out _) && cSession.LeaveRoom(out _), "目标街区同伴预置出门");
            TestCheck.That(bSession.Selected!.Position == towns.InitialReturn && cSession.Selected!.Position == towns.InitialReturn,
                "目标街区同伴位于初始街区");
            await using var bSender = new GameConnectionSender(bOwner, Stream.Null, bCancel, 0, (_, _, _, _, _) => { });
            await using var cSender = new GameConnectionSender(cOwner, Stream.Null, cCancel, 0, (_, _, _, _, _) => { });
            await using var dSender = new GameConnectionSender(dOwner, Stream.Null, dCancel, 0, (_, _, _, _, _) => { });
            // B在目标街区、D在另一个区域；C稍后才加入。先只有B，保证首次进区是2人。
            presence.Join(bOwner, bSender, bSession.Selected!);
            presence.Join(dOwner, dSender, dSession.Selected!);
            var bCharacter = bSession.Selected!;
            var cCharacter = cSession.Selected!;

            var two = await EnterTownAsync("area-user-a1");
            Check(two, bCharacter);
            TestCheck.That(two.Ids.SequenceEqual(new[] { two.Self, bCharacter.Id }),
                "进区24按本人+在场同伴顺序列出actorId，且不含其它区域的D");
            CheckLog(two);

            presence.Join(cOwner, cSender, cCharacter);
            var three = await EnterTownAsync("area-user-a2");
            Check(three, bCharacter, cCharacter);
            TestCheck.That(three.Ids.SequenceEqual(new[] { three.Self, bCharacter.Id, cCharacter.Id }),
                "第三人加入后进区24的count=3并包含全部actorId");
            CheckLog(three);

            presence.Remove(cSender);
            var reduced = await EnterTownAsync("area-user-a3");
            Check(reduced, bCharacter);
            TestCheck.That(reduced.Ids.SequenceEqual(new[] { reduced.Self, bCharacter.Id }),
                "同伴离开后再次进区24的count正确减少");
            CheckLog(reduced);

            // 首次入镇路径同样列出目标区域现有成员（EnterAsync 的 24 与换区共用同一构造）。
            var firstEntry = await FirstEntryAsync("area-user-a4");
            Check(firstEntry, bCharacter);
            CheckLog(firstEntry);

            presence.Remove(bSender);
            presence.Remove(dSender);

            async Task<(ushort Self, ushort[] Ids, byte[] Body)> EnterTownAsync(string account)
            {
                using var aCancel = new CancellationTokenSource();
                using var aOwner = owners.Acquire(account, () => aCancel.Cancel());
                repository.Create(aOwner, new(account.Replace('-', '_'), towns.Room, towns.InitialReturn));
                var session = new GameSession(repository, towns, aOwner);
                session.Select(0); session.MarkReady();
                using var aStream = new MemoryStream();
                var frames = new ConcurrentQueue<(ushort Opcode, byte[] Body)>();
                await using var sender = new GameConnectionSender(aOwner, aStream, aCancel, 0, (kind, opcode, _, body, _) =>
                {
                    if (kind == 0) frames.Enqueue((opcode, body.ToArray()));
                });
                var context = new GameConnectionContext(new(7, IPAddress.Loopback, aStream, aCancel), aOwner, session, sender);
                TestCheck.That(session.LeaveRoom(out var receipt), "进区夹具从赛丽亚房间出门");
                var direct = presence.ScenePeers(aOwner, receipt!.Character, context.Channel);
                if (!direct.Any(peer => peer.Id == bCharacter.Id))
                {
                    var sceneA = towns.Scene(receipt.Character.Position, receipt.Character.CompletedQuests.ToHashSet());
                    var sceneB = towns.Scene(bCharacter.Position, bCharacter.CompletedQuests.ToHashSet());
                    TestCheck.That(false,
                        $"进区前ScenePeers能看到目标街区同伴 direct={string.Join(',', direct.Select(peer => peer.Id))} " +
                        $"aPos={receipt.Character.Position} bPos={bCharacter.Position} " +
                        $"aScene={sceneA} bScene={sceneB} ch={context.Channel} " +
                        $"aQuests={receipt.Character.CompletedQuests.Length} bQuests={bCharacter.CompletedQuests.Length} " +
                        $"aGuild={receipt.Character.Guild?.Id} bGuild={bCharacter.Guild?.Id}");
                }
                await projection.TravelAsync(context, receipt!);
                byte[] body = frames.Last(frame => frame.Opcode == 24).Body;
                ushort self = session.Selected!.Id;
                presence.Remove(sender);
                return (self, ParseIds(body), body);
            }

            async Task<(ushort Self, ushort[] Ids, byte[] Body)> FirstEntryAsync(string account)
            {
                using var aCancel = new CancellationTokenSource();
                using var aOwner = owners.Acquire(account, () => aCancel.Cancel());
                var created = repository.Create(aOwner, new(account.Replace('-', '_'), towns.Room, towns.InitialReturn));
                var session = new GameSession(repository, towns, aOwner);
                session.Select(0);
                session.MarkReady();
                // 新角色选角落在赛丽亚房间；先出门到初始街区，才能验证首次入镇的24列出目标区域现有成员。
                TestCheck.That(session.LeaveRoom(out _), "首次入镇夹具预置街区位置");
                using var aStream = new MemoryStream();
                var frames = new ConcurrentQueue<(ushort Opcode, byte[] Body)>();
                await using var sender = new GameConnectionSender(aOwner, aStream, aCancel, 0, (kind, opcode, _, body, _) =>
                {
                    if (kind == 0) frames.Enqueue((opcode, body.ToArray()));
                });
                var context = new GameConnectionContext(new(8, IPAddress.Loopback, aStream, aCancel), aOwner, session, sender);
                var projected = await projection.EnterAsync(context);
                TestCheck.That(projected.Character.Id == created.Id && session.Selected!.Id == created.Id,
                    "首次入镇使用实际选中角色发布24");
                byte[] body = frames.Last(frame => frame.Opcode == 24).Body;
                return (created.Id, ParseIds(body), body);
            }

            static ushort[] ParseIds(byte[] body)
            {
                int count = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(2));
                return Enumerable.Range(0, count)
                    .Select(index => BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(4 + index * 9))).ToArray();
            }

            static void Check((ushort Self, ushort[] Ids, byte[] Body) frame, params Character[] peers)
            {
                int count = BinaryPrimitives.ReadUInt16LittleEndian(frame.Body.AsSpan(2));
                TestCheck.That(count == 1 + peers.Length && frame.Body.Length == 4 + 9 * count,
                    $"进区24的count与实际在场人数一致且正文长度匹配 actual={count} len={frame.Body.Length} " +
                    $"ids={string.Join(',', frame.Ids)} peers={peers.Length} body={Convert.ToHexString(frame.Body)}");
                TestCheck.That(frame.Ids[0] == frame.Self, "进区24首条为本人");
                for (int index = 0; index < peers.Length; index++)
                {
                    int at = 4 + 9 * (index + 1);
                    var position = peers[index].Position;
                    TestCheck.That(
                        BinaryPrimitives.ReadUInt16LittleEndian(frame.Body.AsSpan(at)) == peers[index].Id &&
                        BinaryPrimitives.ReadUInt16LittleEndian(frame.Body.AsSpan(at + 2)) == position.X &&
                        BinaryPrimitives.ReadUInt16LittleEndian(frame.Body.AsSpan(at + 4)) == position.Y &&
                        frame.Body[at + 6] == position.Direction &&
                        frame.Body[at + 7] == (byte)(1 | (peers[index].VisibilityFlags & 2)) &&
                        frame.Body[at + 8] == 1,
                        "进区24的同伴条目携带actorId、位置、方向、显示状态与尾字节");
                }
            }

            void CheckLog((ushort Self, ushort[] Ids, byte[] Body) frame)
            {
                log.Flush();
                using var stream = new FileStream(Path.Combine(dir, "logs", "server.jsonl"), FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                string[] lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                (int Count, int[] Actors)? last = null;
                foreach (string line in lines)
                {
                    using var document = JsonDocument.Parse(line);
                    if (document.RootElement.GetProperty("Kind").GetString() != "town_area_users") continue;
                    var detail = document.RootElement.GetProperty("Detail");
                    last = (detail.GetProperty("Count").GetInt32(),
                        detail.GetProperty("Actors").EnumerateArray().Select(value => value.GetInt32()).ToArray());
                }
                TestCheck.That(last is { } row && row.Count == frame.Ids.Length &&
                        row.Actors.SequenceEqual(frame.Ids.Select(id => (int)id)),
                    "town_area_users日志的Count与actorId列表与实际24一致");
            }
        }
    }

    // 复用已加载的TCP资源；场景本身验证真实的进程内发送器和活动工作任务。
    internal static async Task RunServerEventPublicationAsync(TcpTestResources resources)
    {
        int before = TestCheck.Count;
        string root = Path.Combine(Path.GetTempPath(), "S5A9-event-publication-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var start = new DateTimeOffset(2026, 10, 29, 6, 0, 0, TimeSpan.FromHours(8));
        var catalog = BattlePassCatalog.Load(resources.Archive);
        try
        {
            await Scenario(false);
            await Scenario(true);
            await CalendarBoundaryAsync();
        }
        finally { TestFiles.DeleteDirectory(root, recursive: true); }
        Console.WriteLine($"PASS {TestCheck.Count - before} server event publication assertions");

        async Task CalendarBoundaryAsync()
        {
            var clock = new DfoServer.Testing.Inventory.DailyBoosterTestClock(start);
            string database = Path.Combine(root, "calendar-boundary.db");
            var repository = new CharacterRepository(database);
            using var owner = new AccountOwners().Acquire("calendar-boundary", () => { });
            repository.Create(owner, new("CalendarRole", resources.Towns.Room, resources.Towns.InitialReturn));
            var session = new GameSession(repository, resources.Towns, owner, timeProvider: clock);
            session.Select(0); session.MarkReady();
            var events = new ServerEventService(new ServerEventRepository(database), clock);
            events.Schedule(64, start.AddSeconds(1), start.AddSeconds(2));
            var town = new TownProjection(resources.Towns, new CharacterStatComputer(resources.Characters), null,
                resources.ItemResources.EpicPieces, clock: clock, events: events);
            using var stop = new CancellationTokenSource();
            using var stream = new MemoryStream();
            using var updated = new SemaphoreSlim(0);
            byte[] latest = [];
            await using var sender = new GameConnectionSender(owner, stream, stop, 0, (kind, opcode, _, body, _) =>
            {
                if (kind != 0 || opcode != 108) return;
                using var input = new MemoryStream(body.ToArray());
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                using var plain = new MemoryStream(); zlib.CopyTo(plain);
                latest = plain.ToArray(); updated.Release();
            });
            var context = new GameConnectionContext(new(3, IPAddress.Loopback, stream, stop), owner, session, sender);
            using var log = new ServerLog(root);
            await using var projection = new ServerEventProjection(context, events, town, log, clock);
            context.ServerEvents = projection;
            await town.ServerEventsAsync(context);
            await CheckAsync(false);
            await clock.WaitForOneShotTimerAsync(start.AddSeconds(1));
            clock.Advance(TimeSpan.FromSeconds(1)); await CheckAsync(true);
            await clock.WaitForOneShotTimerAsync(start.AddSeconds(2));
            clock.Advance(TimeSpan.FromSeconds(1)); await CheckAsync(false);
            events.Override(64, true); await CheckAsync(true);
            events.Override(64, false); await CheckAsync(false);

            async Task CheckAsync(bool active)
            {
                TestCheck.That(await updated.WaitAsync(TimeSpan.FromSeconds(5)), "日历时间或GM状态变化主动发布108");
                ActivityCalendarWireChecks.LegacyDirectory(latest, doubleGold: active);
            }
        }

        async Task Scenario(bool reselect)
        {
            string scenarioRoot = Path.Combine(root, reselect ? "reselect" : "same-character");
            Directory.CreateDirectory(scenarioRoot);
            var items = resources.ItemResources;
            var clock = new DfoServer.Testing.Inventory.DailyBoosterTestClock(reselect ? start.AddSeconds(-1) : start.AddHours(1));
            var repository = new CharacterRepository(Path.Combine(scenarioRoot, "game.db"));
            var policy = new BattlePassMissionPolicy("event2520-publication", start, catalog);
            repository.ConfigureBattlePassMissions(policy);
            var owners = new AccountOwners();
            using var owner = owners.Acquire("event-publication", () => { });
            foreach (string name in new[] { "EventOne", "EventTwo" })
                repository.Create(owner, new NewCharacter(name, resources.Towns.Room, resources.Towns.InitialReturn) { Level = 95 });
            var session = new GameSession(repository, resources.Towns, owner, timeProvider: clock);
            session.Select(0); session.MarkReady();
            var initial = session.Selected!;
            long epoch = session.SelectionEpoch;
            var events = new ServerEventService(new ServerEventRepository(Path.Combine(scenarioRoot, "game.db")), clock);
            events.Override(2532, true); // 仅用于隔离夹具初始化；战令边界变化不使用活动开关。
            var stats = new CharacterStatComputer(resources.Characters);
            var town = new TownProjection(resources.Towns, stats, null, items.EpicPieces,
                clock: clock, events: events, mileageShop: items.CashShop.Mileage) { BattlePassMissions = policy };
            using var stop = new CancellationTokenSource();
            using var stream = new GameSenderBudgetTests.HeldStream();
            if (reselect) stream.Release.TrySetResult();
            var frames = new ConcurrentQueue<(byte Kind, ushort Opcode, byte[] Body, string Action)>();
            var actual108 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var sender = new GameConnectionSender(owner, stream, stop, 0, (kind, opcode, _, body, action) =>
            {
                frames.Enqueue((kind, opcode, body.ToArray(), action));
                if (kind == 0 && opcode == 108) actual108.TrySetResult();
            });
            var context = new GameConnectionContext(new(1, IPAddress.Loopback, stream, stop), owner, session, sender);
            using var log = new ServerLog(Path.Combine(scenarioRoot, "logs"));
            await using var projection = new ServerEventProjection(context, events, town, log, clock);
            context.ServerEvents = projection;
            bool gateHeld = false;
            try
            {
                if (!reselect)
                {
                    await context.CommandGate.WaitAsync(); gateHeld = true;
                    Task held = sender.Send(1, 0, [], "held");
                    await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    long heldBytes = sender.PendingBytes;
                    bool Current() => ReferenceEquals(session.Selected, initial);
                    using (sender.QueuePublication((Func<bool>)Current))
                        await town.ServerEventsAsync(context, Current);
                    TestCheck.That(sender.PendingBytes > heldBytes && !actual108.Task.IsCompleted,
                        "共享活动快照仅排队，实际写泵仍被首帧阻塞");
                    session.UpdateProgress(new(CharacterProgressField.Level, owner.Account, initial.Name, 2, 0));
                    var updated = session.Selected!;
                    TestCheck.That(!Current() && updated.Id == initial.Id && session.SelectionEpoch == epoch && updated.Revision == initial.Revision,
                        "真实GM更新使捕获守卫失效，同时角色号、epoch和revision不变");
                    stream.Release.TrySetResult();
                    await held.WaitAsync(TimeSpan.FromSeconds(5));
                    await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    TestCheck.That(!frames.Any(row => row.Opcode == 108) && !actual108.Task.IsCompleted,
                        "失效共享108出队时被拒绝，不能记成已经展示");
                    context.CommandGate.Release(); gateHeld = false;
                    await actual108.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    var written = frames.Where(row => row.Kind == 0 && row.Opcode == 108).ToArray();
                    TestCheck.That(written.Length == 1, "原worker在同选角守卫失效后补发且只补发一份当前108");
                    Validate108(written[0].Body, true, checked((uint)policy.End.ToUnixTimeSeconds()));
                    TestCheck.That(!stop.IsCancellationRequested && session.Selected!.Id == initial.Id,
                        "同一角色保持在线并收到恢复快照");
                }
                else
                {
                    await town.ServerEventsAsync(context);
                    var first = frames.Where(row => row.Opcode == 108).ToArray();
                    TestCheck.That(first.Length == 1, "旧角色先收到未开始期的完整初始化108");
                    Validate108(first[0].Body, false, checked((uint)policy.End.ToUnixTimeSeconds()));
                    await clock.WaitForOneShotTimerAsync(start);
                    await context.CommandGate.WaitAsync(); gateHeld = true;
                    clock.Advance(TimeSpan.FromSeconds(1));
                    session.ReturnToRoster(); session.Select(1); session.MarkReady();
                    var selected = session.Selected!;
                    TestCheck.That(session.SelectionEpoch != epoch && selected.Id != initial.Id,
                        "开始边界已经唤醒但仍被gate挡住时，真实切换到另一角色");
                    await town.ServerEventsAsync(context);
                    context.CommandGate.Release(); gateHeld = false;
                    await clock.WaitForOneShotTimerAsync(start.AddDays(30));
                    await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    var written = frames.Where(row => row.Kind == 0 && row.Opcode == 108).ToArray();
                    TestCheck.That(written.Length == 2 && session.Selected!.Id == selected.Id && !stop.IsCancellationRequested,
                        "新角色仅收到自己的当前初始化108，旧边界唤醒不追加过期刷新");
                    Validate108(written[1].Body, true, checked((uint)policy.End.ToUnixTimeSeconds()));
                }
            }
            finally
            {
                stream.Release.TrySetResult();
                if (gateHeld) context.CommandGate.Release();
            }
        }

        static void Validate108(byte[] compressed, bool active, uint battlePassEnd)
        {
            using var input = new MemoryStream(compressed);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            byte[] bounded = new byte[32768]; int size = 0;
            while (size < bounded.Length)
            {
                int count = zlib.Read(bounded, size, bounded.Length - size);
                if (count == 0) break;
                size += count;
            }
            using var expected = new MemoryStream();
            using (var writer = new BinaryWriter(expected, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                ushort[] ids = active ? [2037, 2378, 2395, 333, 2522, 2514, 2532, 266, 2520] : [2037, 2378, 2395, 333, 2522, 2514, 2532, 266];
                writer.Write(checked((ushort)ids.Length));
                foreach (ushort id in ids) { writer.Write(id); writer.Write(1u); writer.Write(0u); writer.Write(0u); writer.Write((byte)0); }
                writer.Write((byte)(active ? 5 : 4));
                foreach (ushort id in active ? new ushort[] { 2037, 2522, 2395, 2514, 2520 } : new ushort[] { 2037, 2522, 2395, 2514 })
                {
                    writer.Write(id);
                    uint first = id == 2037 ? 8u : id == 2520 ? battlePassEnd : 0u;
                    for (int index = 0; index < 12; index++) writer.Write(index == 0 ? first : 0u);
                }
            }
            TestCheck.That(zlib.ReadByte() == -1 && ActivityCalendarWireChecks.LegacyDirectory(bounded[..size]).AsSpan().SequenceEqual(expected.ToArray()),
                "独立完整108逐字节保留原目录及原24个active数值，含2522的12个零值及活动期2520季末时间和11个零值");
        }
    }

    sealed class HeldOutput : MemoryStream
    {
        readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Started => started.Task;
        public void Release() => release.TrySetResult();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            await base.WriteAsync(buffer, cancellationToken);
        }
    }
}
