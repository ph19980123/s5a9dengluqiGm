using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.Game.Town;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Builders;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using DfoServer.Testing;

namespace DfoServer;

// 城内换区清场的三种临时模式及参考服帧序回归：3/22(本人) → 23 → 24，无 1707；仅对实际在场 peer 发 02。
internal static class TownTravelClearTests
{
    public static async Task RunAsync(TownCatalog towns, CharacterCatalog characters, ItemResources items)
    {
        int before = TestCheck.Count;
        string root = Path.Combine(Path.GetTempPath(), "S5A9-town-clear-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await NoPeerAsync();
            await KnownPeerAsync(mode: "forget", expectedSelf: [3, 22, 23, 24, 2, 3, 23, 22], expectResentActor: true);
            await KnownPeerAsync(mode: "preserve", expectedSelf: [3, 22, 23, 24, 3, 23, 22], expectResentActor: false);
            await DeleteModeAsync();
            await NewPeerOnlyAsync();
            await PeerLeaveAsync();
            await PartyDowngradeAsync();
            await PolicyAsync();
        }
        finally
        {
            TestFiles.DeleteDirectory(root, recursive: true);
        }

        Console.WriteLine($"PASS {TestCheck.Count - before} town travel clear mode/order assertions");

        async Task NoPeerAsync()
        {
            using var mode = SetMode(null);
            await using var rig = await Rig.CreateAsync(root, "no-peer", towns, characters, items);
            var start = rig.Count(rig.A);
            var route = FindSameTownRoute(rig.A.Session!, towns);
            TestCheck.That(route is not null, "同城镇换区夹具找到实际可走区域");
            await rig.TravelAsync(rig.A, route!.Value);
            var frames = rig.Added(rig.A, start);
            TestCheck.That(frames.Select(frame => (int)frame.Opcode).SequenceEqual(new[] { 3, 22, 23, 24 }),
                "无人在场时本人只收官方进区簇 3/22/23/24，不含 1707/02/06");
            TestCheck.That(rig.LogEntries("town_area_enter_order").Last().GetProperty("Order")
                .EnumerateArray().Select(value => value.GetUInt16()).SequenceEqual(new ushort[] { 3, 22, 23, 24 }),
                "town_area_enter_order 记录实际发给本人的 3/22/23/24 顺序");
            var clear = rig.LogEntries("town_travel_clear").Last();
            TestCheck.That(clear.GetProperty("Mode").GetString() == "preserve" &&
                clear.GetProperty("Effective").GetString() == "preserve" &&
                !clear.GetProperty("HasParty").GetBoolean() &&
                clear.GetProperty("SameTownArea").GetBoolean() &&
                clear.GetProperty("OldTown").GetInt32() == 38 && clear.GetProperty("NewTown").GetInt32() == 38 &&
                clear.GetProperty("OldArea").GetInt32() != clear.GetProperty("NewArea").GetInt32(),
                "town_travel_clear 记录未配置时的默认 preserve、无队伍、同 town 仅 area 变化及旧/新场景");
        }

        async Task KnownPeerAsync(string mode, int[] expectedSelf, bool expectResentActor)
        {
            using var env = SetMode(mode);
            await using var rig = await Rig.CreateAsync(root, "known-peer-" + mode, towns, characters, items);
            var route = FindSameTownRoute(rig.A.Session!, towns);
            TestCheck.That(route is not null, "已知同伴换区夹具找到实际可走区域");
            await rig.TravelAsync(rig.B, route!.Value);
            var start = rig.Count(rig.A);
            var peerStart = rig.Count(rig.B);
            await rig.TravelAsync(rig.A, route.Value);
            var frames = rig.Added(rig.A, start);
            TestCheck.That(frames.Select(frame => (int)frame.Opcode).SequenceEqual(expectedSelf),
                "同伴在场时 3/22 仍在 23 之前，且没有 1707：" + mode + " actual=" +
                string.Join(",", frames.Select(frame => frame.Opcode)) + " target=" + route.Value.Target);
            TestCheck.That(frames.Count(frame => frame.Opcode == 2) == (expectResentActor ? 1 : 0),
                (expectResentActor ? "forget 对已知同伴重投 02" : "preserve 保留已知表，对已知同伴不重投 02") +
                " actual=" + string.Join(",", frames.Select(frame => frame.Opcode)));
            TestCheck.That(frames.All(frame => frame.Opcode != 6), "forget/preserve 不向本人发 06 移除场上角色：" + mode);
            var clear = rig.LogEntries("town_travel_clear").Last();
            TestCheck.That(clear.GetProperty("Mode").GetString() == mode &&
                clear.GetProperty("Effective").GetString() == mode &&
                clear.GetProperty("SameTownArea").GetBoolean(), "town_travel_clear 记录请求与实际清场模式：" + mode);
            if (mode == "preserve")
                TestCheck.That(rig.Added(rig.B, peerStart).All(frame => frame.Opcode != 2),
                    "preserve 下对方也不再收到本人的 02");
        }

        async Task DeleteModeAsync()
        {
            using var env = SetMode("delete");
            await using var rig = await Rig.CreateAsync(root, "delete", towns, characters, items);
            var route = FindSameTownRoute(rig.A.Session!, towns);
            TestCheck.That(route is not null, "delete 模式夹具找到实际可走区域");
            await rig.TravelAsync(rig.B, route!.Value);
            var start = rig.Count(rig.A);
            await rig.TravelAsync(rig.A, route.Value);
            var frames = rig.Added(rig.A, start);
            TestCheck.That(frames.Select(frame => (int)frame.Opcode).SequenceEqual(new[] { 6, 3, 22, 23, 24, 2, 3, 23, 22 }),
                "delete 模式先按 v2.6.9 发 06，再发 3/22/23/24 与重投 02");
            TestCheck.That(rig.LogEntries("town_travel_clear").Last().GetProperty("Effective").GetString() == "delete",
                "town_travel_clear 记录 delete 实际生效");
        }

        async Task NewPeerOnlyAsync()
        {
            using var env = SetMode("preserve");
            await using var rig = await Rig.CreateAsync(root, "new-peer", towns, characters, items);
            var route = FindSameTownRoute(rig.A.Session!, towns);
            TestCheck.That(route is not null, "新同伴换区夹具找到实际可走区域");
            await rig.TravelAsync(rig.B, route!.Value);
            var target = rig.B.Session!.Selected!;
            using var cCancel = new CancellationTokenSource();
            using var cOwner = rig.Owners.Acquire("clear-new-peer", cCancel.Cancel);
            using var cStream = new MemoryStream();
            await using var cSender = new GameConnectionSender(cOwner, cStream, cCancel, 0, (_, _, _, _, _) => { });
            var cCharacter = rig.Repository.Create(cOwner, new("ClearNewPeer", towns.Room, towns.InitialReturn)) with
            {
                Position = target.Position
            };
            rig.Presence.Join(cOwner, cSender, cCharacter);
            await cSender.DrainAsync();
            try
            {
                var start = rig.Count(rig.A);
                await rig.TravelAsync(rig.A, route.Value);
                var frames = rig.Added(rig.A, start);
                TestCheck.That(frames.Count(frame => frame.Opcode == 2) == 1,
                    "进入新区域只对尚未 known 的新玩家发 02; actual=" +
                    string.Join(",", frames.Select(frame => frame.Opcode)) + " c=" + cCharacter.Id + " b=" + rig.B.Character.Id);
            }
            finally
            {
                rig.Presence.Remove(cSender);
            }
        }

        async Task PeerLeaveAsync()
        {
            using var env = SetMode("preserve");
            await using var rig = await Rig.CreateAsync(root, "peer-leave", towns, characters, items);
            var route = FindSameTownRoute(rig.A.Session!, towns);
            TestCheck.That(route is not null, "同伴离开夹具找到实际可走区域");
            await rig.TravelAsync(rig.B, route!.Value);
            await rig.TravelAsync(rig.A, route.Value);
            var start = rig.Count(rig.A);
            rig.Presence.Remove(rig.B.Sender);
            await rig.A.Sender.DrainAsync();
            var frames = rig.Added(rig.A, start);
            TestCheck.That(frames.Length != 0 && frames[^1].Opcode == 6 &&
                frames[^1].Body.SequenceEqual(TownPackets.RemoveActor(rig.B.Character.Id)),
                "保留 known 后同伴真正离开仍按原 Leave 逻辑发 06 移除");
        }

        async Task PartyDowngradeAsync()
        {
            using var env = SetMode("delete");
            await using var rig = await Rig.CreateAsync(root, "party", towns, characters, items, withParty: true);
            var parties = rig.Parties!;
            var invite = parties.Invite(rig.A.Session!, rig.B.Session!, 0x5A5A);
            var accepted = parties.Respond(rig.B.Session!, rig.A.Session!.Selected!.Id, 0x5A5A, true);
            TestCheck.That(invite.Accepted && accepted.Accepted && parties.Current(rig.A.Session!) is not null,
                "队伍降级夹具建立真实队伍");
            var route = FindSameTownRoute(rig.A.Session!, towns);
            TestCheck.That(route is not null, "队伍降级夹具找到实际可走区域");
            var start = rig.Count(rig.A);
            await rig.TravelAsync(rig.A, route!.Value);
            var frames = rig.Added(rig.A, start);
            TestCheck.That(frames.All(frame => frame.Opcode != 6),
                "有队伍时 delete 自动降级 forget，不向本人发 06");
            var clear = rig.LogEntries("town_travel_clear").Last();
            TestCheck.That(clear.GetProperty("Mode").GetString() == "delete" &&
                clear.GetProperty("Effective").GetString() == "forget" &&
                clear.GetProperty("HasParty").GetBoolean(),
                "town_travel_clear 同时记录请求 delete 与实际降级 forget/HasParty");
        }

        static Task PolicyAsync()
        {
            TestCheck.That(TownProjection.EffectiveTownAreaClear(SceneActorClear.Delete, hasParty: false, sameTownAreaSwitch: true) == SceneActorClear.Delete,
                "无队伍 delete 保持 delete");
            TestCheck.That(TownProjection.EffectiveTownAreaClear(SceneActorClear.Delete, hasParty: true, sameTownAreaSwitch: true) == SceneActorClear.Forget,
                "有队伍 delete 降级 forget");
            TestCheck.That(TownProjection.EffectiveTownAreaClear(SceneActorClear.Preserve, hasParty: false, sameTownAreaSwitch: true) == SceneActorClear.Preserve,
                "同 town 仅 area 变化 preserve 保持 preserve");
            TestCheck.That(TownProjection.EffectiveTownAreaClear(SceneActorClear.Preserve, hasParty: false, sameTownAreaSwitch: false) == SceneActorClear.Forget,
                "跨城镇/房间 preserve 回退 forget");
            return Task.CompletedTask;
        }
    }

