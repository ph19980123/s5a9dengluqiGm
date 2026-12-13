using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DfoServer;
using DfoServer.Game.Accounts;
using DfoServer.Game.Adventure;
using DfoServer.Game.Auth;
using DfoServer.Game.Characters;
using DfoServer.GameWorld.Adventure;
using DfoServer.Network.Builders;
using DfoServer.Persistence;
using DfoServer.Testing;
using Microsoft.Data.Sqlite;
using PvfLib;


namespace MigrationValidation;
internal static class CapsuleDiagnostics
{
    public static async System.Threading.Tasks.Task Run(string[] args)
    {
        await System.Threading.Tasks.Task.CompletedTask;
string root = Path.GetFullPath(args[0]);
Directory.CreateDirectory(root);
Environment.SetEnvironmentVariable("TEMP", Path.Combine(root, "temp"));
Environment.SetEnvironmentVariable("TMP", Path.Combine(root, "temp"));
Directory.CreateDirectory(Path.Combine(root, "temp"));
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
Console.OutputEncoding = Encoding.UTF8;
var checks = new List<string>();
void Check(bool valid, string label) { if (!valid) throw new Exception(label); checks.Add(label); Console.WriteLine("PASS " + label); }
void Throws<T>(Action action, string label) where T : Exception
{
    try { action(); } catch (T) { Check(true,label); return; }
    throw new Exception("Did not reject: " + label);
}
string J(object? value) => JsonSerializer.Serialize(value);
string Sha(string p) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))).ToLowerInvariant();
using var pvf = PvfArchive.Open(args[1]);
var catalog = new AdventureCatalog(pvf);
if (args.Length >= 5 && args[2] == "--readback")
{
    string readbackPath=Path.GetFullPath(args[3]); string beforeHash=Sha(readbackPath);
    using var oldPvf=PvfArchive.Open(args[4]);
    Dictionary<string,int> Config(PvfArchive archive)
    {
        var sections=new PvfTokenDocument(archive.ReadTokens(AdventureCatalog.ResourcePath),archive.ResolveString).Sections;
        return new[]{"capsule need minimum exp","capsule max exp","capsule max count","capsule limit level min","capsule limit level max","capsule give exp"}
            .ToDictionary(k=>k,k=>sections.Single(s=>s.Name==k).Values.Single().Value);
    }
    var sourceConfig=Config(oldPvf); var targetConfig=Config(pvf);
    Check(sourceConfig["capsule need minimum exp"]*10L==(long)catalog.Capsule.GaugeExperience && sourceConfig["capsule give exp"]==catalog.Capsule.GrantedExperience,
        "Both actual PVFs prove the entire singleton claim cost/XP exactly 10x");
    using var ro=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=readbackPath,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());ro.Open();
    using var tx=ro.BeginTransaction(deferred:true);
    var read=typeof(CharacterRepository).GetMethod("ReadAdventureState",BindingFlags.Static|BindingFlags.NonPublic)!;
    var rows=new List<object>();
    foreach(string account in new[]{"collab_fixture_01","collab_fixture_02","collab_fixture_03","collab_fixture_04","collab_fixture_05","collab_fixture_06"})
    {
        var state=(AdventureState)read.Invoke(null,[ro,tx,account,catalog,new DateTimeOffset(2026,11,29,21,30,0,TimeSpan.FromHours(8))])!;
        Check(state.LegacyCapsuleReserve>0,"Explicitly migrated copy reads reserve through native reader "+account);
        using var query=ro.CreateCommand();query.Transaction=tx;query.CommandText="SELECT capsule_experience,legacy_capsule_reserve FROM account_adventures WHERE account=$account";query.Parameters.AddWithValue("$account",account);
        using var row=query.ExecuteReader();row.Read();
        rows.Add(new {account,nativeStored=row.GetInt64(0),reserveStored=row.GetInt64(1),nativeRead=state.CapsuleExperience,reserveRead=state.LegacyCapsuleReserve,
            displayed=LegacyCapsules.Display(state,catalog),claims=AdventurePackets.Claims(state,catalog)});
    }
    tx.Rollback();ro.Close();Check(Sha(readbackPath)==beforeHash,"Native readback is byte-exact read-only; no bootstrap or migration constructor");
    File.WriteAllText(Path.Combine(root,"candidate-readback.private.json"),JsonSerializer.Serialize(new{passed=true,dbSha256=beforeHash,assemblySha256=Sha(Assembly.GetExecutingAssembly().Location),
        sourcePvfSha256=Sha(args[4]),targetPvfSha256=Sha(args[1]),sourceConfig,targetConfig,rows,productionWrites=0,entryTests=0},new JsonSerializerOptions{WriteIndented=true}));
    return;
}
if (args.Length >= 3 && args[2] == "--privacy-only")
{
    int start = TestCheck.Count;
    await LegacyCapsulePrivacyTests.RunCoreAsync(catalog);
    File.WriteAllText(Path.Combine(root,"privacy-regression.private.json"),JsonSerializer.Serialize(new
    {
        passed=true,privacyChecks=TestCheck.Count-start,pvfSha256=Sha(args[1]),assemblySha256=Sha(Assembly.GetExecutingAssembly().Location),
        cases=new[]{"native+legacy above UI cap","native+legacy below UI cap"},
        public1403="gauge=0, XP preview=0",owner1403AndRefresh="aggregate and claim XP retained",database="all tables unchanged after each query",
        productionWrites=0,entryTests=0
    },new JsonSerializerOptions{WriteIndented=true}));
    return;
}
var learning = SelfTestCatalogs.SkillLearning(pvf);
var growth = SelfTestCatalogs.Growth(pvf, learning);
var service = new AdventureCapsuleService(catalog, growth);
var now = new DateTimeOffset(2026,11,29,21,30,0,TimeSpan.FromHours(8));
ulong cost = catalog.Capsule.GaugeExperience;
Check(cost == 116914950 && catalog.Capsule.GrantedExperience == 1000000 && catalog.Capsule.MinimumExperience == 11691495,
    "Target PVF capsule singleton cost/XP exactly matches verified 10x conversion");
