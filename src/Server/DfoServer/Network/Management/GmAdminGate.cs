using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DfoServer.Network.Management;

// GM 工作台的管理员认证（网页端唯一入口）：
//   · 口令本身绝不落盘、也不经过网络：只保存 PBKDF2-SHA256 verifier（{data-dir}/gm-admin.json，0600）。
//   · 浏览器端拿到 nonce+salt 后在本地派生 key 并计算 HMAC(key, nonce)，提交 proof；
//     服务端用保存的 verifier 复算比对（常量时间）。nonce 一次性、60s 过期，抓包也无法重放。
//   · 会话 Cookie（gm_session）默认空闲 12 小时、绝对 7 天过期；「不勾记住我」用空闲 2 小时/绝对 24 小时。
//     会话表落盘到 {data-dir}/gm-sessions.json（0600、只存 SHA256(token)、原子写），重启后同一 Cookie 继续可用。
//   · 防爆破：ip 与 ip|device 双维度计数，10 分钟内 5 次失败锁 15 分钟；成功清零，失败统一文案。
// 说明：这是 HTTP 下的折中方案；链路需要更强保障时用 --gm-tls-cert/--gm-tls-key 开 HTTPS。
internal sealed class GmAdminGate
{
    public const string DefaultUser = "admin";
    public const int DefaultIterations = 210_000;
    const string Scope = "s5a9.gm.admin";
    const int NonceLifeSeconds = 60;
    public const int DefaultSessionIdleMinutes = 720;
    public const int DefaultSessionTtlHours = 168;
    public const int ShortSessionIdleMinutes = 120;
    public const int ShortSessionTtlHours = 24;
    internal const string SessionsFileName = "gm-sessions.json";
    static readonly TimeSpan SaveThrottle = TimeSpan.FromSeconds(5);
    const int FailureWindowMinutes = 10;
    const int FailureLimit = 5;
    const int LockMinutes = 15;

    sealed class Challenge
    {
        public DateTimeOffset Issued { get; init; }
        public bool Used { get; set; }
    }

    sealed class Session
    {
        public required string User { get; init; }
        public DateTimeOffset Created { get; init; }
        public DateTimeOffset LastSeen { get; set; }
        public int IdleMinutes { get; init; }
        public int TtlHours { get; init; }
    }

    sealed class SessionFile
    {
        [JsonPropertyName("user")] public string User { get; set; } = DefaultUser;
        [JsonPropertyName("issuedAt")] public string IssuedAt { get; set; } = "";
        [JsonPropertyName("lastSeen")] public string LastSeen { get; set; } = "";
    }

    readonly ConcurrentDictionary<string, Challenge> challenges = new(StringComparer.Ordinal);
    // 键是 SHA256(token) 的十六进制小写，绝不留明文 token（内存与磁盘一致）。
    readonly ConcurrentDictionary<string, Session> sessions = new(StringComparer.Ordinal);
    readonly object failureGate = new();
    readonly object saveGate = new();
    readonly Dictionary<string, List<DateTimeOffset>> failures = new(StringComparer.Ordinal);
    readonly Dictionary<string, DateTimeOffset> locks = new(StringComparer.Ordinal);
    readonly byte[] salt;
    readonly byte[] verifier;
    readonly int iterations;
    readonly int idleMinutes;
    readonly int ttlHours;
    readonly string sessionsPath;
    bool saveQueued;
    DateTimeOffset lastSavedAt = DateTimeOffset.MinValue;

    GmAdminGate(string filePath, string user, byte[] salt, byte[] verifier, int iterations,
        int idleMinutes, int ttlHours, string sessionsPath)
    {
        FilePath = filePath;
        User = user;
        this.salt = salt;
        this.verifier = verifier;
        this.iterations = iterations;
        this.idleMinutes = idleMinutes > 0 ? idleMinutes : DefaultSessionIdleMinutes;
        this.ttlHours = ttlHours > 0 ? ttlHours : DefaultSessionTtlHours;
        this.sessionsPath = sessionsPath;
    }

