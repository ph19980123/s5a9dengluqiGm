using System.Collections.Immutable;
using DfoServer.GameWorld.Dungeons;
using DfoServer.GameWorld.Towns;
using PvfLib;

namespace DfoServer.GameWorld.Items;

// etc/freepassitem.etc [freepass item] 的四元组：(世界地图ID, 子键, 通行证物品ID, 数量)。
// 泰波尔斯 291100320/291100322/5349 由 worldmap/legend.wdm 的 [dungeon] 块声明；
// 这里从 worldmap/worldmap.lst 反查包含泰波尔斯的世界地图，再取该图在 freepassitem 表内
// 声明的全部行作为通行证，因此不写死任何通行证物品ID。PVF 没有对应声明时返回空表，
// 入场继续使用原 [required item] 门票材料。
internal sealed record TayberrsPassCost(int ItemId, int Count)
{
    public static ImmutableArray<TayberrsPassCost> Load(PvfArchive archive)
    {
        if (!archive.Contains(CosmoPassCost.Path)) return [];
        int? worldMap = ResolveWorldMap(archive);
        return worldMap is { } id
            ? Parse(archive.ReadTokens(CosmoPassCost.Path), archive.ResolveString, id)
            : [];
    }

    internal static ImmutableArray<TayberrsPassCost> Parse(IReadOnlyList<PvfToken> tokens, Func<int, string> resolve, int worldMapId)
    {
        var document = new PvfTokenDocument(tokens, resolve);
        var sections = document.Sections.Where(section => section.Name == "freepass item").ToArray();
        if (sections.Length == 0) return [];
        if (!document.Diagnostics.IsEmpty || sections is not [{ Children.Length: 0, IsBlock: true } section] ||
            section.Values.Length % 4 != 0 || section.Values.Any(value => value.Type != 0))
            throw new InvalidDataException("通用副本通行证声明须为唯一完整整数四元组表");
        var rows = ImmutableArray.CreateBuilder<TayberrsPassCost>();
        var seen = new HashSet<int>();
        for (int at = 0; at < section.Values.Length; at += 4)
        {
            int world = section.Values[at].Value, item = section.Values[at + 2].Value, count = section.Values[at + 3].Value;
            // 子键(第二列)按世界地图整体声明，(45,-1) 等形状由资源决定；这里只按世界地图取行。
            if (world <= 0 || item <= 0 || count <= 0)
                throw new InvalidDataException("通用副本通行证编号或数量无效");
            if (world != worldMapId || !seen.Add(item)) continue;
            rows.Add(new(item, count));
        }
        return rows.ToImmutable();
    }

    // 世界地图索引 → *.wdm；只读 [dungeon] 段反查泰波尔斯，找不到就返回 null（退回原逻辑）。
    static int? ResolveWorldMap(PvfArchive archive)
    {
        const string index = "worldmap/worldmap.lst";
        if (!archive.Contains(index)) return null;
        var tokens = archive.ReadTokens(index);
        int? found = null;
        for (int at = 0; at + 1 < tokens.Length;)
        {
            if (tokens[at].Type != 0 || tokens[at + 1].Type != 6) { at++; continue; }
            int id = tokens[at].Value;
            string path = PvfArchive.NormalizePath("worldmap/" + archive.ResolveString(tokens[at + 1].Value));
            at += 2;
            if (id <= 0 || !archive.Contains(path)) continue;
            TownDungeonMap map;
            try { map = TownDungeonMap.Read(id, path, archive.ReadTokens(path), archive.ResolveString); }
            catch (Exception error) when (error is FileNotFoundException or InvalidDataException or NotSupportedException) { continue; }
            if (!map.Options.Any(option => DungeonDefinition.IsTayberrsDungeon(option.DungeonId))) continue;
            if (found is { } previous && previous != id)
                throw new InvalidDataException("泰波尔斯同时声明在多个世界地图：" + previous + "/" + id);
            found = id;
        }
        return found;
    }
}
