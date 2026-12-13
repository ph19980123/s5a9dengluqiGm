using System.Security.Cryptography;
using System.Text;
using DfoServer.Game.Accounts;

namespace DfoServer.Game.Auth;

internal enum RegistrationResult
{
    Created,
    AccountExists,
    InvalidInput
}

internal sealed class RegistrationService(AuthenticationService authentication, IAccountCredentialStore store, AccountOwners owners)
{
    internal RegistrationResult Register(string account, string password)
    {
        account = (account ?? string.Empty).Trim().ToLowerInvariant();
        if (!LoginCredentials.IsAccount(account) || password.Length is < 6 or > 64)
            return RegistrationResult.InvalidInput;

        string digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(password))).ToLowerInvariant();
        var credential = authentication.CreateCredential(digest);
        if (!owners.TryAcquire(account, static () => { }, DuplicateLoginPolicy.Reject, out var lease, out _))
            return RegistrationResult.AccountExists;
        using (lease)
            return lease!.Execute(() => store.TryCreate(account, credential)
                ? RegistrationResult.Created : RegistrationResult.AccountExists);
    }
}
