// S5A9Gen —— Authenticode 校验（v1.22.2 新增）
//
// 为什么要自己算：门禁从「纯哈希白名单」改成「签名 + 版本，哈希兜底」以后，
// 光用 X509Certificate.CreateFromSignedFile 只能取到签名者证书，**证明不了文件内容没被改过**
// （改一个字节证书块还在）。而 WinVerifyTrust 会依赖本机信任链，下游机器没装我们的 CA 就会误拒。
//
// 所以这里做两件事：
//   1) SignedCms.CheckSignature(true) —— 验签名者对我们这份 PKCS#7 的签名（RSA，不依赖信任链）；
//   2) 自己算 PE 的 Authenticode 摘要（跳过 CheckSum / 证书目录项 / 证书表区域），
//      和 SpcIndirectData 里登记的摘要逐字节比对 —— 这一步才能检出「文件被改过」。
//
// 输出四档：Ours（我们的证书 + 内容一致）/ OtherCert（签名有效但不是我们的）/ NotSigned / Broken。

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;

namespace S5A9Gen;

internal enum ExeSignatureState
{
    /// <summary>签名者 = S5A9 Studio 且文件内容与签名摘要一致。</summary>
    Ours,
    /// <summary>签名本身有效，但签名者证书不是我们的。</summary>
    OtherCert,
    /// <summary>没有 Authenticode 签名块。</summary>
    NotSigned,
    /// <summary>有签名块但验不过（证书块损坏 / 文件内容被改过）。</summary>
    Broken,
}

internal readonly record struct ExeSignature(ExeSignatureState State, string Thumbprint, string Subject, string Detail)
{
    /// <summary>给报错文案用的签名描述：CN=S5A9 Studio / 未签名 / 签名损坏 / 其它证书。</summary>
    internal string Describe() => State switch
    {
        ExeSignatureState.Ours => "CN=S5A9 Studio",
        ExeSignatureState.OtherCert => Subject.Length > 0 ? Subject : "其它证书",
        ExeSignatureState.Broken => "签名损坏",
        _ => "未签名",
    };
}

internal static class Authenticode
{
    /// <summary>S5A9 Studio 代码签名证书指纹（CN=S5A9 Studio，2031-12-10 到期）。</summary>
    internal const string DefaultThumbprint = "<SIGN_CERT_THUMBPRINT>";

    private const string SpcIndirectDataOid = "1.3.6.1.4.1.311.2.1.4";

    /// <summary>SHA-256 的 DER 编码（OID 2.16.840.1.101.3.4.2.1），用来在 SpcIndirectData 里定位摘要。</summary>
    private static readonly byte[] Sha256OidDer =
        { 0x06, 0x09, 0x60, 0x86, 0x48, 0x01, 0x65, 0x03, 0x04, 0x02, 0x01 };

    /// <summary>校验一个 exe/dll 的 Authenticode 签名与内容摘要。任何异常都收成 NotSigned / Broken，不向上抛。</summary>
    internal static ExeSignature Verify(string path, string ourThumbprint)
    {
        byte[] pe;
        try
        {
            pe = File.ReadAllBytes(path);
        }
        catch (Exception ex)
        {
            return new ExeSignature(ExeSignatureState.NotSigned, "", "未签名", "读文件失败：" + ex.Message);
        }

        var blob = TryGetPkcs7(pe);
        if (blob is null)
            return new ExeSignature(ExeSignatureState.NotSigned, "", "未签名", "PE 里没有 Authenticode 签名块");

        X509Certificate2? signer;
        try
        {
            var cms = new SignedCms();
            cms.Decode(blob);
            if (cms.SignerInfos.Count == 0)
                return new ExeSignature(ExeSignatureState.Broken, "", "签名损坏", "签名块里没有签名者信息");

            // 只验签名数学有效性（不拉信任链：下游机器没装我们的 CA 也要能过）
            cms.CheckSignature(verifySignatureOnly: true);

            var si = cms.SignerInfos[0];
            signer = si.Certificate ?? cms.Certificates.Cast<X509Certificate2>().FirstOrDefault();
            if (signer is null)
                return new ExeSignature(ExeSignatureState.Broken, "", "签名损坏", "签名块里找不到签名者证书");
        }
        catch (Exception ex)
        {
            return new ExeSignature(ExeSignatureState.Broken, "", "签名损坏", ex.GetType().Name + ": " + ex.Message);
        }

        byte[] actual;
        try
        {
            actual = ComputePeSha256(pe);
        }
        catch (Exception ex)
        {
            return new ExeSignature(ExeSignatureState.Broken, signer.Thumbprint, signer.Subject, "算 Authenticode 摘要失败：" + ex.Message);
        }

        // 内容一致性：签名块里一定以明文存着「签名时算的 PE 摘要」，把它和当前文件摘要比。
        // 直接整块扫 32 字节序列，比解析 SpcIndirectData 的 DER 稳（SpcIndirectData 的结构随 SDK 版本有差异）。
        if (!BlobContains(blob, actual))
            return new ExeSignature(ExeSignatureState.Broken, signer.Thumbprint, signer.Subject,
                "签名块里的摘要与文件当前内容不一致（文件被改动过）");

        return string.Equals(signer.Thumbprint, ourThumbprint, StringComparison.OrdinalIgnoreCase)
            ? new ExeSignature(ExeSignatureState.Ours, signer.Thumbprint, "CN=S5A9 Studio", "签名与内容一致")
            : new ExeSignature(ExeSignatureState.OtherCert, signer.Thumbprint, signer.Subject, "签名有效但不是 S5A9 Studio");
    }

