using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace DfoServer.Network.Management;

// 改密的一次性凭据。
// 注册令牌内嵌在每份登录器里，等于人手一份；revision 又能被同一令牌用 GET /api/accounts?account= 免费读到，
// 所以它当不了"只有账号主人拿得到"的锁。这里改成服务端下发、绑定账号、用掉即废的随机 nonce：
//   · 只在注册令牌读账号时下发（管理员会话不需要它，改密是重置权限）；
//   · 10 分钟过期，同一 nonce 只能用一次（TryRemove 原子消费，重放和并发重复提交都拿不到第二次）；
//   · 错口令不消耗 nonce，玩家改密失败可以原地重试。
internal sealed class GmPasswordNonce
{
    internal const int LifeSeconds = 600;
    const int Capacity = 4096;
    readonly ConcurrentDictionary<string, Entry> issued = new(StringComparer.Ordinal);

    sealed record Entry(string Account, DateTimeOffset Expires);

    internal string Issue(string account)
    {
        var now = DateTimeOffset.UtcNow;
        Prune(now);
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        issued[nonce] = new Entry(Normalize(account), now.AddSeconds(LifeSeconds));
        return nonce;
    }

    // 一次性：命中即移除。之后同一个 nonce 再也用不了，过期或账号不匹配也判失败。
    internal bool Consume(string? nonce, string account)
    {
        if (string.IsNullOrWhiteSpace(nonce)) return false;
        if (!issued.TryRemove(nonce.Trim().ToLowerInvariant(), out var entry)) return false;
        return entry.Expires > DateTimeOffset.UtcNow &&
            string.Equals(entry.Account, Normalize(account), StringComparison.Ordinal);
    }

    void Prune(DateTimeOffset now)
    {
        if (issued.Count < Capacity) return;
        foreach (var pair in issued)
            if (pair.Value.Expires <= now) issued.TryRemove(pair.Key, out _);
    }

    static string Normalize(string account) => (account ?? "").Trim().ToLowerInvariant();
}
