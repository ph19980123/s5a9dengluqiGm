using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using DfoServer.Game.Party;
using DfoServer.Infrastructure;

namespace DfoServer.Network.Relay;

// 组队UDP中转：按(scope,id)为每个队伍/决斗房间分配一个共用UDP端口。
// 所有成员的NOTI11都填服务器可达地址与该共用端口；成员发到该端口的数据报按“来源IP:来源端口”
// 识别发送者，再从同一端口转发给同队其他成员。所有人“发给队端口、从队端口收回”，
// 同一家用NAT下各成员的映射目标一致，不会因服务端换源端口被对端NAT丢弃。
// 关闭时整个服务不创建，调用侧原样使用客户端上报的端点。
internal sealed class PartyRelayService : IDisposable
{
    const int StatsIntervalSeconds = 60;
    const int MaxDatagramBytes = 65535;
    // M3：每腿令牌桶参数。只用于超速统计，超限的包仍照常转发（不丢包）。
    const double MemberBucketRate = 2000;
    const double MemberBucketCapacity = 2000;
    // M2：端口抢回门槛——只有"没有成员"或"从未成功转发且静默≥5分钟"的队伍才允许被回收。
    static readonly TimeSpan ReclaimAfterIdle = TimeSpan.FromSeconds(300);
    // M2：被动回收——组内成员零流量≥10分钟就释放端口，兜住上层漏调 Release 的现场。
    static readonly TimeSpan PassiveIdleLimit = TimeSpan.FromSeconds(600);

    readonly ServerLog log;
    readonly IPAddress? configuredPublicAddress;
    readonly RelayPort[] ports;
    readonly Dictionary<PartyRelayGroup, RelayGroupState> groups = [];
    readonly Dictionary<ushort, IPAddress> peers = [];
    readonly CancellationTokenSource stop = new();
    readonly Timer statsTimer;
    readonly object gate = new();
    readonly TimeProvider time;
    readonly TimeSpan rebindTimeout;
    long useSequence;
    long exhaustedCount;
    long unassignedDrops;
    int disposed;

    public int BasePort { get; }
    public int PoolSize { get; }
    public int BoundPorts => ports.Length;
    // 单人队伍没有对端，保持客户端上报端点，不占用中转端口。
    public static bool ShouldRelay(int endpointCount) => endpointCount > 1;
    public string Describe => $"UDP {BasePort}-{BasePort + PoolSize - 1} bound={BoundPorts}/{PoolSize}" +
        (configuredPublicAddress is null ? "" : " public=" + configuredPublicAddress);

    internal static PartyRelayService? Start(ServerOptions options, ServerLog log, IPAddress? bindAddress = null,
        TimeProvider? time = null)
    {
        if (!options.PartyRelayEnabled)
        {
            log.Write("party_relay_bound", new
            {
                State = "disabled", Reason = "configuration",
                options.PartyRelayBasePort, options.PartyRelayPoolSize
            });
            return null;
        }
        var service = new PartyRelayService(options, log, bindAddress ?? IPAddress.Any, time ?? TimeProvider.System);
        if (service.BoundPorts != 0) return service;
        service.Dispose();
        return null;
    }

