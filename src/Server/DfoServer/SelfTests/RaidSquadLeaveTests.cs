using System.Collections.Immutable;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Party;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Raids;
using DfoServer.GameWorld.Towns;
using DfoServer.Network.Builders;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

// P1 回归：开团后退队 / 单人队解散 / 重新邀请 / 分队自动分配 / 进图身份门禁。
// 夹具用真实 RaidRegistry + PartyService + GameSession（不加载 PVF、不监听端口、不写资产）。
// Handler 接线（13/14 通道、OnPartyFormed 挂钩、591 名册重投）由 anton-raid TCP 用例端到端覆盖；
// 端到端 16 进图需要真实 Battle/PVF（AntonRaidMapEntryTcpTests 级别），本文件只覆盖身份门禁。
internal static class RaidSquadLeaveTests
{
    public static void RunCore()
    {
        int before = Count;
        string root = Path.Combine(Path.GetTempPath(), "s5a9-raid-squad-leave-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        List<GameSession> sessions = [];
        List<AccountOwners.Lease> leases = [];
        try
        {
            var point = new Location(1, 0, 10, 10);
            var map = new TownMap("raid-squad.map", [new(new(0, 0, 20, 20), [], [])], [], false, []);
            var towns = new TownCatalog(new() { [(1, 0)] = new(1, 0, 1, [], [], [], point, map, [], []) },
                point, point, new(0, [], []), [], new Dictionary<uint, uint[]>());
            var owners = new AccountOwners();
            var repository = new CharacterRepository(Path.Combine(root, "game.db"));
            var raids = new RaidRegistry();
            var parties = new PartyService(repository, inviteAntiEvil: _ => 0);
            var settings = new PartySettings(0, "Party : 1", 4, uint.MaxValue, 5, 0, 0, 0, 0, 7);
            int serial = 0;

            // 安徒恩频道(0x17=23)走真实准入；prey=true 用普雷频道(0x32=50)只为构造非分队制团本的类型门禁用例。
            RaidActor Make(bool prey = false)
            {
                int index = serial++;
                var owner = owners.Acquire("raid-squad-" + index, () => { }); leases.Add(owner);
                if (repository.ListRoster(owner).Length == 0)
                    repository.Create(owner, new("RaidS" + index, point, point)
                    {
                        Level = prey ? (byte)95 : (byte)85,
                        CompletedQuests = prey ? [8935] : [12829, 3779]
                    });
                var session = new GameSession(repository, towns, owner,
                    entry: prey ? new(new(2, 42), 50, "[prey]") : new(new(2, 19), 23, "[raid]"));
                sessions.Add(session); session.Select(0); session.MarkReady();
                return session.CaptureRaidActor(raids)!;
            }

            RaidParty Recruit(RaidActor leader, byte type, int capacity, params RaidActor[] members)
            {
                That(raids.Create(leader, type, "squad", "squad"u8.ToArray(), capacity, 1) is not null, "合成夹具建团");
                foreach (var member in members)
                    That(raids.Invite(leader, member, 0) is not null && raids.Respond(member, leader.Character, true).Accepted,
                        "合成夹具沿真实招募加入攻坚队");
                return raids.Find(leader)!;
            }

            // 开战前由团长手动编队（开战后客户端没有按钮，服务端 Assign 也拒绝）。
            void Squads(RaidActor leader, params byte[] squads)
            {
                var party = raids.Find(leader)!;
                for (int at = 0; at < squads.Length; at++)
                    That(raids.Assign(leader, party.Members.OrderBy(member => member.Slot).ElementAt(at).Actor.Character, squads[at]) is not null,
                        "合成夹具开战前手动分队");
            }

            void Start(RaidActor leader, RaidActor[] members)
            {
                var raid = raids.Find(leader)!;
                var started = new RaidStarted(Guid.NewGuid(), DateTimeOffset.UtcNow,
                    raid.Members.Select(member => (member.Actor.Character, member.Slot, member.Squad)).ToImmutableArray());
                var result = leader.Owner.Execute(() => raids.CommitStart(leader, raid, [], new(1, 1),
                    () => (started, members.Select(member => member.Session.Selected!).ToImmutableArray(), Array.Empty<PartyNotice>())));
                That(result.Error == 0 && members.All(member => member.Session.StartedRaid is not null),
                    "合成开战提交成功，全团绑定 StartedRaid");
            }

            // 等价 Handler.OnPartyFormed：普通队伍成立(≥2人)后按官方规则分配分队；单人队不占号。
            PartySnapshot Form(RaidActor leader, params RaidActor[] joiners)
            {
                if (parties.Current(leader.Session) is null)
                    That(parties.SetInformation(leader.Session, 0, settings).Accepted, "合成夹具用12建立普通队伍");
                foreach (var joiner in joiners)
                    That(parties.Invite(leader.Session, joiner.Session, 0).Accepted &&
                        parties.Respond(joiner.Session, leader.Character, 0, true).Accepted, "合成夹具用10/11移交给普通队伍");
                var formed = parties.Current(leader.Session)!;
                if (formed.Members.Length >= 2)
                {
                    var anchor = formed.Members.Single(member => member.Slot == formed.Leader);
                    That(ReferenceEquals(anchor.Actor.Session, leader.Session), "普通队长仍是邀请者");
                    raids.AssignPartySquad(leader, anchor.Actor.Character.Id,
                        formed.Members.Select(member => member.Actor.Character.Id).ToArray());
                }
                return formed;
            }

            ushort SquadOf(RaidActor actor) =>
                raids.Find(actor)!.Members.Single(member => member.Actor.Character == actor.Character).Squad;
            ushort PartyIdOf(RaidActor actor) => parties.Current(actor.Session)?.Id ?? ushort.MaxValue;

            // ── 场景1：2人开团 → 各自退队 → 重邀 → 1队 ─────────────────────────────
            var a = Make(); var b = Make();
            Recruit(a, 0, 20, b);
            Squads(a, 1, 1);
            Start(a, [a, b]);
            Form(a, b);
            That(SquadOf(a) == 1 && SquadOf(b) == 1, "开团时两人同属1队");
            // 通用通道（raidTeamLeave=false）仍按原规则拒绝：只有新通道能在开战后退出。
            That(parties.Leave(a.Session).Error == 19 && parties.Current(a.Session) is { Members.Length: 2 },
                "未走放宽通道的通用退队在开战后仍回19，普通队伍不变");
            That(parties.Leave(a.Session, null, false, raidTeamLeave: true).Accepted,
                "开团后退队成功：普通队伍解散");
            That(parties.Current(a.Session) is null && raids.Find(a) is { Members.Length: 2 },
                "退队不动攻坚队席位，2人名册保留");
            That(raids.DetachSquad(a) is { } detachedA && !ReferenceEquals(detachedA.Before, detachedA.After) && SquadOf(a) == 0,
                "退队后 Squad 归零，名册 revision 推进");
            That(parties.Leave(b.Session, null, false, raidTeamLeave: true).Accepted && parties.Current(b.Session) is null &&
                raids.DetachSquad(b) is not null && SquadOf(b) == 0 && raids.Find(b)!.Members.Length == 2,
                "两人退队后团仍在(席位保留)，Squad 全部归零(团里没有任何分队)");
            That(SocialPackets.Ack(0).SequenceEqual(new byte[] { 1 }) &&
                SocialPackets.Ack(19).SequenceEqual(new byte[] { 0, 0x13, 0 }),
                "ACK13成功=01、失败=00 13 00（退队成功不写错误码）");
            That(parties.SetInformation(a.Session, 0, settings).Accepted && SquadOf(a) == 0,
                "退队后客户端用12建单人队，单人队不占分队号(D3)");
            var regrouped = Form(a, b);
            That(regrouped.Members.Length == 2 && ReferenceEquals(regrouped, parties.Current(b.Session)) &&
                PartyIdOf(a) == PartyIdOf(b),
                "退队后能被重新邀请并组队，双方拿到同一 PartyId");
            That(SquadOf(a) == 1 && SquadOf(b) == 1,
                "团里没有分队 → 新队伍落在1队，邀请者与被邀请者同分队");

            // ── 场景2：4人开团、1队已占用，两人另组 → 2队 ───────────────────────────
            var c = Make(); var d = Make(); var e = Make(); var f = Make();
            Recruit(c, 0, 20, d, e, f);
            Squads(c, 1, 1, 2, 2);
            Start(c, [c, d, e, f]);
            Form(c, d); Form(e, f);
            That(SquadOf(c) == 1 && SquadOf(d) == 1 && SquadOf(e) == 2 && SquadOf(f) == 2, "开团时1队{c,d}、2队{e,f}");
            That(parties.Leave(e.Session, null, false, true).Accepted && raids.DetachSquad(e) is not null &&
                parties.Leave(f.Session, null, false, true).Accepted && raids.DetachSquad(f) is not null &&
                SquadOf(e) == 0 && SquadOf(f) == 0, "2队两人退队后 Squad 归零");
            That(SquadOf(c) == 1 && SquadOf(d) == 1, "1队不被退队影响");
            Form(e, f);
            That(SquadOf(e) == 2 && SquadOf(f) == 2, "已有1队时两人另组 → 自动取2队，不抢1队空位");
            That(PartyIdOf(e) != PartyIdOf(c), "两支队普通队伍编号不同，不复用同一支队伍");

            // ── 场景3：邀请者已在1队 → 被邀请者并入1队（不取最小空号） ─────────────────
            That(parties.Leave(d.Session, null, false, true).Accepted && raids.DetachSquad(d) is not null && SquadOf(d) == 0,
                "1队第二名成员退队后 Squad 归零");
            That(parties.Leave(e.Session, null, false, true).Accepted && raids.DetachSquad(e) is not null && SquadOf(e) == 0,
                "2队成员退队后 Squad 归零（2队仍被另一人占用）");
            Form(c, e);
            That(SquadOf(c) == 1 && SquadOf(e) == 1 && parties.Current(c.Session) is { Members.Length: 2 },
                "邀请者已在1队 → 被邀请者加入1队，即使3/4/5队都是空号");

            // ── 场景4：邀请者在4队（单人队）→ 被邀请者加入4队 ─────────────────────────
            var g = Make(); var h = Make(); var i = Make();
            Recruit(g, 0, 20, h, i);
            Squads(g, 4, 0, 1);
            Start(g, [g, h, i]);
            That(parties.SetInformation(g.Session, 0, settings).Accepted, "4队成员先用12建单人队");
            Form(g, h);
            That(SquadOf(g) == 4 && SquadOf(h) == 4, "邀请者已在4队 → 被邀请者并入4队（优先分支，不取最小空号）");
            // 踢人(14)：队长踢掉刚并入的成员，被踢者同样清 Squad。
            var kickSlot = parties.Current(g.Session)!.Members.Single(member => member.Actor.Character.Id == h.Character).Slot;
            That(parties.Leave(g.Session, kickSlot, false, true).Accepted && parties.Current(h.Session) is null &&
                raids.DetachSquad(g, h.Character) is { } kicked && SquadOf(h) == 0 && SquadOf(g) == 4,
                "队长踢人后被踢者 Squad 归零、退出普通队伍，队长留在4队");

            // ── 场景5：单人队解散 ────────────────────────────────────────────────────
            That(parties.SetInformation(i.Session, 0, settings).Accepted && parties.Current(i.Session) is { Members.Length: 1 },
                "集成普通单人队");
            That(parties.Leave(i.Session, null, false, true).Accepted && parties.Current(i.Session) is null,
                "单人队可以解散：ACK成功、空队被删除");
            That(raids.DetachSquad(i) is not null && SquadOf(i) == 0 && raids.Find(i)!.Members.Length == 3,
                "解散单人队后攻坚队席位保留、Squad 归零");
            That(parties.Leave(i.Session, null, false, true).Error == 19 && raids.Find(i) is not null,
                "已无普通队伍时再发13回19，攻坚队席位仍保留");

            // ── 场景6（门禁部分）：进图身份仍是 Squad>0，分队上界没放宽 ────────────────
            That(!new RaidDungeonIdentity(Guid.NewGuid(), 0, 0, RaidKind.Anton).HasValidGroup,
                "未分队(Squad=0)不能进图：退队后单人进图就是被这条拒的（明确边界）");
            That(new RaidDungeonIdentity(Guid.NewGuid(), 0, 1, RaidKind.Anton).HasValidGroup &&
                new RaidDungeonIdentity(Guid.NewGuid(), 0, 5, RaidKind.Anton).HasValidGroup &&
                !new RaidDungeonIdentity(Guid.NewGuid(), 0, 6, RaidKind.Anton).HasValidGroup, "安徒恩进图分队仍为1..5");
            That(new RaidDungeonIdentity(Guid.NewGuid(), 0, 2, RaidKind.Luke).HasValidGroup &&
                !new RaidDungeonIdentity(Guid.NewGuid(), 0, 3, RaidKind.Luke).HasValidGroup, "卢克进图分队仍为1..2");

            // ── 场景7/8：超时空(2)/普雷(3) 不是分队制，退队/清Squad 一律不发生 ─────────
            var fiend = Make(true);
            Recruit(fiend, 2, 8);
            That(raids.Assign(fiend, fiend.Character, 1) is not null, "超时空开战前手动分队");
            Start(fiend, [fiend]);
            That(RaidTypes.SquadBased(raids.Find(fiend)!) == false && raids.DetachSquad(fiend) is null && SquadOf(fiend) == 1,
                "超时空(2)不是分队制：IsSquadRaidTeamLeave 为假 → 与未分队清理都不发生，名册不变");
            var prey = Make(true);
            Recruit(prey, 3, 12);
            That(raids.AssignPrey(prey, prey.Character, 11) is not null, "普雷开战前手动编队11");
            Start(prey, [prey]);
            That(RaidTypes.SquadBased(raids.Find(prey)!) == false && raids.DetachSquad(prey) is null &&
                raids.Find(prey)!.Members.Single().Squad == 1, "普雷(3)不是分队制：Squad 不变、无清理");
            That(RaidTypes.SquadBased((byte)0) && RaidTypes.SquadBased((byte)1) && !RaidTypes.SquadBased((byte)2) &&
                !RaidTypes.SquadBased((byte)3) && RaidTypes.SquadCount(20) == 5 && RaidTypes.SquadCount(8) == 2,
                "分队制门禁只覆盖安徒恩/卢克，分队数=容量/4取上整");
        }
        finally
        {
            foreach (var session in sessions) session.End();
            foreach (var lease in leases) lease.Dispose();
            TestFiles.DeleteDirectory(root, true);
        }
        Console.WriteLine($"PASS {Count - before} 开团后退队/重邀/自动分队/进图门禁合成断言");
    }
}
