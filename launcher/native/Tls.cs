using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

/// <summary>证书校验失败的类型（决定状态行/日志里给哪种文案）。</summary>
internal enum TlsProblem
{
    None = 0,
    CaMissing,        // 随包 s5a9-ca.crt 不在
    ChainUntrusted,   // 链校验不过（不是这张 CA 签的）
    PinMismatch,      // 与 launcher.json → gm.certSha256 不符
    HostMismatch,     // SAN 里没有当前主机 / IP
    ApiMismatch,      // /api/tls 的 certSha256 与 TLS 层叶子不一致（疑似中间人）
    Protocol,         // 握手失败：协议不匹配 / 明文打到了 HTTPS 口 / 端口没开
}

/// <summary>
/// v1.10：GM 工作台（23103）的 HTTPS 信任实现。
/// 规则（不用 <c>ServerCertificateCustomValidationCallback =&gt; true</c>）：
/// ① 只信任随包的 s5a9-ca.crt（X509Chain + CustomRootTrust），不依赖系统根存储；
/// ② 主机名 / IP 必须与证书 SAN 匹配（由 SslStream 抛出的 NameMismatch 判定）；
/// ③ launcher.json → gm.certSha256 可选指纹固定，配了就必须逐字节相同；
/// ④ 调用方再拿 /api/tls 的 certSha256 与 TLS 层真实叶子证书交叉比对，防假 JSON；
/// ⑤ 逃生开关只有 S5A9_ALLOW_INSECURE_TLS=1，且主窗体必须显示红色横幅。
/// </summary>
internal static class GmTls
{
    public const string CaFileName = "s5a9-ca.crt";
    public const string InsecureEnv = "S5A9_ALLOW_INSECURE_TLS";