var empty = AdventureState.Initial("native",now) with { CapsuleWeek=AdventurePeriod.CapsuleWeek(catalog,now) };
foreach (ulong native in new ulong[]{0,1,cost-1,cost,cost+1,catalog.CapsuleCapacity})
{
    var state = empty with { CapsuleExperience=native };
    Check(LegacyCapsules.Display(state,catalog)==native && AdventurePackets.Claims(state,catalog)==native/cost,
        "Zero reserve preserves native display/claims " + native);
    bool debit = LegacyCapsules.TryDebit(state,cost,out var after);
    Check(debit == (native>=cost) && after.LegacyCapsuleReserve==0 && after.CapsuleExperience==(native>=cost?native-cost:native),
        "Zero reserve preserves native debit " + native);
}
foreach (var pair in new (long Legacy, ulong Native)[]{(0,0),(1,0),((long)cost-1,0),((long)cost-1,1),((long)cost,0),((long)cost+1,7),(long.MaxValue,catalog.CapsuleCapacity)})
{
    var state=empty with { LegacyCapsuleReserve=pair.Legacy,CapsuleExperience=pair.Native };
    bool can = LegacyCapsules.TryDebit(state,cost,out var after);
    decimal total=(decimal)pair.Legacy+pair.Native;
    Check(can==(total>=cost) && (!can || (decimal)after.LegacyCapsuleReserve+after.CapsuleExperience==total-cost) &&
        (!can || after.CapsuleExperience==pair.Native-(cost-(ulong)Math.Min(pair.Legacy,(long)cost))),
        "Boundary debit conserves total and uses legacy first " + pair.Legacy + "/" + pair.Native);
    Check(LegacyCapsules.Display(state,catalog)==(ulong)Math.Min(total,catalog.CapsuleCapacity),
        "Bounded UI avoids overflow " + pair.Legacy + "/" + pair.Native);
}
Throws<InvalidDataException>(()=>LegacyCapsules.Display(empty with {LegacyCapsuleReserve=-1},catalog),"Negative reserve fails closed");
var huge=empty with {LegacyCapsuleReserve=10924130170,CapsuleExperience=4208191};
var next=AdventurePeriod.Apply(huge,catalog,now.AddDays(7));
Check(next.LegacyCapsuleReserve==huge.LegacyCapsuleReserve && next.CapsuleExperience==0,"Weekly reset clears only native, not uncapped reserve");
var gained=AdventureProgression.Advance(huge,0,123,catalog);
Check(gained.LegacyCapsuleReserve==huge.LegacyCapsuleReserve && gained.CapsuleExperience==huge.CapsuleExperience+123,"Native earning keeps legacy reserve unchanged");
var full=AdventureProgression.Advance(huge with {CapsuleExperience=catalog.CapsuleCapacity},0,123,catalog);
Check(full.CapsuleExperience==catalog.CapsuleCapacity && full.LegacyCapsuleReserve==huge.LegacyCapsuleReserve,"Native cap still applies separately");
var refresh=AdventurePackets.Refresh(1,huge,catalog);
var info=AdventurePackets.Information(1,new(huge,[]),catalog,[],1);
Check(BitConverter.ToUInt64(refresh,6+24)==catalog.CapsuleCapacity && BitConverter.ToUInt32(refresh,6+32)==catalog.Capsule.GrantedExperience &&
    BitConverter.ToUInt64(info,18+AdventurePackets.CapsuleOffset)==catalog.CapsuleCapacity,
    "Information and refresh packets expose capped aggregate, unchanged XP preview");

