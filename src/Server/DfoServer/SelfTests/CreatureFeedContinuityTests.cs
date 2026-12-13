using System.Reflection;
using System.Runtime.ExceptionServices;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Creatures;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Items;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

// 独立合成目录，不需要 PVF 或 CharacterCatalog；供补丁候选的反射回归调用。
internal static class CreatureFeedContinuityTests
{
    public static void Run()
    {
        int before = Count;
        TownContinuity();
        RestrictedContexts();
        CommitFailures();
        SelectionAndOwner();
        Console.WriteLine($"PASS {Count - before} ordinary creature feed continuity assertions");
    }

    static void TownContinuity()
    {
        using var f = new Fixture();
        var a = Request(1);
        var b = Request(2);
        var c = Request(3);
        var d = Request(4);
        That(f.Use(a) == ConsumableUseOutcome.Committed && f.Satiety == 40 && f.FoodCount == 7,
            "城镇普通饲料首次只扣一份并增加饱食度");
        var first = f.Session.Selected;
        That(f.Use(a) == ConsumableUseOutcome.Rejected && ReferenceEquals(first, f.Session.Selected),
            "普通同token立即重放拒绝且不修改角色，不断开连接");
        That(f.Use(b) == ConsumableUseOutcome.Committed && f.Satiety == 70 && f.FoodCount == 6,
            "未满且无显式共享组时，新token无需等待旧10秒冷却");
        var second = f.Session.Selected;
        That(f.Use(a) == ConsumableUseOutcome.Rejected && f.Session.RecentCreatureFeed(a, f.Service) &&
            f.Session.RecentCreatureFeed(b, f.Service) && ReferenceEquals(second, f.Session.Selected),
            "A/B/A交错重放保留A和B的成功历史，A不重复扣件");
        That(f.Use(c) == ConsumableUseOutcome.Committed && f.Satiety == 100 && f.FoodCount == 5,
            "新请求正常补至100，不突破饱食上限");
        var full = f.Session.Selected;
        That(f.Use(d) == ConsumableUseOutcome.Rejected && ReferenceEquals(full, f.Session.Selected),
            "饱食已满时不绕过普通饲料原冷却");
        f.Clock.Advance(TimeSpan.FromSeconds(10));
        That(!f.Session.RecentCreatureFeed(a, f.Service) && !f.Session.RecentCreatureFeed(b, f.Service) &&
            f.Use(d) == ConsumableUseOutcome.Committed && f.Satiety == 100 && f.FoodCount == 4,
            "完整冷却后旧历史过期，已满行为继续遵循既有普通喂食规则");

        using var last = new Fixture(foodCount: 1);
        That(last.Use(a) == ConsumableUseOutcome.Committed && last.FoodCount == 0 &&
            last.Use(a) == ConsumableUseOutcome.Rejected && last.Session.RecentCreatureFeed(a, last.Service),
            "最后一份普通饲料消失后同请求仍可识别并只拒绝，不断线");
    }

    static void RestrictedContexts()
    {
        using (var shared = new Fixture(group: 7))
        {
            That(shared.Use(Request(10)) == ConsumableUseOutcome.Committed &&
                shared.Use(Request(11)) == ConsumableUseOutcome.Rejected && shared.FoodCount == 7,
                "显式共享冷却组的普通饲料不开放连续喂食");
            shared.Clock.Advance(TimeSpan.FromSeconds(10));
            That(shared.Use(Request(11)) == ConsumableUseOutcome.Committed,
                "共享组仍可在原冷却结束后提交");
        }
        foreach (var phase in new[] { SessionPhase.Dungeon, SessionPhase.Settlement })
        {
            using var f = new Fixture();
            // 只隔离冷却分支，不伪造实际副本/资格；完整网络副本门禁由既有TCP组覆盖。
            typeof(GameSession).GetProperty(nameof(GameSession.Phase))!.SetValue(f.Session, phase);
            That(f.Use(Request(20)) == ConsumableUseOutcome.Committed &&
                f.Use(Request(21)) == ConsumableUseOutcome.Rejected && f.FoodCount == 7,
                $"{phase}中的普通饲料仍受原冷却限制");
        }
        using (var experience = new Fixture())
        {
            var request = Request(30, 200, 190);
            That(experience.Use(request) == ConsumableUseOutcome.Committed &&
                experience.Use(request) == ConsumableUseOutcome.CloseConnection &&
                experience.Use(request with { OpaqueCheck = 31 }) == ConsumableUseOutcome.Rejected,
                "经验胶囊仍保留同token断连与不同token原冷却");
        }
        using (var growth = new Fixture(itemGrowth: true))
        {
            var request = Request(40, 100, 191);
            That(growth.Use(request) == ConsumableUseOutcome.Committed &&
                growth.Use(request) == ConsumableUseOutcome.CloseConnection,
                "成长饲料没有被误判为普通Feed，重放仍断连");
        }
        using (var crossItem = new Fixture(group: 7))
        {
            That(crossItem.Use(Request(50, 200, 190)) == ConsumableUseOutcome.Committed,
                "共享组先提交短冷却经验道具");
            crossItem.Clock.Advance(TimeSpan.FromSeconds(2));
            That(crossItem.Use(Request(51)) == ConsumableUseOutcome.Rejected && crossItem.FoodCount == 8,
                "共享组以当前饲料10秒冷却检查前项，不能因前项1秒历史过期而绕过");
        }
    }

