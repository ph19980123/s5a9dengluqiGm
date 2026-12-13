using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

// 走真实GAME登录、C2S2、选角、组队和UDP监听，避免手工Observe掩盖生命周期漏记。
internal static class PartyRelayIdentityTcpTests
{
    public static async Task RunAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        int before = Count;
        int relayPort = FreeUdpPort();
        await using var fixture = new TcpTestFixture(source with { FileLogsEnabled = true },
            Path.Combine(root, "party-relay-identity"), resources: resources, partyRelayPort: relayPort);
        await fixture.StartAsync();
        using var alpha = Open(fixture, "relayidentitya");
        using var beta = Open(fixture, "relayidentityb");
        alpha.Create("RelayA");
        beta.Create("RelayB");
        That(alpha.Id < beta.Id, "身份专项按建角顺序建立小/大Actor，UDP到包顺序明确");

        // 两人都在没有Selected时上报。选角后绝不再次发送C2S2，必须由选角路径补记TCP来源。
        byte[] endpoint = Build(writer =>
        {
            writer.Write((byte)5);
            writer.Write(IPAddress.Loopback.GetAddressBytes());
            writer.Write(IPAddress.Loopback.GetAddressBytes());
            writer.Write((ushort)29648);
            writer.Write(512u);
        });
        That(endpoint.Length == 15, "选角前C2S2使用15B端点头：Nat、内外IP、UDP端口和MTU");
        alpha.Send(2, endpoint);
        beta.Send(2, endpoint);
        alpha.Select();
        beta.Select();
        alpha.Barrier();
        beta.Barrier();

        alpha.Send(10, Peer(beta.Id, invitation: true));
        alpha.Expect(1, 10, [1]);
        // 邀请ACK只约束alpha，beta上的通知可能尚未入队；必须先收到真实07再发beta屏障。
        beta.Expect(0, 2);
        var invitation = beta.Expect(0, 7);
        That(invitation.Body.Length == 17 && U16(invitation.Body) == alpha.Id,
            "另一客户端收到带实际邀请者Actor的完整17B组队邀请");
        beta.Barrier();
        beta.Send(11, Peer(alpha.Id, invitation: false));
        beta.Expect(1, 11, [1, .. Build(writer => writer.Write(alpha.Id)), 0]);
        ReadParty(alpha, alpha.Id, beta.Id, relayPort, inviter: true);
        ReadParty(beta, alpha.Id, beta.Id, relayPort, inviter: false);
        alpha.Barrier();
        beta.Barrier();

        using var foreign = Client(IPAddress.Parse("127.0.0.2"));
        using var a = Client(IPAddress.Loopback);
        using var b = Client(IPAddress.Loopback);
        string logPath = Path.Combine(fixture.Options.LogDirectory, "server.jsonl");
        Send(foreign, relayPort, "foreign-before-members");
        await WaitForRelayEventAsync(logPath);
        var initialPeers = Events(logPath, "party_relay_peer");
        var rejects = Events(logPath, "party_relay_bind_reject");
        That(initialPeers.Count == 0 && rejects.Any(detail =>
                detail.GetProperty("Address").GetString() == "127.0.0.2" &&
                detail.GetProperty("Reason").GetString() == "has-unlearned"),
            "选角前端点上报后选角仍补记两名TCP来源，异IP首包不能占用任何Actor");

