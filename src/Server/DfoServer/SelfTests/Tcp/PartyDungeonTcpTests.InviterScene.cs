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
    // 用户实测（公网 035a0e6 仍复现）：A、B 在西海岸见面，A 邀请 B（B 不动）；
    // A 自己走门换图一次后再邀请 B → 客户端提示「队伍人员已满」；A 再换一张图 →
    // A 的好友/公会菜单把 B 画成离线样式（明明同一条线）。
    // 1) 组队：同一待处理邀请在邀请者换区后重发必须幂等成功，旧实现按整份 SocialActor
    //    值相等比较（换图会改位置/revision），于是落到 Reject(4)=「队伍人员已满」，
    //    邀请也永远不会再到 B。
    // 2) 同屏：普通城镇切区不能对本人发 USER_LEAVE(06)——客户端 023D1929 按 UID 删除 Actor
    //    并清队伍槽；旧实现在无队伍时用 Delete 清场，第一次换图后靠旧场景同伴补 02 恢复，
    //    第二张图没有旧场景同伴就不再补，好友/公会菜单于是退化成离线。
    internal static async Task RunInviterSceneReinviteAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "party-inviter-scene"), resources: resources);
        var position = new Location(38, 2, 1085, 249);
        int[] completed = [3145];
        var growth = SelfTestCatalogs.Growth(resources.Archive, resources.Learning);
        var repository = new CharacterRepository(fixture.Database);
        ushort[] ids = new ushort[2];
        for (int i = 0; i < 2; i++)
        {
            string account = "scenerev" + i;
            using var owner = new AccountOwners().Acquire(account, () => { });
            var candidate = CharacterCreation.Prepare("SRev" + i, resources.Characters.Get(0), position, position, resources.Learning.Get);
            var learning = SkillPointLedger.Synchronize(0, 0, 95,
                candidate.InitialLearning with { Experience = growth.GetLevelStartExperience(95) }, resources.Learning);
            ids[i] = repository.Create(owner, candidate with
            {
                GrowType = 0, Level = 95, AcceptedStoryLevel = 95, InitialLearning = learning, CompletedQuests = completed
            }).Id;
        }
        // 双向角色好友：A 看 B、B 看 A 都有一行 273。
        fixture.Sql("INSERT INTO character_social_links(owner_id,target_id,kind,created,memo) VALUES($p0,$p1,0,$p2,'')", ids[0], ids[1], 0L);
        fixture.Sql("INSERT INTO character_social_links(owner_id,target_id,kind,created,memo) VALUES($p0,$p1,0,$p2,'')", ids[1], ids[0], 0L);
        await fixture.StartAsync();
        using var alpha = Open(fixture, "scenerev0");
        using var beta = Open(fixture, "scenerev1");
        alpha.Select(prepared: true, resumeTown: true, room: false);
        beta.Select(prepared: true, resumeTown: true, room: false, presentTownPeers: [alpha.Id]);
        DrainScene(alpha); DrainScene(beta);

        // 1. A 邀请 B；B 留在西海岸，尚未接受。
        alpha.Send(10, Invite(beta.Id));
        That(DrainScene(alpha).Any(p => p is { Kind: 1, Opcode: 10, Body: [1] }), "A 首次邀请 B 返回真实成功");
        That(DrainScene(beta).Any(p => p is { Kind: 0, Opcode: 7 }), "B 收到邀请 NOTI7");

        // 2. A 自己走门换图一次（38/2 → 38/0）；B 不动。
        var (move1Alpha, move1Beta) = TravelTogether(alpha, beta, 38, 0, 622, 196, 38, 2);
        That(move1Beta.Any(p => p is { Kind: 0, Opcode: 23 } && U16(p.Body) == alpha.Id),
            "被邀请者收到邀请者新区域的 USER_AREA");

        // 3. A 再邀请 B：同一份待处理邀请重发必须幂等成功，不能被判成「队伍人员已满」。
        alpha.Send(10, Invite(beta.Id));
        var reinvite = DrainScene(alpha);
        That(reinvite.All(p => p is not { Kind: 1, Opcode: 10, Body: [0, 4, ..] }),
            "邀请者换图后重发同一邀请不能报「队伍人员已满」: " + Opcodes(reinvite));
        That(reinvite.Any(p => p is { Kind: 1, Opcode: 10, Body: [1] }),
            "邀请者换图后重发同一邀请幂等成功: " + Opcodes(reinvite));
        DrainScene(beta);

        // 4. A 再换一张图（38/0 → 38/2，换图第 2 次；第二张图的旧场景同样没有同伴）。
        var (move2Alpha, move2Beta) = TravelTogether(alpha, beta, 38, 2, 1085, 249, 38, 0);
        var moves = move1Alpha.Concat(move2Alpha).ToArray();
        That(moves.All(p => p is not { Kind: 0, Opcode: 6 } || U16(p.Body) != beta.Id),
            "普通城镇换图不得用 USER_LEAVE 删除好友/队友 Actor（客户端会按 UID 删除对象并清队伍槽）");
        That(move1Beta.Concat(move2Beta).All(p => p is not { Kind: 0, Opcode: 274 }),
            "换图期间不得向好友推送 274 离线事件");
        That(move1Beta.Concat(move2Beta).All(p => p is not { Kind: 0, Opcode: 273 } ||
            CharacterFriendChannels(p.Body).All(channel => channel != 0)),
            "换图期间不得下发带离线频道的 273 整表");
        // 服务端在线状态本身仍必须是同一条线（用户右键「跟随频道」看到的就是这个应答）。
        alpha.Send(806, UserChannel("SRev1"));
        var channel = DrainScene(alpha).Single(p => p is { Kind: 1, Opcode: 806 }).Body;
        int serverAt = 6 + checked((int)U32(channel, 2));
        That(channel.Length > serverAt + 2 && channel[serverAt] == 2 && channel[serverAt + 1] == 10,
            "换图两次后好友仍是同一条线的真实频道");

        // 5. B 接受换图前那份邀请：接受路径按当前会话复核身份后仍能成队。
        beta.Send(11, Accept(alpha.Id));
        alpha.WaitForPendingData(2000, "A 应收到 B 同意的队伍投影");
        var acceptedAlpha = DrainScene(alpha);
        var acceptedBeta = DrainScene(beta);
        var roster = Roster(acceptedAlpha.Single(p => p is { Kind: 0, Opcode: 9 }).Body);
        That(roster.Members.Length == 2 && roster.Members.Contains(((byte)0, alpha.Id)) &&
            roster.Members.Contains(((byte)1, beta.Id)), "换图后接受仍成两人队，名册不再只剩队长");
        That(Roster(acceptedBeta.Single(p => p is { Kind: 0, Opcode: 9 }).Body).Members.Length == 2,
            "被邀请者拿到同一份两人名册");

        // 6. 成队后 A 再换图（38/2 → 38/0）：切区名册必须仍是两人两槽（SceneChanged 不会重复加入成员）。
        var (move3Alpha, _) = TravelTogether(alpha, beta, 38, 0, 629, 196, 38, 2);
        var sceneRoster = Roster(move3Alpha.Last(p => p is { Kind: 0, Opcode: 9 }).Body);
        That(sceneRoster.Members.Length == 2 &&
            sceneRoster.Members.Select(m => m.Slot).Distinct().Count() == 2 &&
            sceneRoster.Members.Select(m => m.Actor).Distinct().Count() == 2,
            "成队后换图名册仍是两人两槽，没有重复成员或 Members 计数虚高");
        int syncAt = Array.FindLastIndex(move3Alpha, p => p is { Kind: 0, Opcode: 9 });
        That(syncAt > 1 && move3Alpha[syncAt - 2] is { Kind: 0, Opcode: 153 } &&
            move3Alpha[syncAt - 1] is { Kind: 0, Opcode: 11 } &&
            syncAt + 1 < move3Alpha.Length && move3Alpha[syncAt + 1] is { Kind: 0, Opcode: 26, Body: [0] },
            "普通城镇换区后按 153→11→9→26 重发四连，恢复切区者 P2P 端点与主机");

        // 7. 已成队后再邀请同一队友：同样不能报「队伍人员已满」。
        alpha.Send(10, Invite(beta.Id));
        var teammate = DrainScene(alpha);
        That(teammate.Any(p => p is { Kind: 1, Opcode: 10, Body: [1] }),
            "成队后重邀同一队友幂等成功: " + Opcodes(teammate));
        DrainScene(beta);
        alpha.Barrier(); beta.Barrier();
    }

    // 走门换图并收齐双方本次投影（不跳包，避免与屏障竞争）。
    static (WirePacket[] Mover, WirePacket[] Peer) TravelTogether(TcpPeer mover, TcpPeer peer, byte town, byte area,
        ushort x, ushort y, ushort previousTown, ushort previousArea)
    {
        mover.Send(36, Area(town, area, x, y, previousTown, previousArea, kind: 5));
        var moverRows = DrainScene(mover);
        var peerRows = DrainScene(peer);
        That(moverRows.Any(p => p is { Kind: 0, Opcode: 23 } && U16(p.Body) == mover.Id),
            "换图本人收到真实 USER_AREA");
        return (moverRows, peerRows);
    }

    static byte[] Invite(ushort target) => Build(w => { w.Write(target); w.Write((byte)0); w.Write(0u); w.Write(new byte[6]); });

    static byte[] Accept(ushort source) => Build(w => { w.Write(source); w.Write((byte)0); w.Write(0u); });

    // CMD806 实收形状：保留字节 + u32 长度清零段 + 目标角色名（服务端按偏移 5 读取）。
    static byte[] UserChannel(string name)
    {
        byte[] bytes = CharacterName.Encoding.GetBytes(name);
        return Build(w =>
        {
            w.Write((byte)2); w.Write(checked((ushort)bytes.Length)); w.Write((byte)0); w.Write((byte)0);
            w.Write(bytes);
        });
    }

    static WirePacket[] DrainScene(TcpPeer peer)
    {
        peer.SendBarrier();
        var rows = new List<WirePacket>();
        for (int i = 0; i < 400; i++)
        {
            var packet = peer.Read();
            if (packet is { Kind: 1, Opcode: 1347 }) return rows.ToArray();
            rows.Add(packet);
        }
        throw new InvalidOperationException("FAIL 组队通知超过有界预算");
    }
}
