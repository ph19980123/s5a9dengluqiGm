using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.GameWorld.Items;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed record CreatureNameRepair(long Uid, int ItemId, string PreviousName);

internal sealed partial class CharacterRepository
{
    // 启动时一次性调用（ServerRuntime 与公会等级修复同阶段），幂等；失败向上抛出由宿主记日志、不阻塞启动。
    //
    // #1291 之前的新宠物授予会把 CRE 默认名（无 [name] 时回退 EQU 名）写进实例名。
    // 本版客户端只要实例名非空就在宠物界面与工具提示另行绘制该名，即使与物品名逐字相同；
    // 未改名宠物因此显示两个名字。实例名语义只保存玩家自定义名，所以一次性清理
    // 与资源默认名逐字相同的存量值；文本不同即真实改名，原样保留。UID、成长与期限不动。
    public CreatureNameRepair[] RepairCreatureDefaultNames(ItemCatalog items) => RepairCreatureDefaultNames(items, out _);

    // retained 报告检查到的非空实例名里未被清理的条数（真实改名、模板无资源名或资源名无法用 CP936 表示）。
    public CreatureNameRepair[] RepairCreatureDefaultNames(ItemCatalog items, out int retained)
    {
        retained = 0;
        int named = 0;
        using var db = database.Open();
        var pending = new List<(CreatureNameRepair Row, string Before, string After)>();
        using (var query = db.CreateCommand())
        {
            query.CommandText = """
                SELECT d.item_uid,d.detail,i.item_core FROM inventory_creature_details d
                JOIN character_inventory_items i ON i.item_uid=d.item_uid
                ORDER BY d.item_uid
                """;
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                string before = reader.GetString(1);
                if (JsonNode.Parse(before) is not JsonObject detail ||
                    detail["Name"] is not JsonValue value || !value.TryGetValue(out string? name) || name.Length == 0)
                    continue;
                named++;
                var core = JsonSerializer.Deserialize<ItemCore>(reader.GetString(2)) ??
                    throw new InvalidDataException("物品核心无法读取");
                if (!items.TryGet(core.ItemId, out var template) || template.Kind != ItemKind.Creature ||
                    template.CreatureName is not { Length: > 0 } resourceName)
                    continue;
                if (ResourceDefaultName(resourceName) is not { } expected ||
                    !string.Equals(name, expected, StringComparison.Ordinal)) continue;
                // 只改 Name，其余字段按原 JSON 保留；未知新字段不因反序列化模型缺项而丢失。
                detail["Name"] = "";
                pending.Add((new(reader.GetInt64(0), core.ItemId, name), before, detail.ToJsonString()));
            }
        }
        // 正常启动只有只读检查，不申请无用的 SQLite writer。
        if (pending.Count == 0)
        {
            retained = named;
            return [];
        }
        using var write = db.BeginWrite("CharacterRepository.RepairCreatureDefaultNames");
        using var tx = write.Transaction;
        var repaired = new List<CreatureNameRepair>();
        foreach (var row in pending)
        {
            using var update = ManagementCommand(db, tx, """
                UPDATE inventory_creature_details SET detail=$detail WHERE item_uid=$uid AND detail=$before
                """, ("$detail", row.After), ("$uid", row.Row.Uid), ("$before", row.Before));
            if (update.ExecuteNonQuery() == 1) repaired.Add(row.Row);
        }
        tx.Commit();
        retained = named - repaired.Count;
        return repaired.ToArray();
    }

    // 旧 DefaultName 按 105 的 30 字节上限截断写入；修复必须比对同一结果，长资源名才不会漏判。
    // 资源名不能由 CP936 表示时返回 null，保留实例名交给人工处理。
    static string? ResourceDefaultName(string name)
    {
        Span<byte> buffer = stackalloc byte[30];
        try
        {
            CharacterName.Encoding.GetEncoder().Convert(name.AsSpan(), buffer, true, out int chars, out _, out _);
            return name[..chars];
        }
        catch (EncoderFallbackException)
        {
            return null;
        }
    }
}
