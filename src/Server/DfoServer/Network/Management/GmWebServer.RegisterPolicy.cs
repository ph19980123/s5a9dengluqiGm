using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DfoServer.Network.Management;

// 注册策略的 GM 接口：配置读取/保存、桶占用查询、解封。
// 权限靠管理面边界统一收敛：只有管理会话（管理员 cookie / 全权令牌 / 同机）能过，注册令牌与匿名一律 403。
internal static partial class GmWebServer
{
    internal sealed record RegisterResetBody(string? Ip, bool? All, bool? Confirm);

    internal sealed record BucketRow(string Bucket, string Port, string Key, string Ip, string DeviceHead, int Used, int Max,
        DateTimeOffset ResetAt);

    // 注册令牌（每份登录器都带）不得读写注册策略：只放全权令牌与管理员会话。
    static IResult? AdminOnly(HttpContext http) => IsFullScope(http)
        ? null
        : Results.Json(new { ok = false, error = "需要管理员权限" }, statusCode: StatusCodes.Status403Forbidden);

    static void MapRegisterPolicy(WebApplication app, RegisterPolicyStore? store,
        GmRegisterThrottle? registerThrottle, GmRegisterThrottle? compatThrottle)
    {
        if (store is null) return;

        // 当前策略 + 生效值 + 来源（file/flags）+ 今日放行/拒绝统计。
        app.MapGet("/api/register-policy", (HttpContext http) =>
        {
            if (AdminOnly(http) is { } refuse) return refuse;
            var policy = store.Current();
            int active = ActiveBuckets(store, registerThrottle, compatThrottle);
            var (allowed, denied, _) = store.Stats(active);
            return Results.Json(new
            {
                ok = true,
                policy = PolicyJson(policy),
                effective = new
                {
                    enabled = policy.Enabled,
                    windowHours = policy.WindowHours,
                    maxAccounts = policy.MaxAccounts,
                    bucket = policy.Bucket,
                    applyTo = policy.ApplyTo,
                    requireDevice = policy.RequireDevice
                },
                source = store.Source,
                flags = new { registerLimit = store.FlagLimit, registerWindowHours = store.FlagWindowHours },
                stats = new { allowedToday = allowed, deniedToday = denied, activeBuckets = active },
                updatedAt = policy.UpdatedAt == DateTimeOffset.MinValue ? null
                    : policy.UpdatedAt.ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
                updatedBy = policy.UpdatedBy,
                note = "服务端只能看到 TCP 对端 IP；MAC / CPU 序列号 / 主板序列号服务端读不到，deviceId 由客户端上报、可伪造，仅作辅助维度。"
            });
        });

        // 保存策略：confirm=true 必须带；非法输入 400 且不落盘。
        app.MapPost("/api/register-policy", async (HttpContext http, CancellationToken stop) =>
        {
            if (AdminOnly(http) is { } refuse) return refuse;
            JsonElement body;
            try
            {
                using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: stop);
                body = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                return Results.Json(new { ok = false, error = "请求体必须是 JSON 对象" }, statusCode: StatusCodes.Status400BadRequest);
            }
            string operatorText = http.Items[GmUserItem] as string ?? "admin";
            string sourceIp = http.Connection.RemoteIpAddress?.ToString() ?? "";
            if (!store.TrySave(body, operatorText, sourceIp, out var saved, out string error))
                return Results.Json(new { ok = false, error }, statusCode: StatusCodes.Status400BadRequest);
            Console.WriteLine("[INFO] [register_policy] by=" + operatorText + " enabled=" + saved.Enabled
                + " window=" + saved.WindowHours.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " max=" + saved.MaxAccounts.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " bucket=" + saved.Bucket + " applyTo=" + saved.ApplyTo);
            return Results.Json(new
            {
                ok = true,
                message = "注册策略已保存并立即生效",
                policy = PolicyJson(saved),
                source = store.Source,
                updatedAt = saved.UpdatedAt.ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
                updatedBy = saved.UpdatedBy
            });
        });

