using System.Collections.Immutable;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Dungeons;

// 泰波尔斯：背包或账号金库持有 etc/freepassitem.etc [freepass item] 为泰波尔斯世界地图
// 声明的通行证时，入场优先消耗一张通行证；找不到有效通行证则返回 null，调用方保留原
// [required item] 门票材料逻辑。通行证物品ID全部来自 PVF，不写死。
internal static class TayberrsEntryCost
{
    public static DungeonRequiredItemRow? Select(InventorySnapshot inventory, ImmutableArray<TayberrsPassCost> passes,
        EpicPieceCatalog? pieces, DateTimeOffset utcNow)
    {
        if (pieces is null || passes.IsDefaultOrEmpty) return null;
        foreach (var pass in passes)
        {
            // 复用统一材料容器合同：Main 与账号公共容器、排除锁定/到期实例，并尊重堆叠数量。
            if (!InventoryMaterialConsumptionService.Plan(inventory, [new ItemMaterialCost(pass.ItemId, pass.Count)],
                pieces, utcNow).Accepted) continue;
            return new(pass.ItemId, pass.Count, 1);
        }
        return null;
    }
}
