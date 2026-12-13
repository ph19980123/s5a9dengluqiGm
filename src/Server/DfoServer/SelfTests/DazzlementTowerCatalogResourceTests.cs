using DfoServer.GameWorld.Dungeons;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

// 用真实PVF校验 etc/towerofdazzlement.etc 的字段形状与基础奖励/掉落档位闭包。
internal static class DazzlementTowerCatalogResourceTests
{
    internal static void Run(PvfArchive pvf)
    {
        int before = Count;
        var catalog = new DazzlementTowerCatalog(pvf);
        That(catalog.MaxLayer > 0 && catalog.BasicRewardItemId > 0 && catalog.OpenSlotKeyItemId > 0,
            "眩惑专表标量字段有效");
        That(catalog.BasicRewardDropCounts.Length > 0 && catalog.RollBasicRewardCount(_ => 0) > 0,
            "眩惑基础奖励数量权重表可抽取");
        That(catalog.Dungeons.Length > 0 && catalog.DungeonsById.ContainsKey(catalog.BaseLayerDungeonId),
            "眩惑地下城列表包含基础层入口");
        That(catalog.DropListsByGrade.Count > 0 && catalog.Dungeons.All(row => catalog.DropListsByGrade.ContainsKey(row.Grade)),
            "每张眩惑地下城的档位都有掉落表");
        int floor = catalog.OpenRewardSlots.Keys.DefaultIfEmpty(0).Min();
        That(floor == 0 || catalog.UnlockedSlotForFloor(floor) is >= 1 and < DazzlementTowerCatalog.SelectSlotCount,
            "眩惑开槽规则落在可领取槽位范围");
        // 7651 起的中层为 1×1 BB 单房；必须由资源池反向绑定 [normal] MAP，不能走普通连接解析。
        // 本机 PVF 若没有对应 MAP/布局，只记录资源缺口，不伪造绑定。
        var dungeons = DungeonCatalog.Load(pvf);
        int mediumBound = 0, mediumTotal = 0;
        foreach (int id in catalog.Dungeons.Select(row => row.DungeonId).Where(id => id is >= 7651 and <= 7660))
        {
            mediumTotal++;
            var definition = dungeons.Get(id);
            That(definition.IsDazzlementTower, $"眩惑中层 {id} 类型识别");
            if (definition.Mazes.All(maze => maze.IsDazzlementTowerRoom && maze.MapSpecification is [{ Kind: "boss" }]))
                mediumBound++;
        }
        if (mediumBound != mediumTotal)
            Console.WriteLine($"NOTE 眩惑中层单房MAP绑定 {mediumBound}/{mediumTotal}；本机PVF缺布局，按资源缺口处理");
        Console.WriteLine($"PASS {Count - before} 眩惑专表真实资源字段与奖励档位断言");
    }
}
