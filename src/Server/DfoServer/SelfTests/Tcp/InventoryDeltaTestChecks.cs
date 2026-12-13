using static DfoServer.Testing.TcpPeer;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

internal static class InventoryDeltaTestChecks
{
    // 仅用于已有实例穿脱：严格消费一次清槽/回填，或穿脱整列（NOTI13）里本槽的条目。
    // 去壳 exe 里 062CF69C 只在 0x000D(ITEM_LIST 全量) 处理函数 023BDDF0 置1（写点1 023BDE3C），
    // 客户端装载期间跳过 +996 新获得标记，所以穿脱改为整列；同容器换格仍是 1681 差量。
    internal static byte[] Read(TcpPeer peer, byte list, short slot, int itemId)
    {
        int size = list == 1 ? 165 : 123;
        int countAt = list is 0 or 1 ? 3 : 1;
        var packet = peer.Read();
        if (packet is { Kind: 0, Opcode: 13 })
        {
            var full = packet.Body;
            That(full.Length >= countAt + 2 && full[0] == list, $"整列全量的容器号为{list}");
            int at = Enumerable.Range(0, U16(full, countAt)).Select(index => countAt + 2 + index * size)
                .SingleOrDefault(offset => U16(full, offset) == slot);
            var item = at == 0 ? new byte[size - 2] : full.AsSpan(at + 2, size - 2).ToArray();
            if (at == 0)
                item.AsSpan(0, 4).Fill(0xFF);
            var normalized = new byte[3 + size];
            normalized[0] = list;
            normalized[1] = 1;
            normalized[3] = (byte)slot;
            normalized[4] = (byte)(slot >> 8);
            item.CopyTo(normalized, 5);
            Check(normalized, itemId == 0 ? uint.MaxValue : checked((uint)itemId));
            return normalized;
        }
        var clear = packet.Body;
        That(packet is { Kind: 0, Opcode: 1681 }, $"容器{list}槽{slot}的穿脱更新帧");
        Check(clear, uint.MaxValue);
        if (itemId == 0) return clear;
        var fill = peer.Expect(0, 1681).Body;
        Check(fill, checked((uint)itemId));
        return fill;

        void Check(byte[] body, uint expectedId) => That(body.Length == 3 + size && body[0] == list &&
            U16(body, 1) == 1 && U16(body, 3) == slot && U32(body, 5) == expectedId,
            $"已有实例差量严格匹配容器{list}、槽{slot}、模板{expectedId}和完整条目长度");
    }
}
