using System.Text;

namespace DfoServer.Network.Protocol;

internal sealed partial class NativeChannel
{
    internal const uint AccountStatsRoute = 0x31545341; // AST1

    async Task RunAccountStatsAsync(ConnectionContext connection, NativePacket packet)
    {
        if (accountStats is null || packet.Kind != 1 || packet.Body.Length != 6 ||
            !packet.Body.AsSpan(0, 4).SequenceEqual("ASQ1"u8) || packet.Body[4] > 2 || packet.Body[5] > 1 ||
            !registrations.TryGetValue(packet.Association, out var entry))
            throw new InvalidDataException("Invalid account statistics request");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(connection.Stop, entry.Context.Stop);
        await entry.Context.CommandGate.WaitAsync(lifetime.Token);
        byte[] response;
        try
        {
            response = entry.Context.Owner.Execute(() =>
            {
                if (!IsRegistered(entry) || entry.Context.Session.Selected is not { } selected)
                    throw new InvalidDataException("Expired account statistics association");
                long now = Environment.TickCount64;
                if (now - entry.LastStatsQuery < 1000) throw new InvalidDataException("Account statistics rate limit");
                entry.LastStatsQuery = now;
                string text = accountStats.ReadAccountStats(entry.Context.Owner, selected.Id, packet.Body[4], packet.Body[5] == 1);
                byte[] body = Encoding.UTF8.GetBytes(text);
                return NativeFrame.Build(entry.Token, AccountStatsRoute, body);
            });
        }
        finally { entry.Context.CommandGate.Release(); }
        // 专用一次性只读连接，绝不替换Registration.Current或转发组队载荷。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        await connection.Stream.WriteAsync(response, timeout.Token);
    }
}
