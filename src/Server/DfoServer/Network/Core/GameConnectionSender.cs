using DfoServer.Game.Accounts;
using DfoServer.Network.Builders;
using System.Threading.Channels;

namespace DfoServer.Network;

internal sealed record RemoteTownActor(ushort Id, long Membership, ReadOnlyMemory<byte> Actor, ReadOnlyMemory<byte> State, ReadOnlyMemory<byte> Position, Func<bool> Visible)
{
    public ReadOnlyMemory<byte> Area { get; init; }
    public IReadOnlyList<byte[]> EchonSets { get; init; } = [];
    // 参考服同屏入场的三种实测形态：Full=02+03+23+22（同区域，接收者已清场）；
    // Known=03+23+22（同区域，但对方已持有该 Actor 对象，不得重投 02/06）；
    // Location=02+23（异区域重建，官方只补资料与区域，不带 03/22）。
    public TownEnterMode Mode { get; init; } = TownEnterMode.Full;
}
internal enum TownEnterMode { Full, Known, Location }
// Delete=逐个 USER_LEAVE；Preserve=不发出场帧且保留已知表；Hide=逐个 USER_STATE 隐藏；
// Forget=不发任何出场帧但丢弃已知表，随后的 Enter 按未知对象重投 02 复用客户端同 UID 对象。
internal enum SceneActorClear { Delete, Preserve, Hide, Forget }
// 一个连接只有一个写入泵；账号 gate 内只入队，网络等待及日志在泵内执行。
internal sealed class GameConnectionSender : IAsyncDisposable
{
    // 按包体及帧头计费，包含活动消息；共享包体在每个接收连接独立计费。
    internal const long MaxPendingBytes = 2 * 1024 * 1024;
    // 单批次帧数上限只防滥用，不按通道容量截断；预算仍按包体加帧头计费。
    internal const int MaxBatchFrames = 1103;
    internal readonly record struct BatchFrame(byte Kind, ushort Opcode, ReadOnlyMemory<byte> Body, string Action, bool Protected = false);
    sealed record Output(byte Kind, ushort Opcode, byte[] Body, string Action, TaskCompletionSource? Done = null, Func<bool>? CanSend = null, bool Protected = false, Action? Written = null, Func<byte[]?>? Prepare = null, Action? AfterWritten = null, bool AllowShorter = false);
    sealed record Batch(BatchFrame[] Frames, Func<bool> Current, TaskCompletionSource<bool>? Done = null, long Bytes = 0);
    sealed record Message(long Epoch, Output? Own = null, RemoteTownActor? Enter = null, (ushort, long)? Move = null,
        (ushort Id, long Membership, byte[]? Effect, Func<bool>? Current, byte[]? Prepare, byte[]? DestinationArea, bool HideActor)? Leave = null,
        TaskCompletionSource? Barrier = null, RemoteTownActor? Refresh = null, SceneActorClear Actors = SceneActorClear.Delete, long Bytes = 0, bool IsClear = false,
        Batch? Group = null, bool EnterPreserve = false);
    readonly AccountOwners.Lease owner;
    readonly Stream stream;
    readonly CancellationTokenSource connection;
    readonly Action<byte, ushort, ushort, ReadOnlyMemory<byte>, string> sent;
    readonly Action<byte[]>? capture;
    readonly Action<string, Exception?>? failed;
    int failureReported;
    readonly Channel<Message> queue = Channel.CreateBounded<Message>(new BoundedChannelOptions(256) { SingleReader = true, AllowSynchronousContinuations = false, FullMode = BoundedChannelFullMode.Wait });
    readonly object queueGate = new();
    readonly Dictionary<(ushort, long), RemoteTownActor> moves = [];
    readonly Dictionary<ushort, long> known = [];
    readonly Task pump;
    readonly Lazy<Task> cancellation;
    readonly AsyncLocal<Func<Func<bool>>?> queuedPublication = new();
    ushort sequence;
    long epoch;
    long pendingBytes;
    int dungeonSceneWritten;
    int suppressedTownJumps;
    int preservedKnownEnters;
    bool closed;
    public GameConnectionSender(AccountOwners.Lease owner, Stream stream, CancellationTokenSource connection, ushort sequence, Action<byte, ushort, ushort, ReadOnlyMemory<byte>, string> sent, Action<byte[]>? capture = null, Action<string, Exception?>? failed = null)
    {
        this.owner = owner;
        this.stream = stream;
        this.connection = connection;
        this.sequence = sequence;
        this.sent = sent;
        this.capture = capture;
        this.failed = failed;
        cancellation = new(CancelConnection);
        pump = Run();
    }

