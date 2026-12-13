using DfoServer.Game.Accounts;
using DfoServer.Game.Party;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Raids;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class FiendwarRecoveryTests
{
    // 正式资源、开战扣票及SQLite回执；仅终杀使用显式合成合同，不代替真实战斗/TCP验收。
    internal static void RunMovieDeadlineResources(string root, TcpTestResources resources)
    {
        int before = Count;
        foreach (bool allConfirmed in new[] { false, true })
            CheckMovieDeadlines(Path.Combine(root, allConfirmed ? "all-659" : "mixed-659"), resources, allConfirmed);
        CheckMovieDeadlines(Path.Combine(root, "late-selection"), resources, allConfirmed: true, lateSelection: true);
        CheckMovieDeadlines(Path.Combine(root, "all-online-unselected"), resources, allConfirmed: false, allOnlineUnselected: true);
        Console.WriteLine($"Fiendwar movie deadlines SQLite: {Count - before} passed");
    }

    static void CheckMovieDeadlines(string root, TcpTestResources resources, bool allConfirmed, bool lateSelection = false,
        bool allOnlineUnselected = false)
    {
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "game.db");
        var repository = new CharacterRepository(path, resources.Quests);
        var owners = new AccountOwners();
        var leases = new List<AccountOwners.Lease>();
        var sessions = new List<GameSession>();
        var actors = new List<RaidActor>();
        var online = new OnlineSessionDirectory();
        var clock = new LukeRaidClockTests.Clock(new(2026, 11, 3, 6, 1, 0, TimeSpan.FromHours(8)));
        var definition = new RaidStartSettings { StartMinimumOverride = 1 }.Apply(RaidCatalog.Load(resources.Archive))
            .PrepareResources(resources.Archive, SelfTestCatalogs.Dungeons(resources.Archive), resources.ItemResources.Items).Find(2)!;
        var items = resources.ItemResources;
        var registry = new RaidRegistry(clock);
        var parties = new PartyService(repository);
        var automatic = new LukeAutomaticRewards(repository, owners, online, (lease, id) =>
        {
            var role = repository.LoadCharacter(lease, 0);
            return role.Id == id ? role : null;
        }, items.Items, items.GoldLimits, items.EpicPieces, clock);
        var errors = new List<Exception>();
        var timers = new LukeRaidClocks(clock, repository, (_, error) => errors.Add(error), settleLukeRewards: automatic.SettleAsync);
        var resource = definition.Resources!.Fiendwar!;
        var start = new AntonRaidStart(registry, parties, repository, resources.Towns, items.EpicPieces, clock,
            timers: timers, fiendwarRewards: new(resource, items.Items, items.Boosters),
            fiendwarFacilities: new(resource, definition.Resources.EntryCatalog!,
                DfoServer.GameWorld.Dungeons.DungeonRoomCatalog.Load(resources.Archive)));
        bool offlineEnded = false;
        try
        {
            for (int index = 0; index < 4; index++)
            {
                var lease = owners.Acquire("fwdeadline" + index, () => { });
                leases.Add(lease);
                Seed(repository, lease, resources, "FwDeadline" + index, definition.Resources.Script.EntryCost!.ItemId, clock.GetUtcNow());
                var session = Session(repository, lease, resources, clock);
                sessions.Add(session);
                session.CurrentParty = () => parties.Current(session);
                actors.Add(session.CaptureRaidActor(registry)!);
                online.Register(lease, session);
            }
            That(registry.Create(actors[0], 2, "Deadline", "Deadline"u8.ToArray(), 8) is not null,
                "演出边界夹具沿原目录创建四人团");
            foreach (var actor in actors.Skip(1))
            {
                registry.Invite(actors[0], actor, 0);
                That(registry.Respond(actor, actors[0].Character, true).Accepted, "演出边界夹具沿原邀请加入");
            }
            That(start.Start(actors[0], registry.Find(actors[0])!, definition).Error == 0,
                "演出边界夹具沿正式四人开战事务扣票");
            var battle = sessions[0].CurrentRaidBattle(actors[0])!;
            clock.AdvanceMillisecondsWithoutCallbacks(7_000);
            long anchor = clock.GetTimestamp();
            var candidate = FiendwarSharedLimitTests.CaptureSettledContract(battle, actors.ToArray());
            var committed = repository.CommitLukePhase(candidate);
            battle.AcceptLukeSettlement(candidate, committed);
            That(candidate.Seconds == 7 && committed.Members.Length == 4 && committed.Members.All(row => row.Eligible && row.Offers.Length >= 2),
                "四成员真实资格回执完整，演出起点不是开战起点");
            That(definition.Resources.Script.Headers.Single(row => row.Tag == "[movie end time]").Values.Max(row => row.Number) == 20,
                "本边界夹具依赖当前正式PVF的20秒演出，不修改资源");

            if (allOnlineUnselected)
            {
                // 没有任何20秒到期权益时，也必须恰好消费一次电影，再等待140秒；不能重排已到期的0ms电影。
                int callbacksBeforeMovie = clock.Callbacks;
                clock.AdvanceMillisecondsWithoutCallbacks(19_999);
                clock.Advance(0);
                That(clock.Callbacks == callbacksBeforeMovie && actors.All(actor => actor.IsCurrent && ReceiptCount(actor.Character) == 0) &&
                    battle.DueLukeRewards().Length == 0 && !battle.FiendwarMovieCardsReady(battle.View) &&
                    clock.PendingDeadlines.Single(row => row.Instance == battle.Instance).Due == anchor + 20_000,
                    "全员在线未选牌在19.999秒不自动交付，电影仍按结算锚点精确排期");
                clock.AdvanceMillisecondsWithoutCallbacks(1);
                clock.Advance(0);
                That(clock.Callbacks == callbacksBeforeMovie + 1 && battle.FiendwarMovieCardsReady(battle.View) &&
                    battle.View.State == AntonRaidBattleState.Reward && battle.DueLukeRewards().Length == 0 &&
                    actors.All(actor => ReceiptCount(actor.Character) == 0) &&
                    clock.PendingDeadlines.Single(row => row.Instance == battle.Instance).Due == anchor + 140_000,
                    "全员在线未选牌在20秒只消费一次电影，保持全部权益并将下一次回调排至140秒");
                clock.Advance(0);
                That(clock.Callbacks == callbacksBeforeMovie + 1 && errors.Count == 0,
                    "电影已消费后同刻重入不产生0ms空转或额外回调");
                clock.AdvanceMillisecondsWithoutCallbacks(119_999);
                clock.Advance(0);
                That(clock.Callbacks == callbacksBeforeMovie + 1 && battle.View.State == AntonRaidBattleState.Reward &&
                    actors.All(actor => ReceiptCount(actor.Character) == 0),
                    "全员在线未选牌在139.999秒仍保留原选择宽限");
                clock.AdvanceMillisecondsWithoutCallbacks(1);
                clock.Advance(0);
                That(clock.Callbacks == callbacksBeforeMovie + 2 && battle.View.State == AntonRaidBattleState.Completed &&
                    committed.Members.All(row => ReceiptCount(row.Character) == row.Offers.Length &&
                        ReceiptCards(row.Character).All(card => card == 0)) && errors.Count == 0 &&
                    !clock.PendingDeadlines.Any(row => row.Instance == battle.Instance),
                    "140秒真实回调交付全员默认牌并回收时钟，不依赖测试手动催办");
                string completedUnselected = ReceiptFacts();
                clock.Advance(0);
                clock.FireQueued();
                automatic.SettleAsync(battle).GetAwaiter().GetResult();
                That(clock.Callbacks == callbacksBeforeMovie + 2 && ReceiptFacts() == completedUnselected,
                    "全员在线未选牌完成后重复回调和结算不再增加资产或回执");
                return;
            }

            // 0: 已选非零牌且首个ACK丢失；1: 离线未选；2/3: 在线未选。
            foreach (int index in allConfirmed ? new[] { 0, 1, 2, 3 } : new[] { 0, 3 })
                That(battle.CompleteFiendwarMovie(actors[index], battle.View), "真实659领域入口确认指定成员演出");
            var selectedEligibility = committed.Members.Single(row => row.Character == actors[0].Character);
            var first = sessions[0].ClaimRaidReward(selectedEligibility.Offers[0].Kind, 3, repository,
                items.Items, items.GoldLimits, items.EpicPieces, clock.GetUtcNow());
            That(first is { Prepared.Card: 3, Inventory.Accepted: true } &&
                !battle.HasConfirmedLukeReward(actors[0].Character, 0, selectedEligibility.Offers[0].Kind),
                "已选牌真实提交首kind但故意不确认ACK，后续须沿同牌回放并补齐");
            online.Remove(leases[1].Account, sessions[1]);
            sessions[1].End();
            offlineEnded = true;
            leases[1].Dispose();
            That(!actors[1].IsCurrent && actors[2].IsCurrent && actors[3].IsCurrent,
                "离线与在线身份由真实owner/session状态区分");
            if (allConfirmed)
                That(battle.FiendwarMovieCardsReady(battle.View), "全员659已解开演出屏障，但不是自动交付截止");
            else
                That(!battle.FiendwarMovieCardsReady(battle.View), "缺失659的混合成员仍等待实际演出到期");
            string beforeDeadline = ReceiptFacts();
            That(ReceiptCount(actors[0].Character) == 1 && actors.Skip(1).All(actor => ReceiptCount(actor.Character) == 0),
                "截止前仅有玩家主动选牌的原回执");
            automatic.SettleAsync(battle).GetAwaiter().GetResult();
            That(!battle.FiendwarRewardExpired && battle.DueLukeRewards().Length == 0 && ReceiptFacts() == beforeDeadline,
                "全员659、已选牌和离线均不能把20秒交付提前到零");

            clock.AdvanceMillisecondsWithoutCallbacks(19_999);
            clock.Advance(0);
            automatic.SettleAsync(battle).GetAwaiter().GetResult();
            That(clock.GetTimestamp() == anchor + 19_999 && !battle.FiendwarRewardExpired &&
                battle.DueLukeRewards().Length == 0 && ReceiptFacts() == beforeDeadline && errors.Count == 0,
                "19.999秒仍无自动交付、无额外回执或后台异常");
            clock.AdvanceMillisecondsWithoutCallbacks(1);
            var due = battle.DueLukeRewards().Select(row => row.Eligibility.Character).Order().ToArray();
            That(due.SequenceEqual(actors.Take(2).Select(actor => actor.Character).Order()),
                "精确20.000秒仅已选与离线成员到期，同团在线未选成员不能被带入提前交付");
            clock.Advance(0);
            That(actors.Take(2).All(actor => ReceiptCount(actor.Character) ==
                committed.Members.Single(row => row.Character == actor.Character).Offers.Length),
                "真实单实例计时回调在20秒已完成交付，不靠测试额外手动调用补足");
            automatic.SettleAsync(battle).GetAwaiter().GetResult();
            foreach (int index in new[] { 0, 1 })
            {
                var eligibility = committed.Members.Single(row => row.Character == actors[index].Character);
                That(ReceiptCount(actors[index].Character) == eligibility.Offers.Length &&
                    eligibility.Offers.All(offer => battle.HasConfirmedLukeReward(actors[index].Character, 0, offer.Kind)),
                    "20秒自动交付并确认所选/离线成员全部原kind，已提交ACK丢失回执不重复发奖");
            }
            That(ReceiptCards(actors[0].Character).All(card => card == 3) && ReceiptCards(actors[1].Character).All(card => card == 0),
                "已选非零牌跨全部kind保留，离线未选沿冻结默认牌，不重抽资源");
            That(actors.Skip(2).All(actor => ReceiptCount(actor.Character) == 0) &&
                battle.View.State == AntonRaidBattleState.Reward && battle.DueLukeRewards().Length == 0,
                "20秒后在线未选成员仍保有120秒选择宽限，整团保持Reward");
            string atMovieEnd = ReceiptFacts();
            clock.FireQueued();
            clock.FireQueued();
            automatic.SettleAsync(battle).GetAwaiter().GetResult();
            clock.AdvanceMillisecondsWithoutCallbacks(1);
            clock.Advance(0);
            That(ReceiptFacts() == atMovieEnd && clock.GetTimestamp() == anchor + 20_001 && errors.Count == 0,
                "20.001秒及重复排队回调不重发、不再次确认、不重置剩余成员期限");

            clock.AdvanceMillisecondsWithoutCallbacks(119_998);
            clock.Advance(0);
            automatic.SettleAsync(battle).GetAwaiter().GetResult();
            That(clock.GetTimestamp() == anchor + 139_999 && !battle.FiendwarRewardExpired &&
                battle.DueLukeRewards().Length == 0 && ReceiptFacts() == atMovieEnd && battle.View.State == AntonRaidBattleState.Reward,
                "movie+120前一毫秒仍保留在线未选权益，不从最近一次回调重新计时");
            if (lateSelection)
            {
                var late = committed.Members.Single(row => row.Character == actors[3].Character);
                var chosen = sessions[3].ClaimRaidReward(late.Offers[0].Kind, 2, repository,
                    items.Items, items.GoldLimits, items.EpicPieces, clock.GetUtcNow());
                That(chosen is { Prepared.Card: 2, Inventory.Accepted: true },
                    "139.999秒仍允许在线玩家真实选择非零牌，不被20秒自动默认覆盖");
                automatic.SettleAsync(battle).GetAwaiter().GetResult();
                That(ReceiptCount(actors[3].Character) == late.Offers.Length && ReceiptCards(actors[3].Character).All(card => card == 2) &&
                    ReceiptCount(actors[2].Character) == 0 && battle.View.State == AntonRaidBattleState.Reward,
                    "演出后才选牌也按所选卡位补齐本人的kind，不提前处置同团未选成员");
            }
            clock.AdvanceMillisecondsWithoutCallbacks(1);
            var outstanding = battle.DueLukeRewards().Where(row => row.Eligibility.Offers.Any(offer =>
                    !battle.HasConfirmedLukeReward(row.Eligibility.Character, row.Eligibility.Phase, offer.Kind)))
                .Select(row => row.Eligibility.Character).Order();
            That(outstanding.SequenceEqual(actors.Skip(2).Where((_, index) => !lateSelection || index == 0)
                .Select(actor => actor.Character).Order()),
                "精确140.000秒余下在线未选成员进入自动默认牌交付，已确认kind不重复");
            clock.Advance(0);
            That(battle.View.State == AntonRaidBattleState.Completed,
                "真实单实例计时回调在140秒完成最后在线未选权益，不依赖测试手动催办");
            automatic.SettleAsync(battle).GetAwaiter().GetResult();
            That(battle.View.State == AntonRaidBattleState.Completed && committed.Members.All(row =>
                ReceiptCount(row.Character) == row.Offers.Length && row.Offers.All(offer => battle.HasConfirmedLukeReward(row.Character, 0, offer.Kind))) &&
                actors.Skip(2).All(actor => ReceiptCards(actor.Character).All(card => card ==
                    (lateSelection && actor.Character == actors[3].Character ? 2 : 0))) && errors.Count == 0,
                "140秒原权益全部确认后结束，不因全员659或离线遗留改变领取卡位/资格");
            string completed = ReceiptFacts();
            clock.FireQueued();
            clock.FireQueued();
            automatic.SettleAsync(battle).GetAwaiter().GetResult();
            That(ReceiptFacts() == completed && !clock.PendingDeadlines.Any(row => row.Instance == battle.Instance),
                "完成后重复回调幂等，单实例时钟已回收");
            foreach (var row in committed.Members)
            {
                var active = leases.Single(lease => lease.Account == actors.Single(actor => actor.Character == row.Character).Owner.Account);
                using var offline = row.Character == actors[1].Character ? owners.Acquire(active.Account, () => { }) : null;
                var lease = offline ?? active;
                var character = repository.LoadCharacter(lease, 0);
                foreach (var offer in row.Offers)
                {
                    byte card = row.Character == actors[0].Character ? (byte)3 :
                        lateSelection && row.Character == actors[3].Character ? (byte)2 : (byte)0;
                    var target = new LukeRewardRecoveryTarget(row.Character, row.Instance, row.Phase, offer.Kind, card)
                        { RaidType = RaidKind.Fiendwar };
                    var replay = repository.ReadLukeRewardRecovery(lease, character, target);
                    That(replay.Claimed && replay.Event == row.Event && replay.Anchor == row.Anchor &&
                        replay.Prepared.Source == row.Source && replay.Prepared.Week == row.Week && replay.Prepared.Card == card &&
                        replay.Prepared.Grants.SequenceEqual(offer.Grants),
                        "截止交付保持原冻结event/anchor/source/grants，可从SQLite精确重放");
                }
            }
        }
        finally
        {
            foreach (int index in new[] { 0, 2, 3 })
                if (sessions.Count > index) { online.Remove(leases[index].Account, sessions[index]); sessions[index].End(); }
            if (sessions.Count > 1 && !offlineEnded)
            { online.Remove(leases[1].Account, sessions[1]); sessions[1].End(); }
            foreach (var lease in leases) lease.Dispose();
            timers.DisposeAsync().AsTask().GetAwaiter().GetResult();
            SqliteConnection.ClearAllPools();
        }

        long ReceiptCount(ushort character)
        {
            using var db = new SqliteConnection($"Data Source={path}"); db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT count(*) FROM character_raid_reward_receipts WHERE raid_type=2 AND character_id=$id";
            command.Parameters.AddWithValue("$id", character);
            return (long)command.ExecuteScalar()!;
        }
        byte[] ReceiptCards(ushort character)
        {
            using var db = new SqliteConnection($"Data Source={path}"); db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT card FROM character_raid_reward_receipts WHERE raid_type=2 AND character_id=$id ORDER BY kind";
            command.Parameters.AddWithValue("$id", character);
            using var reader = command.ExecuteReader();
            var cards = new List<byte>();
            while (reader.Read()) cards.Add(checked((byte)reader.GetInt32(0)));
            return cards.ToArray();
        }
        string ReceiptFacts()
        {
            using var db = new SqliteConnection($"Data Source={path}"); db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT character_id,kind,card,created_at,plan_json FROM character_raid_reward_receipts WHERE raid_type=2 ORDER BY character_id,kind";
            using var reader = command.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read()) rows.Add(string.Join("/", Enumerable.Range(0, reader.FieldCount).Select(reader.GetValue)));
            return string.Join("|", rows);
        }
    }
}
