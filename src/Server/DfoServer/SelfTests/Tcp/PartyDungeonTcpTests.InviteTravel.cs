using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Skills;
using DfoServer.GameWorld.Towns;
using DfoServer.Persistence;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class PartyDungeonTcpTests
{
    // 用户实测：A 邀请 B（B 在城镇）→ B 在城镇里换图两次 → A 打开好友列表 → B 同意邀请。
    // 回归点：
    // 1) 换图期间不得把仍在线的被邀请者推成离线（好友行保持真实频道）；
    // 2) 接受时必须按当前会话重新取双方身份，并先给每一方安装全部成员的公开 Actor（02），
    //    之后才发实时/端点/名册/主机；缺 02 时客户端队员槽绑定不到角色对象，
    //    表现就是邀请者看不到队员、被邀请者与队长报「网络冲突」。
    internal static async Task RunInviteAcrossTownTravelAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "party-invite-travel"), resources: resources);
        // 城镇 38/2 是组队夹具的常规落点；38/2 → 38/0 → 38/1 是 PVF 里有向门的真实换图路径。
        var position = new Location(38, 2, 1085, 249);
        int[] completed = [3145];
        var growth = SelfTestCatalogs.Growth(resources.Archive, resources.Learning);
        var repository = new CharacterRepository(fixture.Database);
        ushort[] ids = new ushort[2];
        for (int i = 0; i < 2; i++)
        {
            string account = "invitetravel" + i;
            using var owner = new AccountOwners().Acquire(account, () => { });
            var candidate = CharacterCreation.Prepare("Trav" + i, resources.Characters.Get(0), position, position, resources.Learning.Get);
            var learning = SkillPointLedger.Synchronize(0, 0, 95,
                candidate.InitialLearning with { Experience = growth.GetLevelStartExperience(95) }, resources.Learning);
            ids[i] = repository.Create(owner, candidate with
            {
                GrowType = 0, Level = 95, AcceptedStoryLevel = 95, InitialLearning = learning, CompletedQuests = completed
            }).Id;
        }
        // 角色好友 A→B 单向；关系在选角前落库，登录 273 按真实在线状态回放。
        fixture.Sql("INSERT INTO character_social_links(owner_id,target_id,kind,created,memo) VALUES($p0,$p1,0,$p2,'')", ids[0], ids[1], 0L);
        await fixture.StartAsync();
        using var alpha = Open(fixture, "invitetravel0");
        using var beta = Open(fixture, "invitetravel1");
        alpha.Select(prepared: true, resumeTown: true, room: false);
        beta.Select(prepared: true, resumeTown: true, room: false, presentTownPeers: [alpha.Id]);
        DrainAll(alpha); DrainAll(beta);
        That(U32(alpha.CharacterFriends, 4) == 1, "A 登录即持有角色好友一行");

        // 1. A 邀请 B。
        alpha.Send(10, Build(w => { w.Write(beta.Id); w.Write((byte)0); w.Write(0u); w.Write(new byte[6]); }));
        var invited = DrainAll(alpha);
        That(invited.Any(p => p is { Kind: 1, Opcode: 10, Body: [1] }), "A 邀请返回真实 ACK10");
        var betaInvited = DrainAll(beta);
        That(betaInvited.Any(p => p is { Kind: 0, Opcode: 2 }) && betaInvited.Any(p => p is { Kind: 0, Opcode: 7 }),
            "B 先安装邀请者 Actor 再收到邀请 NOTI7");

        // 2. B 在城镇里换图两次（38/2 → 38/0 → 38/1），A 留在 38/2。
        beta.Send(36, Area(38, 0, 622, 196, 38, 2, kind: 5));
        var betaMove1 = DrainAll(beta); var move1 = DrainAll(alpha);
        That(betaMove1.Any(p => p is { Kind: 0, Opcode: 23 }) && betaMove1.Any(p => p is { Kind: 0, Opcode: 24 }),
            "第一次换图本人收到真实 23/24");
        beta.Send(36, Area(38, 1, 450, 234, 38, 0));
        var betaMove2 = DrainAll(beta); var move2 = DrainAll(alpha);
        That(betaMove2.Any(p => p is { Kind: 0, Opcode: 23 }) && betaMove2.Any(p => p is { Kind: 0, Opcode: 24 }),
            "第二次换图本人收到真实 23/24");
        That(move1.Concat(move2).All(p => p is not { Kind: 0, Opcode: 274 }),
            "被邀请者在城镇换图两次期间不得向好友推送 274 离线事件");
        That(move1.Concat(move2).All(p => p is not { Kind: 0, Opcode: 273 } ||
            CharacterFriendChannels(p.Body).All(channel => channel != 0)),
            "换图期间不发带离线频道的 273 整表");

        // 3. A 打开好友列表：只回分组，不重投整表（不会被当成上下线事件）。
        alpha.Send(1684);
        var opened = DrainAll(alpha);
        That(opened.Length == 1 && opened[0] is { Kind: 0, Opcode: 1702 }, "打开好友列表只回 1702 分组");

        // 4. B 同意邀请：接受请求按当前会话复核，队伍成员的公开 Actor 必须先安装。
        beta.Send(11, Build(w => { w.Write(alpha.Id); w.Write((byte)0); w.Write(0u); }));
        var betaAccepted = DrainAll(beta);
        alpha.WaitForPendingData(2000, "A 应收到 B 同意的队伍投影");
        var accepted = DrainAll(alpha);
        That(Opcodes(betaAccepted) == "1:11,0:2,0:153,0:11,0:9,0:26",
            "异区域被邀请者先收队长 Actor(02)，再收一次 153/11/9/26 四连: " + Opcodes(betaAccepted));
        That(Opcodes(accepted) == "0:2,0:153,0:11,0:9,0:26,0:2,0:8",
            "邀请者同样先收异区域队员 Actor(02)，四连之后才是接受通知 02+08: " + Opcodes(accepted));
        var actors = accepted.Where(p => p is { Kind: 0, Opcode: 2 }).Take(1).Select(p => U16(p.Body, 121)).ToArray();
        That(actors.SequenceEqual([beta.Id]), "名册前的 Actor 帧是被邀请者的真实角色号");
        That(accepted.Where(p => p is { Kind: 0, Opcode: 2 }).Take(1).All(p => U16(p.Body, 1) == 1 && p.Body[4] == 10),
            "成员 Actor 使用真实频道号与本服大区，换图后不能退化成默认频道");
        var roster = Roster(accepted.Single(p => p is { Kind: 0, Opcode: 9 }).Body);
        That(roster.Action == 0 && roster.Leader == 0 &&
            roster.Members.Length == 2 && roster.Members.Contains(((byte)0, alpha.Id)) && roster.Members.Contains(((byte)1, beta.Id)),
            "接受后邀请者收到两人名册：队长槽 0、被邀请者槽 1，而不是只有队长一人");
        var betaRoster = Roster(betaAccepted.Single(p => p is { Kind: 0, Opcode: 9 }).Body);
        That(betaRoster.Members.Length == 2 && betaRoster.Members.Contains(((byte)0, alpha.Id)) &&
            betaRoster.Members.Contains(((byte)1, beta.Id)), "被邀请者拿到同一份两人名册");
        That(fixture.Query("SELECT count(*) FROM characters WHERE id IN ($p0,$p1)", alpha.Id, beta.Id) is [[2L]],
            "换图与接受邀请均不创建额外角色行");
        alpha.Barrier(); beta.Barrier();
    }

    // 273 正文：u32 子命令、u32 行数，行内 server:u8 + channel:u16。
    static ushort[] CharacterFriendChannels(byte[] body)
    {
        using var stream = new MemoryStream(body);
        using var reader = new BinaryReader(stream);
        reader.ReadUInt32();
        int count = checked((int)reader.ReadUInt32());
        var channels = new ushort[count];
        for (int i = 0; i < count; i++)
        {
            reader.ReadByte();
            channels[i] = reader.ReadUInt16();
            reader.ReadBytes(checked((int)reader.ReadUInt32()));
            reader.ReadBytes(1 + 4 + 1 + 1 + 4 + 1 + 1);
        }
        That(stream.Position == body.Length, "273 好友行完整消费");
        return channels;
    }

    static WirePacket[] DrainAll(TcpPeer peer)
    {
        peer.SendBarrier();
        var rows = new List<WirePacket>();
        for (int i = 0; i < 400; i++)
        {
            var packet = peer.Read();
            if (packet is { Kind: 1, Opcode: 1347 }) return rows.ToArray();
            rows.Add(packet);
        }
        throw new InvalidOperationException("FAIL 调试批量读取超过有界预算");
    }

    static string Opcodes(WirePacket[] rows) => string.Join(",", rows.Select(p => p.Kind + ":" + p.Opcode));
}