    public string FilePath { get; }
    public string User { get; }
    public string SessionsFilePath => sessionsPath;

    // 管理员口令是否已就绪：没有 json 且没有首次口令来源时返回 null（网页端会提示未配置，本机仍可管理）。
    public static GmAdminGate? Create(ServerOptions options, Action<string> report)
    {
        string path = options.EffectiveGmAdminPath;
        try
        {
            if (options.GmAdminSetPassword is { Length: >= 12 } reset)
            {
                Write(path, options.GmAdminSetPassword is null ? DefaultUser : ReadUser(path), reset);
                report("[INFO] [gm_admin_password_reset] 管理员口令已更新：" + path);
            }
            else if (!File.Exists(path) && options.GmAdminPassword is { Length: >= 12 } initial)
            {
                Write(path, DefaultUser, initial);
                report("[INFO] [gm_admin_password_created] 管理员账号已创建（admin）：" + path);
            }
            if (!File.Exists(path))
            {
                report("[WARN] [gm_admin_missing] 未配置管理员口令：设置环境变量 S5A9_GM_ADMIN_PASSWORD 或用 "
                    + "--gm-admin-set-password 生成 " + path + "，否则网页端无法登录。");
                return null;
            }
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            string user = root.TryGetProperty("user", out var userElement) ? userElement.GetString() ?? DefaultUser : DefaultUser;
            byte[] salt = Convert.FromBase64String(root.GetProperty("salt").GetString() ?? "");
            byte[] verifier = Convert.FromBase64String(root.GetProperty("verifier").GetString() ?? "");
            int iterations = root.TryGetProperty("iterations", out var iterationElement)
                ? iterationElement.GetInt32() : DefaultIterations;
            if (salt.Length < 16 || verifier.Length < 32 || iterations < 100_000)
                throw new InvalidDataException("gm-admin.json 字段不合法");
            return new GmAdminGate(path, user, salt, verifier, iterations,
                options.GmSessionIdleMinutes, options.GmSessionTtlHours,
                Path.Combine(options.DataDirectory, SessionsFileName))
                .WithSessions(report);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or FormatException or InvalidOperationException or InvalidDataException or KeyNotFoundException)
        {
            report("[ERROR] [gm_admin_load_failed] 管理员口令文件不可用：" + error.GetType().Name + ": " + error.Message);
            return null;
        }
    }

