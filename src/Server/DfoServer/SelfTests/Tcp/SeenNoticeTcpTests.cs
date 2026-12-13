using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static class SeenNoticeTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        // 依据：客户端 0x62DA0C8 的"已看提示"集合只在内存（0x026434B0 懒建，0x02642490 查 +0x14 的 set），
        // 本版材质指南只有 confirm（关闭），客户端从不 AddSeen/发 503。
        // 官方抓包中登录/入城 0 次 440：服务端从不回放已看提示。账号没有 48 时只在判定后记账 48；
        // 已有 48 时同样不回放，客户端集合保持为空，首次穿 Lv95 防具时仍会看到一次材质指南。
        await using var f = new TcpTestFixture(source, Path.Combine(root, "notice"), resources: resources);
        await f.StartAsync();
        using (var peer = Open(f, "noticeaccount"))
        {
            peer.Create("NoticeFirst");
            peer.Create("NoticeSecond");
            peer.Select(0);
            Bytes(peer.SeenNotices, [], "官方抓包无440：新账号不回放已看提示");
            That(f.Query("SELECT notice_id FROM account_seen_notices WHERE account=$p0", "noticeaccount") is [[48L]],
                "不回放440，但仍记账自动展示的材质指南48");
            peer.Send(503, [42,0,0,0]);
            peer.Send(503, [42,0,0,0]);
            peer.Barrier();
            That(f.Query("SELECT notice_id FROM account_seen_notices WHERE account=$p0", "noticeaccount") is [[42L], [48L]],
                "503真实分派静默提交、重复不新增，且不覆盖自动记下的48");
            peer.Send(3, [0]);
            peer.Expect(1, 3, [1]);
            peer.Closed();
        }
        await f.StopAsync();
        await f.StartAsync("restart");
        using (var peer = Open(f, "noticeaccount"))
        {
            peer.Select(1);
            Bytes(peer.SeenNotices, [], "已有48时也不回放440（官方0次）");
            That(f.Query("SELECT notice_id FROM account_seen_notices WHERE account=$p0", "noticeaccount") is [[42L], [48L]],
                "已看提示仍持久化在账号上");
            peer.Send(503, [128,0,0,0]);
            peer.Closed();
            That(f.Query("SELECT count(*) FROM account_seen_notices") is [[2L]], "非法提示不改变已存状态");
        }
        using (var peer = Open(f, "noticeother"))
        {
            peer.Create("NoticeOther");
            peer.Select();
            Bytes(peer.SeenNotices, [], "其他新账号同样从不接收440");
            That(f.Query("SELECT notice_id FROM account_seen_notices WHERE account=$p0", "noticeother") is [[48L]],
                "其他账号首次入城也各自记下48");
            peer.Send(3, [0]);
            peer.Expect(1, 3, [1]);
            peer.Closed();
        }
    }
}