    static (AreaRequest Request, Location Target)? FindSameTownRoute(GameSession session, TownCatalog towns)
    {
        var character = session.Selected!;
        var completed = character.CompletedQuests.ToHashSet();
        foreach (var key in towns.Areas.Keys.Where(key => key.Item1 == character.Position.Town && key.Item2 != character.Position.Area)
                     .OrderBy(key => key.Item2))
        {
            var probe = new Location(key.Item1, key.Item2, 0, 0);
            var entrance = towns.Entrance(character.Position, probe, completed);
            if (entrance is null || towns.IsRoom(entrance, completed) || towns.IsGuildHall(entrance, completed)) continue;
            var request = new AreaRequest(entrance.Town, entrance.Area, entrance.X, entrance.Y, 5,
                character.Position.Town, character.Position.Area, 0);
            if (TownTravel.Plan(character, request, towns, completed).Accepted) return (request, entrance);
        }

        return null;
    }

    static IDisposable SetMode(string? value)
    {
        string? previous = Environment.GetEnvironmentVariable(TownProjection.TownAreaClearVariable);
        Environment.SetEnvironmentVariable(TownProjection.TownAreaClearVariable, value);
        return new Restore(() => Environment.SetEnvironmentVariable(TownProjection.TownAreaClearVariable, previous));
    }

    sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    sealed class Rig : IAsyncDisposable
    {
        public required CharacterRepository Repository { get; init; }
        public required AccountOwners Owners { get; init; }
        public required TownPresence Presence { get; init; }
        public required TownProjection Projection { get; init; }
        public required ServerLog Log { get; init; }
        public required Client A { get; init; }
        public required Client B { get; init; }
        public PartyService? Parties { get; init; }
        string LogPath => Path.Combine(LogDirectory, "server.jsonl");
        public required string LogDirectory { get; init; }

        public static async Task<Rig> CreateAsync(string root, string name, TownCatalog towns, CharacterCatalog characters,
            ItemResources items, bool withParty = false)
        {
            string directory = Path.Combine(root, name);
            Directory.CreateDirectory(directory);
            var repository = new CharacterRepository(Path.Combine(directory, "game.db"));
            var owners = new AccountOwners();
            var stats = new CharacterStatComputer(characters);
            var presence = new TownPresence(towns);
            var log = new ServerLog(directory);
            var parties = withParty ? new PartyService(repository, inviteAntiEvil: _ => 0) : null;
            var projection = new TownProjection(towns, stats, presence, items.EpicPieces, parties: parties, log: log);
            var a = await Client.CreateAsync("clear-a", "ClearA", owners, repository, towns, presence, 1);
            var b = await Client.CreateAsync("clear-b", "ClearB", owners, repository, towns, presence, 2);
            var rig = new Rig
            {
                Repository = repository, Owners = owners, Presence = presence, Projection = projection, LogDirectory = directory,
                Log = log, Parties = parties, A = a, B = b
            };
            await a.Sender.DrainAsync();
            await b.Sender.DrainAsync();
            return rig;
        }

        public int Count(Client client) => Frames(client.Stream).Length;

        public (byte Kind, ushort Opcode, byte[] Body)[] Added(Client client, int start) =>
            Frames(client.Stream).Skip(start).ToArray();

        public async Task TravelAsync(Client client, (AreaRequest Request, Location Target) route)
        {
            TestCheck.That(client.Session.Travel(route.Request, out var receipt) && receipt is not null,
                "城内换区在真实会话中提交：" + client.Name);
            await Projection.TravelAsync(client.Context, receipt!);
            await A.Sender.DrainAsync();
            await B.Sender.DrainAsync();
        }

        public JsonElement[] LogEntries(string kind)
        {
            Log.Flush();
            var result = new List<JsonElement>();
            if (!File.Exists(LogPath)) return [];
            using var stream = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.GetProperty("Kind").GetString() == kind)
                    result.Add(document.RootElement.GetProperty("Detail").Clone());
            }

