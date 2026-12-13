using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;
using DfoServer.Network.Relay;

namespace DfoServer.Network.Projection;

internal static class PartyProjection
{
    public static void Notice(GameConnectionContext context, PartyNotice notice)
    {
        bool Guard() => notice.Recipient.Actor.IsCurrent() && (notice.Guard?.Invoke() ?? true);
        // 诊断用的入队顺序（接收者维度）：Publish 汇总为 party_delivery_order，线上据此核对
        // 是否 02… → 153 → 11 → 09 → 26。只记录投影实际入队的帧，不改变发送语义。
        void Post(NotiPacketType opcode, byte[] body, string action)
        {
            notice.Delivery?.Add((ushort)opcode);
            context.Sender.Post(0, (ushort)opcode, body, action, Guard);
        }
        void Actor(PublicCharacterSnapshot identity, string action = "party_actor") => Post(NotiPacketType.USERINFO,
            TownPackets.Actor(identity.Character, identity.PvpGrade, identity.Channel, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), identity.AdventureName,
                identity.Phase is SessionPhase.Dungeon or SessionPhase.Settlement ? ActorSceneState.Dungeon : ActorSceneState.Town,
                identity.PremiumPcRoom, returningAdventurerType: identity.ReturningAdventurerType, marriage: context.MarriageAppearance), action);
        if (notice.Kind == PartyNoticeKind.Joined && notice.Peer is { } member)
        {
            // 队员增补：先给接收者安装该成员的公开 Actor，随后才允许成员集合变化的四连。
            // 线上日志（2026-11-28 09:27:35）直接证明反序：加入者先收 153→11→9→26，之后才收 02；
            // 客户端 NOTI11 处理器 0x023CDD80 在 0x023CDE19 用 FindActor（0x02D90700）查本机角色表，
            // 查不到就把整项端点静默丢弃且不重问，队伍面板永久停在「连接中」。
            // 因此不能再用「服务端认为同屏」来省略 02：场索引只说明两人同场景，不能证明该连接的
            // 客户端仍持有该对象（切区清场/好友离场/重连都可能已丢）。客户端 02676E60 对同 UID
            // 的 USERINFO 复用现有对象，重复安装不会创建第二个角色。
            // 自己的对象由本人登录流程安装，这里不重投。
            if (!ReferenceEquals(member.Actor.Session, notice.Recipient.Actor.Session))
                Actor(member.Identity);
            return;
        }
        if (notice.Kind == PartyNoticeKind.SettlementCard && notice.Dungeon is { } dungeon)
        {
            if (context.Stop.IsCancellationRequested || context.PartyCardScene is not { } scene ||
                !ReferenceEquals(scene.Instance, dungeon) || !ReferenceEquals(context.Session.PartyDungeon, dungeon)) return;
            IReadOnlyList<DfoServer.Game.Dungeons.DungeonCardView?> cards = notice.CardEvent.IsDefault
                ? dungeon.CardSnapshot() : notice.CardEvent;
            var own = cards[scene.Receipt.PartySlot] ?? new DfoServer.Game.Dungeons.DungeonCardView(null, false, null) { Slot = scene.Receipt.PartySlot };
            bool Current() => Guard() && !context.Stop.IsCancellationRequested &&
                ReferenceEquals(context.Session.PartyDungeon, dungeon) && context.Session.CanPublishPartyCards(scene.Receipt) &&
                (notice.CardEvent.IsDefault ? dungeon.IsCardSnapshotCurrent(cards) : dungeon.CanPublishCardSnapshot(cards));
            // 官方翻牌后按最新全员牌面重投影 35（含翻牌席位牌面与黑钻附加行），随后再回 71 的选中结果；
            // 正文以本人首次 35（PartyCardScene.Body）为底，只替换 8 席的免费/黑钻牌面，不重建结果页其余字段。
            context.Sender.Post(0, (ushort)NotiPacketType.CLEAR_DUNGEON_REWARD,
                DungeonSettlementPackets.PartyCardReward(scene.Body, scene.Receipt.PartySlot, cards), "party_card_reward", Current);
            context.Sender.Post(1, (ushort)CmdPacketType.SELECT_CARD,
                DungeonSettlementPackets.CardSelected(own, cards), "party_card_selected", Current);
            return;
        }
        if (notice.Kind == PartyNoticeKind.Refused)
        {
            context.Sender.Post(1, (ushort)CmdPacketType.RESPONSE_PEER, PartyPackets.Failure(133), "party_refused", Guard);
            return;
        }
        if (notice.Kind is PartyNoticeKind.Invite or PartyNoticeKind.Accepted && notice.Peer is { } peer)
        {
            PartyInviteDisplay? display = notice.Kind == PartyNoticeKind.Invite
                ? notice.InviteDisplay ?? throw new InvalidOperationException("组队邀请缺少显示资料") : null;
            Actor(peer.Identity);
            Post(notice.Kind == PartyNoticeKind.Invite ? NotiPacketType.REQUEST_PEER : NotiPacketType.RESPONSE_PEER,
                PartyPackets.Peer(peer.Actor.Character.Id, 0, notice.PeerId, display), "party_peer");
        }
        else if (notice.Party is { } party)
        {
            var channel = party.Members[0].Identity.Channel;
            var members = party.Members.Select(m => (m.Slot, m.Actor.Character.Id)).ToArray();
            // 队伍面板HP/MP共用一个百分比字节：按发送时刻逐成员取实时角色的真实虚弱值（10–100），不再固定100。
            var now = DateTimeOffset.UtcNow;
            byte Stamina(PartyMember member) => StaminaRecoveryService.Percent(member.CurrentCharacter.Inventory, now);
            byte[] Realtime() => PartyPackets.Realtime(party.Members.Select(m =>
                (m.Actor.Character.Id, m.Slot, Stamina(m))).ToArray());
            if (notice.Kind == PartyNoticeKind.FrameChanged && notice.Peer is { } changed)
            {
                // 仓库回执不更新Data+488；先安装变化者，再由名册消费者重绘边框。
                // 不重发完整Player、血蓝、端点或主机，避免干扰正在进行的战斗与面板。
                // 远端慢队列不能因源角色移动或无关库存revision而吞掉唯一刷新；出队时读取最新不可变角色。
                bool actorPrepared = false;
                byte[]? PrepareActor()
                {
                    if (changed.Actor.Session.Selected is not { } current || current.Id != changed.Identity.Character.Id) return null;
                    var body = TownPackets.Actor(current, changed.Identity.PvpGrade, changed.Identity.Channel,
                            adventureName: changed.Identity.AdventureName,
                            sceneState: changed.Identity.Phase is SessionPhase.Dungeon or SessionPhase.Settlement
                                ? ActorSceneState.Dungeon : ActorSceneState.Town, premiumPcRoom: changed.Identity.PremiumPcRoom, returningAdventurerType: changed.Actor.Session.ReturningAdventurerType, marriage: context.MarriageAppearance);
                    actorPrepared = true;
                    return body;
                }
                context.Sender.PostPrepared(0, (ushort)NotiPacketType.USERINFO, 65520, PrepareActor,
                    "party_frame_actor", Guard, allowShorter: true);
                context.Sender.Post(0, (ushort)NotiPacketType.PARTY_INFO, PartyPackets.Members(party.Id, channel.ServerIndex,
                    checked((byte)channel.Number), members, party.Leader, party.Settings), "party_frame_members", () => actorPrepared && Guard());
                return;
            }
            if (notice.Kind == PartyNoticeKind.SceneChanged)
            {
                // 只恢复切区者的队伍栏；重复Actor会替换客户端成员引用并触发入队音效。
                // 官方组队换区（ref7 117.791/120.855/131.097、ref9 1190.389、到站 ref9 1121.679）统一为
                // 99 实时 → 0B 端点 → 09 名册 → 1A 主机：切区后客户端要靠 0B/1A 重接 P2P，
                // 只发 09+99 时双方会停在「连接中」并最终报网络冲突。
                // 客户端场景重建会销毁异区域队友的 Actor，而 NOTI11 在 FindActor 查不到时整项静默丢弃
                // （0x023CDE19）、不会重问；所以 0B 之前必须先把不在新场景的队友对象补回去。
                // 只有本次清场确实丢弃了 known（Forget / 到站重建）时才补 02：preserve 换区客户端仍持有对象，
                // 重投会重建成员对象并触发入队音效。同场景已有对象的不重投。
                if (notice.SceneActors)
                    foreach (var peerMember in party.Members)
                    {
                        if (ReferenceEquals(peerMember.Actor.Session, notice.Recipient.Actor.Session)) continue;
                        if (context.SharesTownScene?.Invoke(notice.Recipient.Actor.Character.Id, peerMember.Actor.Character.Id) == true) continue;
                        Actor(peerMember.Identity, "party_scene_actor");
                    }
                Post(NotiPacketType.PARTY_MEMBER_REALTIME_INFO, Realtime(),
                    notice.SceneRebind ? "party_scene_rebind_realtime" : "party_scene_realtime");
                Post(NotiPacketType.USER_UDP_IP_PORT, Endpoints(),
                    notice.SceneRebind ? "party_scene_rebind_endpoints" : "party_scene_endpoints");
                Post(NotiPacketType.PARTY_INFO, PartyPackets.Information(party.Id, channel.ServerIndex,
                    checked((byte)channel.Number), members, party.Leader, false, party.Settings),
                    notice.SceneRebind ? "party_scene_rebind_info" : "party_scene_info");
                Post(NotiPacketType.UDP_HOST, PartyPackets.Host(party.Leader),
                    notice.SceneRebind ? "party_scene_rebind_host" : "party_scene_host");
                return;
            }
            if (notice.Kind == PartyNoticeKind.LeaderChanged)
            {
                Post(NotiPacketType.UDP_HOST, PartyPackets.Host(party.Leader), "party_host");
                Post(NotiPacketType.PARTY_INFO, PartyPackets.Members(party.Id, channel.ServerIndex,
                    checked((byte)channel.Number), members, party.Leader, party.Settings), "party_leader_info");
                Post(NotiPacketType.PARTY_MEMBER_REALTIME_INFO, Realtime(), "party_leader_realtime");
                return;
            }
            if (notice.Kind == PartyNoticeKind.Updated && notice.Recipient.Actor.Session.PartyDungeon is not null)
            {
                // 副本中离队只更新名册，不能重建幸存者Actor或用城镇100%覆盖战斗血蓝。
                Post(NotiPacketType.PARTY_INFO, PartyPackets.Members(party.Id, channel.ServerIndex,
                    checked((byte)channel.Number), members, party.Leader, party.Settings), "party_dungeon_members");
                Post(NotiPacketType.UDP_HOST, PartyPackets.Host(party.Leader), "party_dungeon_members_host");
                return;
            }
            if (notice.Kind == PartyNoticeKind.Updated)
            {
                // 参考服建队/入队实测（refparty.txt 25.708/53.584）只有 99→0B→09→1A，**没有** 0002 USERINFO：
                // 补发的 Actor 会让客户端重建成员对象（宠物/外观回退），队伍事件只投影名册、端点、主机与实时血蓝。
                Post(NotiPacketType.PARTY_MEMBER_REALTIME_INFO,
                    Realtime(), "party_realtime");
            }
            byte[] Endpoints()
            {
                var rows = party.Members.Where(m => m.Actor.Session.PartyEndpoint is not null)
                    .Select(m => new PartyEndpointRow(m.Actor.Character.Id, m.Actor.Session.PartyEndpoint!, m.Actor.Session.PeerAccount,
                        Stamina(m))).ToArray();
                // 单人队伍不占用中转端口；两人及以上统一替换为服务器地址与该队共用端口，
                // Inner/Nat/Mtu保持原值，所有成员看到的中转端点相同。
                if (context.PartyRelay is { } relay && PartyRelayService.ShouldRelay(party.Members.Length))
                    rows = relay.Rewrite(PartyRelayGroup.Party(party.Id), rows, context.LocalAddress);
                return PartyPackets.Endpoints(rows);
            }
            if (notice.Kind is PartyNoticeKind.Updated or PartyNoticeKind.Endpoints)
            {
                // NOTI11 每一行都要求接收者本机角色表里已有该 Actor：同大区同频道的 02 才进本机角色表，
                // 跨频道只会进跨频道缓存，FindActor 查不到就让整项丢弃。这种接收者不发 11，
                // 避免制造「端点已下发、仍在连接中」的假象；跨区（同频道不同城镇/房间）不受影响，
                // 因为上面的 02 已按频道装入本机角色表。
                bool Resolvable(PartyMember candidate) => candidate.Identity.Channel == notice.Recipient.Identity.Channel;
                if (party.Members.All(Resolvable))
                    Post(NotiPacketType.USER_UDP_IP_PORT, Endpoints(), "party_endpoints");
            }
            if (notice.Kind == PartyNoticeKind.Endpoints) return;
            // 原生WALKOUT先按旧槽查Actor；清名册后再通知会静默。两帧共用原接收者守卫。
            if (notice.Kind == PartyNoticeKind.Removed && notice.RemovalReason == PartyRemovalReason.Kicked)
                Post(NotiPacketType.WALKOUT, PartyPackets.Kicked(notice.Recipient.Slot), "party_kicked");
            Post(NotiPacketType.PARTY_INFO, PartyPackets.Information(party.Id, channel.ServerIndex, checked((byte)channel.Number),
                party.Members.Select(m => (m.Slot, m.Actor.Character.Id)).ToArray(), party.Leader,
                notice.Kind == PartyNoticeKind.Removed, party.Settings), "party_info");
            if (notice.Kind == PartyNoticeKind.Updated && !context.PreySideSwitchMinimal)
            {
                // 官方建队/入队/成员增减始终是「153 全员实时 → 11 全员端点 → 09 action0 全量 → 26 主机」各一次：
                // 端点写在已有 Actor 上，不能再在名册后补第二遍（重复装槽会让面板闪烁/重复入队公告）。
                // 11 在此已由上面的 Updated 分支排在名册之前；02 USERINFO 由 Respond 的 Joined 通知先入队。
                Post(NotiPacketType.UDP_HOST, PartyPackets.Host(party.Leader), "party_host");
            }
        }
    }
}