string dbPath=Path.Combine(root,"reserve-runtime.sqlite");
var repo=new CharacterRepository(dbPath,null,catalog,growth);
var auth=new AuthenticationService(new AuthenticationRepository(dbPath));
var owners=new AccountOwners();
foreach(string account in new[]{"collab_fixture_01","rollback","zero","overflow","native"}) auth.Create(account,"fixture-password");
using var owner=owners.Acquire("collab_fixture_01",()=>{});
byte level=checked((byte)Math.Max(catalog.Capsule.MinimumLevel,AdventureCredit.CountingLevel));
var actor=repo.Create(owner,new("ReserveActor",new(1,0,10,10),null)
{
    Level=level,DungeonState=CharacterDungeonState.NewOrdinary,
    InitialLearning=new(growth.GetLevelStartExperience(level),[new(0,10,0,[]),new(1,20,0,[])])
});
repo.InitializeAdventure(owner,catalog,now);
using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=dbPath,Pooling=false,ForeignKeys=true}.ToString());db.Open();
void Execute(string sql) {using var cmd=db.CreateCommand();cmd.CommandText=sql;cmd.ExecuteNonQuery();}
object? Query(string sql) {using var cmd=db.CreateCommand();cmd.CommandText=sql;return cmd.ExecuteScalar();}
string Dump()
{
    var tables=new List<string>();using(var q=db.CreateCommand()){q.CommandText="SELECT name FROM sqlite_schema WHERE type='table' ORDER BY name";using var r=q.ExecuteReader();while(r.Read())tables.Add(r.GetString(0));}
    var result=new List<object>();foreach(var table in tables){using var q=db.CreateCommand();q.CommandText="SELECT * FROM \""+table.Replace("\"","\"\"")+"\"";using var r=q.ExecuteReader();var rows=new List<string>();while(r.Read()){var values=new object[r.FieldCount];r.GetValues(values);rows.Add(J(values));}rows.Sort(StringComparer.Ordinal);result.Add(new{table,rows});}return J(result);
}
string AccountNativeRow()
{
    using var cmd=db.CreateCommand();cmd.CommandText="SELECT account,name,created_date,level,experience,remainder,capsule_experience,brave_experience,hex(points),month,name_initialized,capsule_week,login_streak_days,last_login_day,opening_experience,excluded_experience FROM account_adventures WHERE account='collab_fixture_01'";
    using var r=cmd.ExecuteReader();if(!r.Read())throw new Exception("Missing account");var a=new object[r.FieldCount];r.GetValues(a);return J(a);
}
Execute($"UPDATE account_adventures SET capsule_experience=4208191+321,capsule_week={AdventurePeriod.CapsuleWeek(catalog,now)} WHERE account='collab_fixture_01'");
string nativeBefore=AccountNativeRow();
var proof=new LegacyCapsuleCredit("legacy-go-production-cutover-20261129",new string('a',64),"dnf:10002",1092413017);
var credited=repo.CreditLegacyCapsules(owner,proof,catalog,now);
Check(credited.Credited && credited.State.LegacyCapsuleReserve==10924130170 && nativeBefore==AccountNativeRow(),
    "One-time credit preserves native 4208191 plus post-cutover increment and all original account fields");
