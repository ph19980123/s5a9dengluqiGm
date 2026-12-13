using DfoServer.Game.Inventory.Models;
using DfoServer.Network.Builders.Inventory;
using DfoServer.Network.Parsers.Inventory;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers.Inventory;

internal sealed partial class InventoryHandler
{
    async Task<CommandResult> LockAsync(GameConnectionContext context, Packet packet, InventoryLockOperation operation)
    {
        var slot = InventoryRequests.Lock(packet.Body);
        var result = context.Session.MutateInventory(character => inventory.Lock(character, slot, operation),
            invalidStateError: 19, requireTown: IsCargo(slot.List));
        long now = context.Session.InventoryUtcSeconds;
        await context.Reply((CmdPacketType)packet.Opcode, InventoryLockPackets.Ack(slot, operation, result, now),
            result.Accepted ? "item_lock_committed" : "item_lock_rejected");
        if (result.Accepted)
        {
            var item = result.Plan?.After.Find(slot);
            if (operation == InventoryLockOperation.EquipmentUnlock && item is { Core.EquipmentLockId: 0 })
                await context.Notify(NotiPacketType.ITEM_UNLOCK, InventoryLockPackets.Unlocked(slot), "item_unlock_immediate");
            else if (operation is InventoryLockOperation.EquipmentLock or InventoryLockOperation.EquipmentUnlock or InventoryLockOperation.CancelUnlock &&
                item is { Core.EquipmentLockId: not 0 })
                await context.Notify(NotiPacketType.ITEM_LOCK_LIST, InventoryLockPackets.Locked([item], now), "item_lock_state");
            else if (operation == InventoryLockOperation.SortLock && slot.List == InventoryListType.Equipment && result.Receipt is { } receipt)
                await context.Reply(CmdPacketType.REQUEST_ITEM_SORT_UNLOCK,
                    InventoryLockPackets.Ack(slot, InventoryLockOperation.SortUnlock, result), "restore_sort_lock",
                    () => context.Session.CanPublishInventory(receipt));
        }
        return CommandResult.Handled;
    }
}
