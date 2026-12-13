using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;

namespace DfoServer.Network.Projection;

// 团本通关后向整个服务器组播报（626）。引导团走团长连接的单点探测，其余走组广播。
internal sealed class RaidClearAnnouncementProjection(OnlineSessionDirectory online, ServerLog log)
{
    internal void Publish(RaidClearAnnouncement notice)
    {
        try
        {
            var body = RaidClearAnnouncementPackets.Body(notice.Kind, notice.TeamName, notice.LeaderName, notice.GuideRecipient is not null);
            int queued;
            if (notice.GuideRecipient is { } actor && online.FindConnectionByCharacterId(actor.Character) is { } connection &&
                connection.Session == actor.Session && connection.Session.CaptureServerBroadcastGuard(notice.Server) is { } current)
            {
                // 只对原会话的原角色投递；探测失败不算发出，避免把公告错投给同名新会话。
                queued = connection.GuardedProbe is { } probe &&
                    probe(626, body, "raid_clear_announcement", () => actor.IsCurrent && current()) ? 1 : 0;
            }
            else
            {
                queued = online.PostServerGroup(notice.Server, 626, body, "raid_clear_announcement", () => true);
            }
            log.Write("raid_clear_announcement", new
            {
                notice.Instance,
                notice.Event,
                notice.Kind,
                notice.Phase,
                notice.Server,
                Guide = notice.GuideRecipient is not null,
                Queued = queued
            });
        }
        catch (Exception ex)
        {
            log.Write("raid_clear_announcement_failed", new
            {
                notice.Instance,
                notice.Event,
                Reason = ex.GetType().Name,
                ex.Message
            });
        }
    }
}
