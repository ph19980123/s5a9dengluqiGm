using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using DfoServer.Game.Accounts;
using DfoServer.Game.Adventure;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Adventure;
using DfoServer.GameWorld.Towns;
using DfoServer.Network;
using DfoServer.Network.Builders;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;
using DfoServer.Persistence;
using Microsoft.Data.Sqlite;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

internal static class LegacyCapsulePrivacyTests
{
    public static async Task RunCoreAsync(AdventureCatalog catalog)
    {
        int initial = Count;
        string root = Path.Combine(Path.GetTempPath(), "S5A9-legacy-capsule-privacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "game.db");
            var repository = new CharacterRepository(path, null, catalog);
            var auth = new AuthenticationService(new AuthenticationRepository(path));
            auth.Create("privacy-viewer", "fixture-password");
            auth.Create("privacy-target", "fixture-password");
            var owners = new AccountOwners();
            using var viewerOwner = owners.Acquire("privacy-viewer", () => { });
            using var targetOwner = owners.Acquire("privacy-target", () => { });
            var point = new Location(1, 0, 10, 10);
            var towns = new TownCatalog(new(), point, point, new(0, [], []), [], new Dictionary<uint, uint[]>());
            repository.Create(viewerOwner, new("PrivViewer", point, null) { Level = 95, DungeonState = CharacterDungeonState.NewOrdinary });
            repository.Create(targetOwner, new("PrivTarget", point, null) { Level = 95, DungeonState = CharacterDungeonState.NewOrdinary });
            var viewer = new GameSession(repository, towns, viewerOwner, entry: new(new(2, 10), 0, "[normal]"));
            var target = new GameSession(repository, towns, targetOwner, entry: new(new(7, 10), 0, "[normal]"));
            viewer.Select(0); viewer.MarkReady(); target.Select(0); target.MarkReady();
            var now = DateTimeOffset.UtcNow;
            repository.InitializeAdventure(viewerOwner, catalog, now);
            repository.InitializeAdventure(targetOwner, catalog, now);
            That(repository.CreditLegacyCapsules(targetOwner,
                new("privacy-regression", new string('b', 64), "source-target", 1_092_413_017), catalog, now).Credited,
                "Privacy fixture has a real immutable source-SHA/account credit ledger");

            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, ForeignKeys = true }.ToString());
            db.Open();
            void Seed(long legacy)
            {
                using var command = db.CreateCommand();
                command.CommandText = "UPDATE account_adventures SET capsule_experience=4208191,legacy_capsule_reserve=$legacy,capsule_week=$week WHERE account='privacy-target'";
                command.Parameters.AddWithValue("$legacy", legacy);
                command.Parameters.AddWithValue("$week", AdventurePeriod.CapsuleWeek(catalog, DateTimeOffset.UtcNow));
                command.ExecuteNonQuery();
            }
            string Dump()
            {
                var names = new List<string>();
                using (var command = db.CreateCommand())
                {
                    command.CommandText = "SELECT name FROM sqlite_schema WHERE type='table' ORDER BY name";
                    using var reader = command.ExecuteReader();
                    while (reader.Read()) names.Add(reader.GetString(0));
                }
                var result = new List<object>();
                foreach (var name in names)
                {
                    using var command = db.CreateCommand();
                    command.CommandText = "SELECT * FROM \"" + name.Replace("\"", "\"\"") + "\"";
                    using var reader = command.ExecuteReader();
                    var rows = new List<string>();
                    while (reader.Read())
                    {
                        var values = new object[reader.FieldCount]; reader.GetValues(values);
                        rows.Add(JsonSerializer.Serialize(values));
                    }
                    rows.Sort(StringComparer.Ordinal); result.Add(new { name, rows });
                }
                return JsonSerializer.Serialize(result);
            }

