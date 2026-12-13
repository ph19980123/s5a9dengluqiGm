// S5A9Launcher.Web —— HTTPS / 自签 CA 与证书指纹
//
// 服务端 GM 工作台已切 HTTPS（TLS1.3，明文 http:// 直接断连），证书是自签的
// （issuer = CN=S5A9 Dev CA, O=S5A9, C=CN；SAN 含 IP <YOUR_HOST> / IP 127.0.0.1 / DNS localhost）。
// 所以这里做两件事：
//   1) 链校验走「随包 CA」（s5a9-ca.crt），**不信任系统根**，也不用 `=> true` 全放行；
//   2) 再叠一层「叶子证书 DER 的 SHA-256 指纹」白名单——指纹不对就拒；
//      WebView2 那条路径只能按指纹放行（它给的是最终证书，不给链），本类同时供两边用。
//
// 换证书时要改的地方（README 也写了）：
//   · 换 CA            → 替换随包 s5a9-ca.crt（文件名不变即可，代码按名字加载）
//   · 换叶子证书       → 改下面的 DefaultLeafSha256，或 brand.json 里加 "gmCertSha256"，或用环境变量
//                        S5A9_GM_CERT_SHA256 覆盖（优先级：环境变量 > brand.json > 内置常量）
//   · 换证书但忘了改指纹 → 界面上会红字报「指纹不匹配」并打印实际指纹，照着填即可

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;

namespace S5A9Launcher.Web;

internal static class S5A9Trust
{
    /// <summary>服务器叶子证书 DER 的 SHA-256（2026-12 这版自签证书）。</summary>
    public const string DefaultLeafSha256 =
        "<TLS_LEAF_SHA256>";

    /// <summary>随包 CA 文件名（与 exe 同目录，发布时 Content 拷贝）。</summary>
    public const string CaFileName = "s5a9-ca.crt";

    private static string _expected = DefaultLeafSha256;
    private static string _source = "内置常量 DefaultLeafSha256";

    public static string ExpectedLeafSha256 => _expected;
    public static string ExpectedSource => _source;

    public static string CaPath => Path.Combine(AppPaths.BaseDir, CaFileName);
    public static bool CaExists => File.Exists(CaPath);

    /// <summary>按 环境变量 > brand.json > 内置常量 的顺序决定期望指纹。</summary>
    public static void Configure(string? fromBrand)
    {
        var env = Environment.GetEnvironmentVariable("S5A9_GM_CERT_SHA256");
        if (!string.IsNullOrWhiteSpace(env))
        {
            _expected = Normalize(env);
            _source = "环境变量 S5A9_GM_CERT_SHA256";
            return;
        }
        if (!string.IsNullOrWhiteSpace(fromBrand))
        {
            var n = Normalize(fromBrand!);
            if (n.Length == 64)
            {
                _expected = n;
                _source = "brand.json:gmCertSha256";
                return;
            }
        }
        _expected = DefaultLeafSha256;
        _source = "内置常量 DefaultLeafSha256";
    }

    public static string Normalize(string value) =>
        new(value.Where(Uri.IsHexDigit).ToArray());

    public static string Sha256Hex(X509Certificate? cert)
    {
        if (cert is null) return "";
        return Convert.ToHexString(SHA256.HashData(cert.GetRawCertData())).ToLowerInvariant();
    }

    public static string Sha256Hex(X509Certificate2? cert) => Sha256Hex((X509Certificate?)cert);

    /// <summary>WebView2 的 CoreWebView2Certificate 只给 DER/PEM，没有转 X509Certificate 的方法；
    /// 指纹就是叶子证书 DER 的 SHA-256，直接对 DER 算，与 SslStream 那条路的算法完全一致。</summary>
    public static string Sha256Hex(byte[]? der) =>
        der is null || der.Length == 0 ? "" : Convert.ToHexString(SHA256.HashData(der)).ToLowerInvariant();

    /// <summary>把 64 位指纹折成 <TLS_LEAF_SHA256>，界面/日志里看得清又不刷屏。</summary>
    public static string Short(string hex) =>
        hex.Length <= 20 ? hex : hex[..8] + "…" + hex[^4..];

