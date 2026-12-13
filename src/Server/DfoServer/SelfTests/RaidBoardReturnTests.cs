using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Party;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Raids;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network;
using DfoServer.Network.Handlers;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

// 官方 ref2 抓包「战况表→小队移动→回到城镇」定向回归：
// 2 人同分队同 Run 的卢克正式副本内，队长发 C2S72{1,2}，断言两名成员各自收到 S2C72{1,1,2}+24 AREA_USERS，
// 且整条回城段没有 0x06 USER_LEAVE、0x3F8、0x1B/1C/1D/1E；队伍与攻坚队均保留。
internal static class RaidBoardReturnTests
{
    public static async Task RunAsync(TcpTestResources resources)
    {
        int before = Count;
        string directory = Path.Combine(Path.GetTempPath(), "s5a9-raid-board-return-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var owners = new AccountOwners();
        var leases = new List<AccountOwners.Lease>();
        var sessions = new List<GameSession>();
        try
        {
            var items = resources.ItemResources;
            var repository = new CharacterRepository(Path.Combine(directory, "game.db"));
            var raids = new RaidRegistry();
            var parties = new PartyService(repository, inviteAntiEvil: _ => 0);
            var dungeons = SelfTestCatalogs.Dungeons(resources.Archive);
            var rooms = SelfTestCatalogs.Rooms(resources.Archive);
            var definition = RaidCatalog.Load(resources.Archive).PrepareResources(resources.Archive, dungeons, items.Items).Find(1)!;
            var raw = definition.Resources!.Script;
            var catalog = definition.Resources.EntryCatalog!;
            var policy = new LukeRaidRunPolicy("selftest/raid-board-return", raw.Phases.SelectMany((phase, index) =>
                phase.Dungeons.Select(dungeon => new LukeRaidMazeChoice(index, dungeon.Id,
                    catalog.Find(dungeon.Id)!.Mazes.First(maze => maze.QuestConnectionTokens.Count == 0).SourceOrdinal))).ToImmutableArray(),
                LukeRaidRunEconomy.ControlledNoOrdinaryRewards);
            for (int index = 0; index < 2; index++)
            {
                var owner = owners.Acquire("raid-board-return-" + index, () => { });
                leases.Add(owner);
                var origin = new Location(38, 0, 629, 196);
                var candidate = CharacterCreation.Prepare("Rbr" + index, resources.Characters.Get(0), origin, origin, resources.Learning.Get);
                var learning = SkillPointLedger.Synchronize(0, 0, 90,
                    candidate.InitialLearning with { Experience = resources.Growth.GetLevelStartExperience(90) }, resources.Learning);
                var role = repository.Create(owner, candidate with { Level = 90, AcceptedStoryLevel = 90,
                    CompletedQuests = [2903, 4872], InitialLearning = learning });
                var inventory = new InventoryService(items.Items, items.GoldLimits, items.EpicPieces);
                InventoryService.Commit(repository, owner, role, inventory.Grant(role, [new(raw.EntryCost!.ItemId, 2)]));
                var session = new GameSession(repository, resources.Towns, owner, entry: new(new(2, 20), 32, "[raid]"));
                sessions.Add(session);
                session.Select(0);
                session.MarkReady();
                session.CurrentParty = () => parties.Current(session);
            }
            var actors = sessions.Select(session => session.CaptureRaidActor(raids)!).ToArray();
            That(raids.Create(actors[0], 1, "BoardReturn", "BoardReturn"u8.ToArray(), 8, 1) is not null, "真实卢克攻坚队建团");
            That(raids.Invite(actors[0], actors[1], 0) is not null && raids.Respond(actors[1], actors[0].Character, true).Accepted,
                "真实邀请两人入团");
            for (int index = 0; index < 2; index++)
                That(raids.Assign(actors[0], actors[index].Character, 1) is not null, "两人编入同一分队1");
            var expected = raids.Find(actors[0])!;
            var roster = RaidPreparationPlan.Capture(expected, out _)!;
            var reservations = AntonRaidStart.PlanReservations(expected, raw.EntryCost!, raw.WaitingRoom!, resources.Towns,
                items.EpicPieces, DateTimeOffset.UtcNow, out var rejection);
            That(rejection is null && roster is not null, "沿真实费用/候战区/名册准备开团");
            var lifecycle = new RaidLifecycleAdmission("selftest/raid-board-return", DateTimeOffset.UtcNow);
            reservations = reservations.Select(row => row with { Lifecycle = lifecycle }).ToImmutableArray();
            var battle = new AntonRaidBattle(raw, kind: RaidKind.Luke);
            var start = RaidOwnerGroup.Execute(RaidKind.Luke, actors.Select(actor => (actor.Owner, actor.Character)).ToArray(), () =>
            {
                var batch = parties.PlanRaidPreparation(roster!, []).Batch!;
                var bindings = actors.Select(actor => actor.Session.PrepareRaidCombatStart(actor, battle)!).ToArray();
                var started = new RaidStarted(battle.Instance, DateTimeOffset.UtcNow,
                    expected.Members.OrderBy(member => member.Slot).Select(member => (member.Actor.Character, member.Slot, member.Squad)).ToImmutableArray());
                return raids.CommitStart(actors[0], expected, reservations, raw.EntryCost!, () => parties.CreateRaidSquads(expected, () =>
                {
                    var committed = repository.CommitRaidStart(RaidKind.Luke, definition, battle.Instance, reservations);
                    for (int index = 0; index < 2; index++) sessions[index].InstallRaidStart(reservations[index], committed[index]);
                    foreach (var binding in bindings) binding.Install();
                    return (started, committed);
                }, batch));
            });
            That(start.Error == 0 && sessions.All(session => session.StartedRaid?.InstanceId == battle.Instance),
                "真实开团提交，两人绑定同一卢克实例");
            var select = new LukeRaidDungeonService(raids, parties, catalog, policy);
            var runs = new PartyDungeonService(parties, repository);
            var notices = select.Select(sessions[0], 5054, parties.Current(sessions[0]));
            That(notices.Length == 2, "同分队两人都获得5054原生选图权限");
            var entered = runs.Enter(sessions[0], 5054, 2, dungeons, rooms, null, null, null, null);
            That(entered.Length > 0 && sessions.All(session => session.PartyDungeon is { } shared &&
                ReferenceEquals(shared, sessions[0].PartyDungeon) &&
                session.CurrentFormalDungeonScene() is { Entry.RaidEntry: { Kind: RaidKind.Luke } identity } &&
                identity.InstanceId == battle.Instance && identity.Squad == 1),
                "两人进入同一共享正式Run，RaidEntry指向同一卢克实例与分队1");
            var loaded = sessions.Select(session => session.PartyDungeon!.CompleteLoading(session)).ToArray();
            That(loaded.Sum(rows => rows.Length) > 0 && sessions.All(session => session.Phase == SessionPhase.Dungeon),
                "真实共享Run全员加载完成");
            var run = sessions[0].PartyDungeon!;
            That(sessions.All(session => ReferenceEquals(session.PartyDungeon, run) && session.Phase == SessionPhase.Dungeon &&
                session.FormalDungeonResultFocus() is null), "副本内尚无普通结算焦点，正是官方战况表回城的断点");
            using var log = new ServerLog(Path.Combine(directory, "logs"));
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var stats = new CharacterStatComputer(resources.Characters);
            var town = new TownProjection(resources.Towns, stats, null, items.EpicPieces, parties: parties);
            var commands = new GameCommandRegistry();
            var dungeonHandler = new DungeonHandler(log, dungeons, rooms, resources.Growth,
                SelfTestCatalogs.KillExperience(resources.Archive), town, new CharacterLevelProjection(stats),
                partyDungeons: runs, parties: parties);
            dungeonHandler.Register(commands);
            var settlement = new DungeonSettlementHandler(log, dungeons, SelfTestCatalogs.ClearExperience(resources.Archive),
                resources.Growth, town, rooms, SelfTestCatalogs.MonsterDrops(resources.Archive), items.Items,
                new CharacterLevelProjection(stats), partyDungeons: runs, parties: parties, raids: raids);
            settlement.Register(commands);
            commands.Seal();
            var teleport = new TeleportHandler(null!, town, null!, null!, log);
            var streams = new MemoryStream[2];
            var senders = new GameConnectionSender[2];
            var contexts = new GameConnectionContext[2];
            var frames = new List<(byte Kind, ushort Opcode, byte[] Body)>[2];
            try
            {
                for (int index = 0; index < 2; index++)
                {
                    streams[index] = new MemoryStream();
                    var captured = frames[index] = [];
                    senders[index] = new GameConnectionSender(actors[index].Owner, streams[index], stop, 0,
                        (kind, opcode, _, body, _) => captured.Add((kind, opcode, body.ToArray())));
                    contexts[index] = new GameConnectionContext(new(90 + index, IPAddress.Loopback, streams[index], stop),
                        actors[index].Owner, sessions[index], senders[index]);
                    dungeonHandler.PreparePartyContext(contexts[index]);
                    settlement.PreparePartyContext(contexts[index]);
                    teleport.PrepareContext(contexts[index]);
                }
                var result = await commands.DispatchAsync(contexts[0], new Packet(1, 72, [1, 2]));
                log.Flush();
                string logPath = Path.Combine(directory, "logs", "server.jsonl");
                string probeLog = "";
                string boardLog = "";
                if (File.Exists(logPath))
                {
                    using var read = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(read);
                    while (reader.ReadLine() is { } line)
                    {
                        if (line.Contains("raid_board_return_probe", StringComparison.Ordinal)) probeLog = line;
                        else if (line.Contains("\"raid_board_return\"", StringComparison.Ordinal)) boardLog = line;
                    }
                }
                That(result == CommandResult.Handled, $"队长C2S72{{1,2}}被战况表回城分支处理 result={result}: " + probeLog);
                foreach (var sender in senders) await sender.DrainAsync().WaitAsync(TimeSpan.FromSeconds(10));
                for (int index = 0; index < 2; index++)
                {
                    var sent = frames[index];
                    int ack = sent.FindIndex(frame => frame.Kind == 1 && frame.Opcode == 72 && frame.Body.SequenceEqual<byte>([1, 1, 2]));
                    int area = sent.FindIndex(frame => frame.Kind == 0 && frame.Opcode == (ushort)NotiPacketType.AREA_USERS);
                    That(ack >= 0 && area > ack, $"成员{index}收到S2C72{{1,1,2}}且在24 AREA_USERS之前");
                    That(!sent.Any(frame => frame.Kind == 0 && frame.Opcode == (ushort)NotiPacketType.USER_LEAVE),
                        $"成员{index}回城段不发0x06 USER_LEAVE");
                    That(!sent.Any(frame => frame.Opcode == 1016), $"成员{index}回城段不发0x3F8");
                    That(!sent.Any(frame => frame.Opcode is 27 or 28 or 29 or 30), $"成员{index}回城段不发0x1B/1C/1D/1E");
                    That(sessions[index].Phase == SessionPhase.Town && sessions[index].PartyDungeon is null,
                        $"成员{index}已回城并离开共享Run");
                }
                That(parties.Current(sessions[0]) is { Members.Length: 2 }, "回城后普通队伍仍存在，不作解散");
                That(raids.FindPartyBySession(sessions[0]) is { Members.Length: 2, Started: not null },
                    "回城后攻坚队/分队仍保留（官方Party:1语义）");
                log.Flush();
                string logText;
                using (var read = new FileStream(Path.Combine(directory, "logs", "server.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(read)) logText = reader.ReadToEnd();
                That(logText.Contains("\"raid_board_return\"", StringComparison.Ordinal) &&
                    logText.Contains("\"Mode\":\"per-member\"", StringComparison.Ordinal) &&
                    logText.Contains("\"OpCodes\"", StringComparison.Ordinal),
                    "raid_board_return按per-member记录每人实际写出的opcode");
                using (var document = JsonDocument.Parse(boardLog))
                {
                    var detail = document.RootElement.GetProperty("Detail");
                    var perMember = detail.GetProperty("PerMember").EnumerateArray().ToArray();
                    That(detail.GetProperty("Mode").GetString() == "per-member" && detail.GetProperty("Members").GetInt32() == 2 &&
                        perMember.Length == 2 && perMember.All(member =>
                            member.GetProperty("OpCodes").EnumerateArray().Select(value => value.GetInt32()).ToHashSet().IsSupersetOf(new[] { 72, 24 })),
                        "raid_board_return日志含2名成员且各人OpCodes均含72与24");
                }
                Console.WriteLine("RaidBoardReturn opcodes leader=" + OpcodeOrder(frames[0]) + " peer=" + OpcodeOrder(frames[1]));
            }
            finally
            {
                foreach (var sender in senders) if (sender is not null) await sender.DisposeAsync();
                foreach (var stream in streams) stream?.Dispose();
            }
            Console.WriteLine($"PASS {Count - before} 战况表逐人回城：2人各收72{{1,1,2}}+24，无06/3F8/1B-1E");
        }
        finally
        {
            foreach (var session in sessions) session.End();
            foreach (var lease in leases) lease.Dispose();
            TestFiles.DeleteDirectory(directory, recursive: true);
        }

        static string OpcodeOrder(List<(byte Kind, ushort Opcode, byte[] Body)> frames) =>
            string.Join(",", frames.Select(frame => (frame.Kind == 1 ? "ACK:" : "NOTI:") + frame.Opcode));
    }
}