    // 启动时载入未过期会话：文件缺失/损坏一律当作空表（只 warning 一次），绝不让服务起不来。
    GmAdminGate WithSessions(Action<string> report)
    {
        reporter = report;
        try
        {
            if (!File.Exists(sessionsPath)) return this;
            using var document = JsonDocument.Parse(File.ReadAllText(sessionsPath));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("顶层不是对象");
            DateTimeOffset now = DateTimeOffset.Now;
            int loaded = 0;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.Object) continue;
                string? user = property.Value.TryGetProperty("user", out var userElement) ? userElement.GetString() : null;
                if (string.IsNullOrEmpty(user)) continue;
                if (!TryParseStamp(property.Value, "issuedAt", out var created)) continue;
                if (!TryParseStamp(property.Value, "lastSeen", out var lastSeen)) continue;
                if (now - lastSeen > TimeSpan.FromMinutes(idleMinutes)) continue;
                if (now - created > TimeSpan.FromHours(ttlHours)) continue;
                sessions[property.Name] = new Session
                {
                    User = user,
                    Created = created,
                    LastSeen = lastSeen,
                    IdleMinutes = idleMinutes,
                    TtlHours = ttlHours
                };
                loaded++;
            }
            if (loaded > 0) report("[INFO] [gm_session_restored] 已恢复 " + loaded + " 个未过期会话：" + sessionsPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or FormatException or InvalidDataException)
        {
            sessions.Clear();
            report("[WARN] [gm_session_load_failed] 会话文件不可用，按空会话表启动：" + error.GetType().Name + ": " + error.Message);
        }
        return this;
    }

    static bool TryParseStamp(JsonElement element, string name, out DateTimeOffset value)
    {
        value = default;
        if (!element.TryGetProperty(name, out var stamp) || stamp.ValueKind != JsonValueKind.String) return false;
        return DateTimeOffset.TryParse(stamp.GetString(), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out value);
    }

    // 只在内存里留 SHA256(token)：磁盘泄露也拿不到可用的 Cookie。
    internal static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    Action<string>? reporter;

    // immediate：登录签发/登出立刻落盘；滑动刷新走节流（最多每 5 秒写一次）。
    void Persist(bool immediate)
    {
        if (immediate)
        {
            SaveNow();
            return;
        }
        lock (saveGate)
        {
            if (saveQueued) return;
            saveQueued = true;
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(SaveThrottle).ConfigureAwait(false);
            lock (saveGate) saveQueued = false;
            SaveNow();
        });
    }

    void SaveNow()
    {
        try
        {
            var payload = new Dictionary<string, SessionFile>(StringComparer.Ordinal);
            foreach (var (key, session) in sessions)
            {
                payload[key] = new SessionFile
                {
                    User = session.User,
                    IssuedAt = session.Created.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
                    LastSeen = session.LastSeen.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture)
                };
            }
            string? directory = Path.GetDirectoryName(sessionsPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string temp = sessionsPath + ".new";
            File.WriteAllText(temp, JsonSerializer.Serialize(payload, AdminJson), new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, sessionsPath, overwrite: true);
            lock (saveGate) lastSavedAt = DateTimeOffset.Now;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 落盘失败只影响「重启后免登录」，当前会话照常可用；打个 warning 便于排查权限问题。
            reporter?.Invoke("[WARN] [gm_session_save_failed] 会话文件写入失败：" + error.GetType().Name + ": " + error.Message);
        }
    }

    static string ReadUser(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.TryGetProperty("user", out var element) ? element.GetString() ?? DefaultUser : DefaultUser;
        }
        catch (Exception error) when (error is IOException or JsonException) { return DefaultUser; }
    }

    // 只写 verifier：salt(16B) + PBKDF2-SHA256(password, salt, 210000) 的 32B 结果；文件 0600。
    static void Write(string path, string user, string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] verifier = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, DefaultIterations, HashAlgorithmName.SHA256, 32);
        var payload = new AdminFile
        {
            User = user,
            Salt = Convert.ToBase64String(salt),
            Verifier = Convert.ToBase64String(verifier),
            Iterations = DefaultIterations,
            CreatedAt = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture)
        };
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(payload, AdminJson), new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temp, path, overwrite: true);
    }

    sealed class AdminFile
    {
        [JsonPropertyName("user")] public string User { get; set; } = DefaultUser;
        [JsonPropertyName("salt")] public string Salt { get; set; } = "";
        [JsonPropertyName("verifier")] public string Verifier { get; set; } = "";
        [JsonPropertyName("iterations")] public int Iterations { get; set; } = DefaultIterations;
        [JsonPropertyName("createdAt")] public string CreatedAt { get; set; } = "";
    }

    static readonly JsonSerializerOptions AdminJson = new() { WriteIndented = true };

    // 挑战：32B 随机 nonce（base64），一次性、60 秒过期；salt/iterations 供浏览器派生 key。
    public (string Nonce, string Salt, int Iterations) Issue(DateTimeOffset now)
    {
        foreach (var (key, value) in challenges)
        {
            if (now - value.Issued > TimeSpan.FromSeconds(NonceLifeSeconds * 2)) challenges.TryRemove(key, out _);
        }
        string nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        challenges[nonce] = new Challenge { Issued = now };
        return (nonce, Convert.ToBase64String(salt), iterations);
    }

    public sealed record AuthResult(bool Ok, bool Locked, bool Stale, string Error, string? Token, TimeSpan RetryAfter, int MaxAgeSeconds = 0);

    // 校验挑战响应：锁定期一律 429（不泄露口令对错）；nonce 只能用一次、60s 过期（失效回 409）；口令错统一 401。
    // remember=true → 空闲 12 小时 / 绝对 7 天；false → 空闲 2 小时 / 绝对 24 小时（登录页「记住我」）。
    public AuthResult Authenticate(string user, string nonce, string proof, string ip, string device, DateTimeOffset now,
        bool remember = true)
    {
        string ipKey = ip;
        string deviceKey = ip + "|" + device;
        if (LockRemaining(ipKey, deviceKey, now) is { } remaining)
            return new AuthResult(false, true, false,
                "尝试过多，请 " + ((int)Math.Ceiling(remaining.TotalSeconds)).ToString(CultureInfo.InvariantCulture) + " 秒后再试",
                null, remaining);
        Challenge? challenge = null;
        if (nonce.Length > 0) challenges.TryRemove(nonce, out challenge);
        bool validNonce = challenge is not null && now - challenge.Issued <= TimeSpan.FromSeconds(NonceLifeSeconds) && !challenge.Used;
        bool validUser = FixedTimeEquals(Encoding.UTF8.GetBytes(user ?? ""), Encoding.UTF8.GetBytes(User));
        bool validProof = validNonce && VerifyProof(nonce, proof);
        if (!validNonce)
        {
            // 挑战缺失/过期/复用：单独 409，便于前端自动刷新挑战；同样计数，避免被用来白试口令。
            Record(ipKey, deviceKey, now);
            return new AuthResult(false, false, true, "挑战已失效，请刷新页面后重试", null, TimeSpan.Zero);
        }
        if (!validUser || !validProof)
        {
            Record(ipKey, deviceKey, now);
            return new AuthResult(false, false, false, "用户名或密码错误", null, TimeSpan.Zero);
        }
        ClearFailures(ipKey, deviceKey);
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        int sessionIdle = remember ? idleMinutes : Math.Min(idleMinutes, ShortSessionIdleMinutes);
        int sessionTtl = remember ? ttlHours : Math.Min(ttlHours, ShortSessionTtlHours);
        sessions[HashToken(token)] = new Session
        {
            User = User,
            Created = now,
            LastSeen = now,
            IdleMinutes = sessionIdle,
            TtlHours = sessionTtl
        };
        Persist(true);
        return new AuthResult(true, false, false, "", token, TimeSpan.Zero, sessionTtl * 3600);
    }

    bool VerifyProof(string nonce, string proof)
    {
        byte[] expected;
        try
        {
            expected = HMACSHA256.HashData(verifier, Encoding.UTF8.GetBytes(nonce));
        }
        catch (Exception error) when (error is CryptographicException or ArgumentException) { return false; }
        byte[] presented;
        try { presented = Convert.FromBase64String(proof); }
        catch (FormatException) { return false; }
        return presented.Length == expected.Length && CryptographicOperations.FixedTimeEquals(presented, expected);
    }

    static bool FixedTimeEquals(byte[] left, byte[] right) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(left), SHA256.HashData(right));

    // 会话校验：按会话自身的空闲/绝对窗口判断（默认 12h/7d，不勾记住我为 2h/24h）；每次命中刷新 LastSeen 并节流落盘。
    public bool TrySession(string? token, DateTimeOffset now, out string user)
    {
        user = "";
        if (string.IsNullOrEmpty(token)) return false;
        string key = HashToken(token);
        if (!sessions.TryGetValue(key, out var session)) return false;
        lock (session)
        {
            if (now - session.LastSeen > TimeSpan.FromMinutes(session.IdleMinutes) ||
                now - session.Created > TimeSpan.FromHours(session.TtlHours))
            {
                sessions.TryRemove(key, out _);
                Persist(true);
                return false;
            }
            session.LastSeen = now;
            user = session.User;
        }
        Persist(false);
        return true;
    }

    public void Drop(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        if (sessions.TryRemove(HashToken(token), out _)) Persist(true);
    }

    public int ActiveSessions => sessions.Count;

    // 诊断用（只写日志）：Cookie 有没有带、带了多长、是不是过期了——用来区分「浏览器没带 Cookie」和「会话过期」。
    internal readonly record struct GmSessionDiagnostics(bool HasCookie, int CookieLength, bool Known, bool IdleExpired, bool TtlExpired)
    {
        public static readonly GmSessionDiagnostics None = new(false, 0, false, false, false);
    }

    internal GmSessionDiagnostics Diagnose(string? token, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(token)) return GmSessionDiagnostics.None;
        var basic = new GmSessionDiagnostics(true, token.Length, false, false, false);
        if (!sessions.TryGetValue(HashToken(token), out var session)) return basic;
        return basic with
        {
            Known = true,
            IdleExpired = now - session.LastSeen > TimeSpan.FromMinutes(session.IdleMinutes),
            TtlExpired = now - session.Created > TimeSpan.FromHours(session.TtlHours)
        };
    }

    // 会话详情（/api/session 用）：不刷新 LastSeen，只读。
    internal sealed record SessionView(string User, DateTimeOffset IssuedAt, DateTimeOffset LastSeen,
        DateTimeOffset ExpiresAt, int IdleLeftSeconds, int IdleMinutes, int TtlHours);

    internal SessionView? Describe(string? token, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(token)) return null;
        if (!sessions.TryGetValue(HashToken(token), out var session)) return null;
        lock (session)
        {
            if (now - session.LastSeen > TimeSpan.FromMinutes(session.IdleMinutes) ||
                now - session.Created > TimeSpan.FromHours(session.TtlHours))
                return null;
            DateTimeOffset idleDeadline = session.LastSeen.AddMinutes(session.IdleMinutes);
            DateTimeOffset ttlDeadline = session.Created.AddHours(session.TtlHours);
            DateTimeOffset expires = idleDeadline < ttlDeadline ? idleDeadline : ttlDeadline;
            int left = (int)Math.Max(0, Math.Round((expires - now).TotalSeconds));
            return new SessionView(session.User, session.Created, session.LastSeen, expires, left,
                session.IdleMinutes, session.TtlHours);
        }
    }

    TimeSpan? LockRemaining(string ipKey, string deviceKey, DateTimeOffset now)
    {
        lock (failureGate)
        {
            foreach (string key in new[] { deviceKey, ipKey })
            {
                if (locks.TryGetValue(key, out var until) && until > now)
                    return until - now;
            }
        }
        return null;
    }

    void Record(string ipKey, string deviceKey, DateTimeOffset now)
    {
        lock (failureGate)
        {
            foreach (string key in new[] { ipKey, deviceKey })
            {
                if (!failures.TryGetValue(key, out var list)) failures[key] = list = new List<DateTimeOffset>();
                list.RemoveAll(stamp => now - stamp > TimeSpan.FromMinutes(FailureWindowMinutes));
                list.Add(now);
                if (list.Count >= FailureLimit)
                {
                    locks[key] = now + TimeSpan.FromMinutes(LockMinutes);
                    list.Clear();
                }
            }
        }
    }

    void ClearFailures(string ipKey, string deviceKey)
    {
        lock (failureGate)
        {
            failures.Remove(ipKey);
            failures.Remove(deviceKey);
            locks.Remove(ipKey);
            locks.Remove(deviceKey);
        }
    }

    // 日志只记录掩码 IP 与结果，绝不记录口令、derived key 或 proof。
    public static string Mask(string ip)
    {
        if (string.IsNullOrEmpty(ip)) return "unknown";
        int index = ip.LastIndexOf('.');
        return index > 0 ? ip[..index] + ".*" : ip.Length > 4 ? ip[..4] + "…" : "…";
    }
}
