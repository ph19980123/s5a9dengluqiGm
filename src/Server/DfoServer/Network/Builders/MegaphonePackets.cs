using System.Buffers.Binary;
using DfoServer.Game.Chat;
using DfoServer.Game.Adventure;
using DfoServer.Game.Characters;

namespace DfoServer.Network.Builders;

/// <summary>
/// 喇叭通道 <c>NOTI 0x0076 MEGAPHONE_MSG</c>：客户端「喇叭」页签里的一行 <c>str1 : str2</c>，
/// 包体均保留真实发言人和来源频道；118/type14由客户端选择官方显示名，不在服务端替换。
/// <para>
/// 正文：<c>[u8 type][u8 B][u8 C][u8 D][u16LE E][str1][str2][str3]</c>，
/// 每条str保留u32字节长度。023A3AE0按来源分组B、显示模式C、来源频道D、角色编号E读取；
/// type11对应道具36，type13对应道具37，type14是1120官方路径。str1是角色名，str2是正文。
/// </para>
/// <para>
/// str1/str2保留既有29/511字节截断及非空回退；str3是账号冒险团邀请目标，
/// 按现行命名合同完整编码为CP936最多32字节/16UTF16，不截断、不替代、不回退合法占位。
/// 空或未初始化/非法账号名写长度0；配套客户端两tag局部reader解耦窄字节/宽字符容量，
/// 空metadata经原非空菜单门不形成邀请目标，不将reader返回0误称整帧必丢。
/// </para>
/// <para>
/// 正式投递携带发送者的频道身份，不能以接收者频道或全0代替；来源与本机分组/频道匹配时客户端复用本地角色上下文。
/// </para>
/// </summary>
internal static class MegaphonePackets
{
    /// <summary>正文头长度：<c>[u8 type][u8 B][u8 C][u8 D][u16 E]</c>。</summary>
    public const int HeaderLength = 6;

    /// <summary>道具36的服务器喇叭类型，保留玩家发言人。</summary>
    public const byte ServerType = (byte)ChatMessageType.ServerMegaphone;

    /// <summary>道具37的频道喇叭类型，保留玩家发言人及来源频道。</summary>
    public const byte ChannelType = (byte)ChatMessageType.ChannelMegaphone;