long rev=Convert.ToInt64(Query("SELECT revision FROM account_adventures WHERE account='collab_fixture_01'"));
Check(!repo.CreditLegacyCapsules(owner,proof,catalog,now).Credited && Convert.ToInt64(Query("SELECT revision FROM account_adventures WHERE account='collab_fixture_01'"))==rev,
    "Same source proof is exact idempotent no-op");
// Force the two real readers and the shared balance writer repeatedly, as shop/expedition/ledger paths do.
const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Static;
var readState=typeof(CharacterRepository).GetMethod("ReadAdventureState",flags)!;
var writeBalances=typeof(CharacterRepository).GetMethod("WriteAdventureBalances",flags)!;
for(int i=0;i<5;i++)
{
    var snap=repo.ReadAdventure(owner,catalog,now);
    using var tx=db.BeginTransaction();
    var state=(AdventureState)readState.Invoke(null,[db,tx,"collab_fixture_01",catalog,now])!;
    Check(state.LegacyCapsuleReserve==10924130170 && snap.State.LegacyCapsuleReserve==state.LegacyCapsuleReserve,"Both readers keep reserve iteration "+i);
    writeBalances.Invoke(null,[db,tx,"collab_fixture_01",state,state,catalog]);tx.Commit();
}
Check(Convert.ToInt64(Query("SELECT legacy_capsule_reserve FROM account_adventures WHERE account='collab_fixture_01'"))==10924130170 && AccountNativeRow()==nativeBefore,
    "Repeated shared balance writes never lose reserve or native increment");
var beforeClaim=repo.ReadAdventure(owner,catalog,now);var plan=service.Claim(beforeClaim,actor).Plan!;
Check(plan.After.LegacyCapsuleReserve==10924130170-(long)cost && plan.After.CapsuleExperience==4208512,"Large reserve claim chooses legacy only");
string beforeRollback=Dump();
Execute("CREATE TRIGGER fail_reserve_claim BEFORE INSERT ON account_adventure_receipts BEGIN SELECT RAISE(ABORT,'late claim'); END");
Throws<SqliteException>(()=>repo.CommitAdventureCapsule(owner,plan,catalog,now),"Late claim failure throws");
Check(Dump()==beforeRollback,"Late claim failure rolls back every table including XP, dual balances, skills and revisions");
Execute("DROP TRIGGER fail_reserve_claim");
var committed=repo.CommitAdventureCapsule(owner,plan,catalog,now);actor=committed.Character;
Check(committed.Snapshot.State.LegacyCapsuleReserve==plan.After.LegacyCapsuleReserve && committed.Snapshot.State.CapsuleExperience==4208512 &&
    actor.Learning.Experience-plan.Expected.Learning.Experience==1000000 && committed.Snapshot.State.ExcludedExperience==1000000,
    "Legacy claim atomically grants identical XP and excluded-ledger side effects");
