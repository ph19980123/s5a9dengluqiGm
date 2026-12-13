using System.Buffers.Binary;
using DfoServer.Game.Activity;
using DfoServer.Network.Builders;

namespace DfoServer.Network.Protocol;

internal sealed partial class NativeChannel
{
    internal const uint ActivityRoute = 0x31505041; // APP1

    async Task RunActivityAsync(ConnectionContext connection, NativePacket packet)
    {
        // ACQ1：读取可编辑的活跃度目录（任务名/积分/目标、奖励道具与数量），
        // 客户端据此刷新面板文字；与玩家状态无关，不需要 association 注册。
        if (packet.Kind == 1 && packet.Body.Length == 8 &&
            packet.Body.AsSpan(0, 4).SequenceEqual("ACQ1"u8) &&
            BinaryPrimitives.ReadUInt16LittleEndian(packet.Body.AsSpan(4)) == 1 &&
            packet.Body.AsSpan(6).IndexOfAnyExcept((byte)0) < 0)
        {
            byte[] configFrame = NativeFrame.Build(packet.Association, ActivityRoute, ActivenessConfig.WireText);
            using var configTimeout = CancellationTokenSource.CreateLinkedTokenSource(connection.Stop);
            configTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            await connection.Stream.WriteAsync(configFrame, configTimeout.Token);
            return;
        }
        if (activity is null || packet.Kind != 1 || packet.Body.Length != 48 ||
            !packet.Body.AsSpan(0, 4).SequenceEqual("APQ2"u8) ||
            BinaryPrimitives.ReadUInt16LittleEndian(packet.Body.AsSpan(4)) != 2 ||
            BinaryPrimitives.ReadUInt16LittleEndian(packet.Body.AsSpan(10)) != 0 ||
            packet.Body.AsSpan(36).IndexOfAnyExcept((byte)0) >= 0)
            throw new InvalidDataException("Invalid activity request");
        int claim = BinaryPrimitives.ReadUInt16LittleEndian(packet.Body.AsSpan(6));
        int character = BinaryPrimitives.ReadUInt16LittleEndian(packet.Body.AsSpan(8));
        int day = unchecked((int)BinaryPrimitives.ReadUInt32LittleEndian(packet.Body.AsSpan(12)));
        long fingerprint = unchecked((long)BinaryPrimitives.ReadUInt64LittleEndian(packet.Body.AsSpan(16)));
        ulong generation = BinaryPrimitives.ReadUInt64LittleEndian(packet.Body.AsSpan(24));
        uint nonce = BinaryPrimitives.ReadUInt32LittleEndian(packet.Body.AsSpan(32));
        if (claim is < 0 or > 3 || nonce == 0 ||
            claim == 0 && (character != 0 || day != 0 || fingerprint != 0 || generation != 0) ||
            claim > 0 && (character == 0 || day <= 0 || fingerprint <= 0 || generation == 0))
            throw new InvalidDataException("Invalid activity request");
        if (!registrations.TryGetValue(packet.Association, out var entry))
            throw new InvalidDataException("Unknown activity association");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(connection.Stop, entry.Context.Stop);
        await entry.Context.CommandGate.WaitAsync(lifetime.Token);
        byte[] response;
        bool claimed;
        try
        {
            (response, claimed) = entry.Context.Owner.Execute(() =>
            {
                if (!IsRegistered(entry) || entry.Context.Session.Selected is not { } selected)
                    throw new InvalidDataException("Expired activity association");
                long now = Environment.TickCount64;
                if (now - entry.LastActivityQuery < 1000) throw new InvalidDataException("Activity rate limit");
                entry.LastActivityQuery = now;
                if (claim > 0 && character != selected.Id)
                    throw new InvalidDataException("Activity character mismatch");
                ActivenessClaimResult result = claim == 0
                    ? new(activity.Read(entry.Context.Owner, selected.Id))
                    : activity.Claim(entry.Context.Owner, selected.Id, claim, day, fingerprint, (long)generation);
                byte[] body = ActivenessService.Encode(result.Snapshot, selected.Id,
                    (ulong)entry.Context.Owner.Generation, nonce, result.Status, result.Replayed);
                return (NativeFrame.Build(entry.Token, ActivityRoute, body), claim > 0 && result.Status == ActivenessClaimStatus.Ok);
            });
        }
        finally { entry.Context.CommandGate.Release(); }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        await connection.Stream.WriteAsync(response, timeout.Token);
        if (claimed)
        {
            await entry.Context.Notify(NotiPacketType.MAILBOX_ALARM, MailboxPackets.Alarm(), "activity_reward_mail",
                () => IsRegistered(entry) && entry.Context.Session.Selected is { } selected && selected.Id == character);
        }
    }
}
