using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;

namespace DfoServer.Network.Management;

// 登录器公开接口：公告 / 更新清单 / 更新文件。三条都不需要令牌（登录器在登录前就要读），
// 因此这里把安全面收在“只读 + 白名单文件名 + 每 IP 限流 + 不回显服务器路径”四项上。
internal static partial class GmWebServer
{
    const int LauncherRatePerMinute = 60;
    static readonly TimeSpan NoticeCacheLife = TimeSpan.FromSeconds(30);
    // 只允许这三种：登录器本体、界面配置、壁纸。其余一律 400，绝不做“拼路径开目录”。
    static readonly string[] LauncherFileWhitelist = ["s5a9launcher.exe", "ui.json"];

    static readonly ConcurrentDictionary<string, (DateTimeOffset ReadAt, byte[] Body)> LauncherCache = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> LauncherHits = new(StringComparer.Ordinal);
    static readonly object LauncherHitGate = new();

    static string LauncherDirectory(ServerOptions? options) =>
        Path.Combine(string.IsNullOrEmpty(options?.DataDirectory) ? "data" : options!.DataDirectory, "launcher");

    // /api/status 的 launcherVersion：取不到（没配清单/清单坏了）就是 null。
    internal static string? ManifestVersion(ServerOptions? options)
    {
        try
        {
            string path = Path.Combine(LauncherDirectory(options), "manifest.json");
            if (!File.Exists(path)) return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            return document.RootElement.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.String
                ? version.GetString()
                : null;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    static bool AllowLauncherHit(HttpContext context)
    {
        string key = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var now = DateTimeOffset.UtcNow;
        lock (LauncherHitGate)
        {
            if (!LauncherHits.TryGetValue(key, out var queue)) LauncherHits[key] = queue = new Queue<DateTimeOffset>();
            while (queue.Count > 0 && now - queue.Peek() > TimeSpan.FromMinutes(1)) queue.Dequeue();
            if (queue.Count >= LauncherRatePerMinute) return false;
            queue.Enqueue(now);
            if (LauncherHits.Count > 4096)
                foreach (var (stale, hits) in LauncherHits)
                    if (hits.Count == 0 || now - hits.Max() > TimeSpan.FromMinutes(2)) LauncherHits.TryRemove(stale, out _);
            return true;
        }
    }

    // 白名单：精确名（忽略大小写）或 .png 壁纸；出现 .. / 分隔符 / 其它扩展名一律拒绝。
    static bool IsWhitelistedLauncherFile(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 96) return false;
        if (name.Contains('/') || name.Contains('\\') || name.Contains("..", StringComparison.Ordinal)) return false;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        foreach (char ch in name)
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-')) return false;
        if (LauncherFileWhitelist.Contains(name, StringComparer.OrdinalIgnoreCase)) return true;
        return name.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
    }

    static byte[]? ReadLauncherFile(string path, bool cached, out DateTimeOffset stamp)
    {
        stamp = default;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            stamp = info.LastWriteTimeUtc;
            if (!cached) return File.ReadAllBytes(path);
            string key = path + "|" + info.LastWriteTimeUtc.Ticks + "|" + info.Length;
            if (LauncherCache.TryGetValue(key, out var hit) && DateTimeOffset.UtcNow - hit.ReadAt < NoticeCacheLife) return hit.Body;
            byte[] body = File.ReadAllBytes(path);
            LauncherCache[key] = (DateTimeOffset.UtcNow, body);
            return body;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    static void MapLauncher(WebApplication app, ServerOptions? options)    {
        string root = LauncherDirectory(options);
        string noticePath = Path.Combine(root, "notice.json");
        string manifestPath = Path.Combine(root, "manifest.json");

        app.MapMethods("/launcher/notice.json", new[] { "GET", "HEAD" }, (HttpContext context) =>
        {
            if (!AllowLauncherHit(context)) return LauncherUnavailable(context);
            byte[]? body = ReadLauncherFile(noticePath, cached: true, out _);
            if (body is null) return Results.Json(new { ok = false, error = "公告未配置" }, statusCode: StatusCodes.Status404NotFound);
            body = WithMaintenance(body, options);
            context.Response.Headers["Cache-Control"] = "public, max-age=30";
            return Results.Bytes(body, "application/json; charset=utf-8");
        });

        app.MapMethods("/launcher/manifest.json", new[] { "GET", "HEAD" }, (HttpContext context) =>
        {
            if (!AllowLauncherHit(context)) return LauncherUnavailable(context);
            byte[]? body = ReadLauncherFile(manifestPath, cached: true, out _);
            if (body is null) return Results.Json(new { ok = false, error = "更新清单未配置" }, statusCode: StatusCodes.Status404NotFound);
            context.Response.Headers["Cache-Control"] = "public, max-age=30";
            return Results.Bytes(body, "application/json; charset=utf-8");
        });

        app.MapMethods("/launcher/files/{name}", new[] { "GET", "HEAD" }, (HttpContext context, string name) =>
        {
            if (!AllowLauncherHit(context)) return LauncherUnavailable(context);
            if (!IsWhitelistedLauncherFile(name))
                return Results.Json(new { ok = false, error = "文件名不合法" }, statusCode: StatusCodes.Status400BadRequest);
            string path = Path.Combine(root, "files", name);
            if (!File.Exists(path))
                return Results.Json(new { ok = false, error = "文件不存在" }, statusCode: StatusCodes.Status404NotFound);
            // Results.File 自带 Range（206/Content-Range）、ETag 与 Last-Modified，更新大文件靠它续传。
            var info = new FileInfo(path);
            context.Response.Headers["Cache-Control"] = "public, max-age=300";
            return Results.File(path, LauncherContentType(name), fileDownloadName: null,
                enableRangeProcessing: true, lastModified: info.LastWriteTimeUtc, entityTag: LauncherEntityTag(info));
        });
    }

    // 强 ETag：大小 + 最后写入时间，文件一换就变；客户端可用 If-None-Match 换 304。
    static Microsoft.Net.Http.Headers.EntityTagHeaderValue LauncherEntityTag(FileInfo info) =>
        new("\"" + info.Length.ToString("x", CultureInfo.InvariantCulture) + "-" +
            info.LastWriteTimeUtc.Ticks.ToString("x", CultureInfo.InvariantCulture) + "\"", isWeak: false);

    // 登录器维护块：数据来自 <data>/maintenance.json，缺文件=未启用，损坏=未启用（只 warning 一次，绝不因此启动失败）。
    // 只加 "maintenance" 一个顶层字段，公告原有字段原样保留（登录器已在读）。
    static readonly object MaintenanceGate = new();
    static string? MaintenanceWarnedFor;

    static byte[] WithMaintenance(byte[] body, ServerOptions? options)
    {
        try
        {
            var node = JsonNode.Parse(body);
            if (node is not JsonObject notice) return body;
            notice["maintenance"] = ReadMaintenance(options);
            return Encoding.UTF8.GetBytes(notice.ToJsonString());
        }
        catch (JsonException) { return body; }
    }

    static JsonObject ReadMaintenance(ServerOptions? options)
    {
        var result = new JsonObject { ["enabled"] = false };
        try
        {
            string path = Path.Combine(string.IsNullOrEmpty(options?.DataDirectory) ? "data" : options!.DataDirectory, "maintenance.json");
            if (!File.Exists(path)) return result;
            var node = JsonNode.Parse(File.ReadAllText(path));
            if (node is not JsonObject source) throw new JsonException("maintenance.json 顶层不是对象");
            bool enabled = source["enabled"] is JsonValue flag && flag.TryGetValue<bool>(out bool on) && on;
            result["enabled"] = enabled;
            if (source["message"] is JsonValue message && message.TryGetValue<string>(out string? text) && !string.IsNullOrWhiteSpace(text))
                result["message"] = text;
            if (source["endAt"] is JsonValue endAt && endAt.TryGetValue<string>(out string? when) && !string.IsNullOrWhiteSpace(when))
                result["endAt"] = when;
            result["updatedAt"] = File.GetLastWriteTimeUtc(path).ToString("O", CultureInfo.InvariantCulture);
            MaintenanceWarnedFor = null;
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // 同一份坏文件只 warning 一次，避免每个请求刷日志。
            lock (MaintenanceGate)
            {
                string marker = error.Message;
                if (!string.Equals(MaintenanceWarnedFor, marker, StringComparison.Ordinal))
                {
                    MaintenanceWarnedFor = marker;
                    Console.Error.WriteLine("[WARN] [launcher_maintenance_invalid] " + error.Message);
                }
            }
            return result;
        }
    }

    static IResult LauncherUnavailable(HttpContext context)    {
        context.Response.Headers["Retry-After"] = "60";
        return Results.Json(new { ok = false, error = "请求过于频繁，请稍后再试" }, statusCode: StatusCodes.Status429TooManyRequests);
    }

    static string LauncherContentType(string name) =>
        name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png"
        : name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "application/json; charset=utf-8"
        : "application/octet-stream";
}