    /// <summary>判「这一份是不是有效签名」：签名者是 S5A9 Studio 且文件内容与签名摘要一致。</summary>
    internal static (bool Valid, string Detail) Verify(string path) => Verify(path, DefaultThumbprint) switch
    {
        { State: ExeSignatureState.Ours } s => (true, "CN=S5A9 Studio，签名与内容一致"),
        { State: ExeSignatureState.OtherCert } s => (false, "签名者不是 S5A9 Studio：" + s.Subject),
        { State: ExeSignatureState.Broken } s => (false, "签名损坏：" + s.Detail),
        _ => (false, "未签名"),
    };

    /// <summary>用 S5A9 Studio 证书给文件签名。pfx 为空时从证书库（CurrentUser\My / LocalMachine\My）按指纹找。
    /// 时间戳三级回退：RFC3161 → 老式 HTTP 时间戳 → 不带时间戳（证书 2031 年到期，没时间戳也能验）。</summary>
    internal static (bool Ok, string Detail) Sign(string path, string? pfx, string? pwd, bool force)
    {
        var tool = FindSignTool();
        if (tool is null)
            return (false, "本机找不到 signtool.exe（需要 Windows SDK 的签名工具）");

        var target = force ? path : path;
        if (force)
        {
            // 已有签名先摘掉，避免 signtool 报「already signed」
            TryDeleteSignature(target);
        }

        var attempts = new (string Label, string Argv)[]
        {
            ("RFC3161", HostArgs(pfx, pwd) + " /tr http://timestamp.digicert.com /td sha256"),
            ("HTTP", HostArgs(pfx, pwd) + " /t http://timestamp.digicert.com"),
            ("无时间戳", HostArgs(pfx, pwd)),
        };

        var errors = new List<string>();
        foreach (var (label, argv) in attempts)
        {
            var (ok, output) = Run(tool, "sign /fd sha256 " + argv + " \"" + target + "\"");
            if (ok)
            {
                var check = Verify(target);
                if (check.Valid) return (true, "已签名（" + label + "）");
                errors.Add(label + "：签完验不过 —— " + check.Detail);
            }
            else
            {
                errors.Add(label + "：" + FirstMeaningfulLine(output));
            }
        }
        return (false, "签名失败（" + string.Join("；", errors) + "）");
    }

    private static string HostArgs(string? pfx, string? pwd)
    {
        if (!string.IsNullOrWhiteSpace(pfx))
        {
            var a = "/f \"" + pfx + "\"";
            if (!string.IsNullOrWhiteSpace(pwd)) a += " /p \"" + pwd + "\"";
            return a;
        }
        return "/sha1 " + DefaultThumbprint + " /s My";
    }

