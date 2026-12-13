using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Game.Dungeons;

// 组队共享结算：成员各自上报，全员报告到齐后逐个走本人原结算事务，再统一发布结果页。
// 这个partial只保管「共同等待」状态；每名成员的报告仍冻结自己的Run、接取身份与结算回执。
internal sealed partial class PartyDungeonInstance
{
    // 剧情暂停：配对剧情(1)占用暂停位并阻止全团结算；其余演出只登记待恢复。
    // 类型0/2在有至少两名成员时由客户端本地收尾，不保证再发191恢复。
    const byte PairedStoryType = 1;
    readonly PartyDungeonSettlementWork?[] settlementReports = new PartyDungeonSettlementWork?[8];
    readonly byte[] storyPaused = new byte[8];
    readonly byte[] storyResumes = new byte[8];
    DungeonMap? storyMap;
    bool resultQueued;
    bool resultReleased;

    bool ResultReleased => Volatile.Read(ref resultReleased);
    // 已收报告但尚未发布完：此时禁止推进翻牌与过图。
    internal bool ResultPending => Volatile.Read(ref resultQueued) && !ResultReleased;

    // 组队剧情暂停/恢复由共享实例翻译成全团通知：暂停直接下发，恢复必须等全员都不再暂停。
    internal PartyDungeonNotice[] ReportStoryPause(GameSession session, FormalDungeonReceipt scene, byte state, byte type) =>
        Execute(current =>
        {
            var member = current.SingleOrDefault(candidate => ReferenceEquals(candidate.Actor.Session, session));
            if (member is null || !session.CanPublishNativeScene(scene) || state > 1 || type > 2) return [];
            SetStoryRoom(scene.Snapshot.CurrentMap);
            byte bit = (byte)(1 << type);
            if (state == 0)
            {
                if (type == PairedStoryType) storyPaused[member.Slot] |= bit;
                storyResumes[member.Slot] &= (byte)~bit;
                return StoryNotices(current, member.Actor.Character.Id, state, type).ToArray();
            }
            storyPaused[member.Slot] &= (byte)~bit;
            storyResumes[member.Slot] |= bit;
            return ReleaseStoryResumes(current);
        });

    // 换房即作废整套暂停/待恢复；同一张地图内不清，避免演出确认洗掉暂停位。
    void SetStoryRoom(DungeonMap? map)
    {
        if (map is null || storyMap != map)
        {
            storyMap = map;
            Array.Clear(storyPaused);
            Array.Clear(storyResumes);
        }
    }

    PartyDungeonNotice[] ReleaseStoryResumes(PartyMember[] current)
    {
        if (storyPaused.Any(bits => bits != 0)) return [];
        var notices = new List<PartyDungeonNotice>();
        // 以建立时的队伍快照遍历槽位：离场者已转成待恢复，仍要按槽位把恢复通知发给留下的人。
        foreach (var member in party.Members)
        {
            byte bits = storyResumes[member.Slot];
            storyResumes[member.Slot] = 0;
            for (byte type = 0; type <= 2; type++)
                if ((bits & (1 << type)) != 0)
                    notices.AddRange(StoryNotices(current, member.Actor.Character.Id, 1, type));
        }
        return notices.ToArray();
    }

    static IEnumerable<PartyDungeonNotice> StoryNotices(PartyMember[] current, ushort actor, byte state, byte type) =>
        current.Select(member => new PartyDungeonNotice(PartyDungeonNoticeKind.Pause, member, current,
            member.Actor.Session.CurrentFormalDungeonScene(), Peer: actor, State: state, Option: type));

    // 只登记报告；报告正文原样保留，提交与发布由 PartyDungeonProjection 在全员到齐后统一驱动。
    internal bool RecordSettlementReport(GameSession session, DungeonPlayReport report) => Execute(current =>
    {
        var member = current.SingleOrDefault(candidate => ReferenceEquals(candidate.Actor.Session, session));
        if (member is null) return false;
        if (session.CapturePartySettlementReport(report) is not { } identity || identity.InstanceId != Id) return false;
        if (settlementReports[member.Slot] is { } prior)
        {
            // 同成员同实例重复上报：只有正文完全一致才当作重放，否则拒绝覆盖已冻结的报告。
            if (prior.Member != member || prior.Result is not null && prior.Identity != identity) return false;
            if (prior.Identity == identity) return prior.Report.Body.AsSpan().SequenceEqual(report.Body);
        }
        if (ResultReleased) return false;
        settlementReports[member.Slot] = new(member, identity, report);
        Volatile.Write(ref resultQueued, true);
        return true;
    });

    // 全员报告都已就绪才返回；任一成员缺席或实例已变更即整体放弃本次结算。
    internal PartyDungeonSettlementWork[] ReadReadySettlement()
    {
        if (!ResultPending || !Members.Any(m => m.IsCurrent() && ReferenceEquals(m.Actor.Session.PartyDungeon, this))) return [];
        return Execute(ReadySettlement);
    }

    PartyDungeonSettlementWork[] ReadySettlement(PartyMember[] current)
    {
        if (ResultReleased || storyPaused.Any(bits => bits != 0) || pendingDeath is not null || pendingScene is not null ||
            current.Any(member => settlementReports[member.Slot] is not { } work || work.Member != member ||
                member.Actor.Session.CapturePartySettlementReport(work.Report) != work.Identity)) return [];
        return current.Select(member => settlementReports[member.Slot]!).ToArray();
    }

    // 每次只提交未完成的成员；失败只清本人报告，不把未通过业务检查的报告当作已结算。
    internal bool RecordSettlementCommit(PartyDungeonSettlementWork work, FormalDungeonSettlementResult? result) => Execute(current =>
    {
        int slot = work.Member.Slot;
        if (!current.Contains(work.Member) || !ReferenceEquals(settlementReports[slot], work)) return false;
        if (result?.Receipt is not { } receipt)
        {
            settlementReports[slot] = null;
            return false;
        }
        if (receipt.PartySlot != slot || receipt.Snapshot.Identity != work.Identity)
            throw new InvalidOperationException("组队结算回执不属于原成员报告");
        settlementReports[slot] = work with { Result = result };
        return true;
    });

    // 全员提交齐了才一次性置位 released 并交出结果；对外发布必须发生在释放之后。
    internal PartyDungeonSettlementWork[] ReleaseSettlement() => Execute(current =>
    {
        var ready = ReadySettlement(current);
        if (ready.Length == 0 || ready.Any(work => work.Result is null)) return [];
        Volatile.Write(ref resultReleased, true);
        foreach (var work in ready) settlementReports[work.Member.Slot] = work with { Result = null };
        return ready;
    });
}
