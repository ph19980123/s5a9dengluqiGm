// S5A9Launcher.Web —— GM 工作台地址拼装
//
// 服务端 GM 23103 已经切成 HTTPS（明文 http:// 直接断连），所以拼地址一律 https://。
// 为什么不直接调 Core 里的 Program.BuildGmUrl：那份源码是主登录器 Program.cs 的链接编译副本，
// 正在由另一个代理改成 HTTPS，本工程不能写它；这里先自己拼，等主登录器那边合入后两边行为一致。
// 换端口不用改代码（端口来自设置/品牌包），换协议只改这一个常量。

namespace S5A9Launcher.Web;

internal static class GmHttps
{
    public const string Scheme = "https";

    /// <summary>与主登录器 BuildGmUrl 同一个形状：scheme://host:port/gm/</summary>
    public static string Build(string host, int port) => Scheme + "://" + host + ":" + port + "/gm/";

    /// <summary>探测/展示用：host:port。</summary>
    public static string Authority(string host, int port) => host + ":" + port;

    public static bool IsHttps(string url) =>
        url.StartsWith("https://", System.StringComparison.OrdinalIgnoreCase);
}
