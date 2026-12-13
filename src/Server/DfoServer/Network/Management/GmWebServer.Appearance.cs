using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

internal static partial class GmWebServer
{
    // 与 Results.Json / Minimal API 的序列化口径一致（camelCase），供自己改返回体的地方复用。
    static readonly JsonSerializerOptions JsonWeb = new(JsonSerializerDefaults.Web);

    static void MapAppearance(WebApplication app, IGmWebData data)
    {
        app.MapGet("/api/characters/{account}/{name}/management-appearance", (string account, string name) =>
        {
            if (!Token.IsMatch(account) || !Token.IsMatch(name)) return Bad("账号或角色名无效");
            try { return Results.Json(new { ok = true, data = WithOwnedAvatarItems(data.ReadCharacterAppearance(account, name), data) }); }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException) { return Bad(error.Message); }
        });
        app.MapPost("/api/characters/appearance", (HttpContext http, Infrastructure.GmAppearanceChange body) =>
        {
            if (Invalid(body.Account, body.Name, body.Confirm) is { } bad) return bad;
            // 审计动作：纯移除记 appearance-avatar-remove，移除+添加/纯添加仍记 appearance-avatar。
            bool pureRemove = body.RemoveAvatarIds is { Length: > 0 } && body.AvatarIds is not { Length: > 0 };
            string action = body.Mode is "avatar-remove" || pureRemove ? "avatar-remove" : body.Mode;
            string command = body.Mode is "avatar-remove" || pureRemove ? "外观移除" : "外观解锁";
            try
            {
                var result = data.ManageCharacterAppearance(body);
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "appearance-" + action, body.Account + "/" + body.Name,
                    command, true, body.Revision.ToString(), JsonSerializer.Serialize(result), "OK"));
                return Results.Json(new { ok = true, data = WithOwnedAvatarItems(result, data) });
            }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or ArgumentException or OverflowException)
            {
                data.Audit.Append(new(DateTimeOffset.Now, Operator(http), "appearance-" + action, body.Account + "/" + body.Name,
                    command, false, body.Revision.ToString(), "", error.Message));
                return Bad(error.Message);
            }
        });
    }

    // 外观读取/写入的返回体只带编号（ownedAvatars / wornAvatars 都是 id），而角色已拥有的时装大多落在
    // 各槽位候选（items/search 按 id 升序）首页之外，前端因此看不到“我刚保存了什么”。
    // 这里补一层 ownedAvatarItems：[{id,name,tag,slot,rarity,equipped}]，真名/部位/稀有度由服务端解析，
    // equipped 按 wornAvatars 标记；ownedAvatars 原样保留（兼容老页面）。
    static JsonObject WithOwnedAvatarItems(object view, IGmWebData data)
    {
        // 关键：一定要用 Web 默认命名策略（camelCase）。默认的 SerializeToNode 会把 view 的 PascalCase
        // 属性名原样留下（Revision/Job/Name），前端按 revision 读会拿到 undefined → 保存时 revision=0 → 400。
        var node = JsonSerializer.SerializeToNode(view, JsonWeb) as JsonObject ?? new JsonObject();
        var ids = new List<int>();
        if (node["ownedAvatars"] is JsonArray owned)
            foreach (var row in owned)
                if (row is JsonValue value && value.TryGetValue(out int id) && id > 0) ids.Add(id);
        var worn = new HashSet<int>();
        if (node["wornAvatars"] is JsonArray wornRows)
            foreach (var row in wornRows)
                if (row is JsonObject entry && entry["id"] is JsonValue value && value.TryGetValue(out int wornId)) worn.Add(wornId);
        var items = new JsonArray();
        foreach (var item in data.AvatarItems(ids))
        {
            items.Add(new JsonObject
            {
                ["id"] = item.Id,
                ["name"] = item.Name,
                ["tag"] = item.Tag,
                ["slot"] = item.Slot,
                ["rarity"] = item.Rarity,
                ["equipped"] = worn.Contains(item.Id)
            });
        }
        node["ownedAvatarItems"] = items;
        return node;
    }
}
