using System.Runtime.CompilerServices;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.Game.MonsterMockBattle;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class DungeonBestClearTimeTests
{
    public static void RunCore()
    {
        int before = Count;
        DungeonSettlementProtocolTests.PlayResultBestClearTime();
        VerifyPolicyBoundaries();
        string root = Path.Combine(Path.GetTempPath(), "S5A9-best-clear-core-" + Guid.NewGuid().ToString("N"));
        try
        {
            DatabaseSchemaTests.DungeonBestClearTimeUpgrade(Path.Combine(root, "schema"));
            VerifyCopyAndDeletion(Path.Combine(root, "copy-delete", "game.db"));
        }
        finally
        {
            if (Directory.Exists(root)) TestFiles.DeleteDirectory(root, recursive: true);
        }
        Console.WriteLine($"PASS {Count - before} 最佳通关时间协议、准入边界、迁移与删角核心断言");
    }

    static void VerifyPolicyBoundaries()
    {
        var map = new DungeonMap("normal", new DungeonPoint(0, 0), 76121, "map/76121.map");
        var boss = new DungeonMap("boss", new DungeonPoint(1, 0), 76126, "map/76126.map");
        var maze = new DungeonMaze(0, 2, 1, "00", [new(0, 0)], [new(1, 0)], [map, boss], []);
        var formal = new DungeonEntryPlan(4, 1, 3, 0, byte.MaxValue, 0, maze, map, boss) { RouteQuestId = 0 };
        That(DungeonBestClearTimePolicy.Applies(formal), "普通正式副本（QuestId=0, RouteQuestId=0）计入最佳通关时间");
        var ordinaryHunt = formal with { QuestId = 3200, ActiveQuestSlot = 0, RouteQuestId = 0, IsOrdinaryHunt = true };
        That(DungeonBestClearTimePolicy.Applies(ordinaryHunt), "不缩减地图的普通猎杀/寻物路线（RouteQuestId=0, IsOrdinaryHunt=true）计入最佳通关时间");
        That(!DungeonBestClearTimePolicy.Applies(formal with { QuestId = 3145, RouteQuestId = 3145 }), "主线缩减路线（RouteQuestId>0）排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { QuestId = 3145, RouteQuestId = 0, IsOrdinaryHunt = false }), "非普通猎杀的任务入场排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { IsPractice = true }), "练习模式排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { IsTutorial = true }), "新手教程排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { IsQuestReplay = true }), "已完成任务回放排除");
        var trainingMaze = maze with { IsTrainingRoom = true };
        That(!DungeonBestClearTimePolicy.Applies(formal with { DungeonId = 5000, Maze = trainingMaze }), "修炼场排除");
        var experienceMaze = maze with { IsClassExperience = true };
        That(!DungeonBestClearTimePolicy.Applies(formal with { DungeonId = 7142, Maze = experienceMaze }), "职业体验排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { DungeonId = 11006 }), "极限祭坛排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { DungeonId = 11008 }), "绝望之塔排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { IsTagEvildom = true }), "再战魔界排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { IsImperialArena = true }), "帝国竞技场排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { IsRevisedBeast = true }), "改版魔兽排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { IsCosmo = true }), "超星空裂缝排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { IsBossRush = true }), "BossRush排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { SuppressOrdinaryResultBoard = true }), "无普通结果页活动图排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { Strongway2019TimeLimitSeconds = 300 }), "强者之路独立计时排除");
        That(!DungeonBestClearTimePolicy.Applies(formal, evildomWar: true), "魔界大战战役小图排除");
        That(!DungeonBestClearTimePolicy.Applies(formal, strongway2019: true), "强者之路准入排除");
        var tournamentMaze = maze with { IsTournament = true };
        That(!DungeonBestClearTimePolicy.Applies(formal with { Maze = tournamentMaze }), "武斗大会排除");
        var griefMaze = maze with { IsGriefTower = true };
        That(!DungeonBestClearTimePolicy.Applies(formal with { Maze = griefMaze }), "悲叹之塔排除");
        That(!DungeonBestClearTimePolicy.Applies(formal with { RaidEntry = new RaidDungeonIdentity(Guid.NewGuid(), 1, 0, RaidKind.Anton) }), "攻坚团本排除");
        var mockAdmission = (MockBattleAdmission)RuntimeHelpers.GetUninitializedObject(typeof(MockBattleAdmission));
        That(!DungeonBestClearTimePolicy.Applies(formal with { MockBattle = mockAdmission }), "怪物模拟战排除");
    }

    // 只验证读取与删角；角色复制路径的基线适配缺口（character_tutorial_read_flags 未登记复制规则）不在本提交范围。
    static void VerifyCopyAndDeletion(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        var repository = new CharacterRepository(dbPath);
        new AuthenticationService(new AuthenticationRepository(dbPath)).Create("best-copy-src", "pw");
        var owners = new AccountOwners();
        using var srcOwner = owners.Acquire("best-copy-src", () => { });
        var loc = new Location(38, 1, 450, 234);
        var source = repository.Create(srcOwner, new NewCharacter("BestSrc", loc, loc)
        {
            InitialLearning = new CharacterLearningState(0, [new(0, 0, 0, []), new(1, 0, 0, [])])
        });
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false, ForeignKeys = true }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO character_dungeon_best_clear_times(
                  character_id,account,dungeon_id,difficulty,best_clear_time_ms,updated_instance_id,updated_is_new_record)
                VALUES($id,'best-copy-src',3,0,15432,'0123456789abcdef0123456789abcdef',0)
                """;
            cmd.Parameters.AddWithValue("$id", source.Id);
            cmd.ExecuteNonQuery();
        }
        That(repository.ReadBestClearTime(srcOwner, source.Id, 3, 0) == 15432u, "原角色成功读取已持久化的最佳通关时间");
        repository.Delete(srcOwner, repository.LoadDeletionTarget(srcOwner, source.Slot));
        That(repository.ReadBestClearTime(srcOwner, source.Id, 3, 0) is null,
            "删除角色时同步清理character_dungeon_best_clear_times外键行");
    }
}
