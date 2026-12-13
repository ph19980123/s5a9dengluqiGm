using System.Threading.Channels;
using DfoServer.Game.Party;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Towns;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Protocol;
using DfoServer.Network.Parsers;

namespace DfoServer.Network.Projection;

// 只保存本连接成功写出的列表基线；队伍及在线身份仍由PartyService和Session持有。
internal sealed class PartyDirectoryProjection : IAsyncDisposable
{
    readonly GameConnectionContext context;
    readonly PartyService parties;
    readonly TownCatalog towns;
    readonly ServerLog log;
    readonly Channel<bool> pending = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    readonly CancellationTokenSource stop;
    readonly Task worker;
    long version;
    sealed record QueryState(PartyDirectoryQuery Query, long Epoch);
    QueryState? queryState;

    public PartyDirectoryProjection(GameConnectionContext context, PartyService parties, TownCatalog towns, ServerLog log)
    {
        this.context = context; this.parties = parties; this.towns = towns; this.log = log;
        stop = CancellationTokenSource.CreateLinkedTokenSource(context.Stop);
        parties.Changed += Request;
        worker = RunAsync();
    }
    public void Request()
    {
        Interlocked.Increment(ref version);
        pending.Writer.TryWrite(true);
    }
    public void Query(PartyDirectoryQuery query)
    {
        Volatile.Write(ref queryState, new(query, context.Session.SelectionEpoch));
        Request();
    }
    TownScene Scene(PublicCharacterSnapshot identity) => towns.Scene(identity.Character.Position,
        identity.Character.CompletedQuests.ToHashSet());

    async Task RunAsync()
    {
        try
        {
            await foreach (bool _ in pending.Reader.ReadAllAsync(stop.Token))
            {
                long requested = Volatile.Read(ref version);
                var session = context.Session;
                var actor = session.CaptureSocialActor();
                var identity = actor is null ? null : session.PublicCharacter(actor.Character.Id);
                if (identity is null || identity.Phase != SessionPhase.Town) continue;
                var scene = Scene(identity);
                long epoch = context.Sender.Epoch;
                var all = parties.Snapshot();
                var own = all.FirstOrDefault(p => p.Members.Any(m => ReferenceEquals(m.Actor.Session, session) && m.IsCurrent()));
                bool Guard() => actor!.IsCurrent() && session.Phase == SessionPhase.Town && context.Sender.Epoch == epoch &&
                    requested == Volatile.Read(ref version) && !stop.IsCancellationRequested;
                var active = Volatile.Read(ref queryState);
                if (active is not null && active.Epoch == actor!.Epoch)
                {
                    // J面板发现范围为同频道；不能沿用城镇同屏实体的场景门禁。
                    var candidates = all.Where(p =>
                    {
                        var leader = p.Members.Single(m => m.Slot == p.Leader);
                        var target = leader.Actor.Session.PublicCharacter(leader.Actor.Character.Id);
                        return p.Settings.DirectoryVisible && target is { Phase: SessionPhase.Town } && target.Channel == identity.Channel &&
                            parties.IsCurrent(p) &&
                            // 普通频道无队伍时原生默认查询实收kind6，也应列出kind0普通队伍。
                            (p.Settings.Kind == active.Query.Kind || active.Query.Kind == 6 && p.Settings.Kind == 0) &&
                            (!active.Query.Recruiting || p.Members.Length < p.Settings.Capacity) &&
                            (active.Query.Keyword.Length == 0 || p.Settings.Title.Contains(active.Query.Keyword, StringComparison.OrdinalIgnoreCase) ||
                             target.Character.Name.Contains(active.Query.Keyword, StringComparison.OrdinalIgnoreCase));
                    }).OrderBy(p => p.Id).ToArray();
                    // 014636B0每次查询重置本地页槽为0；01463B54按包内序号绘制三页缓存。
                    var rows = candidates.Skip(active.Query.Page * 10).Take(30).ToArray();
                    var members = rows.SelectMany(p => p.Members).DistinctBy(m => m.Actor.Character.Id)
                        .Select(m => m.Actor.Session.PublicCharacter(m.Actor.Character.Id)).ToArray();
                    if (members.Any(m => m is null || m.Channel != identity.Channel)) continue;
                    bool QueryGuard() => Guard() &&
                        ReferenceEquals(active, Volatile.Read(ref queryState)) && rows.All(parties.IsCurrent) &&
                        members.All(m => m!.IsCurrent());
                    foreach (var member in members)
                        if (Scene(member!) != scene && (own is null || own.Members.All(m => m.Actor.Character.Id != member!.Character.Id)))
                            // 异区目录补齐公开资料；本队成员已安装，不能借查询重建引用。
                            await context.Notify(NotiPacketType.USERINFO, TownPackets.Actor(member!.Character, member.PvpGrade, member.Channel,
                                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), member.AdventureName,
                                member.Phase == SessionPhase.Town ? ActorSceneState.Town : ActorSceneState.Dungeon,
                                member.PremiumPcRoom, returningAdventurerType: member.ReturningAdventurerType, marriage: context.MarriageAppearance), "party_directory_actor", QueryGuard);
                    await context.Notify(NotiPacketType.PARTY_INFO, PartyPackets.Directory(identity.Channel.ServerIndex,
                        checked((byte)identity.Channel.Number), rows, candidates.Length), "party_directory_query",
                        QueryGuard);
                    continue;
                }
                // 只保留本人主动查询（J面板）的目录应答。曾按“同场景自动广播”把别人的队伍名册
                // （NOTI9）投给非队员：队伍设置一变就在同区域玩家的切区帧里多出一帧，且离开该区域
                // 还要再补一帧 removed。参考服切区实测（refload-23101 换区只有 06/23/24/02/23）
                // 不含 NOTI9，故删除该自动广播；显式查询路径保持不变。
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            if (!stop.IsCancellationRequested)
            {
                log.Write("party_directory_failed", new { Connection = context.Id, Message = error.Message });
                context.Disconnect();
            }
        }
    }
    public async ValueTask DisposeAsync()
    {
        parties.Changed -= Request;
        stop.Cancel();
        pending.Writer.TryComplete();
        await worker;
        stop.Dispose();
    }
}
