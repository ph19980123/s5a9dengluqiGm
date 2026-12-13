using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Items;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders.Inventory;
using DfoServer.Network.Parsers.Inventory;
using DfoServer.Network.Projection.Inventory;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers.Inventory;

internal sealed class TalismanHandler(InventoryTalismanService service, InventoryTalismanCompoundService compound,
    ItemCatalog items, InventoryProjection projection, ServerLog log, TimeProvider? clock = null) : IGameCommandModule
{
    readonly TimeProvider timer = clock ?? TimeProvider.System;

    public void Register(GameCommandRegistry commands)
    {
        commands.Register(CmdPacketType.EQUIP_RUNE, Equip, nameof(TalismanHandler));
        commands.Register(CmdPacketType.REMOVE_RUNE, Remove, nameof(TalismanHandler));
        commands.Register(CmdPacketType.COMPOUND_RUNE, Compound, nameof(TalismanHandler));
        commands.Register(CmdPacketType.TALISMAN_REFINE, Refine, nameof(TalismanHandler));
    }

    Task<CommandResult> Equip(GameConnectionContext context, Packet packet) => Execute(context, packet,
        body =>
        {
            var request = TalismanRequests.Equip(body);
            var socket = new InventorySlot(InventoryListType.Talisman, (short)request.TargetSlot);
            return (character => service.Equip(character, request, Now()),
                _ => TalismanPackets.Equipped(request.TargetSlot, request.ItemId), () => [socket],
                $"target={request.TargetSlot} source={request.SourceSlot} item={request.ItemId}");
        });

    Task<CommandResult> Remove(GameConnectionContext context, Packet packet) => Execute(context, packet,
        body =>
        {
            ushort target = TalismanRequests.Remove(body);
            var socket = new InventorySlot(InventoryListType.Talisman, (short)target);
            return (character => service.Remove(character, target, Now()), _ => TalismanPackets.Removed(target),
                () => [socket], $"target={target}");
        });

    Task<CommandResult> Compound(GameConnectionContext context, Packet packet) => Execute(context, packet,
        body =>
        {
            var request = TalismanRequests.Compound(body);
            TalismanCompoundReceipt? receipt = null;
            return (character => compound.Compound(character, request, items.TalismanCompoundCosts(), Now(), out receipt),
                _ => receipt is { } product
                    ? TalismanPackets.Compounded((ushort)product.ProductSlot, product.ItemId, product.Upgraded)
                    : TalismanPackets.Failure(InventoryTalismanService.Rejection),
                // 合成回执只清空合成窗格并重画、不写物品容器：材料槽必须与产物槽一起先于回执送达，
                // 否则回执重画会按旧容器把材料画回背包，直到绝对差量到达才消失（表现为材料「回背包再消失」）。
                () => receipt is { } product
                    ? [.. product.SourceSlots.Select(slot => new InventorySlot(InventoryListType.Talisman, slot)),
                        new InventorySlot(InventoryListType.Talisman, product.ProductSlot)]
                    : [],
                // 族/模式/品级是资源表索引，实测字节尚未全部落实，先在日志里留原值便于比对。
                $"family={request.Family} mode={request.Mode} rule={request.Rule} slots={string.Join(',', request.SourceSlots)}");
        });

    Task<CommandResult> Refine(GameConnectionContext context, Packet packet) => Execute(context, packet,
        body =>
        {
            var request = TalismanRequests.Refine(body);
            var target = new InventorySlot(InventoryListType.Talisman, request.TalismanSlot);
            return (character => service.Refine(character, request, items.TalismanRefineCosts(), Now()),
                committed => TalismanPackets.Refined(committed.Index.Find(target)!.Core.ItemId, (uint)target.Index),
                () => [target], $"material={request.MaterialSlot} target={request.TalismanSlot}");
        });

    async Task<CommandResult> Execute(GameConnectionContext context, Packet packet,
        Func<byte[], (Func<Character, InventoryResult> Plan, Func<InventoryCommitReceipt, byte[]> Reply,
            Func<InventorySlot[]> Preload, string Detail)> parse)
    {
        bool isRuneTransfer = (CmdPacketType)packet.Opcode is CmdPacketType.EQUIP_RUNE or CmdPacketType.REMOVE_RUNE;
        var capture = context.Owner.Execute(() => (context.Session.Selected, context.Session.SelectionEpoch, context.Session.Phase));
        (Func<Character, InventoryResult> Plan, Func<InventoryCommitReceipt, byte[]> Reply,
            Func<InventorySlot[]> Preload, string Detail) action;
        try { action = parse(packet.Body); }
        catch (InvalidDataException)
        {
            log.Write("talisman_action", new { Connection = context.Id, Opcode = packet.Opcode, Accepted = false, Reason = "malformed" });
            await context.Reply((CmdPacketType)packet.Opcode, TalismanPackets.Failure(InventoryTalismanService.Rejection), "talisman_malformed");
            return CommandResult.Handled;
        }
        var result = context.BlocksTownActions ? InventoryResult.Reject(InventoryTalismanService.Rejection) :
            context.Session.PlanAndCommitInventory(action.Plan, InventoryTalismanService.Rejection);
        bool Guard() => result.Receipt is { } receipt ? context.Session.CanPublishInventory(receipt) :
            context.Owner.Execute(() => ReferenceEquals(capture.Selected, context.Session.Selected) &&
                capture.SelectionEpoch == context.Session.SelectionEpoch && capture.Phase == context.Session.Phase);
        log.Write("talisman_action", new
        {
            Connection = context.Id,
            Opcode = packet.Opcode,
            result.Accepted,
            result.Error,
            Action = result.Plan?.Reason ?? result.RejectReason,
            Revision = result.Receipt?.Character.Revision,
            action.Detail
        });
        if (!result.Accepted)
        {
            await context.Reply((CmdPacketType)packet.Opcode, TalismanPackets.Failure(result.Error), "talisman_rejected", Guard);
            if (capture.Selected is { } rejected)
                // 容器46的0x000D在装载前会清空全部216格，因此拒绝后的恢复也必须整包216条（空槽itemId=-1）；
                // 只发部分槽会让未列出的护石/符文在清空后消失。
                await context.Notify(NotiPacketType.ITEM_LIST,
                    InventoryPackets.TalismanFull(rejected.Inventory), "talisman_rejected_restore", Guard);
            return CommandResult.Handled;
        }
        var committed = result.Receipt ?? throw new InvalidOperationException("护石操作成功缺少实际提交回执");
        // 客户端 0x067B/0x067C/0x06CE 回执只重画护石窗口与列表，**不写物品容器**（0069A170/0069A4A0 全路径无容器写入）。
        // 图标完全靠回执那一刻的重画读取，因此提交后的容器46必须先于回执到达；否则第一次操作看不到变化。
        // 容器46的0x000D在装载前会清空216格，只适合整包同步；符文装载/卸除必须保留其余护石/符文实例，
        // 因此只对实际变化的孔位与源堆发0x0691差量：处理体023C08D0先清0620A11E（获得文字）→call 023BEC30
        // →再恢复，条目不写「获得[xxx]」播报、但仍按effect=1写实例+0x3E4，客户端原生金闪。
        // 0x000E（023BEC30）会连获得文字一起写，聊天栏刷「获得[xxx]1个」，不能用于容器46差量。
        var preload = action.Preload();
        if (preload.Length > 0)
        {
            if (isRuneTransfer)
                await context.Notify(NotiPacketType.UPDATE_ITEM_LIST_NOT_NOTICE,
                    InventoryPackets.Delta(committed.Character.Inventory, InventoryListType.Talisman, preload, index: committed.Index),
                    "talisman_result_preload", Guard);
            else
                // 合成/重锻/拒绝恢复仍按整包0x000D：回执会立即重画并读取整个容器，整包语义不变。
                await context.Notify(NotiPacketType.ITEM_LIST,
                    InventoryPackets.TalismanFull(committed.Character.Inventory), "talisman_result_preload", Guard);
        }
        await context.Reply((CmdPacketType)packet.Opcode, action.Reply(committed), "talisman_committed", Guard);
        // 刷新阶段只负责其它容器与锁；容器46的权威差量在本处理器按实际变化槽补发。
        await projection.RefreshAsync(context, result, suppressTalisman: isRuneTransfer);
        if (isRuneTransfer)
        {
            // 回执前已投影的孔位不重发；回执后只补源堆绝对数量/返还槽，避免同一符文重复闪。
            var changed = result.Plan!.ChangedSlots
                .Where(slot => slot.List == InventoryListType.Talisman &&
                    slot.Index >= ItemSlotBoundService.RuneBagStart && !preload.Contains(slot))
                .Distinct().Order().ToArray();
            if (changed.Length != 0)
                await context.Notify(NotiPacketType.UPDATE_ITEM_LIST_NOT_NOTICE,
                    InventoryPackets.Delta(committed.Character.Inventory, InventoryListType.Talisman, changed, index: committed.Index),
                    "talisman_list_sync", Guard);
        }
        return CommandResult.Handled;
    }

    long Now() => timer.GetUtcNow().ToUnixTimeSeconds();
}
