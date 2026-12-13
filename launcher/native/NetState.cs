using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

/// <summary>
/// v1.15：服务器维护 / 离线状态感知（纯逻辑，UI 与 CLI 共用同一份实现）。
/// 三件事在这里：① TCP 连通性探测；② 公共公告 notice.json 的解析与拉取；③ 把两者合成一个"能不能开游戏"的判定。
/// </summary>
internal sealed class MaintenanceInfo
{
    public bool Enabled { get; init; }
    public string Message { get; init; } = "";
    public DateTimeOffset? EndAt { get; init; }

    /// <summary>
    /// 黄条文案：<c>维护中：&lt;message&gt;（剩余 12 分）</c>。
    /// 括注自适应（Ver1.15.1）：message 自己已经写了时间/恢复预期（含「预计」「恢复」「维护」）时，只追加「剩余 N 分」，
    /// 避免出现「维护中：服务器维护中，预计 12:30 恢复（预计 12:20 恢复，剩余 12 分）」这种两个时间的读感；
    /// 否则才追加完整的「预计 HH:mm 恢复，剩余 N 分」。倒计时一律以 endAt 为准（与 message 里的时间冲突时也不改写 message）。
    /// </summary>
    public string Banner(DateTimeOffset? now = null)
    {
        var msg = Message.Length > 0 ? Message : "服务器维护中";
        var sb = new StringBuilder("维护中：").Append(msg);
        if (EndAt is not { } end) return sb.ToString();

        var n = now ?? DateTimeOffset.Now;
        var left = end - n;
        if (left <= TimeSpan.Zero) return sb.Append("（已到预计时间）").ToString();

        var mins = (int)Math.Ceiling(left.TotalMinutes);
        var span = mins >= 60 ? (mins / 60) + " 小时 " + (mins % 60) + " 分" : mins + " 分";
        bool msgHasTime = msg.Contains("预计") || msg.Contains("恢复") || msg.Contains("维护");
        return msgHasTime
            ? sb.Append("（剩余 ").Append(span).Append("）").ToString()
            : sb.Append("（预计 ").Append(end.ToLocalTime().ToString("HH:mm")).Append(" 恢复，剩余 ").Append(span).Append("）").ToString();
    }
}

/// <summary>公共公告：<c>{ "maintenance": { "enabled": true, "message": "…", "endAt": "2026-12-11T12:30:00+08:00" } }</c>。
/// 字段缺失 / JSON 坏掉一律按"没有维护"处理，绝不因此拦住玩家。</summary>
internal static class LauncherNotice
{
    public static MaintenanceInfo Parse(string? json)
    {
        var none = new MaintenanceInfo { Enabled = false };
        if (string.IsNullOrWhiteSpace(json)) return none;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return none;
            if (!doc.RootElement.TryGetProperty("maintenance", out var m) || m.ValueKind != JsonValueKind.Object)
                return none;

            bool enabled = false;
            if (m.TryGetProperty("enabled", out var e))
            {
                if (e.ValueKind == JsonValueKind.True) enabled = true;
                else if (e.ValueKind == JsonValueKind.False) enabled = false;
                else if (e.ValueKind == JsonValueKind.String &&
                         bool.TryParse(e.GetString(), out var eb)) enabled = eb;
                else if (e.ValueKind == JsonValueKind.Number) enabled = e.TryGetInt32(out var n) && n != 0;
            }

            string msg = "";
            if (m.TryGetProperty("message", out var mm) && mm.ValueKind == JsonValueKind.String)
                msg = (mm.GetString() ?? "").Trim();

            DateTimeOffset? end = null;
            if (m.TryGetProperty("endAt", out var ea) && ea.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(ea.GetString(), out var eo))
                end = eo;

            return new MaintenanceInfo { Enabled = enabled, Message = msg, EndAt = end };
        }
        catch { return none; }
    }

    /// <summary>按路径读本地 JSON（自测用），或走 HTTPS 拉 <c>/launcher/notice.json</c>。
    /// 失败一律返回 null（调用方保持上一次状态，日志不刷屏）。</summary>
    public static async Task<MaintenanceInfo?> FetchAsync(HttpClient http, string host, int gmPort,
        string? localFile, CancellationToken ct)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(localFile) && File.Exists(localFile))
                return Parse(File.ReadAllText(localFile, Encoding.UTF8));

            var url = "https://" + host + ":" + gmPort + "/launcher/notice.json";
            using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            return Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch { return null; }
    }
}

internal static class NetProbe
{
    /// <summary>TCP 探测（3s 超时由调用方给）。全项目只有这一份实现：测试连接 / 四端口 / 开游戏门禁共用。</summary>
    public static async Task<(bool Ok, int Ms, string Err)> TcpAsync(string host, int port, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var client = new TcpClient();
            var task = client.ConnectAsync(host, port);
            var done = await Task.WhenAny(task, Task.Delay(timeoutMs)).ConfigureAwait(false);
            sw.Stop();
            if (done != task) return (false, (int)sw.ElapsedMilliseconds, "超时");
            await task.ConfigureAwait(false);
            return (true, (int)sw.ElapsedMilliseconds, "");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, (int)sw.ElapsedMilliseconds,
                ex is SocketException se ? se.SocketErrorCode.ToString() : ex.GetType().Name);
        }
    }
}

/// <summary>一次门禁判定：两个业务端口 + 维护公告，合成"能不能开游戏"。</summary>
internal sealed record GateResult(bool ChanOk, bool GameOk, MaintenanceInfo Notice, int ChanMs, int GameMs, string ChanErr, string GameErr)
{
    public bool Reach => ChanOk && GameOk;
    public bool Maintenance => Notice.Enabled;
    public bool Blocked => Maintenance || !Reach;

    public string Reason => Maintenance ? "maintenance" : (!Reach ? "offline" : "ok");

    /// <summary>给人看的细节：登录 15100 不通 / 游戏 15101 不通 / 全部不通</summary>
    public string Detail
    {
        get
        {
            if (Reach) return "登录/游戏端口都通";
            if (!ChanOk && !GameOk) return "登录 " + ChanPort + " / 游戏 " + GamePort + " 全部不通";
            return ChanOk ? "游戏端口 " + GamePort + " 不通" : "登录端口 " + ChanPort + " 不通";
        }
    }

    public int ChanPort { get; init; }
    public int GamePort { get; init; }
}

internal static class NetGate
{
    public const int TimeoutMs = 3000;

    /// <summary>simOffline/simOnline 只服务于自测与截图（--sim-offline / --sim-online），不影响生产判定。</summary>
    public static async Task<GateResult> EvaluateAsync(string host, int chanPort, int gamePort,
        MaintenanceInfo? notice, bool simOffline, bool simOnline, int timeoutMs = TimeoutMs)
    {
        notice ??= new MaintenanceInfo { Enabled = false };
        if (simOffline)
            return new GateResult(false, false, notice, 0, 0, "SIM", "SIM") { ChanPort = chanPort, GamePort = gamePort };
        if (simOnline)
            return new GateResult(true, true, notice, 0, 0, "", "") { ChanPort = chanPort, GamePort = gamePort };

        var chan = NetProbe.TcpAsync(host, chanPort, timeoutMs);
        var game = NetProbe.TcpAsync(host, gamePort, timeoutMs);
        await Task.WhenAll(chan, game).ConfigureAwait(false);
        return new GateResult(chan.Result.Ok, game.Result.Ok, notice,
            chan.Result.Ms, game.Result.Ms, chan.Result.Err, game.Result.Err)
        { ChanPort = chanPort, GamePort = gamePort };
    }
}