    PartyRelayService(ServerOptions options, ServerLog log, IPAddress bindAddress, TimeProvider time)
    {
        this.log = log;
        this.time = time;
        BasePort = options.PartyRelayBasePort;
        PoolSize = options.PartyRelayPoolSize;
        rebindTimeout = TimeSpan.FromSeconds(options.PartyRelayRebindTimeoutSeconds);
        configuredPublicAddress = ConfiguredPublicAddress(options);
        // 公网地址若确为本机地址，就把中转收发绑定到它，保证转发的源IP等于NOTI11通告地址；
        // NAT/端口映射部署中该地址不在本机，绑定失败后仍监听 Any，由系统选择出口地址。
        IPAddress effectiveBind = ResolveBindAddress(bindAddress, configuredPublicAddress);
        var bound = new List<RelayPort>(PoolSize);
        var failures = new List<object>();
        for (int index = 0; index < PoolSize; index++)
        {
            int number = BasePort + index;
            Socket? socket = null;
            try
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.ReceiveBufferSize = 1 << 20;
                socket.SendBufferSize = 1 << 20;
                socket.Bind(new IPEndPoint(effectiveBind, number));
                bound.Add(new RelayPort(number, socket));
            }
            catch (SocketException error)
            {
                socket?.Dispose();
                failures.Add(new { Port = number, Reason = error.SocketErrorCode.ToString() });
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or ObjectDisposedException)
            {
                socket?.Dispose();
                failures.Add(new { Port = number, Reason = error.GetType().Name });
            }
        }
        ports = [.. bound];
        log.Write("party_relay_bound", new
        {
            State = ports.Length == 0 ? "unavailable" : failures.Count == 0 ? "bound" : "partial",
            BasePort, PoolSize, Bound = ports.Length, Address = effectiveBind.ToString(),
            PublicAddress = configuredPublicAddress?.ToString(), Failures = failures.ToArray()
        });
        // 绑定失败时保留空池：调用侧拿到的不是null但不会分配，避免启动直接失败。
        if (ports.Length == 0)
        {
            statsTimer = new Timer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }
        foreach (var port in ports) _ = Task.Run(() => ReceiveAsync(port));
        statsTimer = new Timer(_ => FlushStats(), null, TimeSpan.FromSeconds(StatsIntervalSeconds), TimeSpan.FromSeconds(StatsIntervalSeconds));
    }

    static IPAddress? ConfiguredPublicAddress(ServerOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.PublicAddress) && IPAddress.TryParse(options.PublicAddress, out var configured) &&
            configured.AddressFamily == AddressFamily.InterNetwork) return configured;
        // 未配置公网地址时沿用既有服务端通告地址；connection 模式由每条连接的实际本地地址补足。
        if (options.AdvertisedAddress != "connection" && IPAddress.TryParse(options.AdvertisedAddress, out var advertised) &&
            advertised.AddressFamily == AddressFamily.InterNetwork) return advertised;
        return null;
    }

    static IPAddress ResolveBindAddress(IPAddress requested, IPAddress? publicAddress)
    {
        if (requested.AddressFamily != AddressFamily.InterNetwork || !requested.Equals(IPAddress.Any) || publicAddress is null)
            return requested;
        Socket? probe = null;
        try
        {
            probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Bind(new IPEndPoint(publicAddress, 0));
            return publicAddress;
        }
        catch (SocketException)
        {
            return requested;
        }
        finally
        {
            probe?.Dispose();
        }
    }

    // 记录角色的TCP公网来源；UDP来源必须与它一致，避免任意主机向队端口注包后转发给队友。
    public void Observe(ushort actor, IPAddress peer)
    {
        if (actor == 0 || Normalize(peer) is not { } address) return;
        lock (gate)
        {
            if (Volatile.Read(ref disposed) != 0) return;
            peers[actor] = address;
            foreach (var state in groups.Values)
            {
                if (!state.Members.TryGetValue(actor, out var member) || Equals(member.PeerAddress, address)) continue;
                // 重连或换网后旧UDP来源失效，等下一次数据报重新学习。
                member.PeerAddress = address;
                member.Source = null;
            }
        }
    }

    // 把每行的OuterAddress/Port替换为服务器中转地址与该队共用的中转端口；
    // InnerAddress、Nat保持客户端上报值（Nat 的取值语义未经确认，不做白名单），
    // Mtu 只做白名单计数与荒谬值钳位，见 SanitizeEndpoint。
    // 未启用、未绑定或没有可用服务器地址时返回原数组，不改变现有NOTI11填充；
    // M2：端口池耗尽时同样返回原数组（直通客户端上报端点），并计入 exhausted 统计。
    public PartyEndpointRow[] Rewrite(PartyRelayGroup group, PartyEndpointRow[] rows, IPAddress? connectionAddress)
    {
        if (rows.Length == 0 || Volatile.Read(ref disposed) != 0) return rows;
        // 只有Actor安装行而没有实际端点时不占端口，避免空队伍长期占用端口池。
        if (rows.All(row => row.Endpoint is null)) return rows;
        if (Normalize(configuredPublicAddress ?? connectionAddress) is not { } serverAddress) return rows;
        uint raw = Raw(serverAddress);
        List<RelayAllocationEvent> allocations = [];
        lock (gate)
        {
            if (!groups.TryGetValue(group, out var state))
            {
                state = new RelayGroupState(group);
                groups.Add(group, state);
            }
            if (EnsurePortLocked(state, serverAddress, allocations) is { } port)
            {
                state.LastUsed = ++useSequence;
                for (int index = 0; index < rows.Length; index++)
                {
                    var row = rows[index];
                    if (row.Endpoint is not { } endpoint) continue;
                    EnsureMemberLocked(state, row.Actor, endpoint.Port);
                    // 端口在ushort范围内，由ServerOptions校验端口池上限。
                    rows[index] = row with
                    {
                        Endpoint = SanitizeEndpoint(state, endpoint) with
                        {
                            OuterAddress = raw, Port = checked((ushort)port.Number)
                        }
                    };
                }
            }
            else
            {
                // 池耗尽：不抢有活跃成员的队伍，本组保持 Port==null 走直通，只留一次计数。
                state.Passthrough++;
            }
        }
        foreach (var allocation in allocations) LogAllocation(allocation);
        return rows;
    }

    // 成员离队/队伍解散时归还；队内仍有成员时保留共用端口。未分配过端口时为空操作。
    public void Release(PartyRelayGroup group, IReadOnlyList<ushort> actors)
    {
        if (actors.Count == 0) return;
        lock (gate)
        {
            if (!groups.TryGetValue(group, out var state)) return;
            foreach (ushort actor in actors) state.Members.Remove(actor);
            if (state.Members.Count == 0) ReleaseGroupLocked(state);
        }
    }

    public void Release(PartyRelayGroup group, ushort actor) => Release(group, [actor]);

    // M2：队伍首次构包时分配一个共用端口。池满时**只回收确实空闲的队伍**，
    // 有活跃成员的队伍绝不抢占（抢占会让在打的队伍整队丢包）；拿不到端口就返回 null，
    // 由 Rewrite 直通客户端上报端点，并按 60 秒周期汇总一次 party_relay_exhausted。
    RelayPort? EnsurePortLocked(RelayGroupState state, IPAddress serverAddress, List<RelayAllocationEvent> events)
    {
        if (state.Port is { } current) return current;
        RelayPort? port = null;
        foreach (var candidate in ports)
        {
            if (candidate.Owner is not null) continue;
            port = candidate;
            break;
        }
        if (port is null)
        {
            long now = time.GetTimestamp();
            RelayGroupState? victim = null;
            int activeGroups = 0;
            foreach (var candidate in groups.Values)
            {
                if (candidate.Port is not null) activeGroups++;
                if (candidate.Port is null || ReferenceEquals(candidate, state)) continue;
                if (!ReclaimableLocked(candidate, now)) continue;
                if (victim is null || candidate.LastUsed < victim.LastUsed) victim = candidate;
            }
            if (victim?.Port is { } reclaimedPort)
            {
                events.Add(new("reclaimed", state.Group, reclaimedPort.Number, serverAddress.ToString(), victim.Group, activeGroups));
                ReleaseGroupLocked(victim);
                port = reclaimedPort;
            }
        }
        if (port is null)
        {
            // 没有可回收的空闲队伍：计数留到 FlushStats 汇总，避免每包写日志刷屏。
            exhaustedCount++;
            events.Add(new("exhausted", state.Group, 0, serverAddress.ToString(), null));
            return null;
        }
        port.Owner = state;
        state.Port = port;
        state.LastPacketAt = time.GetTimestamp();
        events.Add(new("allocated", state.Group, port.Number, serverAddress.ToString(), null));
        return port;
    }

    // 回收门槛（满足其一即可）：组内没有成员；或从未成功转发过且已静默≥5分钟。
    // 曾经转发成功过的队伍一律不回收——那说明它在用中转打，抢它的端口等于整队丢包。
    bool ReclaimableLocked(RelayGroupState state, long now)
    {
        if (state.Members.Count == 0) return true;
        if (state.ForwardedTotal != 0) return false;
        return Elapsed(state.LastPacketAt, now) >= ReclaimAfterIdle;
    }

    // M6：端点表字段白名单。Mtu 只接受 512/1024/1280/1472；
    // 其余值只计数、不改客户端原值，但 0 与 >1472 属于荒谬值（0 会让客户端按 MTU 0 分片，
    // >1472 超过以太网 MTU 必然分片丢失），直接钳到 1472 后转发，避免把荒谬值广播给队友。
    // Nat 的取值语义未经确认（线上抓到过 1/5 等未定义值），此处不做白名单，只保持原值。
    static PartyEndpoint SanitizeEndpoint(RelayGroupState state, PartyEndpoint endpoint)
    {
        const uint cap = 1472;
        if (endpoint.Mtu is 512 or 1024 or 1280 or cap) return endpoint;
        state.BadEndpointFields++;
        return endpoint.Mtu is 0 or > cap ? endpoint with { Mtu = cap } : endpoint;
    }

    RelayMember EnsureMemberLocked(RelayGroupState state, ushort actor, ushort reportedPort)
    {
        if (state.Members.TryGetValue(actor, out var member))
        {
            member.ReportedPort = reportedPort;
            if (member.PeerAddress is null && peers.TryGetValue(actor, out var peer)) member.PeerAddress = peer;
            return member;
        }
        member = new RelayMember(actor, peers.GetValueOrDefault(actor), reportedPort, time.GetTimestamp());
        state.Members.Add(actor, member);
        return member;
    }

    void ReleaseGroupLocked(RelayGroupState state)
    {
        if (state.Port is { } port)
        {
            if (ReferenceEquals(port.Owner, state)) port.Owner = null;
            state.Port = null;
        }
        state.Members.Clear();
        groups.Remove(state.Group);
    }

    async Task ReceiveAsync(RelayPort port)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxDatagramBytes);
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                SocketReceiveFromResult received;
                try
                {
                    received = await port.Socket.ReceiveFromAsync(buffer.AsMemory(0, MaxDatagramBytes), SocketFlags.None, remote, stop.Token);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException error) when (stop.IsCancellationRequested || error.SocketErrorCode is
                    SocketError.OperationAborted or SocketError.Interrupted or SocketError.ConnectionReset or SocketError.MessageSize)
                {
                    break;
                }
                catch (SocketException)
                {
                    // 非关闭原因的单次接收失败不能停掉整条端口；短暂退避后继续。
                    try { await Task.Delay(10, stop.Token); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }
                if (received.ReceivedBytes <= 0 || received.RemoteEndPoint is not IPEndPoint source) continue;
                Handle(port, source, buffer.AsSpan(0, received.ReceivedBytes));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    void Handle(RelayPort port, IPEndPoint source, ReadOnlySpan<byte> payload)
    {
        RelayGroupState state;
        RelayMember? sender;
        RelayBindOutcome outcome;
        IPEndPoint[] targets = [];
        RelayBindReject? rejection = null;
        Socket socket;
        int portNumber = port.Number;
        long now = time.GetTimestamp();
        lock (gate)
        {
            if (port.Owner is not { } owner)
            {
                Interlocked.Increment(ref unassignedDrops);
                return;
            }
            state = owner;
            socket = port.Socket;
            state.Datagrams++;
            state.LastUsed = ++useSequence;
            state.LastPacketAt = now;
            IPAddress? normalized = Normalize(source.Address);
            if (normalized is null)
            {
                state.Drops++;
                state.UnknownSource++;
                return;
            }
            var incoming = new IPEndPoint(normalized, source.Port);
            sender = ResolveSenderLocked(state, incoming, now, out outcome);
            if (sender is null)
            {
                state.Drops++;
                state.UnknownSource++;
                if (outcome.RejectReason is { } reason)
                {
                    state.BindRejects++;
                    rejection = new RelayBindReject(state.Group.ToString(), portNumber, incoming,
                        outcome.Actor, reason);
                }
            }
            else
            {
                sender.LastSeen = now;
                // M3：每腿令牌桶只做超速统计——超限时累加 Overspeed，包仍按原目标照常转发。
                if (!TryConsumeToken(sender, now)) state.Overspeed++;
                targets = [.. state.Members.Values
                    .Where(member => !ReferenceEquals(member, sender) && member.Source is not null)
                    .Select(member => member.Source!)
                    .Distinct()];
                if (targets.Length == 0) state.NoPeer++;
            }
        }
        if (rejection is { } rejected)
        {
            log.Write("party_relay_bind_reject", new
            {
                Group = rejected.Group, Port = rejected.Port,
                Address = rejected.Source.Address.ToString(), PeerPort = rejected.Source.Port,
                Actor = rejected.Actor, Reason = rejected.Reason
            });
        }
        if (sender is null) return;
        if (outcome.Rebind is { } info)
        {
            log.Write("party_relay_rebind", new
            {
                Group = state.Group.ToString(), Port = portNumber, Actor = info.Actor,
                OldAddress = info.Old.Address.ToString(), OldPort = info.Old.Port,
                NewAddress = info.New.Address.ToString(), NewPort = info.New.Port,
                IntervalSeconds = info.IntervalSeconds, Reason = info.Reason
            });
        }
        if (outcome.Kind != RelayBindKind.None)
        {
            log.Write("party_relay_peer", new
            {
                Group = state.Group.ToString(), Port = portNumber, Actor = sender.Actor,
                Address = source.Address.ToString(), PeerPort = source.Port,
                State = outcome.Kind switch
                {
                    RelayBindKind.AssignedUnlearned => "assigned-unlearned",
                    RelayBindKind.Rebound => "rebound",
                    _ => "learned"
                }
            });
        }
        if (targets.Length == 0) return;
        int sent = 0;
        foreach (var target in targets)
        {
            try
            {
                socket.SendTo(payload, SocketFlags.None, target);
                sent++;
            }
            catch (Exception error) when (error is SocketException or ObjectDisposedException)
            {
            }
        }
        lock (gate)
        {
            state.Forwarded += sent;
            state.ForwardedTotal += sent;
            int failed = targets.Length - sent;
            if (failed <= 0) return;
            state.Drops += failed;
            state.SendFailed += failed;
        }
    }

    // 来源归属规则按固定优先级执行，命中即固定，避免同一来源在两个成员之间来回抢：
    // 1) 已学习的(来源IP:来源端口)精确命中，直接归属原成员；
    // 2) 队内还有未学习成员时，陌生来源只分配给未学习者——先匹配上报PORT，再匹配自身TCP来源IP，
    //    最后取Actor最小者；只要存在未学习者，绝不改动任何已学习成员的映射；
    // 3) 全员已学习后才允许超时重学：**逐个按来源IP验身份**（M1），只要该来源IP能对上某个静默成员
    //    自己的PeerAddress（或该组已观测IP），就允许这一个成员单独换新端口，
    //    不再要求"全队只有一个静默者"——两人同时换端口时旧的判定会把两人的包永久丢弃。
    RelayMember? ResolveSenderLocked(RelayGroupState state, IPEndPoint source, long now,
        out RelayBindOutcome outcome)
    {
        outcome = default;
        foreach (var member in state.Members.Values)
            if (member.Source is { } known && known.Equals(source)) return member;

        List<RelayMember> unlearned = [.. state.Members.Values.Where(member => member.Source is null)];
        if (unlearned.Count != 0)
        {
            List<RelayMember> candidates =
                [.. unlearned.Where(member => SourceCanBelongTo(state, member, source.Address))];
            // 全队都还没有任何成员被 Observe（同 NAT/登录器刚组好队时常见）：此时无从校验来源，
            // 退化为“按 Actor 顺序分配给未学习者”，否则所有数据报都会被当成陌生来源丢光。
            if (candidates.Count == 0 && !state.Members.Values.Any(member => member.PeerAddress is not null))
                candidates = [.. unlearned];
            if (candidates.Count == 0)
            {
                outcome = new(RelayBindKind.None, "has-unlearned", 0, null);
                return null;
            }
            // 保留同NAT的明确端口信号；端口均被改写或多人同报一端口时，先匹配自身TCP来源，
            // 再退化到未观测成员借用队友IP，不能让小Actor抢走已知属于队友的来源。
            var matched = candidates.OrderByDescending(member => member.ReportedPort == source.Port)
                .ThenByDescending(member => member.PeerAddress?.Equals(source.Address) == true)
                .ThenBy(member => member.Actor).First();
            // 只剩一个未学习者时归属没有歧义；多人竞争时才标记为“分配给未学习者”。
            var kind = unlearned.Count == 1 ? RelayBindKind.Learned : RelayBindKind.AssignedUnlearned;
            BindSource(matched, source, now);
            outcome = new(kind, null, matched.Actor, null);
            return matched;
        }

        if (rebindTimeout <= TimeSpan.Zero)
        {
            outcome = new(RelayBindKind.None, "disabled", 0, null);
            return null;
        }
        // M1：候选=已学习来源且超时静默的成员；谁超时谁才有资格重学，活跃成员的映射不动。
        List<RelayMember> silent = [.. state.Members.Values.Where(member =>
            member.Source is not null && Elapsed(member.LastSeen, now) >= rebindTimeout)];
        if (silent.Count == 0)
        {
            outcome = new(RelayBindKind.None, "no-timeout", 0, null);
            return null;
        }
        // 身份依据只有"来源IP"：新来源必须能对上某个静默成员自己的PeerAddress（或该组已观测IP）。
        // 对不上就拒绝——单人静默记 foreign-address（T2），多人静默且IP全对不上记 multiple-timeout
        // （此时没有任何可用身份依据，宁可拒绝也不猜；multiple-timeout 只在"IP 全不匹配"时出现）。
        List<RelayMember> rebindCandidates =
            [.. silent.Where(member => SourceCanBelongTo(state, member, source.Address))];
        if (rebindCandidates.Count == 0)
        {
            outcome = silent.Count > 1
                ? new(RelayBindKind.None, "multiple-timeout", 0, null)
                : new(RelayBindKind.None, "foreign-address", silent[0].Actor, null);
            return null;
        }
        // 同一来源IP下仍可能有多名静默成员（同NAT/多开）：优先自身PeerAddress精确匹配，
        // 其次上报端口等于来源端口，最后取Actor最小者；只重绑这一个人，不连带其他静默成员。
        var candidate = rebindCandidates.OrderByDescending(member => member.PeerAddress?.Equals(source.Address) == true)
            .ThenByDescending(member => member.ReportedPort == source.Port)
            .ThenBy(member => member.Actor).First();
        // 防主注包：新端口已被同组其他成员的当前来源占用时拒绝，避免抢走别人的映射。
        if (state.Members.Values.Any(member => !ReferenceEquals(member, candidate) &&
            member.Source is { } occupied && occupied.Port == source.Port))
        {
            outcome = new(RelayBindKind.None, "port-taken", candidate.Actor, null);
            return null;
        }
        // LastSeen只在该成员的数据报成功归属时刷新；超过阈值即证明旧来源在窗口内没有包。
        var previous = candidate.Source!;
        double interval = Elapsed(candidate.LastSeen, now).TotalSeconds;
        var rebind = new RelayRebindEvent(candidate.Actor, previous, source, Math.Round(interval, 3), "timeout");
        BindSource(candidate, source, now);
        state.SourceRebinds++;
        outcome = new(RelayBindKind.Rebound, null, candidate.Actor, rebind);
        return candidate;
    }

    // 未观测到TCP来源的成员，只有在该来源IP与队内某个已观测成员一致时才允许认领：
    // 同NAT下“一个成员Observe成功、另一个还没来得及Observe”可以补齐，又不会被任意主机注包。
    static bool SourceCanBelongTo(RelayGroupState state, RelayMember member, IPAddress address)
    {
        if (member.PeerAddress is { } peer) return peer.Equals(address);
        return state.Members.Values.Any(other =>
            other.PeerAddress is { } observed && observed.Equals(address));
    }

    TimeSpan Elapsed(long from, long to) => to > from ? time.GetElapsedTime(from, to) : TimeSpan.Zero;

    // M3 每腿令牌桶：容量 2000、按 2000 包/秒补充。返回 false 表示本包超出速率，
    // 调用方只累加 state.Overspeed，**不丢包**——限流口径未审定前不做任何丢弃。
    bool TryConsumeToken(RelayMember member, long now)
    {
        if (member.LastRefill == 0)
        {
            member.LastRefill = now;
            member.Tokens = MemberBucketCapacity;
        }
        else
        {
            double seconds = Elapsed(member.LastRefill, now).TotalSeconds;
            if (seconds > 0)
            {
                member.Tokens = Math.Min(MemberBucketCapacity, member.Tokens + seconds * MemberBucketRate);
                member.LastRefill = now;
            }
        }
        if (member.Tokens < 1) return false;
        member.Tokens -= 1;
        return true;
    }

    static void BindSource(RelayMember member, IPEndPoint source, long now)
    {
        member.Source = source;
        member.LastSeen = now;
    }

    internal void FlushStats()
    {
        if (Volatile.Read(ref disposed) != 0) return;
        List<object> forwarded = [];
        List<object> dropped = [];
        List<object> reclaimed = [];
        long unassigned;
        long exhausted;
        int poolUsed;
        long unlearnedTotal = 0;
        long bindRejectsTotal = 0;
        long overspeedTotal = 0;
        long badFieldsTotal = 0;
        lock (gate)
        {
            SweepIdleLocked(time.GetTimestamp(), reclaimed);
            unassigned = Interlocked.Exchange(ref unassignedDrops, 0);
            exhausted = exhaustedCount;
            exhaustedCount = 0;
            poolUsed = groups.Values.Count(state => state.Port is not null);
            foreach (var (group, state) in groups.ToArray())
            {
                // PeersLearned按“当前已学习成员数”输出，成员增减时不会被误读成映射全部丢失；
                // Unlearned是本周期该队尚未认出UDP来源的成员数。
                int learned = state.Members.Values.Count(member => member.Source is not null);
                int unlearned = state.Members.Count - learned;
                unlearnedTotal += unlearned;
                bindRejectsTotal += state.BindRejects;
                overspeedTotal += state.Overspeed;
                badFieldsTotal += state.BadEndpointFields;
                if (state.Datagrams != 0 || state.Forwarded != 0 || state.NoPeer != 0 || state.Drops != 0)
                {
                    forwarded.Add(new
                    {
                        Group = group.ToString(), Port = state.Port?.Number ?? 0, Members = state.Members.Count,
                        Unlearned = unlearned, PeersLearned = learned, state.Datagrams, state.Forwarded,
                        state.NoPeer, state.SourceRebinds, state.BindRejects,
                        // M3：本周期该腿桶超速的包数；包仍然照常转发，只做统计。
                        Overspeed = state.Overspeed, BadEndpointFields = state.BadEndpointFields
                    });
                }
                // M2：Reason 区分两种丢包——exhausted=本组没有中转端口（走直通，没包可丢）；
                // unknown-source=有端口但有来源认不出来（含端口被回收后的无主包）。
                if (state.Drops != 0 || state.Passthrough != 0)
                    dropped.Add(new
                    {
                        Group = group.ToString(), Port = state.Port?.Number ?? 0, Dropped = state.Drops,
                        state.UnknownSource, state.SendFailed, Passthrough = state.Passthrough,
                        Reason = state.Port is null ? "exhausted" : "unknown-source"
                    });
                state.Reset();
            }
        }
        // 每分钟固定输出池水位；ExhaustedCount 是本周期内"想拿端口但池满（无空闲组可回收）"的次数。
        log.Write("party_relay_stats", new
        {
            PoolUsed = poolUsed, PoolSize, BoundPorts, ExhaustedCount = exhausted,
            Unlearned = unlearnedTotal, BindRejects = bindRejectsTotal,
            Overspeed = overspeedTotal, BadEndpointFields = badFieldsTotal
        });
        // M2：池耗尽按 60 秒汇总一次，不再每包写日志（原实现每包都可能刷一条 party_relay_exhausted）。
        if (exhausted != 0)
            log.Write("party_relay_exhausted", new
            {
                Reason = "pool-exhausted", Count = exhausted,
                PoolUsed = poolUsed, PoolSize, BoundPorts
            });
        foreach (var detail in forwarded) log.Write("party_relay_forward", detail);
        foreach (var detail in dropped) log.Write("party_relay_drop", detail);
        foreach (var detail in reclaimed) log.Write("party_relay_reclaim", detail);
        if (unassigned != 0)
            log.Write("party_relay_drop", new { Group = "unassigned", Dropped = unassigned, Reason = "unassigned-port" });
    }

    // M2 被动回收：有端口但组内成员零流量≥10分钟的队伍直接释放端口，
    // 避免上层漏调 Release（掉线/异常解散）让端口永久占在池子里。
    void SweepIdleLocked(long now, List<object> reclaimed)
    {
        foreach (var (group, state) in groups.ToArray())
        {
            if (state.Port is not { } port) continue;
            var idle = Elapsed(state.LastPacketAt, now);
            if (idle < PassiveIdleLimit) continue;
            reclaimed.Add(new
            {
                Group = group.ToString(), Port = port.Number, Members = state.Members.Count,
                IdleSeconds = Math.Round(idle.TotalSeconds, 1), Reason = "idle"
            });
            ReleaseGroupLocked(state);
        }
    }

    void LogAllocation(RelayAllocationEvent allocation) => log.Write("party_relay_alloc", new
    {
        State = allocation.State, Group = allocation.Group.ToString(), Port = allocation.Port,
        PublicAddress = allocation.PublicAddress, ReclaimedGroup = allocation.ReclaimedGroup?.ToString()
    });

    static IPAddress? Normalize(IPAddress? address)
    {
        if (address is null) return null;
        var value = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return value.AddressFamily == AddressFamily.InterNetwork ? value : null;
    }

    static uint Raw(IPAddress address) => BinaryPrimitives.ReadUInt32LittleEndian(address.GetAddressBytes());

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        statsTimer.Dispose();
        try { stop.Cancel(); }
        catch (ObjectDisposedException) { }
        foreach (var port in ports)
        {
            try { port.Socket.Dispose(); }
            catch (ObjectDisposedException) { }
        }
    }

    sealed class RelayPort(int number, Socket socket)
    {
        public int Number { get; } = number;
        public Socket Socket { get; } = socket;
        // 仅在服务锁内读写。
        public RelayGroupState? Owner { get; set; }
    }

    sealed class RelayGroupState(PartyRelayGroup group)
    {
        public PartyRelayGroup Group { get; } = group;
        public RelayPort? Port { get; set; }
        public Dictionary<ushort, RelayMember> Members { get; } = [];
        public long LastUsed { get; set; }
        // 最近一次收到本组数据报的单调时间戳：分配端口时初始化，用于被动回收判定。
        public long LastPacketAt { get; set; }
        // 累计转发成功的包数（不随周期清零）：回收门限"从未转发过"必须有累计口径，
        // 用每周期清零的 Forwarded 判断会在下一分钟永远为 0。
        public long ForwardedTotal { get; set; }
        public long Datagrams, Forwarded, NoPeer, Drops, UnknownSource, SendFailed, BindRejects, SourceRebinds;
        // M2：本周期因池满而直通（没有中转端口）的构包次数；M3：本周期超速的包数；M6：本周期非法端点字段数。
        public long Passthrough, Overspeed, BadEndpointFields;

        public void Reset()
        {
            Datagrams = Forwarded = NoPeer = Drops = UnknownSource = SendFailed = BindRejects = SourceRebinds = 0;
            Passthrough = Overspeed = BadEndpointFields = 0;
        }
    }

    sealed class RelayMember(ushort actor, IPAddress? peerAddress, ushort reportedPort, long lastSeen)
    {
        public ushort Actor { get; } = actor;
        public IPAddress? PeerAddress { get; set; } = peerAddress;
        public ushort ReportedPort { get; set; } = reportedPort;
        public IPEndPoint? Source { get; set; }
        // 单调时间戳：每成功收到该成员的数据报就刷新，用于“该成员是否静默超时”的判定。
        public long LastSeen { get; set; } = lastSeen;
        // M3 令牌桶状态：0 表示尚未开始计时，首个包补满后按 MemberBucketRate 回填。
        public double Tokens { get; set; }
        public long LastRefill { get; set; }
    }

    readonly record struct RelayAllocationEvent(string State, PartyRelayGroup Group, int Port,
        string? PublicAddress, PartyRelayGroup? ReclaimedGroup, int ActiveGroups = 0);

    readonly record struct RelayRebindEvent(ushort Actor, IPEndPoint Old, IPEndPoint New,
        double IntervalSeconds, string Reason);

    readonly record struct RelayBindReject(string Group, int Port, IPEndPoint Source, ushort Actor, string Reason);

    readonly record struct RelayBindOutcome(RelayBindKind Kind, string? RejectReason, ushort Actor,
        RelayRebindEvent? Rebind);

    enum RelayBindKind : byte
    {
        None,
        Learned,
        AssignedUnlearned,
        Rebound
    }
}
