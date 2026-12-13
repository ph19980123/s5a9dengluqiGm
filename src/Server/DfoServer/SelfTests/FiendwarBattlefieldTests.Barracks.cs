using DfoServer.Game.Raids;
using DfoServer.GameWorld.Raids;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static partial class FiendwarBattlefieldTests
{
    // 正式团队规则的纯领域回归；只隔离无关行军/生产，不改三兵营恢复动作或时长。
    internal static void RunBarracksResources(FiendwarScript script)
    {
        int before = Count;
        That(!script.Guide, "三兵营错峰夹具使用正式团队而非引导规则");
        var pacing = new FiendwarPacing();
        That(pacing is { EnemySpawn: 2, EnemyMove: 2, FacilityRestore: 2, DungeonLimit: 2, MerchantStay: 2 },
            "保留本服五项倍率2，不移植升级包FacilityRestore=1");
        var engine = new FiendwarBattlefield(script, pacing);
        var start = DateTimeOffset.FromUnixTimeSeconds(1793410200);
        var initial = IsolateRestores(engine.Create(Guid.NewGuid(), start, 9527).State);
        var top = new FiendwarTimerKey("top_restore_center", 27);
        var mid = new FiendwarTimerKey("mid_restore_center", 28);
        var bot = new FiendwarTimerKey("bot_restore_center", 29);
        var topCleared = engine.CompleteArea(initial, 27, start.AddSeconds(10)).State;
        var midCleared = engine.CompleteArea(topCleared, 28, start.AddSeconds(15)).State;
        var allCleared = IsolateRestores(engine.CompleteArea(midCleared, 29, start.AddSeconds(20)).State);
        That(allCleared.Symbols["[movie command center on]"] == 1 &&
            allCleared.Symbols["[top boss state]"] == 1 && allCleared.Symbols["[bot boss state]"] == 1,
            "第三兵营完成仍按原规则解锁罗什两侧");
        That(allCleared.Timers.Count == 3 &&
            allCleared.Timers[top] == new FiendwarTimer(start.AddSeconds(10), start.AddSeconds(1450)) &&
            allCleared.Timers[mid] == new FiendwarTimer(start.AddSeconds(15), start.AddSeconds(1455)) &&
            allCleared.Timers[bot] == new FiendwarTimer(start.AddSeconds(20), start.AddSeconds(1460)),
            "三兵营各自从本次清除起计原720秒乘2，罗什解锁不删除或统一重置");
        That(Center(allCleared, "top") == 0 && Center(allCleared, "mid") == 0 && Center(allCleared, "bot") == 0,
            "解锁后恢复期限之前三处仍为已清除状态");

        var beforeTop = engine.Tick(allCleared, start.AddMilliseconds(1_449_999)).State;
        That(ReferenceEquals(beforeTop, allCleared), "顶路恢复前一毫秒不消费任何兵营时钟");
        var atTop = engine.Tick(beforeTop, start.AddSeconds(1450)).State;
        That(Center(atTop, "top") == 1 && Center(atTop, "mid") == 0 && Center(atTop, "bot") == 0 &&
            !atTop.Timers.ContainsKey(top) && atTop.Timers[mid] == allCleared.Timers[mid] && atTop.Timers[bot] == allCleared.Timers[bot],
            "顶路精确1450秒恢复，仅消费自己的(kind,area)，中底路期限未改变");
        That(atTop.Symbols["[movie command center on]"] == 1 && !atTop.Failed && !atTop.Cleared,
            "罗什已解锁不再屏蔽顶路恢复，入口演出锁存不被恢复倒退");
        That(ReferenceEquals(engine.Tick(atTop, start.AddSeconds(1450)).State, atTop),
            "相同顶路到期回调不重复执行恢复或新建时钟");

        // 在罗什已解锁、另外两兵营尚未恢复时再次清顶路，覆盖原SetTimer抑制分支。
        var recleared = IsolateRestores(engine.CompleteArea(atTop, 27, start.AddSeconds(1451)).State);
        That(Center(recleared, "top") == 0 && recleared.Timers[top] ==
                new FiendwarTimer(start.AddSeconds(1451), start.AddSeconds(2891)) &&
            recleared.Timers[mid] == allCleared.Timers[mid] && recleared.Timers[bot] == allCleared.Timers[bot],
            "解锁后再次清顶路建立新的独立1440秒时钟，不吞掉或重置中底路剩余期限");

        var beforeMid = engine.Tick(IsolateRestores(atTop), start.AddMilliseconds(1_454_999)).State;
        That(Center(beforeMid, "mid") == 0 && beforeMid.Timers[mid] == allCleared.Timers[mid],
            "中路1454.999秒保留自己的原到期时刻");
        var atMid = engine.Tick(beforeMid, start.AddSeconds(1455)).State;
        That(Center(atMid, "top") == 1 && Center(atMid, "mid") == 1 && Center(atMid, "bot") == 0 &&
            !atMid.Timers.ContainsKey(mid) && atMid.Timers[bot] == allCleared.Timers[bot],
            "中路精确1455秒独立恢复，顶路不回滚、底路不提前");
        var beforeBot = engine.Tick(IsolateRestores(atMid), start.AddMilliseconds(1_459_999)).State;
        That(Center(beforeBot, "bot") == 0 && beforeBot.Timers[bot] == allCleared.Timers[bot],
            "底路1459.999秒仍未恢复");
        var atBot = engine.Tick(beforeBot, start.AddSeconds(1460)).State;
        That(Center(atBot, "top") == 1 && Center(atBot, "mid") == 1 && Center(atBot, "bot") == 1 &&
            !atBot.Timers.Keys.Any(IsRestore) && atBot.Symbols["[movie command center on]"] == 1,
            "底路精确1460秒恢复后三个原时钟各消费一次，罗什演出标记仍保留");
        That(ReferenceEquals(engine.Tick(atBot, start.AddSeconds(1460)).State, atBot),
            "最后兵营重复回调也不重置恢复计时");

        var late = engine.Tick(allCleared, start.AddSeconds(1460)).State;
        That(new[] { "top", "mid", "bot" }.All(lane => Center(late, lane) == 1) &&
            !late.Timers.Keys.Any(IsRestore) && !late.Failed && allCleared.Timers.Count == 3,
            "迟到一次tick仍按各自原End消费三个期限，且不修改输入快照");
        var otherRestored = IsolateRestores(engine.Tick(recleared, start.AddSeconds(1460)).State);
        That(Center(otherRestored, "top") == 0 && Center(otherRestored, "mid") == 1 && Center(otherRestored, "bot") == 1 &&
            otherRestored.Timers.Count == 1 && otherRestored.Timers[top] == recleared.Timers[top],
            "顶路重清分支中中底路仍按1455/1460秒恢复，不共用新顶路期限");
        var beforeAgain = engine.Tick(otherRestored, start.AddMilliseconds(2_890_999)).State;
        That(Center(beforeAgain, "top") == 0 && beforeAgain.Timers[top] == recleared.Timers[top],
            "解锁后新建的顶路时钟2890.999秒仍未到期");
        var restoredAgain = engine.Tick(beforeAgain, start.AddSeconds(2891)).State;
        That(Center(restoredAgain, "top") == 1 && !restoredAgain.Timers.ContainsKey(top) &&
            restoredAgain.Symbols["[movie command center on]"] == 1 && !restoredAgain.Failed,
            "解锁后新建时钟精确2891秒仍可再次恢复，不受旧三兵营汇合抑制");
        Console.WriteLine($"PASS {Count - before} 漩涡三兵营错峰及罗什解锁后恢复断言");

        static int Center(FiendwarFieldState field, string lane) => field.Symbols[$"[{lane} command center state]"];
        static bool IsRestore(FiendwarTimerKey key) => key.Kind.EndsWith("_restore_center", StringComparison.Ordinal);
        static FiendwarFieldState IsolateRestores(FiendwarFieldState field) => field with
        {
            Timers = field.Timers.RemoveRange(field.Timers.Keys.Where(key => !IsRestore(key))),
            Merchant = null,
            PendingMoves = field.PendingMoves.Clear(),
            PendingProduction = field.PendingProduction.Clear()
        };
    }
}
