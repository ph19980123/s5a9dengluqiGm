// 文件：S5A9Launcher.Core/GmErrors.cs
// v1.13：把 GM 通道的英文底层异常翻译成玩家看得懂的三类人话。
//   ① 连不上（网络 / 端口 / 明文打到 TLS 端口）
//   ② 证书校验失败（CA / 指纹 / 主机名）
//   ③ 被服务端拒绝（4xx / 429，交由 GmException 原样透传）
// 说明：原生登录器的 Program.cs（由 dev3 维护）里已有一层 DescribeNet；
// 这里只做"兜底翻译"，绝不改变业务语义，也不改 Program.cs。

using System.Text;

namespace S5A9Launcher.Core;

public static class GmErrors
{
    /// <summary>把任意异常消息翻译成中文提示；已经是中文的原样返回。</summary>
    public static string Humanize(string? message)
    {
        var m = (message ?? "").Trim();
        if (m.Length == 0) return "GM 工作台无响应";

        // 已经是中文（服务端/原生端已翻译过）→ 走中文业务错误分型，不整体丢掉
        if (HasCjk(m)) return ClassifyCn(m);

        var low = m.ToLowerInvariant();
        if (low.Contains("an error occurred while sending the request")
            || low.Contains("the response ended prematurely")
            || low.Contains("unexpected eof")
            || low.Contains("connection closed")
            || low.Contains("connection reset"))
        {
            return "连接被服务端中断 —— GM 工作台 23103 只接受 https（明文 http 会被直接断开），"
                 + "也可能是证书被中间设备替换或端口前面挡了代理";
        }

        if (low.Contains("ssl") || low.Contains("tls") || low.Contains("certificate")
            || low.Contains("authentication failed") || low.Contains("handshake"))
        {
            return "证书校验失败 —— 随包 CA（s5a9-ca.crt）不匹配或叶子指纹变了，"
                 + "请确认 GM 工作台用的是 S5A9 Dev CA（原始错误：" + m + "）";
        }

        if (low.Contains("no such host") || low.Contains("name or service not known")
            || low.Contains("nodename nor servname"))
#if PUBLIC_BUILD
            return "服务器地址解析不了 —— 检查设置里的服务器地址";
#else
            return "服务器地址解析不了 —— 检查「GM 设置」里的服务器地址";
#endif

        if (low.Contains("connection refused")) return "连接被拒绝，服务端可能未启动";
        if (low.Contains("timed out") || low.Contains("timeout"))
            return "连接超时 —— 23103 端口可能没放通，或被安全软件拦住";

        return "连不上 GM 工作台（原始错误：" + m + "）";
    }

    /// <summary>
    /// v2.0.1：中文业务错误分型。服务端返回的是中文原文，旧实现直接透传，
    /// 于是「账号在线或正在处理其他操作，请退出账号后重新读取」这种句子会被上层
    /// 那个宽泛的「重新读取」关键词误判成 revision 冲突。
    /// 判定顺序是硬要求：先占用（在线/正在处理/请退出账号），再版本，再旧密码，再已存在。
    /// 其余中文一律原样返回（不包装、不加前缀），避免破坏已有文案。
    /// </summary>
    public static string ClassifyCn(string? message)
    {
        var m = (message ?? "").Trim();
        if (m.Length == 0) return m;

        if (m.Contains("在线", StringComparison.Ordinal)
            || m.Contains("正在处理", StringComparison.Ordinal)
            || m.Contains("请退出账号", StringComparison.Ordinal))
            return "账号正在游戏中（或正在保存存档），请先退出游戏再改密";

        if (m.Contains("版本已改变", StringComparison.Ordinal))
            return "账号版本已改变（revision 不一致），请重新读取账号后再试";

        if (m.Contains("旧密码", StringComparison.Ordinal) || m.Contains("旧口令", StringComparison.Ordinal))
            return "旧密码不正确";

        if (m.Contains("已存在", StringComparison.Ordinal))
            return "账号已存在，未覆盖原密码";

        return m;
    }

    private static bool HasCjk(string s)
    {
        foreach (var c in s)
            if (c >= 0x4E00 && c <= 0x9FFF) return true;
        return false;
    }

    /// <summary>把消息压成单行，避免日志里出现换行把界面撑开。</summary>
    public static string OneLine(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (var c in s) sb.Append(c is '\r' or '\n' or '\t' ? ' ' : c);
        return sb.ToString();
    }
}