    /// <summary>随包 CA 的落地路径（登录器 exe 同目录，与 s5a9-launcher-ui.json 同层）。</summary>
    public static string CaPath => Path.Combine(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar), CaFileName);

    /// <summary>调试逃生开关：跳过全部校验（界面上会出现红色横幅，绝不静默）。</summary>
    public static bool AllowInsecure =>
        string.Equals(Environment.GetEnvironmentVariable(InsecureEnv), "1", StringComparison.Ordinal);

    /// <summary>launcher.json → gm.certSha256（64 位小写 hex，可空 = 只做链校验）。</summary>
    public static string ExpectedSha256 { get; set; } = "";

    public static TlsProblem LastProblem { get; private set; } = TlsProblem.None;
    public static string LastError { get; private set; } = "";
    public static string LastLeafSha256 { get; private set; } = "";
    public static string LastLeafSubject { get; private set; } = "";
    public static DateTime LastLeafNotAfter { get; private set; }
    public static string LastCaSubject { get; private set; } = "";

    /// <summary>读随包 CA（PEM）。文件不在 / 解析失败都返回 null，由调用方按「CA 缺失」报错。</summary>
    public static X509Certificate2? LoadCa()
    {
        try
        {
            if (!File.Exists(CaPath)) return null;
            var ca = X509Certificate2.CreateFromPem(File.ReadAllText(CaPath));
            LastCaSubject = ca.Subject;
            return ca;
        }
        catch (Exception ex)
        {
            LastCaSubject = "";
            LastError = ex.Message;
            return null;
        }
    }

    public static string Sha256Hex(X509Certificate2 c)
    {
        var h = SHA256.HashData(c.RawData);
        return Convert.ToHexString(h).ToLowerInvariant();
    }

    /// <summary>SHA-256 前 8 + 后 4，日志/状态行里用的短形式（<TLS_LEAF_SHA256>）。</summary>
    public static string ShortPin(string sha) =>
        string.IsNullOrWhiteSpace(sha) || sha.Length < 16 ? (sha ?? "") : sha.Substring(0, 8) + "…" + sha.Substring(sha.Length - 4);

    /// <summary>TLS 层校验回调：自定义链 + SAN + 可选指纹。返回 false 时 HttpRequest 会抛 AuthenticationException。</summary>
    private static bool Validate(X509Certificate? cert, SslPolicyErrors errors)
    {
        if (AllowInsecure)
        {
            LastProblem = TlsProblem.None;
            LastError = "";
            return true;
        }

        if (cert is null)
        {
            Fail(TlsProblem.ChainUntrusted, "服务端没有提供证书");
            return false;
        }

        var leaf = cert as X509Certificate2 ?? new X509Certificate2(cert);
        LastLeafSha256 = Sha256Hex(leaf);
        LastLeafSubject = leaf.Subject;
        LastLeafNotAfter = leaf.NotAfter;

        if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
        {
            Fail(TlsProblem.HostMismatch, "证书 SAN 不含当前主机");
            return false;
        }

        var ca = LoadCa();
        if (ca is null)
        {
            Fail(TlsProblem.CaMissing, File.Exists(CaPath) ? "CA 解析失败：" + LastError : "CA 文件不存在");
            return false;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;   // 自建 CA 无 CRL/OCSP，不查吊销
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        if (!chain.Build(leaf))
        {
            var st = string.Join(",", chain.ChainStatus.Select(s => s.Status.ToString()));
            Fail(TlsProblem.ChainUntrusted, "链校验不通过（" + (st.Length == 0 ? "未知" : st) + "）");
            return false;
        }

        if (ExpectedSha256.Length == 64 && !string.Equals(ExpectedSha256, LastLeafSha256, StringComparison.OrdinalIgnoreCase))
        {
            Fail(TlsProblem.PinMismatch, "实际 " + LastLeafSha256 + " ≠ 期望 " + ExpectedSha256);
            return false;
        }

        LastProblem = TlsProblem.None;
        LastError = "";
        return true;
    }

    private static void Fail(TlsProblem p, string detail)
    {
        LastProblem = p;
        LastError = detail ?? "";
    }

    /// <summary>建一个已开启上述校验的 SocketsHttpHandler（GmClient 与 TLS 探针共用）。</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(4),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        SslOptions = new SslClientAuthenticationOptions
        {
            // 只允许 TLS1.2+（服务端是 TLS1.3，禁掉 1.0/1.1 这侧的降级可能）
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            RemoteCertificateValidationCallback = (_, cert, _, errors) => Validate(cert, errors),
        },
    };

    /// <summary>四种失败 + 握手失败各给一套能一眼定位的文案。</summary>
    public static string Describe(TlsProblem p)
    {
        switch (p)
        {
            case TlsProblem.CaMissing:
                return "证书校验失败：随包 CA 缺失 —— " + CaPath + " 不存在或损坏（把 s5a9-ca.crt 放到登录器同目录）";
            case TlsProblem.ChainUntrusted:
                return "证书校验失败：服务端证书不是由随包 CA（" + (LastCaSubject.Length > 0 ? LastCaSubject : "S5A9 CA")
                       + "）签发的（" + LastError + "）—— 服务器换过证书就用 /api/tls 的 certSha256 更新配置并换 CA";
            case TlsProblem.PinMismatch:
                return "证书指纹不匹配：实际 " + ShortPin(LastLeafSha256) + " ≠ 期望 " + ShortPin(ExpectedSha256)
                       + "（launcher.json → gm.certSha256；服务器换证后要同步改）";
            case TlsProblem.HostMismatch:
                return "证书主机名不匹配：证书 SAN 里没有当前地址（证书 subject=" + LastLeafSubject
                       + "，需要 IP 或 localhost 写在 SAN 里）";
            case TlsProblem.ApiMismatch:
                return "/api/tls 与 TLS 层证书不一致（疑似中间人）：接口报 " + ShortPin(LastError) + " vs 实际 " + ShortPin(LastLeafSha256);
            case TlsProblem.Protocol:
                return "TLS 握手失败：该端口可能只允许 TLS1.2/1.3，或你把明文 http:// 打到了 HTTPS 口（23103 现在是 https，明文会被直接断连），也可能是端口没开";
            default:
                return "";
        }
    }

    /// <summary>GM 设置里显示的 TLS 状态行。</summary>
    public static string StatusText()
    {
        if (AllowInsecure) return "忽略校验（调试）：" + InsecureEnv + "=1";
        if (LastProblem != TlsProblem.None) return Describe(LastProblem);
        if (LastLeafSha256.Length == 0) return "尚未连接（https:// + 随包 CA 校验，配置了 gm.certSha256 时强制匹配）";
        var pin = ExpectedSha256.Length == 64 ? "已固定 " + ShortPin(ExpectedSha256) : "未固定（仅链校验）";
        return "https " + pin + "；当前证书 " + ShortPin(LastLeafSha256)
               + "（有效期至 " + LastLeafNotAfter.ToUniversalTime().ToString("yyyy-MM-dd") + "）";
    }
}
