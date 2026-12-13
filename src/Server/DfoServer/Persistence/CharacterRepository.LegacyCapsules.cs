using DfoServer.Game.Accounts;
using DfoServer.Game.Adventure;
using DfoServer.GameWorld.Adventure;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository
{
    // Explicit migration API only. Crediting never depends on the current remaining reserve.
    internal (bool Credited, AdventureState State) CreditLegacyCapsules(AccountOwners.Lease owner,
        LegacyCapsuleCredit proof, AdventureCatalog catalog, DateTimeOffset now) => owner.Execute(() =>
    {
        long amount = proof.Amount;
        using var db = database.Open(); using var write = db.BeginWrite("CharacterRepository.CreditLegacyCapsules");
        using var tx = write.Transaction;
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.Parameters.AddWithValue("$namespace", proof.SourceNamespace);
        command.Parameters.AddWithValue("$sha", proof.SourceSha256);
        command.Parameters.AddWithValue("$source", proof.SourceAccount);
        command.Parameters.AddWithValue("$account", owner.Account);
        command.CommandText = """
            SELECT source_namespace,source_sha256,source_account,account,source_experience,scale,credited_experience
            FROM account_legacy_capsule_credits
            WHERE (source_namespace=$namespace AND (source_account=$source OR account=$account))
               OR (source_sha256=$sha AND account=$account)
            """;
        bool credited = false;
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                if (reader.GetString(0) != proof.SourceNamespace || reader.GetString(1) != proof.SourceSha256 ||
                    reader.GetString(2) != proof.SourceAccount || reader.GetString(3) != owner.Account ||
                    reader.GetInt64(4) != proof.SourceExperience || reader.GetInt32(5) != LegacyCapsuleCredit.Scale ||
                    reader.GetInt64(6) != amount)
                    throw new InvalidDataException("Legacy capsule source was already bound to a different proof");
                credited = true;
            }
        // Read the stored native balance without applying the weekly projection: migration must not reset or overwrite it.
        command.CommandText = "SELECT revision,legacy_capsule_reserve FROM account_adventures WHERE account=$account";
        long revision, reserve;
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) throw new InvalidDataException("Legacy capsule account row is absent");
            revision = reader.GetInt64(0); reserve = reader.GetInt64(1);
        }
        if (!credited)
        {
            command.Parameters.AddWithValue("$amount", amount);
            command.Parameters.AddWithValue("$before", revision);
            command.Parameters.AddWithValue("$after", checked(revision + 1));
            command.Parameters.AddWithValue("$reserve", checked(reserve + amount));
            command.Parameters.AddWithValue("$raw", proof.SourceExperience);
            command.Parameters.AddWithValue("$scale", LegacyCapsuleCredit.Scale);
            command.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
            command.CommandText = """
                UPDATE account_adventures SET legacy_capsule_reserve=$reserve,revision=$after
                WHERE account=$account AND revision=$before;
                """;
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Legacy capsule revision mismatch");
            command.CommandText = """
                INSERT INTO account_legacy_capsule_credits(source_namespace,source_sha256,source_account,account,
                  source_experience,scale,credited_experience,before_revision,revision,created_at)
                VALUES($namespace,$sha,$source,$account,$raw,$scale,$amount,$before,$after,$now)
                """;
            command.ExecuteNonQuery();
        }
        var state = ReadAdventureState(db, tx, owner.Account, catalog, now) ??
            throw new InvalidDataException("Legacy capsule account disappeared");
        tx.Commit(); return (!credited, state);
    });
}