    static void CommitFailures()
    {
        using var f = new Fixture();
        var request = Request(60);
        var before = f.Session.Selected;
        f.Sql("CREATE TRIGGER fail_feed AFTER INSERT ON inventory_audit_log WHEN NEW.action_name='creature_feed' " +
            "BEGIN SELECT RAISE(ABORT,'feed rollback'); END");
        Reject<SqliteException>(() => f.Use(request), "普通喂食在审计阶段注入SQL失败");
        That(ReferenceEquals(before, f.Session.Selected) && f.Stored.Inventory.Find(request.Position)!.Core.Count == 8 &&
            !f.Session.RecentCreatureFeed(request, f.Service),
            "SQL失败回滚饱食和扣件，不发布快照也不记成功token");
        f.Sql("DROP TRIGGER fail_feed");
        That(f.Use(request) == ConsumableUseOutcome.Committed && f.FoodCount == 7,
            "SQL失败后原token可以成功重试一次");

        using var rejected = new Fixture();
        var fault = CreatureFeedCommitFaultProxy.Arm(rejected.Session);
        var beforeReject = rejected.Session.Selected;
        That(rejected.Use(request) == ConsumableUseOutcome.Rejected && fault.Calls == 1 &&
            ReferenceEquals(beforeReject, rejected.Session.Selected) && rejected.FoodCount == 8 &&
            !rejected.Session.RecentCreatureFeed(request, rejected.Service),
            "资格提交被拒绝时返回失败，不误报Committed或记录成功历史");
        That(rejected.Use(request) == ConsumableUseOutcome.Committed && fault.Calls == 2 && rejected.FoodCount == 7,
            "返回式提交失败后同token仍可重试，不受虚假历史阻挡");
    }

    static void SelectionAndOwner()
    {
        using var f = new Fixture();
        var request = Request(70);
        That(f.Use(request) == ConsumableUseOutcome.Committed, $"换角测试先建立成功历史；actual={f.Actual}");
        long previousEpoch = f.Session.SelectionEpoch;
        // 真实选角必须先退出当前角色，不能在Selected非空时直接Select。
        f.Session.ReturnToRoster();
        That(f.Session.Selected is null && !f.Session.Ready && f.Session.SelectionEpoch > previousEpoch,
            $"返回名册先清除当前角色并递增epoch；previousEpoch={previousEpoch}, actual={f.Actual}");
        f.Session.Select(0);
        f.Session.MarkReady();
        bool recent = f.Session.RecentCreatureFeed(request, f.Service);
        var outcome = f.Use(request);
        That(!recent && outcome == ConsumableUseOutcome.Committed,
            $"重选角色递增epoch，旧epoch成功历史不误阻挡新会话请求；recent={recent}, actual={f.Actual}");
        using var replacement = f.Owners.Acquire("creature-feed-continuity", () => { });
        var before = f.Repository.LoadCharacter(replacement, 0);
        Reject<InvalidOperationException>(() => f.Use(request with { OpaqueCheck = 71 }),
            "owner被替换后旧会话不能喂食");
        var after = f.Repository.LoadCharacter(replacement, 0);
        That(after.Revision == before.Revision && after.Inventory.Gold == before.Inventory.Gold &&
            after.Inventory.Items.SequenceEqual(before.Inventory.Items),
            $"旧owner失败不修改持久饱食或库存；beforeRevision={before.Revision}, afterRevision={after.Revision}, " +
            $"beforeGold={before.Inventory.Gold}, afterGold={after.Inventory.Gold}, actual={f.Actual}");
    }