Throws<InvalidOperationException>(()=>repo.CommitAdventureCapsule(owner,plan,catalog,now),"Committed stale plan cannot pay twice");
// Mixed boundary and malicious non-legacy-first plan.
Execute($"UPDATE account_adventures SET legacy_capsule_reserve={cost-20},capsule_experience=25,revision=revision+1 WHERE account='collab_fixture_01'");
var mixedBefore=repo.ReadAdventure(owner,catalog,now);var mixed=service.Claim(mixedBefore,actor).Plan!;
Check(mixed.After.LegacyCapsuleReserve==0 && mixed.After.CapsuleExperience==5,"Mixed claim spends last legacy remainder then exactly required native units");
var tampered=mixed with {After=mixed.After with {LegacyCapsuleReserve=1,CapsuleExperience=4}};
Throws<InvalidDataException>(()=>repo.CommitAdventureCapsule(owner,tampered,catalog,now),"Equal-total but wrong priority debit rejected");
var mixedCommit=repo.CommitAdventureCapsule(owner,mixed,catalog,now);actor=mixedCommit.Character;
Check(mixedCommit.Snapshot.State.LegacyCapsuleReserve==0 && mixedCommit.Snapshot.State.CapsuleExperience==5,"Mixed claim persists exact residual");
// After real consumption to zero, the permanent proof prevents any recredit.
string drained=Dump();
Check(!repo.CreditLegacyCapsules(owner,proof,catalog,now).Credited && Dump()==drained,"Consumed-to-zero reserve does not resurrect on migration rerun");
Execute("UPDATE account_adventures SET capsule_experience=0 WHERE account='collab_fixture_01'");
Check(service.Claim(repo.ReadAdventure(owner,catalog,now),actor).Error==3,"Both balances zero retains native insufficient-balance error");
Throws<InvalidDataException>(()=>repo.CreditLegacyCapsules(owner,proof with {SourceSha256=new string('b',64)},catalog,now),"Repacked source snapshot cannot recredit same namespace/account");
Throws<InvalidDataException>(()=>repo.CreditLegacyCapsules(owner,proof with {SourceNamespace="another"},catalog,now),"Same source SHA/account cannot recredit under another namespace");
Throws<InvalidDataException>(()=>repo.CreditLegacyCapsules(owner,proof with {SourceExperience=proof.SourceExperience+1},catalog,now),"Conflicting raw proof cannot overwrite permanent credit");
Throws<SqliteException>(()=>Execute("DELETE FROM account_legacy_capsule_credits"),"Permanent proof cannot be deleted");
Throws<SqliteException>(()=>Execute("UPDATE account_legacy_capsule_credits SET source_experience=0"),"Permanent proof cannot be modified");
// Credit itself must roll back when permanent ledger persistence fails late.
using var rollbackOwner=owners.Acquire("rollback",()=>{});repo.InitializeAdventure(rollbackOwner,catalog,now);
string creditBefore=Dump();
Execute("CREATE TRIGGER fail_reserve_credit BEFORE INSERT ON account_legacy_capsule_credits BEGIN SELECT RAISE(ABORT,'late credit'); END");
Throws<SqliteException>(()=>repo.CreditLegacyCapsules(rollbackOwner,proof with {SourceAccount="dnf:rollback",SourceSha256=new string('c',64)},catalog,now),"Late credit ledger failure throws");
Check(Dump()==creditBefore,"Late credit failure rolls back reserve and revision across all tables");
Execute("DROP TRIGGER fail_reserve_credit");
// Weekly projection must not destroy reserve during normal shared balance writes.
Execute($"UPDATE account_adventures SET legacy_capsule_reserve=9876543210,capsule_experience=4208191,capsule_week={AdventurePeriod.CapsuleWeek(catalog,now.AddDays(-7))} WHERE account='rollback'");
var weekly=repo.ReadAdventure(rollbackOwner,catalog,now).State;
Check(weekly.LegacyCapsuleReserve==9876543210 && weekly.CapsuleExperience==0,"Repository projects weekly reset of native only");
using(var tx=db.BeginTransaction()){writeBalances.Invoke(null,[db,tx,"rollback",weekly,weekly,catalog]);tx.Commit();}
Check(Convert.ToInt64(Query("SELECT legacy_capsule_reserve FROM account_adventures WHERE account='rollback'"))==9876543210 &&
    Convert.ToInt64(Query("SELECT capsule_experience FROM account_adventures WHERE account='rollback'"))==0,"Weekly reset persists without erasing reserve");
