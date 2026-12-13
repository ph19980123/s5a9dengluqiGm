using System.Net;
using DfoServer.Network.Management;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

// 网页端口分工：15104（充值网页）只服务充值页，23103（GM 工作台）保持原样。
// 断言口径与 RechargeWebTcpTests / GmWebServerTests.ClientPages 一致：先断纯函数契约，再起真实 Kestrel 打真实 HTTP。
internal static partial class GmWebServerTests
{
    static async Task WebPortRolesAsync(FakeData data)
    {
        int before = Count;

        // 一律不用自动跟随：要断言的就是 302/404 本身。
        static HttpClient Raw(string address, int port) =>
            new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
                { BaseAddress = new Uri($"http://{address}:{port}"), Timeout = TimeSpan.FromSeconds(5) };

        // —— 纯函数契约：端口根折到充值路由，查询串原样带过去 ——
        That(GmWebServer.IsRechargeEntryPath("/"), "充值端口根就是充值页入口");
        That(GmWebServer.IsRechargeEntryPath("/index.html"), "旧的内嵌链接 /index.html 一起折到充值路由");
        That(!GmWebServer.IsRechargeEntryPath("/client/includeImg.htm"), "只折端口根，不干扰客户端宣传页等既有路径");
        That(!GmWebServer.IsRechargeEntryPath("/gm/"), "GM 路径不属于充值入口");
        That(GmWebServer.RechargeEntryTarget(null) == GmWebServer.RechargeRoot, "无查询串时 302 到充值路由本身");
        That(GmWebServer.RechargeEntryTarget("") == GmWebServer.RechargeRoot, "空查询串等同无查询串");
        That(GmWebServer.RechargeEntryTarget("?") == GmWebServer.RechargeRoot, "只有问号也不算查询串");
        That(GmWebServer.RechargeEntryTarget("?ticket=abc&ticketKey=7") == GmWebServer.RechargeRoot + "?ticket=abc&ticketKey=7",
            "票据查询串原样带到充值路由，页面 root+… 相对路径不需要改");
        That(GmWebServer.IsGmConsolePath("/gm") && GmWebServer.IsGmConsolePath("/gm/") && GmWebServer.IsGmConsolePath("/gm/index.html"),
            "充值端口上 /gm 全子树都属于「这端口没有的功能」：" + GmWebServer.GmRoot);
        That(!GmWebServer.IsGmConsolePath("/api/status") && !GmWebServer.IsGmConsolePath("/launcher"),
            "GM 接口由管理面边界按端口拆评判 403，不在这一层放大成 404");
        That(!GmWebServer.IsGmConsolePath("/gmx") && !GmWebServer.IsGmConsolePath("/gm-x") &&
            !GmWebServer.IsGmConsolePath("/") && !GmWebServer.IsGmConsolePath("/client"),
            "按路径段匹配：/gmx、/gm-x、端口根、客户端页都不算 GM 路径");

        int managementPort = FreeWebPort();
        int rechargePort = FreeWebPort();
        using var stop = new CancellationTokenSource();
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = GmWebServer.RunWithRechargeAsync(managementPort, rechargePort, data, stop.Token,
            options: new ServerOptions { ListenAddress = "127.0.0.2", GmWebPort = managementPort },
            started: ready.SetResult);
        try
        {
            await AwaitWebStart(host, ready.Task);
            using var plain = Raw("127.0.0.2", rechargePort);

            // 1) 充值端口 GET / → 302 到充值路由
            using (var root = await plain.GetAsync("/"))
            {
                string location = root.Headers.Location?.ToString() ?? "(无 Location)";
                That(root.StatusCode == HttpStatusCode.Found && location == GmWebServer.RechargeRoot,
                    "充值端口 GET / 必须是 302 到 " + GmWebServer.RechargeRoot + "，实际 " +
                    (int)root.StatusCode + " → " + location);
                That(root.Headers.CacheControl?.NoStore == true, "充值入口的 302 不可缓存，避免票据被中间层串用");
            }

            // 票据查询串必须跟着跳，否则内嵌浏览器打开的充值页拿不到票。
            using (var ticketed = await plain.GetAsync("/?ticket=abc&ticketKey=7"))
                That(ticketed.StatusCode == HttpStatusCode.Found &&
                    ticketed.Headers.Location?.ToString() == GmWebServer.RechargeRoot + "?ticket=abc&ticketKey=7",
                    "带票据打开端口根时 302 保留 ?ticket=&ticketKey=，实际 " +
                    (int)ticketed.StatusCode + " → " + (ticketed.Headers.Location?.ToString() ?? "(无 Location)"));

            using (var head = await plain.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/")))
                That(head.StatusCode == HttpStatusCode.Found && head.Headers.Location?.ToString() == GmWebServer.RechargeRoot,
                    "HEAD / 与 GET / 口径一致（302），实际 " + (int)head.StatusCode);

            // 2) 充值路由本身 → 200 且是真充值页
            using (var page = await plain.GetAsync(GmWebServer.RechargeRoot))
            {
                string body = await page.Content.ReadAsStringAsync();
                That(page.StatusCode == HttpStatusCode.OK && page.Content.Headers.ContentType?.MediaType == "text/html",
                    "充值端口 " + GmWebServer.RechargeRoot + " 必须是 200 text/html，实际 " +
                    (int)page.StatusCode + " " + (page.Content.Headers.ContentType?.MediaType ?? "(无 Content-Type)"));
                That(body.Contains("<title>", StringComparison.Ordinal) &&
                    body.Contains("id=\"rechargeButton\"", StringComparison.Ordinal) &&
                    body.Contains("comm-htdocs/pay/client/dnf/", StringComparison.Ordinal),
                    "充值页正文含 <title> 与充值页特征串（账户/购买按钮）");
                That(body.Contains("这是充值页面，请从游戏内", StringComparison.Ordinal),
                    "无票直开时页面自带「请从游戏内打开」的落地提示条");
            }

            using (var followed = await new HttpClient(new HttpClientHandler { UseProxy = false })
                { BaseAddress = new Uri($"http://127.0.0.2:{rechargePort}"), Timeout = TimeSpan.FromSeconds(5) }
                .GetAsync("/"))
                That(followed.StatusCode == HttpStatusCode.OK &&
                    (await followed.Content.ReadAsStringAsync()).Contains("id=\"rechargeButton\"", StringComparison.Ordinal),
                    "浏览器跟随 302 后落在可用的充值页（端口根一条链走通）");

            // 3) 充值端口 GET /gm/ → 404，而且明确不是跳转
            foreach (string gmPath in new[] { "/gm/", "/gm" })
            {
                using var gm = await plain.GetAsync(gmPath);
                string body = await gm.Content.ReadAsStringAsync();
                That(gm.StatusCode == HttpStatusCode.NotFound,
                    "充值端口 " + gmPath + " 必须是 404，实际 " + (int)gm.StatusCode);
                That(gm.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                        HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) &&
                    gm.Headers.Location is null,
                    "充值端口 " + gmPath + " 不能是 301/302/307/308 跳转，实际 " + (int)gm.StatusCode +
                    " → " + (gm.Headers.Location?.ToString() ?? "(无 Location)"));
                That(body.Contains("充值", StringComparison.Ordinal),
                    "充值端口的 404 说清「这端口只有充值页」，不留空响");
            }

            // 4) GM 接口不得出现在充值端口
            foreach (string apiPath in new[] { "/api/status", "/launcher" })
            {
                using var api = await plain.GetAsync(apiPath);
                That(api.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden,
                    "充值端口 " + apiPath + " 不能是 GM 接口，实际 " + (int)api.StatusCode);
            }

            // 客户端宣传页仍随充值端口发布（既有行为不许被顺手改掉）
            using (var welcome = await plain.GetAsync("/client/includeImg.htm"))
                That(welcome.StatusCode == HttpStatusCode.OK &&
                    (await welcome.Content.ReadAsStringAsync()).Contains("banner_top.jpg", StringComparison.Ordinal),
                    "充值端口的客户端宣传页保持 200，端口分工不影响既有资源");

            // 5) GM 端口保持既有行为（本夹具未启用 TLS，故走 http；启用证书时同一断言按 https 口径成立）
            using var management = Raw("127.0.0.2", managementPort);
            using (var login = await management.GetAsync("/gm/"))
                That((login.StatusCode == HttpStatusCode.OK && login.Content.Headers.ContentType?.MediaType == "text/html") ||
                    (login.StatusCode == HttpStatusCode.Found && login.Headers.Location?.ToString() == "/gm/login"),
                    "GM 端口 /gm/ 仍是登录页或 302 到登录页，实际 " + (int)login.StatusCode +
                    " → " + (login.Headers.Location?.ToString() ?? "(无 Location)"));
            using (var adminApi = await management.GetAsync("/api/status"))
                That(adminApi.StatusCode is HttpStatusCode.OK or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
                    "GM 端口的 /api/* 仍然存在（未带令牌时按鉴权拒绝），实际 " + (int)adminApi.StatusCode);
        }
        finally
        {
            stop.Cancel();
            await host;
        }

        Console.WriteLine($"PASS {Count - before} web port role assertions: 15104 只服务充值页（/ → 302 充值路由、/gm → 404），23103 GM 工作台不变");
    }
}
