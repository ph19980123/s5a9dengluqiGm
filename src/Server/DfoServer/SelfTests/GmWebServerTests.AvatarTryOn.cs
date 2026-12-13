using System.Net;
using DfoServer.Network.Management;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

// 试穿语义自测：所有部位一视同仁 —— 脸部（槽位 2）与光环（aurora/aura 系列，层位 11）
// 现在和外套等部位一样可以参与 tryOn，合成层会被调用，输出像素随试穿变化；
// 不带 tryOn 的请求行为不变。这里把每一条都写成「正向」断言，防止再把这两个部位做成特殊件。
internal static partial class GmWebServerTests
{
    static async Task AvatarTryOnAsync(FakeData data)
    {
        int before = Count;
        int gmPort = FreeWebPort();
        int clientPort = FreeWebPort();
        using var stop = new CancellationTokenSource();
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var capture = new Network.PacketCapture(null, retainRecent: true);
        var host = GmWebServer.RunWithRechargeAsync(gmPort, clientPort, data, stop.Token, capture,
            new ServerOptions { ListenAddress = "127.0.0.2" }, started: ready.SetResult);
        try
        {
            await AwaitWebStart(host, ready.Task);
            That(await ready.Task, "纸娃娃试穿自测夹具启动");
            using var http = WebClient("127.0.0.2", gmPort);
            async Task<(HttpStatusCode Status, byte[] Bytes)> GetBytes(string path)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Add("X-GM-Request", "1");
                request.Headers.Add("Origin", "http://127.0.0.2:" + gmPort);
                using var response = await http.SendAsync(request);
                return (response.StatusCode, await response.Content.ReadAsByteArrayAsync());
            }
            async Task<(HttpStatusCode Status, string Body)> Get(string path)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Add("X-GM-Request", "1");
                request.Headers.Add("Origin", "http://127.0.0.2:" + gmPort);
                using var response = await http.SendAsync(request);
                return (response.StatusCode, await response.Content.ReadAsStringAsync());
            }

            int callsBefore = data.AvatarCalls.Count;
            var baseline = await GetBytes("/api/characters/acct/Hero/portrait");
            That(baseline.Status == HttpStatusCode.OK && baseline.Bytes.Length > 0 && data.AvatarCalls.Count == callsBefore + 1,
                "基线：不带 tryOn 照常出图：" + (int)baseline.Status + " len=" + baseline.Bytes.Length);

            // 脸部（槽位 2）：可试穿，200，且输出像素与基线不同。
            var face = await GetBytes("/api/characters/acct/Hero/portrait?tryOn=39801");
            That(face.Status == HttpStatusCode.OK, "脸部可试穿（不再是 400）：" + (int)face.Status);
            That(data.AvatarCalls.Count == callsBefore + 2 && data.AvatarCalls[^1] == "39801",
                "脸部试穿真的走进合成层：calls=" + string.Join("|", data.AvatarCalls));
            That(!face.Bytes.AsSpan().SequenceEqual(baseline.Bytes), "脸部试穿改变了输出像素（与基线不同）");

            // 光环（aura 系列，合成层位 11）：可试穿，200，像素与基线不同，layers 也不许 400。
            var aura = await GetBytes("/api/characters/acct/Hero/portrait?tryOn=39802");
            That(aura.Status == HttpStatusCode.OK, "光环可试穿（不再是 400）：" + (int)aura.Status);
            That(data.AvatarCalls.Count == callsBefore + 3 && data.AvatarCalls[^1] == "39802",
                "光环试穿真的走进合成层：calls=" + string.Join("|", data.AvatarCalls));
            That(!aura.Bytes.AsSpan().SequenceEqual(baseline.Bytes), "光环试穿改变了输出像素（与基线不同）");
            var auraLayers = await Get("/api/characters/acct/Hero/portrait/layers?tryOn=39802");
            That(auraLayers.Status == HttpStatusCode.OK && auraLayers.Body.Contains("\"ok\":true", StringComparison.Ordinal),
                "光环 layers 可试穿（不再是 400）：" + (int)auraLayers.Status + " " + auraLayers.Body);

            // 混合：合法部位 + 脸部一起试穿，整条照常合成，不静默丢弃任何编号。
            var mixed = await GetBytes("/api/characters/acct/Hero/portrait?tryOn=39803,39801");
            That(mixed.Status == HttpStatusCode.OK && data.AvatarCalls[^1] == "39803,39801",
                "多部位混合试穿照常合成：" + (int)mixed.Status + " calls=" + data.AvatarCalls[^1]);

            // 不带 tryOn 的图层接口行为不变。
            var plain = await Get("/api/characters/acct/Hero/portrait/layers");
            That(plain.Status == HttpStatusCode.OK && plain.Body.Contains("\"width\":120", StringComparison.Ordinal),
                "不带 tryOn 的图层接口行为不变：" + (int)plain.Status);
        }
        finally { stop.Cancel(); await host.WaitAsync(TimeSpan.FromSeconds(10)); }
        Console.WriteLine($"PASS {Count - before} 纸娃娃试穿部位断言（脸部/光环与其它部位同口径，可试穿可出像素）");
    }
}
