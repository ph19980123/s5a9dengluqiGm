using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DfoServer.Network.Management;

// 注册策略（可在 GM 工作台热改，保存即生效，不用重启）。
//
// 硬事实：服务端只能亲见 TCP 对端 IP。MAC / CPU 序列号 / 主板序列号只能由客户端本机读取，
// 服务端拿不到，且客户端可以伪造。所以这里分两层：
//   · 强制维度 IP —— 服务端亲见，可信；
//   · 软指纹 deviceId —— 客户端自报（登录器算 sha256(MACHINE-GUID|MAC|ProcessorId|系统盘卷序列号) 前 32 hex，
//     安卓取 ANDROID_ID），服务端只当"同一 IP 下的细分桶"，标注为可伪造的辅助维度。
internal sealed record RegisterPolicy(
    bool Enabled,
    int WindowHours,
    int MaxAccounts,
    string Bucket,
    bool RequireDevice,
    string ApplyTo,
    string[] Whitelist,
    string[] Blacklist,
    DateTimeOffset UpdatedAt,
    string UpdatedBy)
{
    internal static readonly string[] BucketModes = ["ip", "device", "ip+device"];
    internal static readonly string[] ApplyModes = ["both", "token", "compat"];

    // 启动参数回落的策略：与改造前完全同语义（--register-limit / --register-window-hours，桶=ip+device）。
    internal static RegisterPolicy FromFlags(int limit, int windowHours) => new(
        limit > 0, Math.Clamp(windowHours, 1, 8760), Math.Clamp(limit, 0, 1000), "ip+device", false, "both",
        [], [], DateTimeOffset.MinValue, "flags");

    internal bool AppliesTo(string port) => ApplyTo is "both" || ApplyTo == port;

    internal RegisterPolicy Normalized() => this with
    {
        WindowHours = Math.Clamp(WindowHours, 1, 8760),
        MaxAccounts = Math.Clamp(MaxAccounts, 0, 1000),
        Bucket = BucketModes.Contains(Bucket) ? Bucket : "ip+device",
        ApplyTo = ApplyModes.Contains(ApplyTo) ? ApplyTo : "both",
        Whitelist = Whitelist ?? [],
        Blacklist = Blacklist ?? []
    };
}

// 注册判定结果：Allow 放行；其余是拒绝码，端点据此回 403/429。
internal enum RegisterVerdict { Allow, Disabled, IpBlocked, DeviceRequired, Limited }

internal sealed record RegisterDecision(RegisterVerdict Verdict, string Code, string Message,
    int Used = 0, int Max = 0, DateTimeOffset ResetAt = default, bool Exempt = false);

// 策略文件读写 + 热生效 + 名单匹配 + 统计。
// 读盘策略：缓存 mtime+长度，命中就直接返回内存副本（每次请求只 stat 一次，不做全量解析）。
internal sealed class RegisterPolicyStore
{
    readonly object gate = new();
    readonly string filePath;
    readonly string auditPath;
    readonly int flagLimit;
    readonly int flagWindowHours;
    RegisterPolicy cachedFlags;
    RegisterPolicy? filePolicy;
    long cachedStamp = long.MinValue;
    long cachedLength = -1;
    bool fileBroken;
    DateTime date = DateTime.Today;
    int allowedToday;
    int deniedToday;

    internal RegisterPolicyStore(string dataDirectory, int flagLimit, int flagWindowHours)
    {
        this.flagLimit = flagLimit;
        this.flagWindowHours = flagWindowHours;
        filePath = Path.Combine(dataDirectory, "register-policy.json");
        auditPath = Path.Combine(dataDirectory, "register-policy-audit.jsonl");
        cachedFlags = RegisterPolicy.FromFlags(flagLimit, flagWindowHours);
    }

