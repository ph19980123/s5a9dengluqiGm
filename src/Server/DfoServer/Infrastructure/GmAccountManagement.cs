using System.Security.Cryptography;
using System.Text;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Persistence;

namespace DfoServer.Infrastructure;

// 凭据派生在锁外完成；修改时持拒绝接管的账号租约，并在存储事务内复验版本。
internal sealed class GmAccountManagement(AuthenticationRepository repository, AccountOwners owners)
{
    readonly AuthenticationService authentication = new(repository);

    // 三种写操作共用一条路径：register 建号、password 改密（可要求旧口令）、status 启停用。
    // requireOldPassword 是注册令牌改密的第二道保险（路由层已用 VerifyPassword + 一次性 nonce 挡过一遍），
    // 万一将来有别的入口忘了挡，这里仍然拒绝——旧口令错就不写库、不递增 revision。
    internal object Write(string operation, string account, string? password, string? oldPassword, long expectedRevision,
        bool? disabled, bool requireOldPassword = false)
    {
        account = (account ?? "").Trim().ToLowerInvariant();
        if (!LoginCredentials.IsAccount(account)) throw new ArgumentException("账号应为1至30位字母、数字、下划线或短横线");
        if (operation is not ("register" or "password" or "status")) throw new ArgumentException("未知账号操作");
        if (operation != "register" && expectedRevision < 0) throw new ArgumentException("账号版本无效，请重新读取");
        if (operation == "status" && disabled is null) throw new ArgumentException("请明确账号启用状态");
        PasswordCredential? credential = null;
        if (operation is "register" or "password")
        {
            // 口径与兼容口/第三方登录器一致：6–64 位（超长不截断，直接拒绝）。改规则只改 AccountPasswordPolicy。
            if (!AccountPasswordPolicy.IsValid(password)) throw new ArgumentException(AccountPasswordPolicy.Message);
            credential = authentication.CreateCredential(Digest(password!));
        }
        if (!owners.TryAcquire(account, static () => { }, DuplicateLoginPolicy.Reject, out var lease, out _))
            throw new InvalidOperationException("账号在线或正在处理其他操作，请退出账号后重新读取");
        using (lease)
        {
            return lease!.Execute(() =>
            {
                // 旧口令复验放在租约内、写事务外：既不会与并发改密交错，也不会为一次失败校验留下任何写入。
                if (requireOldPassword && operation == "password" && !Matches(account, oldPassword))
                    throw new InvalidOperationException("旧密码不正确");
                bool changed = operation == "register" ? repository.TryCreate(account, credential!)
                    : repository.TryUpdate(account, expectedRevision, credential, operation == "status" ? disabled : null);
                if (!changed) throw new InvalidOperationException(operation == "register"
                    ? "账号已存在，未覆盖密码、状态或存档" : "账号版本已改变或账号不存在，请重新读取");
                var actual = repository.Find(account) ?? throw new InvalidOperationException("账号修改已提交，回读未确认，请重新读取");
                return (object)new
                {
                    account, revision = actual.Revision, disabled = actual.Disabled,
                    message = operation == "register" ? "账号已注册"
                        : operation == "password" ? "密码已更新，下次登录使用新密码"
                        : actual.Disabled ? "账号已禁用，角色存档保留" : "账号已启用"
                };
            });
        }
    }

    // 旧口令校验（只读）：派生链与 Write 完全一致——明文先 MD5 成 32 位 hex，再用存档里的
    // salt/iterations 做 PBKDF2 并常量时间比对。路由在消耗一次性 nonce 之前先调它挡掉错口令，
    // 所以失败的尝试既不写库、也不消耗 nonce、也不递增 revision。
    internal bool VerifyPassword(string account, string? password)
    {
        if (!LoginCredentials.IsAccount(account) || string.IsNullOrEmpty(password) || password.Length > 256) return false;
        return repository.Find(account) is { } stored && authentication.VerifyDigest(stored, Digest(password));
    }

    bool Matches(string account, string? password) => VerifyPassword(account, password);

    // 删号是破坏性操作，只给全权令牌：先持租约（在线账号拒绝），再在单事务里删账号与全部角色存档。
    // force=false 且存在角色存档时抛冲突，由路由回 409 让人确认；账号不存在抛 404。
    internal object Delete(string account, bool force)
    {
        account = (account ?? "").Trim().ToLowerInvariant();
        if (!LoginCredentials.IsAccount(account)) throw new ArgumentException("账号应为1至30位字母、数字、下划线或短横线");
        _ = repository.Find(account) ?? throw new AccountDeleteNotFoundException();
        if (!owners.TryAcquire(account, static () => { }, DuplicateLoginPolicy.Reject, out var lease, out _))
            throw new InvalidOperationException("账号在线或正在处理其他操作，请退出账号后重新读取");
        using (lease)
        {
            var outcome = repository.Delete(account, force) ?? throw new AccountDeleteNotFoundException();
            if (!outcome.Deleted) throw new AccountDeleteConflictException(outcome.Characters);
            return new { account, characters = outcome.Characters, deleted = true };
        }
    }

    static string Digest(string password) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(password))).ToLowerInvariant();
}

// 有待删角色存档时的冲突：路由用 Characters 拼「该账号有 N 个角色存档，确认删除请带 force=true」。
internal sealed class AccountDeleteConflictException(int characters)
    : Exception("该账号有 " + characters + " 个角色存档，确认删除请带 force=true")
{
    internal int Characters { get; } = characters;
}

internal sealed class AccountDeleteNotFoundException() : Exception("账号不存在");
