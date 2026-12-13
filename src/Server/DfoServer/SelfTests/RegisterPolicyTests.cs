using System.Net;
using System.Text;
using System.Text.Json;
using DfoServer.Network.Management;
using DfoServer.Testing;

namespace DfoServer;

// 注册策略自测：桶键口径、名单匹配、端口判定、文件热生效与审计。
// 重点保证「与改造前同语义」：默认桶 ip+device（键 ip|device）、默认窗口 24h、默认 3 个账号。
internal static class RegisterPolicyTests
{
    internal static void RunCore()
    {
        int checks = TestCheck.Count;

        RegisterPolicy flags = RegisterPolicy.FromFlags(3, 24);
        TestCheck.That(flags is { Enabled: true, MaxAccounts: 3, WindowHours: 24, Bucket: "ip+device", ApplyTo: "both" },
            "启动参数回落的策略与改造前一致：enabled/3/24h/ip+device/both");
        TestCheck.That(RegisterPolicy.FromFlags(0, 24).Enabled == false, "limit<=0 时回落到关闭");
        TestCheck.That(RegisterPolicy.FromFlags(3, 0).WindowHours == 1 && RegisterPolicy.FromFlags(5000, 24).MaxAccounts == 1000,
            "窗口与上限按 1–8760 / 0–1000 夹紧");

        RegisterPolicy weird = (flags with { Bucket = "cpu-serial", ApplyTo = "web", WindowHours = 0, MaxAccounts = -5 }).Normalized();
        TestCheck.That(weird is { Bucket: "ip+device", ApplyTo: "both", WindowHours: 1, MaxAccounts: 0 },
            "非法枚举归一：bucket→ip+device、applyTo→both、数值夹紧");

        var ip = IPAddress.Parse("203.0.113.9");
        TestCheck.That(RegisterPolicyStore.BucketKey(flags, ip, "abcdef0123456789") == "203.0.113.9|abcdef0123456789",
            "ip+device 桶键与改造前逐字节一致（ip|device）");
        TestCheck.That(RegisterPolicyStore.BucketKey(flags with { Bucket = "ip" }, ip, "abcdef0123456789") == "203.0.113.9",
            "ip 桶只按 IP 计数");
        TestCheck.That(RegisterPolicyStore.BucketKey(flags with { Bucket = "device" }, ip, "abcdef0123456789") == "dev:abcdef0123456789"
            && RegisterPolicyStore.BucketKey(flags with { Bucket = "device" }, ip, "") == "dev:unknown",
            "device 桶按软指纹计数，缺省回落到 dev:unknown");

        TestCheck.That(RegisterPolicyStore.IsValidEntry("203.0.113.9") && RegisterPolicyStore.IsValidEntry("10.0.0.0/8")
            && RegisterPolicyStore.IsValidEntry("2001:db8::/32"), "名单接受 IP 与 CIDR");
        TestCheck.That(!RegisterPolicyStore.IsValidEntry("10.0.0.0/33") && !RegisterPolicyStore.IsValidEntry("abc")
            && !RegisterPolicyStore.IsValidEntry(""), "名单拒绝非法条目");
        TestCheck.That(RegisterPolicyStore.Matches("10.0.0.0/8", IPAddress.Parse("10.1.2.3"))
            && !RegisterPolicyStore.Matches("10.0.0.0/8", IPAddress.Parse("11.1.2.3"))
            && RegisterPolicyStore.Matches("203.0.113.9", ip), "CIDR 位比较与精确匹配都正确");

        RegisterDecision disabled = new RegisterPolicyStore(Path.GetTempPath(), 3, 24)
            .Evaluate("token", flags with { Enabled = false }, ip, "");
        TestCheck.That(disabled is { Verdict: RegisterVerdict.Disabled, Code: "register_disabled" }, "关闭注册时两个入口都判 Disabled");
        RegisterDecision blocked = new RegisterPolicyStore(Path.GetTempPath(), 3, 24)
            .Evaluate("compat", flags with { Blacklist = ["203.0.113.0/24"] }, ip, "");
        TestCheck.That(blocked is { Verdict: RegisterVerdict.IpBlocked, Code: "ip_blocked" }, "黑名单命中判 IpBlocked（compat 口同样生效）");
        RegisterDecision exempt = new RegisterPolicyStore(Path.GetTempPath(), 3, 24)
            .Evaluate("token", flags with { Whitelist = ["203.0.113.0/24"] }, ip, "");
        TestCheck.That(exempt is { Verdict: RegisterVerdict.Allow, Exempt: true }, "白名单命中直接放行且免除计数");
        RegisterDecision needDevice = new RegisterPolicyStore(Path.GetTempPath(), 3, 24)
            .Evaluate("token", flags with { RequireDevice = true }, ip, "");
        TestCheck.That(needDevice is { Verdict: RegisterVerdict.DeviceRequired, Code: "device_required" },
            "要求设备标识时缺 device 判 DeviceRequired");
        TestCheck.That(new RegisterPolicyStore(Path.GetTempPath(), 3, 24)
                .Evaluate("compat", flags with { ApplyTo = "token" }, ip, "dev") is { Verdict: RegisterVerdict.Allow },
            "applyTo=token 时 compat 口不做策略判定（入口维度可分开管）");

        string folder = Path.Combine(Path.GetTempPath(), "ServerS5A9-register-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new RegisterPolicyStore(folder, 3, 24);
            TestCheck.That(store.Source == "flags" && store.Current().MaxAccounts == 3, "没有策略文件时用启动参数（source=flags）");
            using var bad = JsonDocument.Parse("{\"confirm\":true,\"windowHours\":0}");
            TestCheck.That(!store.TrySave(bad.RootElement, "self-test", "127.0.0.1", out _, out string badError)
                && badError.Contains("窗口小时", StringComparison.Ordinal), "非法窗口拒绝保存且给出中文原因");
            using var good = JsonDocument.Parse(
                "{\"confirm\":true,\"enabled\":true,\"windowHours\":12,\"maxAccounts\":5,\"bucket\":\"ip+\u0064evice\"," +
                "\"requireDevice\":false,\"applyTo\":\"both\",\"whitelist\":[\"127.0.0.1\"],\"blacklist\":[\"198.51.100.0/24\"]}");
            TestCheck.That(store.TrySave(good.RootElement, "self-test", "127.0.0.1", out RegisterPolicy saved, out _)
                && saved.MaxAccounts == 5 && saved.WindowHours == 12, "合法策略保存成功并立即返回新值");
            TestCheck.That(store.Source == "file" && store.Current().MaxAccounts == 5, "保存后热生效（source=file，不用重启）");
            // 回归：进程重启后要能读回同一份策略（曾经因为落盘名与读取名大小写不一致，读成 enabled=false、maxAccounts=0）。
            var reloaded = new RegisterPolicyStore(folder, 3, 24);
            TestCheck.That(reloaded.Source == "file"
                && reloaded.Current() is { Enabled: true, MaxAccounts: 5, WindowHours: 12, Bucket: "ip+device" },
                "重启后从策略文件读回同一份策略（键名大小写不敏感）");
            TestCheck.That(File.Exists(store.AuditPath) && File.ReadAllText(store.AuditPath).Contains("\"maxAccounts\":5", StringComparison.Ordinal),
                "保存写一条策略审计（register-policy-audit.jsonl）");
            using (var reparse = JsonDocument.Parse(File.ReadAllText(store.FilePath)))
            {
                string bucket = reparse.RootElement.TryGetProperty("bucket", out var lower) && lower.ValueKind == JsonValueKind.String
                    ? lower.GetString() ?? ""
                    : reparse.RootElement.TryGetProperty("Bucket", out var upper) && upper.ValueKind == JsonValueKind.String
                        ? upper.GetString() ?? ""
                        : "";
                TestCheck.That(bucket == "ip+device", "策略文件里的 bucket 原样落盘（默认 ip+device）");
            }
            File.WriteAllText(store.FilePath,
                "{\"Enabled\":true,\"WindowHours\":6,\"MaxAccounts\":7,\"Bucket\":\"ip\",\"ApplyTo\":\"compat\"}", new UTF8Encoding(false));
            var legacy = new RegisterPolicyStore(folder, 3, 24);
            TestCheck.That(legacy.Current() is { Enabled: true, MaxAccounts: 7, WindowHours: 6, Bucket: "ip", ApplyTo: "compat" },
                "手写的 PascalCase 策略文件同样生效（不因键名大小写回落到启动参数）");
            TestCheck.That(store.TryResetFile(out _) && store.Source == "flags", "删除策略文件后回落启动参数");
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }

        Console.WriteLine($"PASS {TestCheck.Count - checks} register policy assertions: 桶键 ip+device / 名单 / 判定 / 热生效 / 审计");
    }
}
