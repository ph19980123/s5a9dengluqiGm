// S5A9Launcher.Core —— 登录器业务规则（唯一实现）
//
// 为什么单独抽这一层：主登录器 LauncherForm.ValidateLoginInputs / AccountDialog 里的账号密码校验
// 与文案，Web 面板、原生降级面板、生成器都要用同一份。以前每个视图各抄一遍，改一次业务就多出
// 两套 bug（实测：Web 桥把"密码至少 4 位"和主登录器"密码 1–256 字符"写成了两套）。
//
// 口令口径（服务端已强制）：注册/改密 6–64 个字符；登录不校验下限，避免把 6 位规则之前
// 建的老账号挡在门外。UI 侧文案见 PasswordLengthMessage。
//
// 文案与规则严格对齐主登录器 Program.cs：
//   · ValidateLoginInputs（Program.cs:2196-2208）
//   · AccountDialog 注册/改密校验（AccountDialog.cs:200-208）
// 主登录器并入 PATCH-生成按钮.md 第 4 节后，ValidateLoginInputs 直接 return CoreRules.ValidateLoginInputs(...)，
// 从此只有这一份规则。

using System.IO;
using System.Text.RegularExpressions;

namespace S5A9Launcher.Core;

public static class CoreRules
{
    /// <summary>账号允许的字符集（与 Program.cs:2203 / AccountDialog.cs:201 完全一致）。</summary>
    public const string AccountPattern = "^[A-Za-z0-9_\\-]{1,30}$";

    /// <summary>服务器地址允许的字符集（与 Program.cs:2164 一致）。</summary>
    public const string HostPattern = "^[A-Za-z0-9\\.\\-_]+$";

    public const int AccountMaxLength = 30;

    /// <summary>服务端已强制口令 6–64 个字符（GM 注册/改密与兼容口一致返回「密码须为6至64个字符」）。</summary>
    public const int PasswordMinLength = 6;
    public const int PasswordMaxLength = 64;

    /// <summary>口令长度文案：客户端前置校验与服务端回显使用同一句。</summary>
    public const string PasswordLengthMessage = "密码需 6–64 个字符";

    public static bool ValidAccount(string? account) =>
        !string.IsNullOrEmpty(account) && Regex.IsMatch(account, AccountPattern);

    /// <summary>服务器地址校验：null 表示通过。文案对齐 Program.cs:2161/2166。</summary>
    public static string? ValidateHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return "服务器地址不能为空";
        if (!Regex.IsMatch(host.Trim(), HostPattern)) return "服务器地址只能是 IP 或域名";
        return null;
    }

    /// <summary>
    /// 登录前的账号 / 密码 / 客户端目录校验：null 表示通过。
    /// 文案逐字对齐主登录器 Program.cs:2199-2206，顺序也一致（客户端目录 → 账号 → 密码）。
    /// </summary>
    public static string? ValidateLoginInputs(string? clientDir, string? account, string? password)
    {
        account ??= "";
        password ??= "";

        if (string.IsNullOrWhiteSpace(clientDir)) return "未选择客户端目录";
        if (!Directory.Exists(clientDir)) return "客户端目录不存在：" + clientDir;
        if (!File.Exists(Path.Combine(clientDir, "ARAD.exe"))) return "客户端目录没有 ARAD.exe：" + clientDir;
        if (account.Length == 0) return "请先填写账号（开发账号 100000 / 123456）";
        if (!ValidAccount(account)) return "账号只能是 1–30 位字母 / 数字 / 下划线 / 减号";
        if (account.Contains('?')) return "账号不能包含 ?（会破坏启动票据）";
        if (password.Length == 0) return "密码不能为空";
        // 登录不校验下限：老账号可能是在 6 位规则之前建的，不能把人挡在门外；
        // 上限仍拦住明显异常的超长输入（服务端也是硬拒）。
        if (password.Length > PasswordMaxLength)
            return $"密码超过 {PasswordMaxLength} 字符";
        return null;
    }

    /// <summary>
    /// 注册校验：null 表示通过。文案对齐 AccountDialog.cs:200-205（v1.8 皮肤版弹窗）。
    /// 口令 6–64：服务端已强制，客户端前置拦下，避免"点了才 400"。
    /// </summary>
    public static string? ValidateRegisterInputs(string? account, string? password, string? confirm)
    {
        account ??= "";
        password ??= "";
        confirm ??= "";

        if (account.Length == 0) return "请填写账号";
        if (!ValidAccount(account)) return "账号只能 1–30 位字母/数字/下划线/减号";
        if (account.Contains('?')) return "账号不能包含 ?（会破坏启动票据）";
        if (password.Length < PasswordMinLength || password.Length > PasswordMaxLength)
            return PasswordLengthMessage;
        if (password != confirm) return "两次输入的密码不一致";
        return null;
    }

    /// <summary>改密校验：只校验新密码长度，旧密码只要求非空（不能拿长度规则误伤历史口令）。</summary>
    public static string? ValidateChangePasswordInputs(string? oldPassword, string? newPassword, string? confirm)
    {
        oldPassword ??= "";
        newPassword ??= "";
        confirm ??= "";

        if (oldPassword.Length == 0) return "请填写旧密码";
        if (newPassword.Length == 0) return "请填写新密码";
        if (newPassword.Length < PasswordMinLength || newPassword.Length > PasswordMaxLength)
            return PasswordLengthMessage;
        if (newPassword != confirm) return "两次输入的新密码不一致";
        return null;
    }

    /// <summary>端口合法性（与 ClientConfig.ReadInt 的 1–65535 口径一致）。</summary>
    public static bool ValidPort(int port) => port > 0 && port <= 65535;
}
