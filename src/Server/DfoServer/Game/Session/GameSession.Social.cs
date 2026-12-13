using DfoServer.Game.Party;
using DfoServer.Game.Social;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    public Action<SocialView>? SocialNoticeArrived { get; set; }
    public Action<string, Func<bool>>? SocialAccountDeleted { get; set; }
    // 好友菜单要本机已装该玩家的端点+Actor：刷新列表时把在线好友的端点打包发下去。
    public Action<PartyEndpointRow[]>? SocialEndpointsArrived { get; set; }
    // 端点/选角/进城等"上线可见"的时机触发一次好友在线状态刷新。
    public Action? SocialPresenceOnline { get; set; }
    // 任何状态切换（进副本/回城/选图/结算）都要让好友看到最新在线状态。
    internal Action? SocialPresenceRefresh { get; set; }

    // 在源账号锁内固定身份；接收者发送泵只读失效标记，不能再取源账号锁。
    internal Func<bool> CaptureSocialPresenceGuard()
    {
        try
        {
            return owner.Execute(() =>
            {
                long epoch = SelectionEpoch;
                bool ready = Ready;
                ushort? character = Selected?.Id;
                return new Func<bool>(() => owner.IsCurrent && SelectionEpoch == epoch &&
                    Ready == ready && Selected?.Id == character);
            });
        }
        // 目录尚未清理的旧会话已离线；调用方仍须复核目录未被新会话替换。
        catch (InvalidOperationException) when (!owner.IsCurrent) { return () => !owner.IsCurrent; }
    }

    public SocialActor? CaptureSocialActor()
    {
        try
        {
            return owner.Execute(() => Ready && Selected is { } character
                ? new SocialActor(owner, this, character, SelectionEpoch) : null);
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return null; }
    }
}
