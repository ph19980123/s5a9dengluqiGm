using System.Globalization;
using System.Net;
using System.Text.Json;

namespace DfoServer.Network.Management;

// 注册令牌的建号限速：只记录「成功新建」的时间戳，键为 TCP 对端 IP（不读 X-Forwarded-For，除非部署侧有可信反代）。
// 计数落盘为 {data-dir}/register-throttle.json（ip -> ISO8601 时间戳数组），先写临时文件再原子替换，重启后沿用旧计数。
// 采用滑动窗口：每次判定前剔除早于 window 的记录；最早那次注册滚出窗口时才腾出名额。
// 名额与窗口可以由 RegisterPolicy 动态提供（GM 工作台热改），构造参数只作为默认值。
internal sealed class GmRegisterThrottle(int limit, TimeSpan window, string filePath, Func<(int Limit, TimeSpan Window)>? dynamic = null)
{
    readonly object gate = new();
    Dictionary<string, List<DateTimeOffset>> counts = Load(filePath);

    // 当前生效的名额/窗口：有动态来源就用它，否则用构造参数。
    internal (int Limit, TimeSpan Window) Effective => dynamic is null ? (limit, window) : dynamic();
    public int Limit => Effective.Limit;
    public TimeSpan Window => Effective.Window;
    public string FilePath => filePath;
    public bool Enabled => Limit > 0 && Window > TimeSpan.Zero;

    // 达到上限时回 (已用次数, 最早一次注册过期的时间)，否则回 null。
    public (int Used, DateTimeOffset ResetAt)? Check(string key, DateTimeOffset now)
    {
        var (currentLimit, currentWindow) = Effective;
        if (currentLimit <= 0 || currentWindow <= TimeSpan.Zero) return null;
        lock (gate)
        {
            var list = Recent(key, now, currentWindow);
            return list.Count < currentLimit ? null : (list.Count, list[0] + currentWindow);
        }
    }

    public void Record(string key, DateTimeOffset now)
    {
        var (currentLimit, currentWindow) = Effective;
        if (currentLimit <= 0 || currentWindow <= TimeSpan.Zero) return;
        lock (gate)
        {
            var list = Recent(key, now, currentWindow);
            list.Add(now);
            list.Sort();
            counts[key] = list;
            Persist(now, currentWindow);
        }
    }

    // 窗口内的注册时间戳（升序），顺带清掉过期项。
    List<DateTimeOffset> Recent(string key, DateTimeOffset now, TimeSpan window)
    {
        if (!counts.TryGetValue(key, out var list)) return [];
        list.RemoveAll(stamp => now - stamp >= window);
        return list;
    }

    // 桶占用快照（GM「注册策略」页表格）：键 + 已用次数 + 下一次腾出名额的时间。
    public List<(string Key, int Used, DateTimeOffset ResetAt)> Snapshot(DateTimeOffset now)
    {
        var (_, currentWindow) = Effective;
        var result = new List<(string, int, DateTimeOffset)>();
        if (currentWindow <= TimeSpan.Zero) currentWindow = TimeSpan.FromHours(24);
        lock (gate)
        {
            foreach (var (key, list) in counts)
            {
                list.RemoveAll(stamp => now - stamp >= currentWindow);
                if (list.Count == 0) continue;
                list.Sort();
                result.Add((key, list.Count, list[0] + currentWindow));
            }
        }
        result.Sort((left, right) => right.Item2.CompareTo(left.Item2));
        return result;
    }

    public int ActiveBuckets(DateTimeOffset now)
    {
        var (_, currentWindow) = Effective;
        if (currentWindow <= TimeSpan.Zero) currentWindow = TimeSpan.FromHours(24);
        lock (gate)
        {
            int active = 0;
            foreach (var list in counts.Values)
            {
                list.RemoveAll(stamp => now - stamp >= currentWindow);
                if (list.Count > 0) active++;
            }
            return active;
        }
    }

    // 精确清一个桶（GM「解封」）。
    public int Reset(string key, DateTimeOffset now)
    {
        lock (gate)
        {
            int removed = counts.Remove(key) ? 1 : 0;
            if (removed > 0) Persist(now, TimeSpan.FromHours(24));
            return removed;
        }
    }

    // 按条件清桶（例如按 IP 前缀清掉该 IP 的所有设备桶），返回清理了几个。
    public int ResetWhere(Func<string, bool> predicate, DateTimeOffset now)
    {
        lock (gate)
        {
            var targets = counts.Keys.Where(predicate).ToList();
            foreach (string key in targets) counts.Remove(key);
            if (targets.Count > 0) Persist(now, TimeSpan.FromHours(24));
            return targets.Count;
        }
    }

    // 全部清空（GM「全部清空」）。
    public int ResetAll(DateTimeOffset now)
    {
        lock (gate)
        {
            int removed = counts.Count;
            counts.Clear();
            if (removed > 0) Persist(now, TimeSpan.FromHours(24));
            return removed;
        }
    }

    void Persist(DateTimeOffset now, TimeSpan window)
    {
        try
        {
            var snapshot = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var (key, list) in counts)
            {
                list.RemoveAll(stamp => now - stamp >= window);
                if (list.Count == 0) continue;
                list.Sort();
                snapshot[key] = list.Select(stamp => stamp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)).ToList();
            }
            counts = counts.Where(pair => pair.Value.Count > 0).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            Directory.CreateDirectory(Path.GetDirectoryName(filePath) ?? ".");
            string temp = filePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, filePath, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // 落盘失败不影响本次放行：内存计数仍然生效，下一轮会再次尝试写盘。
        }
    }

    static Dictionary<string, List<DateTimeOffset>> Load(string file)
    {
        var result = new Dictionary<string, List<DateTimeOffset>>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(file)) return result;
            var parsed = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(file));
            if (parsed is null) return result;
            foreach (var (key, stamps) in parsed)
            {
                var list = new List<DateTimeOffset>();
                foreach (string stamp in stamps)
                    if (DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var value))
                        list.Add(value);
                if (list.Count == 0) continue;
                list.Sort();
                result[key] = list;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // 文件损坏按空计数处理，避免把所有人都锁死。
        }
        return result;
    }

    // 计数键：TCP 对端 IPv4；IPv4-mapped IPv6 归一到 IPv4，避免同一来源出现两条记录。
    public static string ClientKey(IPAddress? address) => address is null
        ? "unknown"
        : (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();

    // 限速桶：出口 IP + 客户端自报设备标识（X-Device-Mac，见 GmWebServer.DeviceId）。
    // 同一出口 IP 下不同设备各有独立额度（运营口径）；设备标识由客户端自报、可伪造，
    // 这层是“防滥用配额”而不是安全边界——真正的安全边界是注册令牌的权限收敛。
    // 缺设备标识（老客户端/脚本）时退化为 "ip|"，与拆分前的纯 IP 桶等价。
    public static string Bucket(IPAddress? address, string? device) => ClientKey(address) + "|" + (device ?? "");
}
