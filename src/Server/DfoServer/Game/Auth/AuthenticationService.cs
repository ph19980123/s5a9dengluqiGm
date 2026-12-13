using System.Collections.Immutable;
using System.Net;
using System.Security.Cryptography;

namespace DfoServer.Game.Auth;

public sealed class AuthenticationService : ILoginAuthenticator
{
    const int SaltSize = 16, HashSize = 32, DefaultIterations = 120000;
    readonly IAccountCredentialStore store;
    readonly int iterations;

    public AuthenticationService(IAccountCredentialStore store, int iterations = DefaultIterations)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (iterations < 100000)
            throw new ArgumentOutOfRangeException(nameof(iterations));
        this.store = store;
        this.iterations = iterations;
    }

    public void Create(string accountId, string password)
    {
        string account = Normalize(accountId);
        ValidatePassword(password);
        if (!store.TryCreate(account, Derive(password)))
            throw new InvalidOperationException("Account already exists");
    }

    public void EnsureDevelopmentAccount()
    {
        if (store.Find(LoginCredentials.DevelopmentAccount) is null)
            // 并发初始化只竞争缺失行，已有密码、禁用状态及 revision 不变。
            store.TryCreate(LoginCredentials.DevelopmentAccount, Derive(LoginCredentials.DevelopmentDigest));
    }

    public AuthenticationResult VerifyOrCreateLogin(string accountId, string digest, IPAddress peer, string protocol, TimeSpan ttl)
    {
        if (!LoginCredentials.IsAccount(accountId) || !LoginCredentials.IsDigest(digest) || ttl <= TimeSpan.Zero)
            return AuthenticationResult.Rejected(AuthenticationFailure.InvalidCredentials);
        string account = Normalize(accountId);
        digest = digest.ToLowerInvariant();
        // 登录不再自动建号：账号只能由 GM 工作台或注册令牌的账号注册接口创建。
        // 账号不存在与密码错误返回同一失败原因，避免把账号是否存在当成可探测信号。
        return Verify(account, digest, store.Find(account), peer, protocol, ttl);
    }

    public AuthenticationResult Verify(string accountId, string password, IPAddress clientAddress, string protocolVersion, TimeSpan ttl)
    {
        if (string.IsNullOrEmpty(password))
            return AuthenticationResult.Rejected(AuthenticationFailure.InvalidCredentials);
        string account = Normalize(accountId);
        return Verify(account, password, store.Find(account), clientAddress, protocolVersion, ttl);
    }

    static AuthenticationResult Verify(string account, string password, AccountCredential? stored, IPAddress peer, string protocol, TimeSpan ttl)
    {
        if (stored is null)
            return AuthenticationResult.Rejected(AuthenticationFailure.InvalidCredentials);
        if (stored.Disabled)
            return AuthenticationResult.Rejected(AuthenticationFailure.AccountDisabled);
        if (!CryptographicOperations.FixedTimeEquals(stored.Password.Hash.AsSpan(),
            Hash(password, stored.Password.Salt.AsSpan(), stored.Password.Iterations)) || ttl <= TimeSpan.Zero)
            return AuthenticationResult.Rejected(AuthenticationFailure.InvalidCredentials);
        var now = DateTimeOffset.UtcNow;
        return AuthenticationResult.Success(new(account, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), now, now.Add(ttl), peer, protocol, stored.Revision));
    }

    public void Disable(string accountId) => SetDisabled(accountId, true);
    public void Enable(string accountId) => SetDisabled(accountId, false);
    void SetDisabled(string accountId, bool disabled)
    {
        if (!store.SetDisabled(Normalize(accountId), disabled))
            throw new KeyNotFoundException("Account not found");
    }

    public void ChangePassword(string accountId, string password)
    {
        ValidatePassword(password);
        string account = Normalize(accountId);
        if (!store.ChangePassword(account, Derive(password)))
            throw new KeyNotFoundException("Account not found");
    }

    PasswordCredential Derive(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        return new(salt.ToImmutableArray(), Hash(password, salt, iterations).ToImmutableArray(), iterations);
    }

    static byte[] Hash(string password, ReadOnlySpan<byte> salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, HashSize);

    internal PasswordCredential CreateCredential(string password)
    {
        ValidatePassword(password);
        return Derive(password);
    }

    // 旧口令校验：与 GM 改密的派生链完全一致（明文 → MD5 hex → PBKDF2(salt,iterations)），
    // 常量时间比较，避免登录与改密两套口径各自演化后互不认识。
    internal bool VerifyDigest(AccountCredential stored, string digest) =>
        CryptographicOperations.FixedTimeEquals(stored.Password.Hash.AsSpan(),
            Hash(digest, stored.Password.Salt.AsSpan(), stored.Password.Iterations));

    static string Normalize(string account)
    {
        if (string.IsNullOrWhiteSpace(account) || account.Length > 64)
            throw new ArgumentException("Invalid account id", nameof(account));
        return account.Trim().ToLowerInvariant();
    }

    static void ValidatePassword(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length > 256)
            throw new ArgumentException("Invalid password", nameof(password));
    }
}