    /// <summary>
    /// 粉色喇叭的 <c>0x0076</c> 显示线值 = <c>0x35</c>：同心喇叭(10002758)与倾慕喇叭(490703876)共用。
    /// <para>
    /// <b>颜色来源（两条插入链都存在，且都以 type 为唯一自变量）：</b>
    /// </para>
    /// <para>
    /// 1）同来源链（<c>0x23A3AE0</c> 判定 B==本机分组且 D==本机频道 → <c>0x23A3DFB</c> 调 <c>0x2E30280</c>
    /// →<c>0x2E2FB00</c>）：<c>0x2E300E3</c> 处
    /// <c>mov eax,[esi+0x18]; add eax,-0xb; cmp eax,0x31; jmp [byte表 0x2E30244]</c>，
    /// 落点 <c>0x2E300FC/0x2E30103/0x2E3010A/0x2E3010F</c>：
    /// 11/12/13/15/59/60→<c>0xFF00F0FF</c>（黄）、14→<c>0xFF1EFF96</c>、37→<c>-1</c>、
    /// <b>53(0x35)→<c>[0x5997168]</c>=<c>0xFFC56DF7</c>，按客户端 ABGR 约定(R=0xF7,G=0x6D,B=0xC5)即粉红</b>，
    /// 其余取 actor 色。
    /// </para>
    /// <para>
    /// 2）跨来源链（B/D 与本机不一致 → <c>0x23A3F4A</c> 调 <c>0x2E2CBC0</c> →<c>0x2E2C9E0</c>）：
    /// 颜色由 <c>0x2E1C4A0(type, 默认色)</c> 决定，字节表 <c>0x2E1C54C</c>、跳表 <c>0x2E1C510</c>：
    /// 11/12/13/15/59/60→<c>[0x643B868]</c>（可配置的“喇叭”色）、14→<c>[0x643B870]</c>、
    /// 50(0x32)→<c>[0x5997190]</c>=<c>0xFF0000FF</c>、<b>53(0x35)→<c>[0x5997168]</c>=粉</b>、
    /// 55/56→<c>[0x643B880]</c>、57/58→<c>0xFF18B0FF</c>，其余取传入默认色。
    /// </para>
    /// <para>
    /// <b>「喇叭」页签不是 type 白名单，粉色与页签不互斥。</b><c>0x23A3E18</c> 起那张
    /// <c>0x0B/0x0C/0x0D/0x0E/0x0F/0x1F/0x3B/0x3C</c> 表只是“<b>跨来源时允许显示的 type</b>”闸门，
    /// 而且它在 <c>0x23A3EFA</c> 另有一支 <c>cmp al,0x35</c> 专门放行 0x35（放行后仍以粉色进入
    /// <c>0x2E2CBC0</c>，与 0x0D 完全同一条插入链）。客户端自己的“喇叭类”字节表
    /// <c>0x2E2CB8C / 0x2E2C8AC / 0x2E2C96C / 0x2E2C9A8</c>（索引 type-0x0A，置 1 表示喇叭类）
    /// 把 <b>53(0x35) 与 13(0x0D) 同等标记为喇叭类</b>。真正决定“落在哪个页签”的是
    /// <c>0x2E2C180</c> 里 0 至 6 的页签循环：<c>0x2E2C437</c> 以
    /// <c>0x2E1B310(页签号, type)</c> 查窗口 <c>+0x2F0</c> 处 7×0x45 的
    /// <b>(页签×type) 显示过滤矩阵</b>（默认值在 <c>0x2E1B4B0</c>），返回 0 才跳过该页签。
    /// 该矩阵按 type 单独成列 —— <b>0x35 的列(53)与 0x0D 的列(13)彼此独立</b>，
    /// 所以“某个客户端里 0x0D 进喇叭而 0x35 只在普通”是该客户端过滤矩阵的取值，
    /// 不是 wire 互斥，服务端换 type 也就无法把 0x35 塞进喇叭列。
    /// </para>
    /// <para>
    /// <b>官服“粉色 + 喇叭页签 + Ch.xx”的成因：</b><c>Ch.NN</c> 前缀只由 <c>0x2E2C9E0</c>
    /// 用固定串 <c>0x50993FC</c> 拼出（<c>0x2E2CAA3</c>）；它只在<b>跨来源</b>时才有意义，
    /// 所以官服那一屏是“别的频道发来的 0x0076”。服务端只要把 B/D 填成发送者真实分组/频道，
    /// 异频道收件人自然走跨来源链，同时得到 <c>Ch.xx</c> 与粉色。单账号同频道永远看不到 Ch 行。
    /// </para>
    /// </summary>
    public const byte PinkType = (byte)ChatMessageType.SelectedMegaphone53;

    /// <summary><c>str1</c>（发言人）字节上限；客户端要求 <c>len &lt; 0x1E</c>，所以最多 29 字节。</summary>
    public const int SpeakerMaxBytes = 0x1E - 1;

    /// <summary><c>str2</c>（正文）字节上限；客户端要求 <c>len &lt; 0x200</c>，所以最多 511 字节。</summary>
    public const int TextMaxBytes = 0x200 - 1;

    /// <summary><c>str3</c>账号冒险团名的完整编码上限；另须满足16UTF16的现行命名合同。</summary>
    public const int TagMaxBytes = 32;

    // 只有发言人/正文沿用非空回退；目标串不能生成可命中另一账号的占位。
    const string SpeakerFallback = "?";
    const string TextFallback = " ";