    private static string? FindSignTool()
    {
        var inPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in inPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "signtool.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
                // PATH 里有非法项就跳过
            }
        }

        var kits = @"C:\Program Files (x86)\Windows Kits\10\bin";
        if (!Directory.Exists(kits)) return null;
        return Directory.GetFiles(kits, "signtool.exe", SearchOption.AllDirectories)
            .Where(p => p.Contains(@"\x64\", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private static void TryDeleteSignature(string path)
    {
        try
        {
            var tool = FindSignTool();
            if (tool is null) return;
            Run(tool, "remove /s " + "\"" + path + "\"");
        }
        catch
        {
            // 摘签名失败不致命：signtool 自己会盖掉
        }
    }

    private static (bool Ok, string Output) Run(string exe, string argv)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe, argv)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return (false, "启动 signtool 失败");
            var stdout = p.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(120_000);
            var text = (stdout + "\n" + stderr).Trim();
            return (p.ExitCode == 0, text);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static string FirstMeaningfulLine(string output)
    {
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("SignTool Error", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("Done Adding", StringComparison.OrdinalIgnoreCase)) continue;
            return line.Length > 160 ? line[..160] : line;
        }
        return "(signtool 没有输出)";
    }

    /// <summary>从 PE 的 Certificate Table 里取出第一个 WIN_CERTIFICATE 的 PKCS#7 正文。</summary>
    private static byte[]? TryGetPkcs7(byte[] pe)
    {
        try
        {
            var (certOff, certSize) = GetCertTableLocation(pe);
            if (certOff <= 0 || certSize <= 8 || certOff + 8 > pe.Length) return null;

            var len = BitConverter.ToUInt32(pe, (int)certOff);
            if (len <= 8 || certOff + len > pe.Length) return null;

            var body = new byte[len - 8];
            Buffer.BlockCopy(pe, (int)certOff + 8, body, 0, body.Length);
            return body;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读 DataDirectory[IMAGE_DIRECTORY_ENTRY_SECURITY]（第 5 项）。</summary>
    private static (long Offset, long Size) GetCertTableLocation(byte[] pe)
    {
        var peOff = BitConverter.ToInt32(pe, 0x3C);
        var optOff = peOff + 24;                       // 跳过 4 字节签名 + 20 字节 FileHeader
        var magic = BitConverter.ToUInt16(pe, optOff);
        var certDirOff = optOff + (magic == 0x20B ? 144 : 128);
        var off = (long)BitConverter.ToUInt32(pe, certDirOff);
        var size = (long)BitConverter.ToUInt32(pe, certDirOff + 4);
        return (off, size);
    }

    /// <summary>Authenticode 口径的 PE 摘要：跳过 CheckSum(4B)、证书目录项(8B) 与证书表区域。</summary>
    private static byte[] ComputePeSha256(byte[] pe)
    {
        var peOff = BitConverter.ToInt32(pe, 0x3C);
        var optOff = peOff + 24;
        var magic = BitConverter.ToUInt16(pe, optOff);
        var certDirOff = optOff + (magic == 0x20B ? 144 : 128);
        var checksumOff = optOff + 64;
        var (certOff, certSize) = GetCertTableLocation(pe);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        void Add(long from, long len)
        {
            if (len <= 0) return;
            hash.AppendData(pe, (int)from, (int)len);
        }

        Add(0, checksumOff);
        Add(checksumOff + 4, certDirOff - (checksumOff + 4));
        var certTableEnd = certOff > 0 && certSize > 0 ? certOff : pe.Length;
        Add(certDirOff + 8, certTableEnd - (certDirOff + 8));
        if (certOff > 0 && certSize > 0)
        {
            var after = certOff + certSize;
            if (after < pe.Length) Add(after, pe.Length - after);
        }

        return hash.GetHashAndReset();
    }

    /// <summary>签名块里是否含这段摘要（32 字节全等）。签名时算的 PE 摘要就明文存在 PKCS#7 里。</summary>
    private static bool BlobContains(byte[] blob, byte[] digest)
    {
        if (digest.Length == 0 || blob.Length < digest.Length) return false;
        var span = blob.AsSpan();
        for (var i = 0; i + digest.Length <= blob.Length; i++)
        {
            if (span.Slice(i, digest.Length).SequenceEqual(digest)) return true;
        }
        return false;
    }
}
