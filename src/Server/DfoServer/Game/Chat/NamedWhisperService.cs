using DfoServer.Game.Session;

namespace DfoServer.Game.Chat;

internal sealed class NamedWhisperService(OnlineSessionDirectory online, DfoServer.Game.Social.ISocialStore store)
{
    public static ChatMessageType? ResponseType(byte type) => (ChatRequestType)type switch
    {
        ChatRequestType.Whisper => ChatMessageType.Whisper,
        // 冒险团私聊（64）与悄悄话同形：收方按 whisper 渲染。
        ChatRequestType.Named64 => ChatMessageType.Whisper,
        ChatRequestType.WhisperReply => ChatMessageType.WhisperReply,
        ChatRequestType.OneToOne or ChatRequestType.OneToOneReply => ChatMessageType.OneToOne,
        _ => null
    };

    // 冒险团私聊的发言人按参考服样本装饰成 `<冒险团名>角色名`。
    static string Speaker(string name, string adventure, bool decorated) =>
        !decorated || adventure.Length == 0 ? name : $"<{adventure}>{name}";

    public ChatDispatch Send(GameSession source, ChatSend request, byte[]? textBytes = null, byte[]? records = null)
    {
        var response = ResponseType(request.Type);
        if (response is null) return ChatDispatch.Rejected("unsupported-named-type");
        var actor = source.ChatOrigin(includeAdventureName: true);
        if (actor is null || request.TargetName is null) return ChatDispatch.Rejected("no-character");
        if (request.TargetServer != 0 && request.TargetServer != actor.Scene.Channel.ServerIndex)
            return new(false, 0, TargetOffline: true);
        var target = online.Snapshot().FirstOrDefault(row => row.Ready && row.Name == request.TargetName);
        if (target is null || online.Find(target.Account) is not { } session) return new(false, 0, TargetOffline: true);
        var peer = session.ChatOrigin(includeAdventureName: true);
        if (peer is null || peer.CharacterId != target.CharacterId) return new(false, 0, TargetOffline: true);
        if (peer.Scene.Channel.ServerIndex != actor.Scene.Channel.ServerIndex) return new(false, 0, TargetOffline: true);
        if (store.IsBlocked(target.CharacterId, actor.CharacterId)) return ChatDispatch.Rejected("blacklisted");
        bool decorated = (ChatRequestType)request.Type == ChatRequestType.Named64;
        string text = textBytes is null ? ChatText.Truncate(request.Text, out _) : "";
        var notice = new ChatNotice(ChatKind.Whisper, actor.CharacterId, actor.ChannelNumber)
        {
            Named = new(response.Value, 0, Speaker(actor.Name, actor.AdventureName, decorated),
                actor.Scene.Channel.ServerIndex, text)
            { AdventureName = Speaker(actor.Name, actor.AdventureName, decorated) },
            TextBytes = textBytes, ItemRecords = records,
            Origin = actor,
            Guard = () => (actor.IsCurrent?.Invoke() ?? false) && (peer.IsCurrent?.Invoke() ?? false)
        };
        bool delivered = session.TryDeliverChat(row => row.CharacterId == target.CharacterId, notice);
        if (!delivered) return new(false, 0, TargetOffline: true);
        // 参考服会给发送方回投一份：悄悄话用 0x3D(61)、名字格填对方；1vs1 用 36 并把会话对象填成对方。
        Echo(source, actor, peer, response.Value, text, textBytes, records, decorated);
        return new(true, 1);
    }

    void Echo(GameSession source, ChatOrigin actor, ChatOrigin peer, ChatMessageType response, string text,
        byte[]? textBytes, byte[]? records, bool decorated)
    {
        ChatMessageType? echoType = response switch
        {
            ChatMessageType.Whisper => ChatMessageType.WhisperEcho,
            ChatMessageType.OneToOne => ChatMessageType.OneToOne,
            _ => null
        };
        if (echoType is not { } mode) return;
        bool isEcho = mode == ChatMessageType.WhisperEcho;
        // 回投(61)名字格填「对方」，并按原消息是否冒险团私聊做同样装饰：
        // 参考服抓包 dnf95-capture-chat4.pcap 冒险团私聊的发方回投是 `3D 00 | <test2>test2 | 00 | text | <test2>test2`，
        // 即装饰的是对方（收消息方）的冒险团名；普通私聊则不带装饰。1vs1(36) 名字格与会话对象仍填发言人。
        string name = isEcho
            ? Speaker(peer.Name, peer.AdventureName, decorated)
            : Speaker(actor.Name, actor.AdventureName, decorated);
        var notice = new ChatNotice(ChatKind.Whisper, actor.CharacterId, actor.ChannelNumber)
        {
            Named = new(mode, 0, name, actor.Scene.Channel.ServerIndex, text)
            {
                AdventureName = name,
                SessionName = isEcho ? null : peer.Name
            },
            TextBytes = textBytes, ItemRecords = records,
            Origin = actor,
            Guard = () => (actor.IsCurrent?.Invoke() ?? false) && (peer.IsCurrent?.Invoke() ?? false)
        };
        source.TryDeliverChat(row => row.CharacterId == actor.CharacterId, notice);
    }
}
