// S5A9Launcher.Core —— 给 Web 版 / 生成器用的只读元信息
// 所有取值都直接来自链接进来的 Program / ClientConfig / DeviceIdentity（同源，不复制常量表）。

namespace S5A9Launcher.Core;

/// <summary>共享层对外的只读元信息（端口 / 默认目录 / 版本 / 注册令牌默认值 / 设备标识）。</summary>
public static class CoreHostInfo
{
    /// <summary>默认客户端目录（与原登录器 Program.DefaultClientDir 完全同源）。</summary>
    public static string DefaultClientDir => Program.DefaultClientDir;

    /// <summary>默认服务端地址（读客户端 launcher.json，读不到就是内置默认值）。</summary>
#if PUBLIC_BUILD
    public static string DefaultHost => BakedConf.Host;
#else
    public static string DefaultHost => ClientConfig.Load(DefaultClientDir).Host;
#endif

#if PUBLIC_BUILD
    public const int DefaultChannelPort = BakedConf.ChannelPort;
    public const int DefaultGamePort = BakedConf.GamePort;
    public const int DefaultGmPort = BakedConf.GmPort;
    public const int DefaultWebPort = BakedConf.WebPort;
#else
    public const int DefaultChannelPort = 15100;
    public const int DefaultGamePort = 15101;
    public const int DefaultGmPort = 23103;
    public const int DefaultWebPort = 15104;
#endif

    /// <summary>原登录器版本号（Program.AppVersion）。</summary>
    public static string AppVersion => Program.AppVersion;

    /// <summary>原登录器标题（Program.AppTitle）。</summary>
    public static string AppTitle => Program.AppTitle;

    /// <summary>注册令牌默认值（与原登录器同源；只允许账号查询 / 注册 / 改密）。</summary>
#if PUBLIC_BUILD
    public static string DefaultRegisterToken => BakedConf.RegisterToken;
#else
    public static string DefaultRegisterToken => Program.DefaultRegisterToken;
#endif

    /// <summary>本机设备标识（X-Device-Mac 用，和原登录器同一套算法）。</summary>
    public static string DeviceId => DeviceIdentity.Value;

    /// <summary>设备的可用性（拿不到网卡 MAC 时为 false，此时请求不带 X-Device-Mac）。</summary>
    public static bool DeviceIdOk => DeviceIdentity.Ok;
}
