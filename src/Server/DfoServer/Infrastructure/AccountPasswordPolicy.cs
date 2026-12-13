namespace DfoServer.Infrastructure;

// 账号口令长度口径（用户口径，2026-12-11）：**至少 6 位、最多 64 位**。
//
// 只约束"写入"路径（注册、改密），不约束"校验"路径：老账号若历史上是更短的口令，
// 仍然要能登录，否则加规则就会把人锁在门外。
// GM 网页（/api/accounts/register、/api/accounts/password）与第三方登录器兼容口
// （/api/register）共用这一份，禁止各写一遍——口径一旦分叉，前端就会出现
// "一边能注册、一边被拒"的怪现象。
internal static class AccountPasswordPolicy
{
    internal const int MinLength = 6;
    internal const int MaxLength = 64;
    // 三处返回同一句中文：GM 走 {ok:false,error:…}，兼容口走 code=invalid_password。
    internal const string Message = "密码须为6至64个字符";

    internal static bool IsValid(string? password) => password is { Length: >= MinLength and <= MaxLength };
}