using var overflowOwner=owners.Acquire("overflow",()=>{});repo.InitializeAdventure(overflowOwner,catalog,now);
Throws<OverflowException>(()=>repo.CreditLegacyCapsules(overflowOwner,proof with {SourceAccount="overflow",SourceExperience=long.MaxValue},catalog,now),"Credit multiplication overflow rejected");
Execute("UPDATE account_adventures SET legacy_capsule_reserve=9223372036854775807 WHERE account='overflow'");
Throws<OverflowException>(()=>repo.CreditLegacyCapsules(overflowOwner,proof with {SourceAccount="overflow",SourceExperience=1},catalog,now),"Credit addition overflow rejected");
using var zeroOwner=owners.Acquire("zero",()=>{});repo.InitializeAdventure(zeroOwner,catalog,now);
var zeroProof=proof with {SourceAccount="zero",SourceExperience=0};
Check(repo.CreditLegacyCapsules(zeroOwner,zeroProof,catalog,now).Credited && !repo.CreditLegacyCapsules(zeroOwner,zeroProof,catalog,now).Credited &&
    repo.ReadAdventure(zeroOwner,catalog,now).State.LegacyCapsuleReserve==0,"Zero source credit is permanently recorded once without granting value");
using var nativeOwner=owners.Acquire("native",()=>{});repo.InitializeAdventure(nativeOwner,catalog,now);
Check(repo.ReadAdventure(nativeOwner,catalog,now).State.LegacyCapsuleReserve==0 && Convert.ToInt64(Query("SELECT count(*) FROM account_legacy_capsule_credits WHERE account='native'"))==0,
    "Non-migrated account keeps default zero reserve and no migration ledger");
Check(Query("PRAGMA integrity_check") is "ok" && Query("SELECT count(*) FROM pragma_foreign_key_check") is 0L,"Runtime fixture integrity/FK checks pass");

// Existing untouched tests cover native-only protocol, resource claim, shared ledger and shop behavior.
int originalStart=TestCheck.Count;
AdventureCoreTests.RunCore();
AdventureProgressionTests.RunCore();
AdventureShopTests.RunCore();
AdventureCapsuleTests.RunResources(pvf, learning, catalog);
AdventureLedgerTests.Run(pvf);
await AdventurePublicationTests.RunCoreAsync();
await LegacyCapsulePrivacyTests.RunCoreAsync(catalog);
int originalCount=TestCheck.Count-originalStart;
Check(originalCount>0,"Existing native-only regression suites all pass");
var receipt=new {passed=true,customChecks=checks.Count,existingNativeChecks=originalCount,checks,pvfSha256=Sha(args[1]),assemblySha256=Sha(Assembly.GetExecutingAssembly().Location),schemaVersion=Query("PRAGMA user_version"),runtimeDatabase=dbPath,productionWrites=0,entryTests=0,
    note="Isolated candidate build; no deployed assembly or pinned 219 baseline was modified. Test fixture manipulation is not a production migration."};
File.WriteAllText(Path.Combine(root,"native-regression.private.json"),JsonSerializer.Serialize(receipt,new JsonSerializerOptions{WriteIndented=true}));
Console.WriteLine(J(new{passed=true,customChecks=checks.Count,existingNativeChecks=originalCount}));

    }
}
