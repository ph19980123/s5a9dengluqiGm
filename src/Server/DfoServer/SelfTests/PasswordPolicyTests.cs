using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Infrastructure;
using DfoServer.Persistence;
using DfoServer.Testing;

namespace DfoServer;

// 口令长度口径 6–64：GM 注册、GM 改密、兼容口三处共用 AccountPasswordPolicy。
// 兼容口由 GmCompatRegisterTests 覆盖；这里覆盖 GM 网页的两条入口（走同一 GmAccountManagement 写路径）：
// 拒绝时不建号 / revision 不变 / 旧口令仍然有效，接受时 revision +1 且新口令可校验。
internal static class PasswordPolicyTests
{
    internal static void Run()
    {
        int before = TestCheck.Count;
        // 规则层边界：null/空/5 位拒，6 位与 64 位收，65 位拒（只加下限，不改上限语义、不截断）。
        TestCheck.That(!AccountPasswordPolicy.IsValid(null) && !AccountPasswordPolicy.IsValid("")
            && !AccountPasswordPolicy.IsValid("Ab1cd") && AccountPasswordPolicy.IsValid("Ab1cde")
            && AccountPasswordPolicy.IsValid(new string('a', AccountPasswordPolicy.MaxLength))
            && !AccountPasswordPolicy.IsValid(new string('a', AccountPasswordPolicy.MaxLength + 1))
            && AccountPasswordPolicy.Message == "密码须为6至64个字符", "口令规则 6–64 位边界与统一文案");

        string directory = Path.Combine(Path.GetTempPath(), "s5a9-pwpolicy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var repository = new AuthenticationRepository(Path.Combine(directory, "accounts.db"));
            var management = new GmAccountManagement(repository, new AccountOwners());

            bool Reject(Func<object> action, out string? message)
            {
                try { action(); message = null; return false; }
                catch (ArgumentException error) { message = error.Message; return true; }
            }

            bool rejected = Reject(() => management.Write("register", "pwlen-short", "Ab1cd", null, 0, null), out var message);
            TestCheck.That(rejected && message == AccountPasswordPolicy.Message && repository.Find("pwlen-short") is null,
                "GM 注册拒绝 5 位口令且不建号");

            management.Write("register", "pwlen-six", "Ab1cde", null, 0, null);
            TestCheck.That(repository.Find("pwlen-six") is { Revision: 1 } six && management.VerifyPassword("pwlen-six", "Ab1cde"),
                "GM 注册接受 6 位口令并建号 revision=1");

            rejected = Reject(() => management.Write("register", "pwlen-long", new string('a', 65), null, 0, null), out message);
            TestCheck.That(rejected && message == AccountPasswordPolicy.Message && repository.Find("pwlen-long") is null,
                "GM 注册拒绝 65 位口令且不截断");

            rejected = Reject(() => management.Write("password", "pwlen-six", "Ab1cd", null, 1, null), out message);
            TestCheck.That(rejected && message == AccountPasswordPolicy.Message &&
                repository.Find("pwlen-six") is { Revision: 1 } && management.VerifyPassword("pwlen-six", "Ab1cde"),
                "GM 改密拒绝 5 位口令且 revision 不变、旧口令仍有效");

            rejected = Reject(() => management.Write("password", "pwlen-six", new string('a', 65), null, 1, null), out message);
            TestCheck.That(rejected && message == AccountPasswordPolicy.Message && repository.Find("pwlen-six") is { Revision: 1 },
                "GM 改密拒绝 65 位口令且 revision 不变");

            management.Write("password", "pwlen-six", "Ab1cdef", null, 1, null);
            TestCheck.That(repository.Find("pwlen-six") is { Revision: 2 } && management.VerifyPassword("pwlen-six", "Ab1cdef")
                && !management.VerifyPassword("pwlen-six", "Ab1cde"), "GM 改密接受 6 位口令并 revision +1");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        Console.WriteLine($"PASS {TestCheck.Count - before} gm account password policy assertions");
    }
}
