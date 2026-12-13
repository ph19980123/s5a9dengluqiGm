using System.Net;
using System.Net.Http.Json;
using DfoServer.Network.Management;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

// 「保存后能不能立刻看到角色拥有的时装」的自测：
// 服务端 management-appearance 必须带上 ownedAvatarItems（真名 / 部位 / 稀有度 / 是否穿着中），
// 且一次 appearance 写入之后重新 GET 就能看到新写入的那件 —— 前端「已拥有时装（N 件）」区块的数据源就是它。
// 另外把响应式的关键资源断言（抽屉按钮、卡片化 data-label、三/两/单栏断点、owned 样式）也放这里，
// 免得页面被改回「只能 PC 看」。
internal static partial class GmWebServerTests
{
    static async Task OwnedAvatarsAsync(FakeData data)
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
            That(await ready.Task, "已拥有时装自测夹具启动");
            using var http = WebClient("127.0.0.2", gmPort);
            async Task<string> Get(string path)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Add("X-GM-Request", "1");
                request.Headers.Add("Origin", "http://127.0.0.2:" + gmPort);
                using var response = await http.SendAsync(request);
                That(response.StatusCode == HttpStatusCode.OK, "GET " + path + " → " + (int)response.StatusCode);
                return await response.Content.ReadAsStringAsync();
            }

            // 一、读取：ownedAvatars 保留兼容，ownedAvatarItems 是新增的展示用结构。
            string first = await Get("/api/characters/acct/Hero/management-appearance");
            That(first.Contains("\"ownedAvatars\":[200,201]", StringComparison.Ordinal),
                "ownedAvatars 兼容字段未变：" + Head(first, 180));
            That(first.Contains("\"ownedAvatarItems\":[", StringComparison.Ordinal),
                "management-appearance 带 ownedAvatarItems");
            That(first.Contains("\"equipped\":true", StringComparison.Ordinal),
                "ownedAvatarItems 按 wornAvatars 标出穿着中");

            // 二、写入之后立刻回读：新件出现在 ownedAvatarItems 里（前端不用刷新页面就能看到的那条链路）。
            using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/characters/appearance"))
            {
                request.Headers.Add("X-GM-Request", "1");
                request.Headers.Add("Origin", "http://127.0.0.2:" + gmPort);
                request.Content = JsonContent.Create(new
                {
                    account = "acct", name = "Hero", characterId = 7, revision = 4,
                    mode = "avatar", avatarIds = new[] { 39803 }, confirm = true
                });
                using var response = await http.SendAsync(request);
                That(response.StatusCode == HttpStatusCode.OK, "写入时装栏 → " + (int)response.StatusCode);
            }
            string second = await Get("/api/characters/acct/Hero/management-appearance");
            That(second.Contains("\"id\":39803", StringComparison.Ordinal) &&
                 second.Contains("\"name\":\"夹具外套\"", StringComparison.Ordinal) &&
                 second.Contains("\"tag\":\"coat avatar\"", StringComparison.Ordinal) &&
                 second.Contains("\"slot\":3", StringComparison.Ordinal),
                "保存后 ownedAvatarItems 立刻含新件（真名/部位/槽位）：" + Head(second, 240));
            That(second.Contains("\"ownedAvatars\":[200,201,39803]", StringComparison.Ordinal),
                "保存后 ownedAvatars 同步增长：" + Head(second, 180));

            // 三、响应式关键资源：静态资源里必须留着抽屉、卡片化、三档断点与已拥有区块样式。
            string index = await Get("/gm/index.html");
            That(index.Contains("name=\"viewport\"", StringComparison.Ordinal) &&
                 index.Contains("id=\"navToggle\"", StringComparison.Ordinal) &&
                 index.Contains("id=\"navMask\"", StringComparison.Ordinal),
                "index.html 带 viewport + 抽屉按钮/遮罩");
            string css = await Get("/gm/polish.css");
            That(css.Contains("@media (max-width:900px)", StringComparison.Ordinal) &&
                 css.Contains("@media (max-width:600px)", StringComparison.Ordinal) &&
                 css.Contains("@media (max-width:1180px)", StringComparison.Ordinal),
                "响应式断点齐备（1180 / 900 / 600）");
            That(css.Contains("data-label", StringComparison.Ordinal) &&
                 css.Contains("body.nav-open .sidebar", StringComparison.Ordinal),
                "窄屏表格卡片化 + 侧栏抽屉样式就位");
            That(css.Contains("grid-template-areas:\"preview\" \"slots\" \"candidates\"", StringComparison.Ordinal),
                "≤600 试衣间单列（肖像 → 槽位 → 候选）");
            string workbench = await Get("/gm/workbench.css");
            That(workbench.Contains(".wardrobe-owned-chip", StringComparison.Ordinal) &&
                 workbench.Contains(".wardrobe-owned-row", StringComparison.Ordinal),
                "已拥有时装区块样式就位");
            string app = await Get("/gm/app.js");
            That(app.Contains("function labelTableCells(", StringComparison.Ordinal) &&
                 app.Contains("data-owned-preview", StringComparison.Ordinal) &&
                 app.Contains("function tryOnOwnedItem(", StringComparison.Ordinal),
                "前端补表头标签 + 已拥有区块点击试穿");
            string adapter = await Get("/gm/gm-api-adapter.js");
            That(adapter.Contains("ownedAvatarItems", StringComparison.Ordinal),
                "适配器归一 ownedAvatarItems");
        }
        finally { stop.Cancel(); await host.WaitAsync(TimeSpan.FromSeconds(10)); }
        Console.WriteLine($"PASS {Count - before} 已拥有时装/响应式断言（保存后 ownedAvatarItems 立刻含新件、断点与抽屉/卡片齐备）");
    }

    static string Head(string text, int length) =>
        text.Length <= length ? text.Replace('\n', ' ') : text[..length].Replace('\n', ' ') + "…";
}
