using System.Text.RegularExpressions;
using DfoServer.Network.Management.Avatar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

// 纸娃娃结果：Portrait 为 null 时 Error 是 "ERR 原因"（角色不存在、ImagePacks2 不可用等）。
internal sealed record GmAvatarResult(AvatarPortrait? Portrait, string? Error);

// 纸娃娃（只读 GET，不改库、不审计）：
//   /api/characters/{account}/{name}/portrait[?tryOn=id,id][&scale=1|2|4][&job=0-15|职业名]          → image/png；没有任何可画图层时 204
//   /api/characters/{account}/{name}/portrait/layers[?tryOn=id,id][&scale=1|2|4][&job=0-15|职业名]   → JSON：尺寸、帧号、职业标签、逐层来源/IMG/调色板序号/是否画出、说明
// tryOn 为最多 16 个物品编号（逗号分隔），按各物品自己的部位在内存中替换，不写库。可试穿列表复用 /api/items/search（tag=coat avatar 等，job=职业）。
// scale 为像素放大倍数（默认 2，允许 1–4），layers 的 width/height 与 PNG 实际尺寸一致。
// job 为跨职业预览覆盖（0–15 或 character.lst 里的职业名），只影响取材（选 .chr / 挑 NPK），不改角色存档；越界或未知职业返回 400。
internal static partial class GmWebServer
{
    static readonly Regex TryOnList = new(@"^[0-9]{1,10}(,[0-9]{1,10}){0,15}$", RegexOptions.Compiled);

    static void MapAvatar(WebApplication app, IGmWebData data)
    {
        app.MapGet("/api/characters/{account}/{name}/portrait", (string account, string name, string? tryOn, int? scale, string? job, HttpContext http) =>
        {
            if (Portrait(data, account, name, tryOn, scale, job, out var result) is { } bad) return bad;
            if (result!.Png is null) return Results.NoContent();
            http.Response.Headers["X-Avatar-Layers"] = result.Layers.Count(layer => layer.Drawn) + "/" + result.Layers.Count;
            return Results.File(result.Png, "image/png");
        });
        app.MapGet("/api/characters/{account}/{name}/portrait/layers", (string account, string name, string? tryOn, int? scale, string? job) =>
        {
            if (Portrait(data, account, name, tryOn, scale, job, out var result) is { } bad) return bad;
            return Results.Json(new
            {
                ok = true,
                data = new
                {
                    width = result!.Width, height = result.Height, frame = result.Frame, jobTag = result.JobTag, drawn = result.Png is not null,
                    layers = result.Layers.Select(layer => new { slot = layer.Slot, itemId = layer.ItemId, source = layer.Source, layer = layer.Layer, z = layer.Z, img = layer.Img, palette = layer.Palette, frame = layer.Frame, drawn = layer.Drawn, note = layer.Note, x = layer.X, y = layer.Y }),
                    notes = result.Notes
                }
            });
        });
    }

    static IResult? Portrait(IGmWebData data, string account, string name, string? tryOn, int? scale, string? job, out AvatarPortrait? portrait)
    {
        portrait = null;
        if (!Token.IsMatch(account) || !Token.IsMatch(name)) return Bad("账号或角色名无效");
        if (tryOn is { Length: > 0 } && !TryOnList.IsMatch(tryOn)) return Bad("试穿编号须为逗号分隔的正整数，最多 16 个");
        if (scale is < 1 or > 4) return Bad("放大倍数须为 1–4");
        int? jobOverride = null;
        if (!string.IsNullOrWhiteSpace(job))
        {
            if (int.TryParse(job, out int number))
            {
                if (number is < 0 or > 15) return Bad("职业编号须为 0–15");
                jobOverride = number;
            }
            else
            {
                jobOverride = data.JobByName(job);
                if (jobOverride is null) return Bad("未知职业：" + job + "（可用 0–15 或 character.lst 里的职业名）");
            }
        }
        int[] ids = string.IsNullOrEmpty(tryOn) ? [] : tryOn.Split(',').Select(value => int.TryParse(value, out int id) ? id : 0).ToArray();
        if (ids.Any(id => id <= 0)) return Bad("试穿编号须为正整数");
        // 校验顺序（自上而下，先格式后语义，任何一条不合规都不会继续往下走）：
        //   1) 账号/角色名 → 2) tryOn 形状与数量上限 → 3) scale → 4) job → 5) 每个编号为正整数。
        // 所有部位（含脸部 slot 2、光环 slot 9/合成层位 11）都按同样口径参与试穿，不再有禁用槽位特判：
        // 试穿只在内存里替换图层，不写库；要落存档走 POST /api/characters/appearance（mode=avatar）。
        var result = data.AvatarPortrait(account, name, ids, scale ?? 2, jobOverride);
        if (result.Portrait is null) return Reply(result.Error ?? "ERR 纸娃娃不可用");
        portrait = result.Portrait;
        return null;
    }
}