            return [.. result];
        }

        public async ValueTask DisposeAsync()
        {
            Presence.Remove(A.Sender);
            Presence.Remove(B.Sender);
            await A.DisposeAsync();
            await B.DisposeAsync();
            Log.Dispose();
        }
    }

    sealed class Client : IAsyncDisposable
    {
        public required string Name { get; init; }
        public required AccountOwners.Lease Owner { get; init; }
        public required CancellationTokenSource Cancel { get; init; }
        public required MemoryStream Stream { get; init; }
        public required GameConnectionSender Sender { get; init; }
        public required GameSession Session { get; init; }
        public required GameConnectionContext Context { get; init; }
        public required Character Character { get; init; }

        public static async Task<Client> CreateAsync(string account, string name, AccountOwners owners, CharacterRepository repository,
            TownCatalog towns, TownPresence presence, int id)
        {
            var cancel = new CancellationTokenSource();
            var owner = owners.Acquire(account, cancel.Cancel);
            repository.Create(owner, new NewCharacter(name, towns.Room, towns.InitialReturn)
            {
                Level = 95, CompletedQuests = [3155, 3156]
            });
            var session = new GameSession(repository, towns, owner);
            session.Select(0);
            session.MarkReady();
            TestCheck.That(session.LeaveRoom() && session.Selected!.Position == towns.InitialReturn,
                "城镇换区夹具角色离开房间到普通区域");
            var character = session.Selected!;
            var stream = new MemoryStream();
            var sender = new GameConnectionSender(owner, stream, cancel, 0, (_, _, _, _, _) => { });
            var context = new GameConnectionContext(new(id, IPAddress.Loopback, stream, cancel), owner, session, sender);
            presence.Join(owner, sender, character);
            var client = new Client
            {
                Name = name, Owner = owner, Cancel = cancel, Stream = stream, Sender = sender, Session = session,
                Context = context, Character = character
            };
            await sender.DrainAsync();
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            await Sender.DisposeAsync();
            Owner.Dispose();
            Cancel.Dispose();
            Stream.Dispose();
        }
    }

    static (byte Kind, ushort Opcode, byte[] Body)[] Frames(MemoryStream stream)
    {
        byte[] raw = stream.ToArray();
        var result = new List<(byte, ushort, byte[])>();
        int at = 0;
        ushort sequence = 0;
        while (at < raw.Length)
        {
            if (at + 16 > raw.Length) throw new InvalidOperationException("frame header truncated");
            int size = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(at + 3));
            if (size < 16 || at + size > raw.Length ||
                BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(at + 11)) != sequence++)
                throw new InvalidOperationException("sender frame sequence/length invalid");
            result.Add((raw[at], BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(at + 1)), raw[(at + 16)..(at + size)]));
            at += size;
        }

        return [.. result];
    }
}