    internal string FilePath => filePath;
    internal string AuditPath => auditPath;
    internal int FlagLimit => flagLimit;
    internal int FlagWindowHours => flagWindowHours;
    // 策略文件坏了（JSON 解析失败/读不到）时回落到启动参数的标记，GM 页面据此提示"文件无效，当前用启动参数"。
    internal bool PolicyFileBroken
    {
        get { lock (gate) { Refresh(); return fileBroken; } }
    }

    // 当前生效策略：文件优先，缺失/坏掉回落启动参数（只 warning，不抛）。
    internal RegisterPolicy Current()
    {
        lock (gate)
        {
            Refresh();
            return filePolicy ?? cachedFlags;
        }
    }

    internal string Source
    {
        get { lock (gate) { Refresh(); return filePolicy is null ? "flags" : "file"; } }
    }

    internal (int Allowed, int Denied, int Active) Stats(int activeBuckets)
    {
        lock (gate)
        {
            RollDay();
            return (allowedToday, deniedToday, activeBuckets);
        }
    }

    internal void CountAllowed() { lock (gate) { RollDay(); allowedToday++; } }
    internal void CountDenied() { lock (gate) { RollDay(); deniedToday++; } }

    void RollDay()
    {
        DateTime today = DateTime.Today;
        if (today == date) return;
        date = today;
        allowedToday = 0;
        deniedToday = 0;
    }

