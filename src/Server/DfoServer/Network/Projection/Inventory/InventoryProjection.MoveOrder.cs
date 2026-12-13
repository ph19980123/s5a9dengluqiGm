using DfoServer.Game.Inventory.Models;

namespace DfoServer.Network.Projection.Inventory;

internal sealed partial class InventoryProjection
{
    internal static InventoryListType[] ChangedListOrder(InventoryResult result, IEnumerable<InventoryListType> changedLists,
        bool preserveExistingOrder = false)
    {
        var lists = changedLists.Distinct().Order().ToArray();
        if (preserveExistingOrder || !result.Accepted || result.Plan is not { Reason: "move_item" } plan ||
            result.MoveSource is not { } source || result.MoveDestination is not { } destination ||
            source.List == destination.List || !CargoEndpoint(source.List) || !CargoEndpoint(destination.List) ||
            lists.Any(list => list != source.List && list != destination.List))
            return lists;
        // ACK可保留倒序空源请求；排序按提交前真正持有物品的端点，而不按枚举数值。
        if (plan.BeforeIndex.Find(source) is null && plan.BeforeIndex.Find(destination) is not null)
            (source, destination) = (destination, source);
        // 沿用原仓库发送器的source-first约定：先发布源清空/余量，再发布目的实例。
        // 不改ACK、条目正文、同容器、穿戴/外观或其它物品操作的顺序。
        return lists.OrderBy(list => list == source.List ? 0 : 1).ToArray();
    }

    static bool CargoEndpoint(InventoryListType list) =>
        list is InventoryListType.Main or InventoryListType.PersonalCargo or InventoryListType.AccountCargo;
}
