using DfoServer.GameWorld.Adventure;

namespace DfoServer.Game.Adventure;

internal static class LegacyCapsules
{
    // Avoid summing an unbounded reserve and native gauge: the client receives at most its existing cap.
    public static ulong Display(AdventureState state, AdventureCatalog catalog)
    {
        if (state.LegacyCapsuleReserve < 0 || state.CapsuleExperience > catalog.CapsuleCapacity)
            throw new InvalidDataException("Invalid capsule balances");
        return state.CapsuleExperience + Math.Min((ulong)state.LegacyCapsuleReserve,
            catalog.CapsuleCapacity - state.CapsuleExperience);
    }

    public static bool TryDebit(AdventureState before, ulong cost, out AdventureState after)
    {
        if (before.LegacyCapsuleReserve < 0 || cost == 0 || cost > long.MaxValue)
            throw new InvalidDataException("Invalid capsule debit");
        ulong legacy = Math.Min((ulong)before.LegacyCapsuleReserve, cost);
        ulong native = cost - legacy;
        after = before;
        if (before.CapsuleExperience < native) return false;
        after = before with
        {
            LegacyCapsuleReserve = before.LegacyCapsuleReserve - checked((long)legacy),
            CapsuleExperience = before.CapsuleExperience - native
        };
        return true;
    }
}

// Only the offline, reviewed migration may create this proof; no network command exposes crediting.
internal sealed record LegacyCapsuleCredit(string SourceNamespace, string SourceSha256, string SourceAccount,
    long SourceExperience)
{
    public const int Scale = 10;
    public long Amount
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SourceNamespace) || string.IsNullOrWhiteSpace(SourceAccount) ||
                SourceSha256.Length != 64 || SourceSha256.Any(c => !char.IsAsciiHexDigitLower(c)) || SourceExperience < 0)
                throw new InvalidDataException("Invalid legacy capsule source proof");
            return checked(SourceExperience * Scale);
        }
    }
}