            using var viewerStop = new CancellationTokenSource();
            using var targetStop = new CancellationTokenSource();
            using var viewerOutput = new MemoryStream();
            using var targetOutput = new MemoryStream();
            var viewerSent = new ConcurrentQueue<(ushort Opcode, byte[] Body)>();
            var targetSent = new ConcurrentQueue<(ushort Opcode, byte[] Body)>();
            await using var viewerSender = new GameConnectionSender(viewerOwner, viewerOutput, viewerStop, 0,
                (_, opcode, _, body, _) => viewerSent.Enqueue((opcode, body.ToArray())));
            await using var targetSender = new GameConnectionSender(targetOwner, targetOutput, targetStop, 0,
                (_, opcode, _, body, _) => targetSent.Enqueue((opcode, body.ToArray())));
            var viewerContext = new GameConnectionContext(new(1, IPAddress.Loopback, viewerOutput, viewerStop), viewerOwner, viewer, viewerSender);
            var targetContext = new GameConnectionContext(new(2, IPAddress.Loopback, targetOutput, targetStop), targetOwner, target, targetSender);
            var projection = new AdventureProjection(catalog);
            int caseNumber = 0;
            foreach (long legacy in new[] { 10_924_130_170L, checked((long)catalog.Capsule.GaugeExperience) })
            {
                ++caseNumber;
                Seed(legacy);
                var state = target.ReadAdventure(catalog, DateTimeOffset.UtcNow).State;
                var viewerState = viewer.ReadAdventure(catalog, DateTimeOffset.UtcNow).State;
                ulong expected = Math.Min(checked((ulong)legacy + 4_208_191), catalog.CapsuleCapacity);
                That(viewerOwner.Account != targetOwner.Account && viewerState.LegacyCapsuleReserve == 0 &&
                    state.LegacyCapsuleReserve == legacy && state.CapsuleExperience == 4_208_191,
                    $"Privacy case {caseNumber} uses distinct owners and both nonzero target balances");
                That(AdventurePackets.Claims(state, catalog) > 0,
                    $"Privacy case {caseNumber} target remains entitled to real capsule claims");
                string before = Dump();
                await projection.OtherInformationAsync(viewerContext, target, target.Selected!.Id);
                byte[] otherBody = viewerSent.Last(row => row.Opcode == (ushort)CmdPacketType.REQUEST_ADVENTURE_INFO).Body;
                That(otherBody[0] == 1 && BitConverter.ToUInt16(otherBody, 1) == target.Selected.Id,
                    $"Privacy case {caseNumber} publishes a real cross-account acknowledged 1403");
                That(BitConverter.ToUInt64(otherBody, 19 + AdventurePackets.CapsuleOffset) == 0 &&
                    BitConverter.ToUInt32(otherBody, 19 + AdventurePackets.CapsuleOffset + 8) == 0,
                    $"Privacy case {caseNumber} public 1403 hides native and legacy gauge plus XP preview");
                That(Dump() == before,
                    $"Privacy case {caseNumber} public query changes no database table, balance, revision or ledger");
                await projection.InformationAsync(targetContext, ack: true);
                byte[] ownBody = targetSent.Last(row => row.Opcode == (ushort)CmdPacketType.REQUEST_ADVENTURE_INFO).Body;
                That(BitConverter.ToUInt64(ownBody, 19 + AdventurePackets.CapsuleOffset) == expected &&
                    BitConverter.ToUInt32(ownBody, 19 + AdventurePackets.CapsuleOffset + 8) == catalog.Capsule.GrantedExperience,
                    $"Privacy case {caseNumber} owner's actual 1403 still aggregates balances and shows claim XP");
                await projection.ProgressAsync(targetContext, target.Selected,
                    new AdventureProgressionCommit(state, 0), () => true);
                byte[] refresh = targetSent.Last(row => row.Opcode == (ushort)NotiPacketType.ADVENTURE_LV_EXP).Body;
                That(BitConverter.ToUInt64(refresh, 6 + 24) == expected &&
                    BitConverter.ToUInt32(refresh, 6 + 32) == catalog.Capsule.GrantedExperience,
                    $"Privacy case {caseNumber} owner's actual refresh still aggregates balances and shows claim XP");
                That(Dump() == before,
                    $"Privacy case {caseNumber} public/self information and refresh leave all DB data unchanged");
                var after = target.ReadAdventure(catalog, DateTimeOffset.UtcNow).State;
                That(after.LegacyCapsuleReserve == legacy && after.CapsuleExperience == state.CapsuleExperience &&
                    after.Revision == state.Revision && AdventurePackets.Claims(after, catalog) == AdventurePackets.Claims(state, catalog),
                    $"Privacy case {caseNumber} redaction is projection-only and cannot erase owner assets or claims");
            }
        }
        finally { TestFiles.DeleteDirectory(root, true); }
        Console.WriteLine($"PASS {Count - initial} dual-account capsule privacy assertions (real projection and sender, not live clients)");
    }
}
