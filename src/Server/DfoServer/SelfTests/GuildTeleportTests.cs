using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Guild;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Guilds;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class GuildTeleportTests
{
    const int TeleportCost = 5, StartingCoins = 50;
    static readonly GuildTeleportRequest Destination = new(new(2, 0, 20, 20, 5), 0);
    static string Key(int value) => value.ToString("x64");

    public static void RunCore()
    {
        int before = Count;
        That(GuildTeleportRequests.TryBegin([2, 0, 20, 0, 20, 0, 5, 0], out var parsed) && parsed == Destination &&
            !GuildTeleportRequests.TryBegin([2, 0, 20, 0, 20, 0, 5, 1], out _) &&
            !GuildTeleportRequests.TryBegin([2, 0, 0, 128, 20, 0, 5, 0], out _) &&
            !GuildTeleportRequests.TryBegin([2, 0, 20, 0, 20, 0, 5, 0, 0], out _),
            "434公会来源0与光环来源1严格区分，坐标保留有符号16位边界且消费完整包体");
        Bytes(GuildTeleportPackets.Rejected(2), [0, 7, 0, 2, 0, 0, 0, 0, 0],
            "95公会传送拒绝使用u16错误及完整434失败尾部");
        ReferenceCapture();
        SoloTransaction();
        PartyConfirmation();
        SingleMemberParty();
        InsufficientCoins();
        ChangedIdentity();
        Console.WriteLine($"PASS {Count - before} 公会传送确认、超时、全员原子提交与耐久回执断言");
    }

    // 参考服实测帧逐字节回归：D:\ref-teleport.pcapng 切流 D:\reftp-23101.txt，119.656–125.450。
    // 官服公会窗口发的是 source=5（不是0），且 434 ACK 先于 377、377 未答复成员写2。
    static void ReferenceCapture()
    {
        int before = Count;
        // 119.656 C2S 434 `27 00 AB 0B 5D 01 05 05`：town39 area0 x2987 y349 direction5 source5。
        That(GuildTeleportRequests.TryBegin([0x27, 0x00, 0xAB, 0x0B, 0x5D, 0x01, 0x05, 0x05], out var guild) &&
            guild == new GuildTeleportRequest(new(0x27, 0x00, 0x0BAB, 0x015D, 5), 5),
            "434公会传送按参考服正文解析：town39/area0/x2987/y349/direction5/source5");
        That(!GuildTeleportRequests.TryBegin([0x27, 0x00, 0xAB, 0x0B, 0x5D, 0x01, 0x05, 0x01], out _) &&
            !GuildTeleportRequests.TryBegin([0x27, 0x00, 0xAB, 0x0B, 0x5D, 0x01, 0x04, 0x05], out _),
            "来源1组队光环与direction4仍不能进入公会传送解析");
        // 失败正文仍按9B回读，来源必须回显5：00 + error:u16(7) + town + 剩余秒i32 + source。
        Bytes(GuildTeleportPackets.Rejected(0x27, source: 5), [0, 7, 0, 0x27, 0, 0, 0, 0, 5],
            "公会传送拒绝正文回显请求来源5");
        using var f = new Fixture(2);
        var wire = new GuildTeleportRequest(new(0x27, 0x00, 0x0BAB, 0x015D, 5), 5);
        var peers = new[]
        {
            new GuildTeleportPeer(new(f.Sessions[0], f.Owners[0], 1, "test", 0, default, () => true), 0,
                static _ => { }, static _ => Task.CompletedTask, static _ => Task.CompletedTask, 0),
            new GuildTeleportPeer(new(f.Sessions[1], f.Owners[1], 2, "test2", 0, default, () => true), 1,
                static _ => { }, static _ => Task.CompletedTask, static _ => Task.CompletedTask, 0)
        };
        var offer = new GuildTeleportOffer(wire, wire, Key(90), peers[0], peers, null, new GuildTeleportEntitlement(1, 0), 0);
        // 119.790 等待态：队长0号槽已同意=1，队友未答复（offer.Answers 里没有2号）→ 377 写2。
        That(Convert.ToHexString(GuildTeleportPackets.Status(
                new GuildTeleportStatus(offer, 0, new (ushort Id, byte Slot, byte Answer)[] { (1, 0, 1), (2, 1, 0) })))
                == "2700000000010001020002FFFF00FFFF00FFFF00FFFF00FFFF00FFFF0000",
            "377等待态与参考服逐字节一致（state0/substate0/未答复=2）");
        // 125.440 成功态：2号也同意后落入 offer.Answers，两名成员皆answer=1，state/substate=1。
        offer.Answers[2] = 1;
        That(Convert.ToHexString(GuildTeleportPackets.Status(
                new GuildTeleportStatus(offer, 1, new (ushort Id, byte Slot, byte Answer)[] { (1, 0, 1), (2, 1, 1) })))
                == "2701010000010001020001FFFF00FFFF00FFFF00FFFF00FFFF00FFFF0000",
            "377成功态与参考服逐字节一致（state1/substate1/全员同意）");
        Console.WriteLine($"PASS {Count - before} 参考服434公会传送帧逐字节回归");
    }

    static void SoloTransaction()
    {
        using var f = new Fixture(1);
        var session = f.Sessions[0];
        string original = f.Assets();
        That(!f.Service.Begin(session, Destination with { Source = 1 }, Key(1)).Success &&
            !f.Service.Begin(session, Destination with { Target = new(2, 0, 500, 500, 5) }, Key(2)).Success &&
            !f.Service.Begin(session, Destination with { Target = new(3, 0, 20, 20, 5) }, Key(3)).Success &&
            original == f.Assets() && f.Coins == StartingCoins, "非法来源、不可走位置及缺前置任务均不扣硬币或改角色");
        f.Sql("CREATE TRIGGER guild_tp_fail BEFORE INSERT ON guild_teleport_receipts BEGIN SELECT RAISE(ABORT,'teleport rollback'); END");
        var rollback = f.Service.Begin(session, Destination, Key(4));
        That(rollback.Success && !f.Service.Complete(rollback.Offer!).Success && original == f.Assets() &&
            f.Coins == StartingCoins && f.Number("SELECT count(*) FROM guild_teleport_receipts") == 0 && f.Errors.Count == 1,
            "末段回执SQL失败时5个公会硬币、位置、revision及在线快照整体回滚");
        That(!f.Service.Begin(session, Destination, Key(4)).Success, "失败窗口不能用相同请求身份返回假成功");
        f.Sql("DROP TRIGGER guild_tp_fail");
        var offer = f.Service.Begin(session, Destination, Key(5)).Offer!;
        var expected = session.Selected!;
        var success = f.Service.Complete(offer);
        That(success.Success && success.Travels?.Length == 1 && f.Coins == StartingCoins - TeleportCost &&
            session.Selected!.Position == Destination.Target && session.Selected.Revision == expected.Revision + 1 &&
            f.Repository.LoadCharacter(f.Owners[0], 0).Position == Destination.Target,
            "单人公会传送只提交一人位置并按次扣5个公会硬币，不要求装备光环");
        f.Service.PublishAsync(success).GetAwaiter().GetResult();
        That(f.Travels.Count == 1 && f.Statuses.Count == 0 && f.Inventories.Count == 1, "单人直接发送实际旅行回执，不制造不存在的确认窗口");
        var replay = f.Service.Begin(session, Destination, Key(5));
        f.Service.PublishAsync(replay).GetAwaiter().GetResult();
        That(replay.Replayed && f.Travels.Count == 1 && f.Coins == StartingCoins - TeleportCost && !f.Service.Complete(offer).Success &&
            f.Inventories.Count == 1, "重复434与重复完成不能再移动、再次扣硬币或重复发布旅行");
        var plan = new GuildTeleportCommitPlan(Key(5), offer.Entitlement, offer.Leader, offer.Positions!, success.Payment!.Plan!, () => true);
        That(f.Repository.CommitGuildTeleport(plan).Replayed && f.Coins == StartingCoins - TeleportCost &&
            !f.Repository.CommitGuildTeleport(plan with { Positions = offer.Positions!.Select(position =>
                position with { Destination = new(2, 0, 21, 20, 5) }).ToArray() }).Success,
            "持久回执在仓储重试仍幂等，身份相同而目的地不同必须拒绝");
        var actual = session.Selected!;
        That(actual.Inventory.Gold == expected.Inventory.Gold &&
            JsonSerializer.Serialize(actual.Inventory.AccountWallet) == JsonSerializer.Serialize(expected.Inventory.AccountWallet) &&
            actual.TeleportCooldowns == expected.TeleportCooldowns,
            "公会传送只扣公会硬币，不消费金币、账号钱包或组队光环冷却");
    }

    static void PartyConfirmation()
    {
        using var f = new Fixture(4);
        var leader = f.Sessions[0];
        string original = f.Assets();
        That(!f.Service.Begin(f.Sessions[1], Destination, Key(10)).Success,
            "真实队伍只有当前队长能发起公会传送");
        var declined = f.Service.Begin(leader, Destination, Key(11)).Offer!;
        f.Service.Activate(declined);
        var packet = GuildTeleportPackets.Status(f.Statuses[0]);
        That(packet.Length == 30 && packet[0] == 2 && packet[1] == 0 && packet[2] == 0 &&
            BitConverter.ToUInt16(packet, 3) == 0 && Enumerable.Range(0, 4).All(index =>
                BitConverter.ToUInt16(packet, 5 + index * 3) == f.Sessions[index].Selected!.Id &&
                packet[7 + index * 3] == (index == 0 ? 1 : 2)) &&
            Enumerable.Range(4, 4).All(index => BitConverter.ToUInt16(packet, 5 + index * 3) == ushort.MaxValue),
            "377完整八行使用真实队伍槽，队长默认同意，队友未答复=2，空槽FFFF");
        f.Service.Confirm(f.Sessions[1], 0, 1);
        That(declined.Phase == 2 && original == f.Assets() && f.Coins == StartingCoins &&
            !f.Service.Begin(leader, Destination, Key(11)).Success,
            "任意队员拒绝取消全队窗口，不扣硬币，旧434重放不能假成功");
        var expired = f.Service.Begin(leader, Destination, Key(12)).Offer!;
        f.Service.Activate(expired); f.Clock.Advance(30000);
        That(expired.Phase == 3 && f.Statuses.Last().Phase == 3 && f.Coins == StartingCoins && original == f.Assets(),
            "真正30秒timer取消窗口，未回复的全队保持原位置与硬币");
        f.Sessions[1].ObserveGuildRequest(50);
        var accepted = f.Service.Begin(leader, Destination, Key(13)).Offer!;
        f.Service.Activate(accepted);
        That(!f.Service.Confirm(f.Sessions[1], 1, 50).Success && accepted.Answers.Count == 1,
            "offer之前的确认序号不能接受当前窗口");
        f.Service.Confirm(f.Sessions[1], 1, 51); f.Service.Confirm(f.Sessions[2], 1, 1);
        That(original == f.Assets() && f.Coins == StartingCoins, "尚有一人未同意不移动任何人也不提前扣硬币");
        var final = f.Service.Confirm(f.Sessions[3], 1, 1);
        That(final.Success && final.Travels?.Length == 4 && accepted.Phase == 1 && f.Coins == StartingCoins - TeleportCost &&
            f.Sessions.All(session => session.Selected!.Position == Destination.Target) &&
            f.Owners.All(owner => f.Repository.LoadCharacter(owner, 0).Position == Destination.Target),
            "四人全同意后全员持久位置与5个公会硬币原子提交，队友不要求同公会");
        f.Service.PublishAsync(final).GetAwaiter().GetResult();
        var complete = GuildTeleportPackets.Status(f.Statuses.Last());
        That(f.Travels.Count == 4 && f.Statuses.Last().Phase == 1 && complete[2] == 1 &&
            f.Parties.Current(leader)?.Members.Length == 4 && f.Inventories.Count == 1 &&
            f.Number("SELECT count(*) FROM guild_teleport_receipts") == 1,
            "提交后每人收到实际旅行回执，完成377 substate=1，真实四人队伍保留，只有一份耐久消费回执");
    }

    // CMD12 建立的一人队同样走434：队长自动同意，不需要435，但仍然收到377完成收尾。
    static void SingleMemberParty()
    {
        using var f = new Fixture(2);
        var leader = f.Sessions[0];
        That(f.Parties.Leave(f.Sessions[1]).Accepted && f.Parties.Current(leader)?.Members.Length == 1,
            "真实退队后保留仅队长一人的队伍");
        var offer = f.Service.Begin(leader, Destination, Key(40)).Offer!;
        var result = f.Service.Complete(offer);
        That(result.Success && result.Travels?.Length == 1 && f.Coins == StartingCoins - TeleportCost &&
            f.Parties.Current(leader)?.Members.Length == 1,
            "一人队无需435即可提交并只扣5个公会硬币");
        f.Service.PublishAsync(result).GetAwaiter().GetResult();
        var packet = GuildTeleportPackets.Status(f.Statuses.Single());
        That(f.Statuses.Count == 1 && f.Statuses[0].Phase == 1 && packet[2] == 1 &&
            BitConverter.ToUInt16(packet, 3) == 0 && BitConverter.ToUInt16(packet, 5) == leader.Selected!.Id &&
            packet[7] == 1 && f.Travels.Count == 1 && f.Inventories.Count == 1,
            "一人队发布377 state/substate=1，队长0号槽已同意，随后扣费并切图");
    }

    static void InsufficientCoins()
    {
        using var f = new Fixture(2, coins: TeleportCost - 1);
        var leader = f.Sessions[0];
        var result = f.Service.Begin(leader, Destination, Key(41));
        That(!result.Success && result.Offer is null && f.Statuses.Count == 0 && f.Coins == TeleportCost - 1 &&
            f.Number("SELECT count(*) FROM guild_teleport_receipts") == 0,
            "不足5个公会硬币在询问队友前拒绝，不产生377、不移动、不写回执");
    }

    static void ChangedIdentity()
    {
        using var f = new Fixture(2);
        var leader = f.Sessions[0];
        var offer = f.Service.Begin(leader, Destination, Key(20)).Offer!;
        f.Service.Activate(offer);
        f.Sql("UPDATE guild_members SET joined_at_unix=joined_at_unix+1 WHERE guild_id=1");
        That(!f.Service.Confirm(f.Sessions[1], 1, 1).Success && f.Coins == StartingCoins && f.Travels.Count == 0,
            "退会重入造成joinedAt变化时旧窗口不能消费新会籍权益");
        var changedParty = f.Service.Begin(leader, Destination, Key(21)).Offer!;
        f.Service.Activate(changedParty); f.Parties.Leave(f.Sessions[1]);
        That(!f.Service.Confirm(f.Sessions[1], 1, 2).Success && f.Coins == StartingCoins,
            "等待期间退队后原队伍授权不能继续提交全队位置");
        f.Service.Close(leader);
        var solo = f.Service.Begin(leader, Destination, Key(22)).Offer!;
        f.Service.Dispose();
        That(!f.Service.Complete(solo).Success && f.Coins == StartingCoins, "退出清理后迟到完成不能写库");
    }

    sealed class Fixture : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "guild-teleport-" + Guid.NewGuid().ToString("N"));
        readonly GuildInvitations invitations = new();
        public CharacterRepository Repository { get; }
        public AccountOwners.Lease[] Owners { get; }
        public GameSession[] Sessions { get; }
        public PartyService Parties { get; }
        public GuildTeleportService Service { get; }
        public Clock Clock { get; } = new();
        public List<GuildTeleportStatus> Statuses { get; } = [];
        public List<ushort> Travels { get; } = [];
        public List<InventoryResult> Inventories { get; } = [];
        public List<Exception> Errors { get; } = [];
        public ushort LeaderId { get; }
        string Database => Path.Combine(root, "game.db");
        public long Coins => Number($"SELECT COALESCE(sum(json_extract(item_core,'$.Value')),0) FROM character_inventory_items " +
            $"WHERE character_id={LeaderId} AND json_extract(item_core,'$.ItemId')={GuildNpcCatalog.MemberCoinItem}");

        public Fixture(int count, int coins = StartingCoins)
        {
            Directory.CreateDirectory(root); Repository = new(Database);
            var accounts = new AccountOwners();
            Owners = Enumerable.Range(0, count).Select(index => accounts.Acquire("tp-" + index, static () => { })).ToArray();
            var room = new Location(1, 0, 10, 10);
            TownArea Area(byte id, bool isRoom, int[] quests) => new(id, 0, 1, quests, [], [], new(id, 0, 10, 10),
                new("teleport.map", [new(new(0, 0, 100, 100), [], [])], [], isRoom, []), [], []);
            var towns = new TownCatalog(new() { [(1, 0)] = Area(1, true, []), [(2, 0)] = Area(2, false, []),
                [(3, 0)] = Area(3, false, [42]) }, room, new(2, 0, 10, 10), new(0, [], []), [], new Dictionary<uint, uint[]>());
            var coin = new InventoryItem(0, new(InventoryListType.Main,
                ItemSlotBoundService.Range(ItemKind.Material, InventorySnapshot.Empty).Start),
                new(GuildNpcCatalog.MemberCoinItem, ItemKind.Material, coins));
            var roles = Owners.Select((owner, index) => Repository.Create(owner,
                new("Tp" + index, room, towns.InitialReturn)
                {
                    Level = 60,
                    Inventory = index == 0 ? InventorySnapshot.Empty with { Items = [coin] } : InventorySnapshot.Empty
                })).ToArray();
            LeaderId = roles[0].Id;
            Sql($"""
                INSERT INTO guilds(guild_id,name,address,master_character_id,created_at_unix)
                VALUES(1,'传送公会','teleport',{roles[0].Id},1000);
                INSERT INTO guild_members(guild_id,character_id,grade,joined_at_unix) VALUES(1,{roles[0].Id},1,1000);
                """);
            Parties = new(Repository, inviteAntiEvil: _ => 0);
            Sessions = Owners.Select(owner => new GameSession(Repository, towns, owner)).ToArray();
            foreach (var session in Sessions)
            {
                session.Select(0); session.MarkReady(); session.CurrentParty = () => Parties.Current(session);
                session.GuildTeleportStatusArrived = Statuses.Add;
                session.GuildTeleportTravelArrived = receipt => { Travels.Add(receipt.Character.Id); return Task.CompletedTask; };
                session.GuildTeleportInventoryArrived = result => { Inventories.Add(result); return Task.CompletedTask; };
            }
            if (count > 1)
                foreach (var member in Sessions.Skip(1))
                    That(Parties.Invite(Sessions[0], member, 1).Accepted &&
                        Parties.Respond(member, roles[0].Id, 2, true).Accepted, "传送夹具使用真实队伍邀请及接受");
            var management = new GuildManagementService(Repository, new(), invitations, new());
            Service = new(Repository, Parties, towns, management, TeleportCost,
                new EpicPieceCatalog("[piece list]\n1 2\n[/piece list]"), Clock, Errors.Add);
        }
        public string Assets() => JsonSerializer.Serialize(Owners.Select(owner => Repository.LoadCharacter(owner, 0))) +
            JsonSerializer.Serialize(Sessions.Select(session => session.Selected));
        public void Sql(string sql)
        {
            using var db = new SqliteConnection("Data Source=" + Database + ";Pooling=False"); db.Open();
            using var command = db.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery();
        }
        public long Number(string sql)
        {
            using var db = new SqliteConnection("Data Source=" + Database + ";Pooling=False"); db.Open();
            using var command = db.CreateCommand(); command.CommandText = sql; return Convert.ToInt64(command.ExecuteScalar());
        }
        public void Dispose()
        {
            Service.Dispose(); invitations.Dispose();
            foreach (var session in Sessions) { Parties.Detach(session); session.End(); }
            foreach (var owner in Owners) owner.Dispose();
            TestFiles.DeleteDirectory(root, true);
        }
    }

    sealed class Clock : TimeProvider
    {
        long milliseconds = 1700000000000;
        readonly List<ManualTimer> timers = [];
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, milliseconds + (long)dueTime.TotalMilliseconds); timers.Add(timer); return timer;
        }
        public void Advance(long delta)
        {
            milliseconds += delta;
            foreach (var timer in timers.ToArray()) if (!timer.Disposed && timer.Deadline <= milliseconds) timer.Fire();
        }
        sealed class ManualTimer(TimerCallback callback, object? state, long deadline) : ITimer
        {
            public long Deadline { get; } = deadline;
            public bool Disposed { get; private set; }
            public void Fire() { if (!Disposed) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