        Send(a, relayPort, "a-learn");
        await WaitForPeerCountAsync(logPath, 1);
        Send(b, relayPort, "b-learn");
        var toA = await ReceiveAsync(a);
        That(toA.Received && Encoding.UTF8.GetString(toA.Data) == "b-learn" && toA.Port == relayPort,
            "选角补登记后第二名真实成员学习来源并从队端口转发给第一名");
        Send(a, relayPort, "a-to-b");
        var toB = await ReceiveAsync(b);
        That(toB.Received && Encoding.UTF8.GetString(toB.Data) == "a-to-b" && toB.Port == relayPort,
            "未再次上报端点也可真实UDP反向转发");
        await WaitForPeerCountAsync(logPath, 2);
        var peers = Events(logPath, "party_relay_peer");
        That(peers.Count == 2 && peers.Any(detail => ActorPort(detail, alpha.Id, LocalPort(a))) &&
            peers.Any(detail => ActorPort(detail, beta.Id, LocalPort(b))),
            "两名角色各绑定真实UDP来源，异IP探测没有污染成员映射");
        Console.WriteLine($"PASS {Count - before} 真实TCP选角前UDP端点上报、选角补记来源、异IP拒绝和双向UDP转发断言");
    }

    static byte[] Peer(ushort actor, bool invitation) => Build(writer =>
    {
        writer.Write(actor);
        writer.Write((byte)0);
        writer.Write(0u);
        if (invitation) writer.Write(new byte[6]);
    });

    // 接受ACK同样不能屏障另一连接；逐包等到本次入队的终帧，再由调用者发送屏障。
    static void ReadParty(TcpPeer peer, ushort first, ushort second, int relayPort, bool inviter)
    {
        ushort[] expected = inviter ? [2, 153, 11, 9, 26, 2, 8] : [2, 153, 11, 9, 26];
        foreach (ushort opcode in expected)
        {
            var packet = peer.Expect(0, opcode);
            if (opcode == 11)
            {
                That(packet.Body.Length == 45 && packet.Body[0] == 2,
                    "两人端点通知保留count和每行22B格式");
                var actors = new HashSet<ushort>();
                for (int index = 0; index < 2; index++)
                {
                    actors.Add(U16(packet.Body, 1 + index * 22));
                    That(packet.Body.AsSpan(7 + index * 22, 4).SequenceEqual(IPAddress.Loopback.GetAddressBytes()) &&
                        BinaryPrimitives.ReadUInt16BigEndian(packet.Body.AsSpan(11 + index * 22)) == relayPort,
                        "每行端点都使用专项中继的回环地址和共享端口");
                }
                That(actors.SetEquals([first, second]), "端点表同时包含两名实际组队角色");
            }
            if (opcode == 26) Bytes(packet.Body, [0], "组队主机为实际邀请者所在0号槽");
            if (opcode == 8) Bytes(packet.Body, Peer(second, invitation: false), "邀请者收到另一成员已接受的真实通知");
        }
    }

    static int FreeUdpPort()
    {
        using var socket = Client(IPAddress.Loopback);
        return LocalPort(socket);
    }

    static Socket Client(IPAddress address)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try { socket.Bind(new IPEndPoint(address, 0)); return socket; }
        catch { socket.Dispose(); throw; }
    }

    static ushort LocalPort(Socket socket) => checked((ushort)((IPEndPoint)socket.LocalEndPoint!).Port);
    static void Send(Socket socket, int port, string text) =>
        socket.SendTo(Encoding.UTF8.GetBytes(text), new IPEndPoint(IPAddress.Loopback, port));

    static async Task<(bool Received, byte[] Data, int Port)> ReceiveAsync(Socket socket)
    {
        byte[] bytes = new byte[1024];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var received = await socket.ReceiveFromAsync(bytes, SocketFlags.None,
                new IPEndPoint(IPAddress.Any, 0), timeout.Token);
            return (true, bytes[..received.ReceivedBytes], ((IPEndPoint)received.RemoteEndPoint).Port);
        }
        catch (OperationCanceledException) { return (false, [], 0); }
    }

    static bool ActorPort(JsonElement detail, ushort actor, ushort port) =>
        detail.GetProperty("Actor").GetInt32() == actor &&
        detail.GetProperty("Address").GetString() == "127.0.0.1" &&
        detail.GetProperty("PeerPort").GetInt32() == port;

    static Task WaitForRelayEventAsync(string path) => WaitUntilAsync(() =>
        Events(path, "party_relay_peer").Count + Events(path, "party_relay_bind_reject").Count > 0,
        "真实UDP首包没有产生绑定或拒绝事件");

    static Task WaitForPeerCountAsync(string path, int count) => WaitUntilAsync(() =>
        Events(path, "party_relay_peer").Count >= count, "真实UDP成员来源未及时完成学习");

    static async Task WaitUntilAsync(Func<bool> condition, string failure)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(5)) throw new InvalidDataException(failure);
            await Task.Delay(25);
        }
    }

    static List<JsonElement> Events(string path, string kind)
    {
        var result = new List<JsonElement>();
        if (!File.Exists(path)) return result;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            // 正在写入的最后一行留给下次轮询，不把日志刷新时序当成协议错误。
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.GetProperty("Kind").GetString() == kind)
                    result.Add(document.RootElement.GetProperty("Detail").Clone());
            }
            catch (JsonException) when (reader.EndOfStream) { }
        }
        return result;
    }
}