    public long Epoch => Volatile.Read(ref epoch);
    // 本服新增诊断（默认关闭）：真实写帧成功后回报opcode，供raid_board_return核对每人实际发送的帧；
    // 不参与发送、守卫、重试或字节布局，观察者抛错也不能影响发送泵。
    internal Action<ushort>? WrittenOpcode { get; set; }
    // 仅记录本连接实际写出的原生场景；不代表Session业务状态或副本准入。
    internal bool DungeonSceneWritten => Volatile.Read(ref dungeonSceneWritten) != 0;
    internal bool IsPublicationQueued => queuedPublication.Value is not null;
    public long PendingBytes { get { lock (queueGate) return pendingBytes; } }

    public int PendingMoves
    {
        get
        {
            lock (queueGate)
                return moves.Count;
        }
    }

    public Task Send(byte kind, ushort opcode, byte[] body, string action, Func<bool>? canSend = null)
    {
        if (queuedPublication.Value is { } current) return QueuePublished(kind, opcode, body, action, canSend, current());
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Enqueue(new(Epoch, new(kind, opcode, body, action, done, canSend))))
            done.TrySetException(new IOException("Game send queue unavailable"));
        return done.Task;
    }

    public Task SendProtected(byte kind, ushort opcode, byte[] body, string action, Func<bool>? canSend = null)
    {
        if (queuedPublication.Value is { } current) return QueuePublished(kind, opcode, body, action, canSend, current(), true);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Enqueue(new(Epoch, new(kind, opcode, body, action, done, canSend, Protected: true))))
            done.TrySetException(new IOException("Game send queue unavailable"));
        return done.Task;
    }

    // 自然区域共同入场必须区分真实写帧与守卫失效后的静默跳过。
    internal async Task<bool> SendConfirmedAsync(byte kind, ushort opcode, byte[] body, string action, Func<bool> canSend)
    {
        bool written = false;
        var outer = queuedPublication.Value?.Invoke();
        bool Current() => (outer?.Invoke() ?? true) && canSend();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var message = new Message(Epoch, new(kind, opcode, body, action, done, Current, Written: () => written = true));
        var admission = Admit(message, body.Length + 16L, Current);
        if (admission == Admission.Stale) return false;
        if (admission == Admission.Unavailable)
        {
            RejectQueue(message);
            done.TrySetException(new IOException("Game send queue unavailable"));
        }
        await done.Task;
        return written;
    }

    // 原生只读快照排队后仍须复核目录及角色；不改变已提交奖励的原发布语义。
    internal Task SendProtectedRevalidated(byte kind, ushort opcode, byte[] body, string action, Func<bool> canSend)
    {
        if (queuedPublication.Value is not { } captureCurrent) return SendProtected(kind, opcode, body, action, canSend);
        var outer = captureCurrent();
        bool Current() => outer() && canSend();
        var message = new Message(Epoch, new(kind, opcode, body, action, CanSend: Current, Protected: true));
        if (Admit(message, body.Length + 16L, Current) != Admission.Unavailable) return Task.CompletedTask;
        RejectQueue(message);
        return Task.FromException(new IOException("Game send queue unavailable"));
    }

    // Written仅用于成功写帧后的本人owner内展示记账，不得执行网络等待或SQL。
    public void Post(byte kind, ushort opcode, byte[] body, string action, Func<bool>? canSend = null, Action? written = null)
    {
        TryPost(kind, opcode, body, action, canSend, written);
    }

    // 返回的是有界队列接收状态，不表示网络已经写出或客户端已经显示。
    // afterWritten在写成功且退出本人owner后同步调用；不得等待网络/SQL，可发布已提交领域变化。
    internal bool TryPost(byte kind, ushort opcode, byte[] body, string action, Func<bool>? canSend = null, Action? written = null, Action? afterWritten = null) =>
        Enqueue(new(Epoch, new(kind, opcode, body, action, CanSend: canSend, Written: written, AfterWritten: afterWritten)));

    // 默认固定长度；变长快照可显式按上限预算。泵内不得执行SQL或网络等待，null代表原身份失效。
    internal void PostPrepared(byte kind, ushort opcode, int bodyLength, Func<byte[]?> prepare, string action, Func<bool> canSend,
        bool allowShorter = false, Action? written = null)
    {
        if (bodyLength is < 0 or > 65520) throw new ArgumentOutOfRangeException(nameof(bodyLength));
        Enqueue(new(Epoch, new(kind, opcode, new byte[bodyLength], action, CanSend: canSend, Prepare: prepare, AllowShorter: allowShorter, Written: written)));
    }

    // 共享副本先完整规划并提交；发布只入原有有界发送队列，不持队伍/连接门禁等待慢客户端。
    // 原回执守卫在入队时复核；泵复核原会话，后续合法revision不能吞掉已提交的奖励帧。
    public IDisposable QueuePublication(Func<bool> current) => QueuePublication(() => current);

    public IDisposable QueuePublication(Func<Func<bool>> captureCurrent)
    {
        var previous = queuedPublication.Value;
        queuedPublication.Value = captureCurrent;
        return new PublicationScope(() => queuedPublication.Value = previous);
    }

    sealed class PublicationScope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    Task QueuePublished(byte kind, ushort opcode, byte[] body, string action, Func<bool>? canSend, Func<bool> current, bool protectedFrame = false)
    {
        // 本人已提交消息必须在FIFO中的后续清场前写出；不能因同一命令推进场景就丢掉传送效果或奖励。
        var message = new Message(Epoch, new(kind, opcode, body, action, CanSend: current, Protected: protectedFrame));
        if (Admit(message, body.Length + 16L, () => current() && (canSend?.Invoke() ?? true)) != Admission.Unavailable)
            return Task.CompletedTask;
        RejectQueue(message);
        return Task.FromException(new IOException("Game send queue unavailable"));
    }

    // 批量帧共用一次准入：整批同生共死，避免跨连接的交错切场把一组快照拆开。
    // 返回任务只表示已入队；确认版在整批真实写出后才完成。
    internal Task SendBatch(IReadOnlyList<BatchFrame> frames, Func<bool> canAdmit, Func<bool> current)
    {
        var task = QueueBatch(frames, canAdmit, current, confirm: !IsPublicationQueued);
        return task ?? Task.CompletedTask;
    }

    internal Task<bool> SendBatchConfirmedAsync(IReadOnlyList<BatchFrame> frames, Func<bool> canAdmit, Func<bool> current) =>
        QueueBatch(frames, canAdmit, current, confirm: true) ?? Task.FromResult(false);

    Task<bool>? QueueBatch(IReadOnlyList<BatchFrame> frames, Func<bool> canAdmit, Func<bool> current, bool confirm)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(canAdmit);
        ArgumentNullException.ThrowIfNull(current);
        int count = frames.Count;
        if (count is < 1 or > MaxBatchFrames) throw new InvalidDataException("Game batch frame bounds");
        long bytes = 0;
        var copy = new BatchFrame[count];
        for (int index = 0; index < copy.Length; index++)
        {
            var frame = frames[index];
            if (frame.Kind > 1 || frame.Body.Length > 65520) throw new InvalidDataException("Frame bounds");
            bytes = checked(bytes + frame.Body.Length + 16);
            if (bytes > MaxPendingBytes)
            {
                RejectQueue(new(Epoch));
                throw new IOException("Game send batch byte budget exceeded");
            }
            copy[index] = frame with { Body = frame.Body.ToArray() };
        }

        var outer = queuedPublication.Value?.Invoke();
        bool Current() => !connection.IsCancellationRequested && (outer?.Invoke() ?? true) && current();
        var done = confirm ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        var message = new Message(Epoch, Group: new(copy, Current, done, bytes));
        var admission = Admit(message, bytes, () => Current() && canAdmit(), rejectCanceled: true);
        if (admission == Admission.Stale) return Task.FromResult(false);
        if (admission == Admission.Accepted) return done?.Task;
        RejectQueue(message);
        var failure = new IOException("Game send queue unavailable");
        if (done is null) throw failure;
        done.TrySetException(failure);
        return done.Task;
    }

    enum Admission { Stale, Accepted, Unavailable }

    // receipt复验与入队共用本人owner，避免后续资产提交越过已获准的旧消息。
    Admission Admit(Message message, long bytes, Func<bool> current, bool rejectCanceled = false) => owner.Execute(() =>
    {
        if (!current()) return rejectCanceled && connection.IsCancellationRequested ? Admission.Unavailable : Admission.Stale;
        if (SuppressesTownJump(message)) return Admission.Accepted;
        lock (queueGate)
            return TryEnqueue(message with { Bytes = bytes }, bytes) ? Admission.Accepted : Admission.Unavailable;
    });

    public Task ClearScene(SceneActorClear actors = SceneActorClear.Delete)
    {
        long next = Interlocked.Increment(ref epoch);
        var done = queuedPublication.Value is null ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        if (!Enqueue(new(next, Barrier: done, Actors: actors, IsClear: true)))
        {
            var failure = new IOException("Game scene clear queue unavailable");
            if (done is null) return Task.FromException(failure);
            done.TrySetException(failure);
        }
        return done?.Task ?? Task.CompletedTask;
    }

    // 退出应答必须实际写出；调用方释放共享门禁后等待，不额外发送网络帧或清场。
    public Task DrainAsync()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Enqueue(new(Epoch, Barrier: done)))
            done.TrySetException(new IOException("Game send queue unavailable"));
        return done.Task;
    }

    public void InvalidateScene() => Interlocked.Increment(ref epoch);
    // 参考服城内换区簇没有 1707（06AB）；只压制本次同步 Join 期间入队的 town_jump_enable，
    // 不丢弃需要可靠完成的任务帧。作用域结束后首次入城/其它场景仍按原逻辑下发。
    internal IDisposable SuppressTownJump()
    {
        Interlocked.Increment(ref suppressedTownJumps);
        return new TownJumpSuppression(this);
    }
    sealed class TownJumpSuppression(GameConnectionSender sender) : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref sender.suppressedTownJumps);
    }
    // 城内换区 preserve：客户端仍持有同 UID 对象，但同伴重新 Join 会换 membership。
    // 只在本次入场包内把“已知 ID 换 membership”视为同一对象更新，避免仍然先 06 再 02。
    internal IDisposable PreserveKnownActors()
    {
        Interlocked.Increment(ref preservedKnownEnters);
        return new PreserveKnownScope(this);
    }
    sealed class PreserveKnownScope(GameConnectionSender sender) : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref sender.preservedKnownEnters);
    }
    // 入队时捕获 preserve 语义：泵可能在该次 Join 作用域结束后才执行，不能读 sender 的瞬时计数。
    public void Enter(RemoteTownActor actor) =>
        Enqueue(new(Epoch, Enter: actor, EnterPreserve: Volatile.Read(ref preservedKnownEnters) > 0));
    public void Refresh(RemoteTownActor actor) => Enqueue(new(Epoch, Refresh: actor));
    public void Leave(ushort id, long membership, byte[]? departureEffect = null, Func<bool>? current = null,
        byte[]? prepareEffect = null, byte[]? destinationArea = null, bool hideActor = false) =>
        Enqueue(new(Epoch, Leave: (id, membership, departureEffect, current, prepareEffect, destinationArea, hideActor)));
    public void Move(RemoteTownActor actor)
    {
        var key = (actor.Id, actor.Membership);
        bool accepted = false;
        lock (queueGate)
        {
            if (!closed && !connection.IsCancellationRequested)
            {
                long bytes = ActorBytes(actor);
                if (moves.TryGetValue(key, out var previous))
                {
                    long difference = bytes - ActorBytes(previous);
                    if (difference <= MaxPendingBytes - pendingBytes)
                    {
                        moves[key] = actor;
                        pendingBytes += difference;
                        accepted = true;
                    }
                }
                else
                {
                    moves.Add(key, actor);
                    // 移动消息只保存键，其计费随合并字典中的最新快照变化。
                    accepted = TryEnqueue(new(Epoch, Move: key), bytes);
                    if (!accepted)
                        moves.Remove(key);
                }
            }
        }
        if (!accepted) { ReportFailure("move-queue"); Cancel(); }
    }

    bool Enqueue(Message message)
    {
        // 城内换区的 1707 与官方抓包不一致；只吞掉本次 Join 同步入队的非可靠 town_jump_enable。
        if (SuppressesTownJump(message)) return true;
        long bytes = message.Group is { } group ? group.Bytes :
            message.Own is { } own ? own.Body.Length + 16L :
            message.Enter is { } enter ? ActorBytes(enter) :
            message.Refresh is { } refresh ? ActorBytes(refresh) :
            message.Leave is { } left ? 16L + (left.HideActor ? 7 : left.DestinationArea?.Length ?? 2) + (left.Effect is { } effect ? 16L + effect.Length : 0) +
                (left.Prepare is { } prepare ? 16L + prepare.Length : 0) : message.Actors switch
                {
                    SceneActorClear.Hide => 23,
                    SceneActorClear.Preserve or SceneActorClear.Forget => 0,
                    _ => 18
                };
        bool accepted;
        lock (queueGate)
            accepted = TryEnqueue(message with { Bytes = bytes }, bytes);
        // 标记取消并异步执行回调，不能从源账号/成员锁内重入另一账号。
        if (!accepted) RejectQueue(message);
        return accepted;
    }

    bool SuppressesTownJump(Message message) =>
        message.Own is { Opcode: (ushort)NotiPacketType.DOODLE_JUMP, Action: "town_jump_enable", Done: null } &&
        Volatile.Read(ref suppressedTownJumps) > 0;

    void RejectQueue(Message message)
    {
        ReportFailure("queue", new IOException($"Game send queue rejected action={message.Own?.Action ?? (message.Group is null ? "scene" : "batch")} pending={queue.Reader.Count} bytes={PendingBytes}"));
        Cancel();
    }

    bool TryEnqueue(Message message, long bytes)
    {
        if (closed || connection.IsCancellationRequested || bytes > MaxPendingBytes - pendingBytes)
            return false;
        pendingBytes += bytes;
        if (queue.Writer.TryWrite(message))
            return true;
        pendingBytes -= bytes;
        return false;
    }

    static long ActorBytes(RemoteTownActor actor) => (long)actor.Actor.Length + actor.State.Length + actor.Position.Length + 3 * 16 +
        (actor.Area.IsEmpty ? 0 : actor.Area.Length + 16L) + actor.EchonSets.Sum(body => body.Length + 16L);

    void ReportFailure(string stage, Exception? error = null)
    {
        if (!connection.IsCancellationRequested && Interlocked.Exchange(ref failureReported, 1) == 0)
            failed?.Invoke(stage, error);
    }

    void Cancel() => _ = cancellation.Value;

    Task CancelConnection()
    {
        try
        {
            return connection.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            return Task.CompletedTask;
        }
    }

    async Task Write(byte kind, ushort opcode, ReadOnlyMemory<byte> body, string action, bool protectedFrame = false)
    {
        owner.Execute(() => true);
        ushort sentSequence = sequence;
        byte[] frame = protectedFrame ? GameFrame.BuildProtected(kind, opcode, body.Span) : GameFrame.Build(kind, opcode, sequence++, body.Span);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        await stream.WriteAsync(frame, timeout.Token);
        capture?.Invoke(frame);
        owner.Execute(() =>
        {
            if (kind == 0 && opcode == (ushort)NotiPacketType.DUNGEON_INFO)
                Volatile.Write(ref dungeonSceneWritten, 1);
            else if (kind == 0 && opcode == (ushort)NotiPacketType.AREA_USERS)
                Volatile.Write(ref dungeonSceneWritten, 0);
            return true;
        });
        sent(kind, opcode, protectedFrame ? sentSequence : (ushort)(sequence - 1), body, action);
        if (WrittenOpcode is { } observe)
        {
            try { observe(opcode); }
            catch (Exception) { /* 诊断观察者异常不得中断发送泵 */ }
        }
    }

    bool Visible(RemoteTownActor actor, long expected) => owner.Execute(() => Epoch == expected && actor.Visible());
    async Task<bool> EnsureActor(RemoteTownActor actor, long expected, bool preserveMembership = false)
    {
        if (!Visible(actor, expected))
            return false;
        if (known.TryGetValue(actor.Id, out long current))
        {
            if (current == actor.Membership || preserveMembership)
            {
                // preserve 换区只更新 membership；对象仍在客户端，不能先 06 再 02。
                if (current != actor.Membership) known[actor.Id] = actor.Membership;
                return true;
            }
            await Write(0, (ushort)NotiPacketType.USER_LEAVE, TownPackets.RemoveActor(actor.Id), "town_peer_leave");
            known.Remove(actor.Id);
        }

        if (!Visible(actor, expected))
            return false;
        await Write(0, (ushort)NotiPacketType.USERINFO, actor.Actor, "town_peer_actor");
        await WriteEchonSets(actor, expected);
        known[actor.Id] = actor.Membership;
        return true;
    }

    async Task WriteEchonSets(RemoteTownActor actor, long expected)
    {
        foreach (var body in actor.EchonSets)
            if (Visible(actor, expected))
                await Write(0, (ushort)NotiPacketType.CUSTOM_ABILITY_PART_SET_OPTION, body, "town_peer_echon_set");
    }

    async Task Run()
    {
        Message? active = null;
        Exception? failure = null;
        try
        {
            await foreach (var message in queue.Reader.ReadAllAsync(connection.Token))
            {
                active = message;
                RemoteTownActor? latest = null;
                long activeBytes = message.Bytes;
                bool batchWritten = false;
                lock (queueGate)
                    if (message.Move is { } move && moves.Remove(move, out latest))
                        activeBytes = ActorBytes(latest);
                try
                {
                    if (message.Own is { } own)
                    {
                        var body = owner.Execute(() => (own.CanSend?.Invoke() ?? true)
                            ? own.Prepare is { } prepare ? prepare() : own.Body : null);
                        if (body is not null)
                        {
                            if (body.Length > own.Body.Length || !own.AllowShorter && body.Length != own.Body.Length)
                                throw new InvalidDataException("发送时包体长度违反预留预算合同");
                            await Write(own.Kind, own.Opcode, body, own.Action, own.Protected);
                            if (own.Written is { } written) owner.Execute(() => { written(); return true; });
                            own.AfterWritten?.Invoke();
                        }
                    }
                    else if (message.Group is { } group)
                    {
                        // 批内不穿插后续消息；在途帧无法回滚，身份失效后终止剩余帧及成功确认。
                        bool current = owner.Execute(group.Current);
                        connection.Token.ThrowIfCancellationRequested();
                        if (current)
                        {
                            foreach (var frame in group.Frames)
                            {
                                if (!owner.Execute(group.Current)) throw new InvalidOperationException("Game send batch scope expired");
                                connection.Token.ThrowIfCancellationRequested();
                                await Write(frame.Kind, frame.Opcode, frame.Body, frame.Action, frame.Protected);
                                connection.Token.ThrowIfCancellationRequested();
                                if (!owner.Execute(group.Current)) throw new InvalidOperationException("Game send batch scope expired");
                            }
                            batchWritten = true;
                        }
                    }
                    else if (message.IsClear)
                    {
                        // 普通切区由本人AREA_USERS重置地图；USER_LEAVE还会清掉客户端队伍槽，不能用于切区。
                        // Forget只丢本地已知表，不写出场帧：组队换区沿用官方 23/24 + 02/03/23，不销毁队友对象。
                        if (message.Actors is SceneActorClear.Delete or SceneActorClear.Hide)
                            foreach (ushort id in known.Keys.ToArray())
                            {
                                if (message.Actors == SceneActorClear.Hide)
                                    await Write(0, (ushort)NotiPacketType.USER_STATE, TownPackets.HideTownEntity(id), "town_peer_phase_clear");
                                else
                                    await Write(0, (ushort)NotiPacketType.USER_LEAVE, TownPackets.RemoveActor(id), "town_peer_clear");
                            }
                        // Preserve 是唯一保留已知表的清场：其余模式（Delete/Hide/Forget）都要丢弃，
                        // 否则随后的 Enter 不会再补 02，客户端会缺 Actor。
                        if (message.Actors is not SceneActorClear.Preserve)
                            known.Clear();
                    }
                    else if (message.Enter is { } enter)
                    {
                        // 官方同屏入场帧集按形态区分：Full=02+03+23+22，Known=03+23+22，Location=02+23。
                        // 23 正文已带 x/y/direction，22 只额外提供实时速度；异区域只保留 23。
                        // Known 形态仅在对方确实已持有该 Actor 时省略 02；未知时退回完整形态，避免客户端收不到对象。
                        bool actorReady = enter.Mode == TownEnterMode.Known && known.ContainsKey(enter.Id)
                            ? Visible(enter, message.Epoch)
                            : await EnsureActor(enter, message.Epoch, message.EnterPreserve) && Visible(enter, message.Epoch);
                        if (actorReady && !enter.Area.IsEmpty)
                        {
                            // 复用既有对象时同步最新 membership，后续离场 06 才能按精确身份匹配。
                            known[enter.Id] = enter.Membership;
                            if (enter.Mode != TownEnterMode.Location)
                                await Write(0, (ushort)NotiPacketType.USER_STATE, enter.State, "town_peer_state");
                            await Write(0, (ushort)NotiPacketType.USER_AREA, enter.Area, "town_peer_area");
                            if (enter.Mode != TownEnterMode.Location && Visible(enter, message.Epoch))
                                await Write(0, (ushort)NotiPacketType.USER_POSITION, enter.Position, "town_peer_position");
                        }
                    }
                    else if (message.Refresh is { } refreshed)
                    {
                        bool alreadyKnown = known.TryGetValue(refreshed.Id, out long membership) && membership == refreshed.Membership;
                        if (await EnsureActor(refreshed, message.Epoch) && alreadyKnown && Visible(refreshed, message.Epoch))
                        {
                            await Write(0, (ushort)NotiPacketType.USERINFO, refreshed.Actor, "town_peer_equipment");
                            await WriteEchonSets(refreshed, message.Epoch);
                        }
                    }
                    else if (message.Move is not null)
                    {
                        if (latest is not null && await EnsureActor(latest, message.Epoch) && Visible(latest, message.Epoch))
                            await Write(0, (ushort)NotiPacketType.USER_POSITION, latest.Position, "town_peer_position");
                    }
                    else if (message.Leave is { } left && Epoch == message.Epoch && known.GetValueOrDefault(left.Id) == left.Membership)
                    {
                        // 出发事件与旧成员离场同队列：源已离场不抹掉已提交事件，未知Actor、旧目标视图或旧源owner仍跳过。
                        if (left.Prepare is { } prepare && owner.Execute(() => Epoch == message.Epoch && left.Current?.Invoke() != false))
                            await Write(0, (ushort)NotiPacketType.SHOW_EFFECT, prepare, "teleport_party_prepare_peer");
                        if (left.Effect is { } effect && owner.Execute(() => Epoch == message.Epoch && left.Current?.Invoke() != false))
                            await Write(0, (ushort)NotiPacketType.SHOW_EFFECT, effect, "teleport_aura_departure_peer");
                        if (Epoch == message.Epoch)
                        {
                            if (left.HideActor)
                            {
                                await Write(0, (ushort)NotiPacketType.USER_STATE, TownPackets.HideTownEntity(left.Id), "town_peer_phase_leave");
                                known.Remove(left.Id);
                            }
                            else if (left.DestinationArea is { } area)
                            {
                                // 同频道仅区域变化：官方只补 23，客户端保留 Actor 与队伍槽（Docs/协议/队伍.md:35），
                                // 不能 USER_LEAVE 销毁对象，也不能清掉本连接的已知表。
                                await Write(0, (ushort)NotiPacketType.USER_AREA, area, "town_peer_depart_area");
                            }
                            else
                            {
                                await Write(0, (ushort)NotiPacketType.USER_LEAVE, TownPackets.RemoveActor(left.Id), "town_peer_leave");
                                known.Remove(left.Id);
                            }
                        }
                    }
                }
                finally
                {
                    lock (queueGate)
                        pendingBytes -= activeBytes;
                }

                message.Own?.Done?.TrySetResult();
                message.Group?.Done?.TrySetResult(batchWritten);
                message.Barrier?.TrySetResult();
                active = null;
            }
        }
        catch (Exception ex)
        {
            // 泵的任何失败都结束该连接并释放等待者；不能留下无人消费的可靠发送任务。
            ReportFailure("pump", ex);
            failure = ex is IOException or OperationCanceledException or InvalidOperationException ? ex : new IOException("Game sender failed", ex);
            Cancel();
        }
        finally
        {
            failure ??= new IOException("Game sender closed");
            active?.Own?.Done?.TrySetException(failure);
            active?.Group?.Done?.TrySetException(failure);
            active?.Barrier?.TrySetException(failure);
            lock (queueGate)
            {
                closed = true;
                queue.Writer.TryComplete();
            }
            while (queue.Reader.TryRead(out var message))
            {
                message.Own?.Done?.TrySetException(failure);
                message.Group?.Done?.TrySetException(failure);
                message.Barrier?.TrySetException(failure);
            }

            lock (queueGate)
            {
                moves.Clear();
                pendingBytes = 0;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        queue.Writer.TryComplete();
        Cancel();
        await pump;
        await cancellation.Value;
    }
}