    public static bool MatchesExpected(X509Certificate? cert, out string actual)
    {
        actual = Sha256Hex(cert);
        return actual.Length > 0 && string.Equals(actual, _expected, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ CA 与链校验

    private static X509Certificate2? _ca;
    private static string _caError = "";

    /// <summary>加载随包 CA（失败时把原因留在 CaError，界面直接红字显示）。</summary>
    public static X509Certificate2? LoadCa()
    {
        if (_ca is not null) return _ca;
        if (!CaExists)
        {
            _caError = "随包 CA 缺失：" + CaPath;
            return null;
        }
        try
        {
            var pem = File.ReadAllText(CaPath, Encoding.ASCII);
            var der = PemToDer(pem);
            var ca = X509CertificateLoader.LoadCertificate(der);
            _ca = ca;
            _caError = "";
            Log.Write("已加载随包 CA：" + CaPath + " subject=" + ca.Subject + " notAfter=" + ca.NotAfter.ToString("u"));
            return _ca;
        }
        catch (Exception ex)
        {
            _caError = "随包 CA 解析失败：" + ex.Message;
            Log.Error("加载随包 CA", ex);
            return null;
        }
    }

    public static string CaError
    {
        get
        {
            _ = LoadCa();
            return _caError;
        }
    }

    private static byte[] PemToDer(string pem)
    {
        const string begin = "-----BEGIN CERTIFICATE-----";
        const string end = "-----END CERTIFICATE-----";
        var s = pem.IndexOf(begin, StringComparison.Ordinal);
        var e = pem.IndexOf(end, StringComparison.Ordinal);
        if (s < 0 || e < 0) throw new FormatException("不是 PEM 证书（找不到 BEGIN/END CERTIFICATE）");
        var body = pem.Substring(s + begin.Length, e - s - begin.Length);
        return Convert.FromBase64String(new string(body.Where(c => !char.IsWhiteSpace(c)).ToArray()));
    }

    /// <summary>
    /// 用随包 CA 做链校验（CustomRootTrust：不信任系统根），并检查 SAN 是否匹配 host。
    /// 只给本机 HTTP 客户端（SslStream）用；WebView2 那条路径只能按指纹。
    /// </summary>
    public static bool VerifyWithCa(X509Certificate2 leaf, string host, out string reason)
    {
        reason = "";
        var ca = LoadCa();
        if (ca is null)
        {
            reason = CaError;
            return false;
        }

        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(ca);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // serverAuth
            // 服务器证书没有 CRL/OCSP，关闭在线吊销检查避免长时间等待
            chain.ChainPolicy.DisableCertificateDownloads = true;

            if (!chain.Build(leaf))
            {
                var statuses = chain.ChainStatus
                    .Where(s => s.Status != X509ChainStatusFlags.NoError)
                    .Select(s => s.Status + (string.IsNullOrEmpty(s.StatusInformation) ? "" : "（" + s.StatusInformation.Trim() + "）"));
                reason = "证书链不受随包 CA 信任：" + string.Join("；", statuses);
                return false;
            }

            if (!SanMatches(leaf, host))
            {
                reason = "证书 SAN 不包含 " + host + "（" + string.Join(", ", SanList(leaf)) + "）";
                return false;
            }

            reason = "随包 CA 校验通过";
            return true;
        }
        catch (Exception ex)
        {
            reason = "证书校验异常：" + ex.Message;
            return false;
        }
    }

    private static IEnumerable<string> SanList(X509Certificate2 cert)
    {
        var list = new List<string>();
        foreach (var ext in cert.Extensions)
        {
            if (ext is X509SubjectAlternativeNameExtension san)
            {
                list.AddRange(san.EnumerateDnsNames().Select(d => "DNS:" + d));
                foreach (var ip in SanIps(san)) list.Add("IP:" + ip);
            }
        }
        return list;
    }

    /// <summary>IP SAN 要按 4/16 字节原始值比（X509SubjectAlternativeNameExtension 不直接给 IP）。</summary>
    private static IEnumerable<string> SanIps(X509SubjectAlternativeNameExtension san)
    {
        var raw = san.RawData;
        var result = new List<string>();
        // SEQUENCE { OID 2.5.29.17 的内容：OCTET STRING 里是 GeneralNames }
        for (var i = 0; i + 1 < raw.Length; i++)
        {
            // GeneralName ::= [7] IMPLICIT OCTET STRING  → tag 0x87
            if (raw[i] != 0x87) continue;
            var len = raw[i + 1];
            if (len == 0 || i + 2 + len > raw.Length) continue;
            if (len == 4)
                result.Add(new System.Net.IPAddress(raw.AsSpan(i + 2, 4)).ToString());
            else if (len == 16)
                result.Add(new System.Net.IPAddress(raw.AsSpan(i + 2, 16)).ToString());
        }
        return result;
    }

    private static bool SanMatches(X509Certificate2 cert, string host)
    {
        var sans = SanList(cert).ToList();
        if (sans.Count == 0) return false;
        if (System.Net.IPAddress.TryParse(host, out var ip))
        {
            var text = ip.ToString();
            return sans.Any(s => s.Equals("IP:" + text, StringComparison.OrdinalIgnoreCase));
        }
        return sans.Any(s => s.Equals("DNS:" + host, StringComparison.OrdinalIgnoreCase))
               || sans.Any(s => s.StartsWith("DNS:*.", StringComparison.OrdinalIgnoreCase)
                                && host.EndsWith(s[4..], StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ 本机 HTTPS 探测

    /// <summary>
    /// 用与界面同一个信任策略探一次 HTTPS（GM 23103）：SslStream 握手 + 随包 CA 链校验 + SAN 匹配，
    /// 再核对叶子指纹。返回的 Detail 直接进界面文案（成功时带 TLS 版本与指纹）。
    /// </summary>
    public static async Task<(bool Ok, long Ms, string Detail, string Sha256)> ProbeTlsAsync(
        string host, int port, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        X509Certificate2? leaf = null;
        var chainReason = "";
        var nameOk = true;

        try
        {
            using var tcp = new TcpClient();
            var connect = tcp.ConnectAsync(host, port);
            var finished = await Task.WhenAny(connect, Task.Delay(timeoutMs <= 0 ? 6000 : timeoutMs));
            if (finished != connect) return (false, sw.ElapsedMilliseconds, "超时", "");
            await connect;

            using var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, errors) =>
            {
                // 这里只做“记录 + 名称标志”，真正的链校验在下面用随包 CA 重做一遍
                if (cert is not null) leaf = new X509Certificate2(cert);
                nameOk = (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0;
                return true; // 先握完，再自己判
            });

            using var cts = new System.Threading.CancellationTokenSource(timeoutMs <= 0 ? 8000 : timeoutMs);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            }, cts.Token);

            if (leaf is null) return (false, sw.ElapsedMilliseconds, "服务端未提供证书", "");

            var actual = Sha256Hex(leaf);
            var chainOk = VerifyWithCa(leaf, host, out chainReason);
            var fingerprintOk = string.Equals(actual, _expected, StringComparison.OrdinalIgnoreCase);

            if (!chainOk)
                return (false, sw.ElapsedMilliseconds,
                    chainReason + "；实际指纹 " + Short(actual), actual);

            if (!nameOk && !SanMatches(leaf, host))
                return (false, sw.ElapsedMilliseconds,
                    "证书 SAN 与本机地址不匹配；实际指纹 " + Short(actual), actual);

            if (!fingerprintOk)
                return (false, sw.ElapsedMilliseconds,
                    "证书指纹不匹配（期望 " + Short(_expected) + "，实际 " + Short(actual) + "）", actual);

            var tls = ssl.SslProtocol.ToString().Replace("Tls13", "TLS 1.3").Replace("Tls12", "TLS 1.2");
            return (true, sw.ElapsedMilliseconds,
                tls + " · 指纹 " + Short(actual) + " 校验通过", actual);
        }
        catch (Exception ex)
        {
            return (false, sw.ElapsedMilliseconds, Shorten(ex.Message, 90), "");
        }
        finally
        {
            leaf?.Dispose();
        }
    }

    private static string Shorten(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";

    /// <summary>给本机 HTTP 客户端（原生面板 / 需要打 /api 的场景）用的 HttpClient：只信随包 CA。</summary>
    public static HttpClient CreateHttpClient(string host, TimeSpan timeout)
    {
        var handler = new HttpClientHandler
        {
            // 不用 => true：走随包 CA 链校验 + SAN 匹配
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
            {
                if (cert is null) return false;
                var ok = VerifyWithCa(cert, host, out var reason);
                if (!ok) Log.Write("HTTPS 证书被拒：" + host + " — " + reason);
                return ok;
            },
        };
        return new HttpClient(handler) { Timeout = timeout };
    }
}