using DfoServer.Game.Guild;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers;

internal sealed class GuildRankingHandler(GuildRankingService ranking) : IGameCommandModule
{
    public void Register(GameCommandRegistry commands)
    {
        commands.Register(CmdPacketType.GET_JOINED_GUILD_RANKING_INFO, SummaryAsync, nameof(GuildRankingHandler));
        commands.Register(CmdPacketType.SEARCH_GUILD_RANKING, PageAsync, nameof(GuildRankingHandler));
    }

    async Task<CommandResult> SummaryAsync(GameConnectionContext context, Packet request)
    {
        if (context.Session.CaptureGuildManagement(false) is not { } actor) return CommandResult.Handled;
        var summary = GuildRankingRequests.TrySummary(request.Body, out _) ? ranking.Summary(actor) : null;
        await context.Reply(CmdPacketType.GET_JOINED_GUILD_RANKING_INFO,
            summary is null ? [0, 0, 0] : GuildRankingPackets.Summary(summary), "guild_ranking_summary", actor.IsCurrent);
        return CommandResult.Handled;
    }

    async Task<CommandResult> PageAsync(GameConnectionContext context, Packet request)
    {
        if (context.Session.CaptureGuildPanelQuery() is not { } query) return CommandResult.Handled;
        if (!GuildRankingRequests.TryPage(request.Body, out byte mode, out byte sort, out ushort page))
        {
            await context.Reply(CmdPacketType.SEARCH_GUILD_RANKING, [0, 0, 0], "guild_ranking_page", query.IsCurrent);
            return CommandResult.Handled;
        }
        var result = ranking.Page(mode, sort, page);
        // 参考服（tools/frames_guild.pkl）在登录/入城收到 `01 00 01 00` 固定 4B 后会回 1507：
        // 无公会时是 6B 空页 `01 01 0000 0000`，有公会时是 `01 01 0100 0100 + 76B 行`。
        // 02345830 的 mode1 分支随后调用 02DAEE30/02DAE900，把前三名写进客户端缓存并建 0x180 公会对象；
        // 这一支正是排行界面的数据源。曾因“登录闪退”把 mode1 全部静默，实测闪退另有原因（去掉本帧后仍闪退），
        // 结果排行界面永远停在“正在统计……”。这里恢复参考服应答；空页也按参考服原样下发。
        await context.Reply(CmdPacketType.SEARCH_GUILD_RANKING, GuildRankingPackets.Page(result),
            "guild_ranking_page", query.IsCurrent);
        return CommandResult.Handled;
    }
}