        // 当前桶占用：按桶键拆回 IP / device 前 8 位，便于对账与解封。
        app.MapGet("/api/register-policy/buckets", (HttpContext http, int? limit) =>
        {
            if (AdminOnly(http) is { } refuse) return refuse;
            int take = Math.Clamp(limit ?? 50, 1, 200);
            var policy = store.Current();
            int max = policy is { Enabled: true } ? policy.MaxAccounts : 0;
            var rows = new List<BucketRow>();
            var now = DateTimeOffset.UtcNow;
            foreach (var (port, throttle) in new[] { ("token", registerThrottle), ("compat", compatThrottle) })
            {
                if (throttle is null) continue;
                foreach (var (key, used, resetAt) in throttle.Snapshot(now))
                {
                    var (ip, deviceHead) = SplitBucketKey(key);
                    rows.Add(new BucketRow(policy.Bucket, port, key, ip, deviceHead, used, max, resetAt));
                }
            }
            var ordered = rows
                .OrderByDescending(row => row.Used)
                .Take(take)
                .Select(row => new
                {
                    bucket = row.Bucket,
                    port = row.Port,
                    key = row.Key,
                    ip = row.Ip,
                    deviceHead = row.DeviceHead,
                    used = row.Used,
                    max = row.Max,
                    resetAt = row.ResetAt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
                    resetLocal = row.ResetAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
                })
                .ToList();
            return Results.Json(new { ok = true, total = rows.Count, rows = ordered });
        });

        // 解封：{ip} 清该 IP 的所有桶（含 device 细分），{all:true} 全清。
        app.MapPost("/api/register-policy/reset", (HttpContext http, RegisterResetBody body) =>
        {
            if (AdminOnly(http) is { } refuse) return refuse;
            if (body.Confirm != true)
                return Results.Json(new { ok = false, error = "需要二次确认（confirm=true）" }, statusCode: StatusCodes.Status400BadRequest);
            string operatorText = http.Items[GmUserItem] as string ?? "admin";
            var now = DateTimeOffset.UtcNow;
            int cleared = 0;
            string target;
            if (body.All == true)
            {
                target = "all";
                cleared += registerThrottle?.ResetAll(now) ?? 0;
                cleared += compatThrottle?.ResetAll(now) ?? 0;
            }
            else
            {
                string ip = (body.Ip ?? "").Trim();
                if (!System.Net.IPAddress.TryParse(ip, out var address))
                    return Results.Json(new { ok = false, error = "ip 参数不是合法地址" }, statusCode: StatusCodes.Status400BadRequest);
                target = address.ToString();
                bool Match(string key) => SplitBucketKey(key).Ip == target;
                cleared += registerThrottle?.ResetWhere(Match, now) ?? 0;
                cleared += compatThrottle?.ResetWhere(Match, now) ?? 0;
            }
            Console.WriteLine("[INFO] [register_policy_reset] by=" + operatorText + " target=" + target
                + " cleared=" + cleared.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return Results.Json(new { ok = true, message = "已清空 " + cleared + " 个计数桶", cleared, target });
        });
    }

    static object PolicyJson(RegisterPolicy policy) => new
    {
        enabled = policy.Enabled,
        windowHours = policy.WindowHours,
        maxAccounts = policy.MaxAccounts,
        bucket = policy.Bucket,
        requireDevice = policy.RequireDevice,
        applyTo = policy.ApplyTo,
        whitelist = policy.Whitelist,
        blacklist = policy.Blacklist,
        updatedAt = policy.UpdatedAt == DateTimeOffset.MinValue ? null
            : policy.UpdatedAt.ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
        updatedBy = policy.UpdatedBy
    };

    // 桶键 → (ip, device 前 8 位)。三种形状：ip / ip|device / dev:device。
    internal static (string Ip, string DeviceHead) SplitBucketKey(string key)
    {
        if (key.StartsWith("dev:", StringComparison.Ordinal))
            return ("", Head(key[4..]));
        int bar = key.IndexOf('|');
        if (bar < 0) return (key, "");
        return (key[..bar], Head(key[(bar + 1)..]));
    }

    static string Head(string device) => device.Length > 8 ? device[..8] : device;

    static int ActiveBuckets(RegisterPolicyStore store, GmRegisterThrottle? registerThrottle, GmRegisterThrottle? compatThrottle)
    {
        var now = DateTimeOffset.UtcNow;
        return (registerThrottle?.ActiveBuckets(now) ?? 0) + (compatThrottle?.ActiveBuckets(now) ?? 0);
    }
}