    // mtime + 长度双重比对：文件被替换（rename）或改写都会变化；未变化就不解析。
    void Refresh()
    {
        long stamp;
        long length;
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists) { filePolicy = null; fileBroken = false; cachedStamp = long.MinValue; cachedLength = -1; return; }
            stamp = info.LastWriteTimeUtc.Ticks;
            length = info.Length;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return;
        }
        if (stamp == cachedStamp && length == cachedLength) return;
        cachedStamp = stamp;
        cachedLength = length;
        try
        {
            string text = File.ReadAllText(filePath);
            if (TryParse(text, out var parsed, out string error))
            {
                filePolicy = parsed.Normalized();
                fileBroken = false;
            }
            else
            {
                Warn("注册策略文件解析失败，回落到启动参数：" + error);
                filePolicy = null;
                fileBroken = true;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Warn("注册策略文件读取失败，回落到启动参数：" + error.Message);
            filePolicy = null;
            fileBroken = true;
        }
    }

    bool warned;
    void Warn(string message)
    {
        if (warned) return;
        warned = true;
        Console.Error.WriteLine("[WARN] [register_policy] " + message);
    }

    // 校验 + 写盘（.new → rename，0600）+ 审计。非法输入直接拒绝且不落盘。
    internal bool TrySave(JsonElement body, string operatorText, string sourceIp, out RegisterPolicy saved, out string error)
    {
        saved = Current();
        if (!TryParseBody(body, out var candidate, out error)) return false;
        lock (gate)
        {
            RegisterPolicy before = Current();
            RegisterPolicy next = candidate.Normalized() with
            {
                UpdatedAt = DateTimeOffset.Now,
                UpdatedBy = string.IsNullOrWhiteSpace(operatorText) ? "admin" : operatorText
            };
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(filePath) ?? ".");
                string temp = filePath + ".new";
                string json = JsonSerializer.Serialize(next, JsonOptions);
                File.WriteAllText(temp, json + Environment.NewLine, new UTF8Encoding(false));
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.Move(temp, filePath, true);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                error = "写注册策略文件失败：" + failure.Message;
                return false;
            }
            cachedStamp = new FileInfo(filePath).LastWriteTimeUtc.Ticks;
            cachedLength = new FileInfo(filePath).Length;
            filePolicy = next;
            saved = next;
            Audit(before, next, operatorText, sourceIp);
            return true;
        }
    }

    internal bool TryResetFile(out string error)
    {
        error = "";
        try
        {
            lock (gate)
            {
                RegisterPolicy before = Current();
                RegisterPolicy next = before with { UpdatedAt = DateTimeOffset.Now, UpdatedBy = before.UpdatedBy };
                File.Delete(filePath);
                cachedStamp = long.MinValue;
                cachedLength = -1;
                filePolicy = null;
                Audit(before, next, "reset-file", "");
            }
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            error = failure.Message;
            return false;
        }
    }

    void Audit(RegisterPolicy before, RegisterPolicy after, string operatorText, string sourceIp)
    {
        try
        {
            var line = new
            {
                ts = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
                by = string.IsNullOrWhiteSpace(operatorText) ? "admin" : operatorText,
                ip = sourceIp,
                from = new { enabled = before.Enabled, windowHours = before.WindowHours, maxAccounts = before.MaxAccounts, bucket = before.Bucket, requireDevice = before.RequireDevice, applyTo = before.ApplyTo, whitelist = before.Whitelist, blacklist = before.Blacklist },
                to = new { enabled = after.Enabled, windowHours = after.WindowHours, maxAccounts = after.MaxAccounts, bucket = after.Bucket, requireDevice = after.RequireDevice, applyTo = after.ApplyTo, whitelist = after.Whitelist, blacklist = after.Blacklist }
            };
            Directory.CreateDirectory(Path.GetDirectoryName(auditPath) ?? ".");
            File.AppendAllText(auditPath, JsonSerializer.Serialize(line) + Environment.NewLine, new UTF8Encoding(false));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 审计失败不影响策略生效。
        }
    }

    // 落盘用 camelCase（与 /api/register-policy 的 JSON 同形状），读取侧再做大小写不敏感兜底，
    // 这样早期版本写出的 PascalCase 文件也能原样读回——否则重启后会出现「enabled=false/maxAccounts=0」的假策略。
    static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    // 大小写不敏感取属性：策略文件可能来自不同版本/手改，键名大小写不该决定限额是否生效。
    static bool Find(JsonElement root, string name, out JsonElement value)
    {
        value = default;
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (root.TryGetProperty(name, out value)) return true;
        foreach (var property in root.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        return false;
    }

    // 解析文件：缺字段按默认值补齐，解析不出来算失败（由调用方回落 flags）。
    internal static bool TryParse(string text, out RegisterPolicy policy, out string error)
    {
        policy = RegisterPolicy.FromFlags(0, 24);
        error = "";
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object) { error = "根节点必须是对象"; return false; }
            if (!TryRead(document.RootElement, policy, out policy, out error)) return false;
            if (policy.WindowHours is < 1 or > 8760) { error = "windowHours 必须为 1–8760"; return false; }
            if (policy.MaxAccounts is < 0 or > 1000) { error = "maxAccounts 必须为 0–1000"; return false; }
            if (!RegisterPolicy.BucketModes.Contains(policy.Bucket)) { error = "bucket 只能是 ip / device / ip+device"; return false; }
            if (!RegisterPolicy.ApplyModes.Contains(policy.ApplyTo)) { error = "applyTo 只能是 both / token / compat"; return false; }
            foreach (string entry in policy.Whitelist.Concat(policy.Blacklist))
                if (!IsValidEntry(entry)) { error = "名单条目非法：" + entry; return false; }
            return true;
        }
        catch (JsonException)
        {
            error = "不是合法 JSON";
            return false;
        }
    }

    // GM 提交体：confirm 必需，字段可缺省（缺省即不修改？这里取"整体覆盖"，缺字段用当前值）。
    internal bool TryParseBody(JsonElement root, out RegisterPolicy candidate, out string error)
    {
        candidate = Current();
        error = "";
        if (root.ValueKind != JsonValueKind.Object) { error = "请求体必须是 JSON 对象"; return false; }
        if (!Find(root, "confirm", out var confirm) || confirm.ValueKind != JsonValueKind.True)
        {
            error = "需要二次确认（confirm=true）";
            return false;
        }
        if (!TryRead(root, candidate, out candidate, out error)) return false;
        if (candidate.WindowHours is < 1 or > 8760) { error = "窗口小时必须在 1–8760 之间"; return false; }
        if (candidate.MaxAccounts is < 0 or > 1000) { error = "窗口内最多账号数必须在 0–1000 之间（0=不限）"; return false; }
        if (!RegisterPolicy.BucketModes.Contains(candidate.Bucket)) { error = "桶模式只能是 ip / device / ip+device"; return false; }
        if (!RegisterPolicy.ApplyModes.Contains(candidate.ApplyTo)) { error = "生效范围只能是 both / token / compat"; return false; }
        foreach (string entry in candidate.Whitelist)
            if (!IsValidEntry(entry)) { error = "白名单条目非法（需为 IP 或 CIDR）：" + entry; return false; }
        foreach (string entry in candidate.Blacklist)
            if (!IsValidEntry(entry)) { error = "黑名单条目非法（需为 IP 或 CIDR）：" + entry; return false; }
        return true;
    }

    static bool TryRead(JsonElement root, RegisterPolicy fallback, out RegisterPolicy policy, out string error)
    {
        policy = fallback;
        error = "";
        bool enabled = Read(root, "enabled", fallback.Enabled, out _);
        int windowHours = Read(root, "windowHours", fallback.WindowHours, out _);
        int maxAccounts = Read(root, "maxAccounts", fallback.MaxAccounts, out _);
        string bucket = Read(root, "bucket", fallback.Bucket, out _);
        bool requireDevice = Read(root, "requireDevice", fallback.RequireDevice, out _);
        string applyTo = Read(root, "applyTo", fallback.ApplyTo, out _);
        string[] whitelist = ReadList(root, "whitelist", fallback.Whitelist, out _);
        string[] blacklist = ReadList(root, "blacklist", fallback.Blacklist, out _);
        DateTimeOffset updatedAt = fallback.UpdatedAt;
        if (Find(root, "updatedAt", out var stamp) && stamp.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(stamp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            updatedAt = parsed;
        string updatedBy = Read(root, "updatedBy", fallback.UpdatedBy, out _);
        policy = new RegisterPolicy(enabled, windowHours, maxAccounts, bucket, requireDevice, applyTo,
            whitelist, blacklist, updatedAt, updatedBy);
        return true;
    }

    static bool Read(JsonElement root, string name, bool fallback, out string error)
    {
        error = "";
        if (!Find(root, name, out var element)) return fallback;
        if (element.ValueKind is JsonValueKind.True or JsonValueKind.False) return element.GetBoolean();
        error = name + " 必须是布尔值";
        return fallback;
    }

    static int Read(JsonElement root, string name, int fallback, out string error)
    {
        error = "";
        if (!Find(root, name, out var element)) return fallback;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int value)) return value;
        error = name + " 必须是整数";
        return fallback;
    }

    static string Read(JsonElement root, string name, string fallback, out string error)
    {
        error = "";
        if (!Find(root, name, out var element)) return fallback;
        if (element.ValueKind == JsonValueKind.String) return (element.GetString() ?? "").Trim();
        error = name + " 必须是字符串";
        return fallback;
    }

    static string[] ReadList(JsonElement root, string name, string[] fallback, out string error)
    {
        error = "";
        if (!Find(root, name, out var element)) return fallback;
        if (element.ValueKind == JsonValueKind.Null) return [];
        if (element.ValueKind != JsonValueKind.Array) { error = name + " 必须是字符串数组"; return fallback; }
        var result = new List<string>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) { error = name + " 必须是字符串数组"; return fallback; }
            string text = (item.GetString() ?? "").Trim();
            if (text.Length > 0) result.Add(text);
        }
        return [.. result.Distinct(StringComparer.Ordinal)];
    }

    // 名单条目：IP 或 CIDR。只接受可解析的地址，前缀长度按地址族校验。
    internal static bool IsValidEntry(string entry)
    {
        if (string.IsNullOrWhiteSpace(entry)) return false;
        string text = entry.Trim();
        int slash = text.IndexOf('/');
        if (slash < 0) return IPAddress.TryParse(text, out _);
        string addressPart = text[..slash];
        string prefixPart = text[(slash + 1)..];
        if (!IPAddress.TryParse(addressPart, out var address)) return false;
        if (!int.TryParse(prefixPart, NumberStyles.None, CultureInfo.InvariantCulture, out int prefix)) return false;
        int max = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
        return prefix >= 0 && prefix <= max;
    }

    // 命中判定：黑名单优先于白名单（调用方先查黑名单）。CIDR 用位比较，不展开网段。
    internal static bool Matches(string entry, IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        string text = entry.Trim();
        int slash = text.IndexOf('/');
        if (slash < 0) return IPAddress.TryParse(text, out var exact) && Same(exact, address);
        if (!IPAddress.TryParse(text[..slash], out var network)) return false;
        if (network.IsIPv4MappedToIPv6) network = network.MapToIPv4();
        if (!int.TryParse(text[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int prefix)) return false;
        byte[] net = network.GetAddressBytes();
        byte[] target = address.GetAddressBytes();
        if (net.Length != target.Length) return false;
        if (prefix < 0 || prefix > net.Length * 8) return false;
        int fullBytes = prefix / 8;
        int remainder = prefix % 8;
        for (int index = 0; index < fullBytes; index++)
            if (net[index] != target[index]) return false;
        if (remainder == 0) return true;
        int mask = 0xFF << (8 - remainder) & 0xFF;
        return (net[fullBytes] & mask) == (target[fullBytes] & mask);
    }

    static bool Same(IPAddress left, IPAddress right)
    {
        if (left.IsIPv4MappedToIPv6) left = left.MapToIPv4();
        if (right.IsIPv4MappedToIPv6) right = right.MapToIPv4();
        return left.Equals(right);
    }

    internal static bool MatchesAny(string[] entries, IPAddress? address)
    {
        foreach (string entry in entries)
            if (Matches(entry, address)) return true;
        return false;
    }

    // 桶键：与改造前 Bucket() 在 ip+device 模式下逐字节一致（"ip|device"），保证老计数文件照常复用。
    internal static string BucketKey(RegisterPolicy policy, IPAddress? address, string device)
    {
        string ip = GmRegisterThrottle.ClientKey(address);
        string dev = device ?? "";
        return policy.Bucket switch
        {
            "ip" => ip,
            "device" => "dev:" + (dev.Length == 0 ? "unknown" : dev),
            _ => ip + "|" + dev
        };
    }

    // 端口维度判定（disabled / 黑名单 / 白名单 / 设备必填）。限额判定在调用方用 throttle 做，因为要读计数。
    internal RegisterDecision Evaluate(string port, RegisterPolicy policy, IPAddress? address, string device)
    {
        if (!policy.AppliesTo(port))
            return new RegisterDecision(RegisterVerdict.Allow, "", "");
        if (!policy.Enabled)
            return new RegisterDecision(RegisterVerdict.Disabled, "register_disabled", "本服已关闭注册");
        if (MatchesAny(policy.Blacklist, address))
            return new RegisterDecision(RegisterVerdict.IpBlocked, "ip_blocked", "该来源 IP 已被列入黑名单");
        if (MatchesAny(policy.Whitelist, address))
            return new RegisterDecision(RegisterVerdict.Allow, "", "", Exempt: true);
        if (policy.RequireDevice && policy.Bucket != "ip" && string.IsNullOrEmpty(device))
            return new RegisterDecision(RegisterVerdict.DeviceRequired, "device_required", "本服要求客户端上报设备标识后才能注册");
        return new RegisterDecision(RegisterVerdict.Allow, "", "");
    }
}