    static ConsumableUseRequest Request(ushort token, int itemId = 24, short slot = 189) =>
        new(new(InventoryListType.Pet, slot), token, itemId, 0);

    sealed class Fixture : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "S5A9-feed-continuity-" + Guid.NewGuid().ToString("N"));
        readonly string path;
        public AccountOwners Owners { get; } = new();
        public AccountOwners.Lease Owner { get; }
        public CharacterRepository Repository { get; }
        public GameSession Session { get; }
        public ConsumableUseSessionTests.FakeClock Clock { get; } = new();
        public CreatureService Service { get; }
        public Character Stored => Repository.LoadCharacter(Owner, 0);
        public int FoodCount => Session.Selected!.Inventory.Find(new(InventoryListType.Pet, 189))?.Core.Count ?? 0;
        public int Satiety => Session.Selected!.Inventory.Find(CreatureRules.EquippedSlot)!.Creature!.Satiety;

        public Fixture(int? group = null, bool itemGrowth = false, int foodCount = 8)
        {
            Directory.CreateDirectory(root);
            path = Path.Combine(root, "game.db");
            Repository = new(path);
            Owner = Owners.Acquire("creature-feed-continuity", () => { });
            var room = new Location(38, 1, 1, 1);
            var towns = new TownCatalog(new Dictionary<(byte, byte), TownArea>(), room, room,
                new TownDock(0, [], []), [], new Dictionary<uint, uint[]>());
            Repository.Create(Owner, new("FeedCheck", room, null)
            {
                Inventory = new([
                    new(0, CreatureRules.EquippedSlot, new(7001, ItemKind.Creature, 0))
                    { Creature = new() { Satiety = 10, Mode = itemGrowth ? (byte)1 : (byte)0 } },
                    new(0, new(InventoryListType.Pet, 189), new(24, ItemKind.CreatureConsumable, foodCount)),
                    new(0, new(InventoryListType.Pet, 190), new(200, ItemKind.CreatureConsumable, 3)),
                    new(0, new(InventoryListType.Pet, 191), new(100, ItemKind.CreatureConsumable, 3))
                ])
            });
            Service = new(CreatureSystemTests.Synthetic(itemGrowth, group, growthCoolTime: itemGrowth ? 1000 : 0), Clock);
            Session = new(Repository, towns, Owner);
            Session.Select(0);
            Session.MarkReady();
        }

        ConsumableUseResult? lastUse;
        public string Actual => $"lastCompletedUse={lastUse?.Outcome}/{lastUse?.Reason}, ready={Session.Ready}, " +
            $"phase={Session.Phase}, epoch={Session.SelectionEpoch}, selected={Session.Selected?.Id}, " +
            $"satiety={Session.Selected?.Inventory.Find(CreatureRules.EquippedSlot)?.Creature?.Satiety}, " +
            $"foodCount={Session.Selected?.Inventory.Find(new(InventoryListType.Pet, 189))?.Core.Count ?? 0}";

        public ConsumableUseOutcome Use(ConsumableUseRequest request)
        {
            lastUse = Session.FeedCreature(request, Service);
            return lastUse.Outcome;
        }
        public void Sql(string sql)
        {
            using var connection = new SqliteConnection($"Data Source={path}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        public void Dispose()
        {
            Owner.Dispose();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }
}

// 只对第一次宠物喂食提交抛资格拒绝，复用生产 CommitInventory 的返回式拒绝路径。
internal class CreatureFeedCommitFaultProxy : DispatchProxy
{
    ICharacterRepository? target;
    internal int Calls { get; private set; }
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method is null || target is null) throw new InvalidOperationException("feed fault proxy not armed");
        try
        {
            if (method.Name == nameof(ICharacterRepository.CommitInventory) &&
                args is [_, _, InventoryPlan { Reason: "creature_feed" }] && ++Calls == 1)
                throw new InventoryQualificationExpiredException();
            return method.Invoke(target, args);
        }
        catch (TargetInvocationException error)
        {
            ExceptionDispatchInfo.Capture(error.InnerException ?? error).Throw();
            throw;
        }
    }
    internal static CreatureFeedCommitFaultProxy Arm(GameSession session)
    {
        var field = typeof(GameSession).GetField("<repository>P", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var proxy = DispatchProxy.Create<ICharacterRepository, CreatureFeedCommitFaultProxy>();
        var fault = (CreatureFeedCommitFaultProxy)(object)proxy;
        fault.target = (ICharacterRepository)field.GetValue(session)!;
        field.SetValue(session, proxy);
        return fault;
    }
}
