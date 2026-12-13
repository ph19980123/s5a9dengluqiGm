namespace DfoServer.Network.Relay;

// 端口池按用途分区，避免队伍ID与决斗房间ID同为ushort时互相覆盖。
internal enum PartyRelayScope : byte
{
    Party = 1,
    Arena = 2
}

internal readonly record struct PartyRelayGroup(PartyRelayScope Scope, ushort Id)
{
    public static PartyRelayGroup Party(ushort id) => new(PartyRelayScope.Party, id);
    public static PartyRelayGroup Arena(ushort id) => new(PartyRelayScope.Arena, id);

    public override string ToString() => (Scope switch
    {
        PartyRelayScope.Party => "party",
        PartyRelayScope.Arena => "arena",
        _ => "group"
    }) + ":" + Id;
}