    /// <summary>
    /// 玩家服务器/频道喇叭对应原生type11/13，GM1120独立对应官方type14，
    /// 同心喇叭与倾慕喇叭共用粉色线值0x35。
    /// 颜色由这一个字节唯一决定；页签归属另由客户端 <c>(页签×type)</c> 过滤矩阵决定，
    /// 两者不互斥，依据见 <see cref="PinkType"/>。
    /// 非喇叭种类直接抛出，避免静默按频道喇叭发出去。
    /// </summary>
    public static byte TypeOf(ChatKind kind) => kind switch
    {
        ChatKind.ServerMegaphone => ServerType,
        ChatKind.ChannelMegaphone => ChannelType,
        // 官方形态：粉色。页签归属由客户端 (页签×type) 过滤矩阵决定，换 line value 并不能移动页签，
        // 只会在换色（0x0D=黄）的同时仍受同一张矩阵的 13 列约束。依据见 PinkType 注释。
        ChatKind.CoupleMegaphone or ChatKind.AdmirationMegaphone => PinkType,
        ChatKind.OfficialMegaphone => (byte)ChatMessageType.Official1120Megaphone,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "只有喇叭种类有 0x0076 类型")
    };

    /// <summary>不提供账号冒险团名时目标为空，不以角色名或固定占位代替。</summary>
    public static byte[] Build(ChatKind kind, string speaker, string text) => Build(kind, speaker, text, null);

    public static byte[] Build(ChatKind kind, MegaphoneText message) => Build(kind, message.Speaker, message.Text,
        message.AdventureName, message.Channel.ServerIndex, message.Channel.Number, message.Actor);

    public static byte[] BuildBytes(ChatKind kind, MegaphoneText message, byte[] text) => Build(kind, message.Speaker,
        text.Length == 0 ? [(byte)' '] : text, message.AdventureName, message.Channel.ServerIndex, message.Channel.Number, message.Actor);

    /// <summary>
    /// 按种类构造一帧 <c>NOTI 0x0076</c> 正文；<paramref name="tag"/> 是完整账号冒险团名，
    /// 空或不合法时写空目标，不截断或替代。生产投递通过MegaphoneText携带owner快照。
    /// </summary>
    public static byte[] Build(ChatKind kind, string speaker, string text, string? tag,
        byte server = 0, byte channel = 0, ushort actor = 0) =>
        Build(kind, speaker, Encode(text, TextMaxBytes, TextFallback), tag, server, channel, actor);

    static byte[] Build(ChatKind kind, string speaker, byte[] textBytes, string? tag,
        byte server, byte channel, ushort actor)
    {
        byte[] speakerBytes = Encode(speaker, SpeakerMaxBytes, SpeakerFallback);
        byte[] tagBytes = EncodeAdventureTarget(tag);

        byte[] body = new byte[HeaderLength + 3 * sizeof(uint) + speakerBytes.Length + textBytes.Length + tagBytes.Length];
        body[0] = TypeOf(kind);
        // 023A3AE0依次读取来源分组、显示模式、来源频道及角色编号；不能用接收者频道或全0代替。
        body[1] = server;
        body[3] = channel;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4), actor);
        int offset = HeaderLength;
        offset = WriteString(body, offset, speakerBytes);
        offset = WriteString(body, offset, textBytes);
        WriteString(body, offset, tagBytes);
        return body;
    }

    /// <summary>
    /// 编码后的实际字节数（<c>type</c> 与两条串），供投递日志使用：
    /// 与 <see cref="Build(ChatKind,string,string)"/> 共用同一套截断/回退规则，日志不会与真实帧不一致。
    /// </summary>
    public static (byte Type, int SpeakerBytes, int TextBytes) Measure(ChatKind kind, string speaker, string text) =>
        (TypeOf(kind),
            Encode(speaker, SpeakerMaxBytes, SpeakerFallback).Length,
            Encode(text, TextMaxBytes, TextFallback).Length);

    /// <summary>邀请键必须完整满足现行冒险团命名合同；坏旧数据只失去目标，不生成截断别名。</summary>
    public static byte[] EncodeAdventureTarget(string? name)
    {
        if (name is null || !AdventureName.IsValid(name)) return [];
        byte[] bytes = CharacterName.Encoding.GetBytes(name);
        return bytes.Length <= TagMaxBytes && CharacterName.Encoding.GetString(bytes) == name ? bytes : [];
    }

    /// <summary>写一条 <c>u32LE 字节长度 + 字节</c>，返回下一段的偏移。</summary>
    static int WriteString(byte[] body, int offset, byte[] bytes)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(offset), (uint)bytes.Length);
        bytes.CopyTo(body, offset + sizeof(uint));
        return offset + sizeof(uint) + bytes.Length;
    }

    /// <summary>
    /// CP936 编码并按字节上限截断：截断走 <see cref="ChatText.Truncate(string,int,System.Text.Encoding,out bool)"/>
    /// 按字符边界回退；截空（首字符就是双字节汉字且上限只有 1 字节这类极端）时回退成单字节占位，保证 <c>len ≥ 1</c>。
    /// </summary>
    static byte[] Encode(string? value, int maxBytes, string fallback)
    {
        string kept = ChatText.Truncate(value ?? "", maxBytes, ChatText.Encoding, out _);
        return ChatText.Encoding.GetBytes(kept.Length == 0 ? fallback : kept);
    }
}
