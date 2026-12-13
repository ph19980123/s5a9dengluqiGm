using DfoServer.Game.Accounts;
using DfoServer.GameWorld.Towns;
using DfoServer.Game.Characters;
using DfoServer.Network.Builders;
using DfoServer.GameWorld.Channels;
using DfoServer.Game.Town;
using DfoServer.Game.Settings;
using DfoServer.Game.ExpertJob;
using DfoServer.Game.Raids;
using DfoServer.Infrastructure;

namespace DfoServer.Network.Projection;

internal sealed class TownPresence(TownCatalog towns, ChannelIdentity channel = default, TimeProvider? clock = null,
    GameDebugSettings? debugSettings = null, ExpertJobStoreBoard? expertStores = null, MarriageAppearance? marriage = null,
    bool townJump = false, ServerLog? log = null)
{
    internal MarriageAppearance? MarriageAppearance => marriage;
    // 换区后的夫妻信息补发门槛：客户端进区那 1~2 秒正在装载场景，任何 03F8 都会重建夫妻表现对象/惰性创建
    // 戒指特效，等于再走一轮 Loading。补发推迟到换区 1500ms 之后，且必须叠加一次真实移动（入场位置同步不算）。
    internal const int MarriageCatchUpDelayMs = 1500;
    sealed record Scene(ChannelIdentity Channel, byte Town, byte Area, string Map, string? RoomAccount, RaidTownScene Raid);
    sealed class Member(AccountOwners.Lease owner, GameConnectionSender sender, Scene scene, Character character, long serial, string adventureName)
    {
        public AccountOwners.Lease Owner { get; } = owner;
        public GameConnectionSender Sender { get; } = sender;
        public Scene Scene { get; set; } = scene;
        public Character Character { get; set; } = character;
        public DfoServer.Game.Pvp.PvpDisplayGrade PvpGrade { get; set; }
        public ushort ScaledSpeed { get; set; } = 100;
        public string AdventureName { get; set; } = adventureName;
        public long Serial { get; set; } = serial;
        public RaidTownScope Scope { get; set; } = RaidTownScope.Public;
        // 同频道换区时本人进区那一批不能夹带夫妻信息：参考服 117.949 同区形态为
        // 06 → 23 → 24 → 02 → 03 → 23 → 22，没有 03F8。标志置位后由换区窗口结束后的真实移动补发一次；
        // 成员对象每次 Join 重建，标志不会跨场景残留。
        public bool MarriageCatchUp { get; set; }
        // 换区时刻（Unix 毫秒，0 表示当前成员不在换区窗口）。窗口内任何 03F8 都不发，
        // 避免客户端在读条那批帧里重建夫妻表现对象。
        public long MarriageCatchUpAt { get; set; }
        // 同一窗口只记录一次被拦原因，避免每个位置包刷屏；补发成功或新换区时清空。
        public string? MarriageCatchUpLog { get; set; }
        public ChannelIdentity Channel => Scene.Channel;
    }

    readonly object gate = new();
    readonly Dictionary<GameConnectionSender, Member> members = [];
    readonly Dictionary<ushort, Member> characters = [];
    readonly Dictionary<Scene, HashSet<Member>> scenes = [];
    long serial;
    public bool CanInteract(AccountOwners.Lease first, ushort firstId, AccountOwners.Lease second, ushort secondId)
    {
        lock (gate)
            return characters.TryGetValue(firstId, out var a) && characters.TryGetValue(secondId, out var b) &&
                ReferenceEquals(a.Owner, first) && ReferenceEquals(b.Owner, second) && first.IsCurrent && second.IsCurrent &&
                a.Scope.IsCurrent && b.Scope.IsCurrent &&
                a.Scene == b.Scene && (a.Scene.RoomAccount is null || a.Scene.RoomAccount.StartsWith("guild:", StringComparison.Ordinal));
    }

    // 同屏判定：两名当前成员是否共处一个场景键。场景键含频道、PVF 阶段、房间账号与团身份，
    // 所以团本频道落地房间（32/0、57/0、59/0、19/0 等 Gate_Seria 变体按账号分房）里两个不同账号永远不共场景，
    // 候战区与攻坚实例内同团成员才共场景。发送带 town/area 的远端入场帧前用它判定，禁止跨房给对方建实体。
    // 只读成员索引，不取得任何账号锁，也不改变成员身份。
    internal bool SharesScene(ushort first, ushort second)
    {
        lock (gate)
            return characters.TryGetValue(first, out var a) && characters.TryGetValue(second, out var b) &&
                a.Owner.IsCurrent && b.Owner.IsCurrent && a.Scope.IsCurrent && b.Scope.IsCurrent && a.Scene == b.Scene;
    }

    Scene SceneOf(AccountOwners.Lease owner, Character character, ChannelIdentity identity, RaidTownScope scope)
    {
        // 与聊天共用 TownCatalog.Scene 的场景定位（PVF 地图阶段 + 房间判定），避免两处各算一份；
        // 频道与房间账号在这里补齐。
        var town = towns.Scene(character.Position, character.CompletedQuests.ToHashSet());
        return new(identity, town.Town, town.Area, town.Map, town.OwnerKey(owner.Account,character.Id,
            character.Guild?.Id ?? 0,
            character.Marriage is { State: 4 } marriage && marriage.IsMember(character.Id) ? marriage.Id : null,
            character.WeddingHall?.CeremonyId), scope.Scene);
    }

    Func<bool> CaptureVisibility(Member source, Member target, Func<Character, Character, bool>? recipient = null, bool sameScene = true)
    {
        long sourceSerial = source.Serial, targetSerial = target.Serial;
        return () => Visible(source, target, sourceSerial, targetSerial, recipient, sameScene);
    }
    bool Visible(Member source, Member target, long sourceSerial, long targetSerial,
        Func<Character, Character, bool>? recipient = null, bool sameScene = true)
    {
        lock (gate)
            return members.TryGetValue(source.Sender, out var current) && ReferenceEquals(current, source) &&
                members.TryGetValue(target.Sender, out var currentTarget) && ReferenceEquals(currentTarget, target) &&
                source.Serial == sourceSerial && target.Serial == targetSerial && source.Scope.IsCurrent && target.Scope.IsCurrent &&
                (!sameScene || source.Scene == target.Scene) && source.Owner.IsCurrent && target.Owner.IsCurrent &&
                recipient?.Invoke(source.Character, target.Character) != false;
    }
    readonly record struct Bodies(ReadOnlyMemory<byte> Actor, ReadOnlyMemory<byte> State, ReadOnlyMemory<byte> Position,
        ReadOnlyMemory<byte> Area);
    // zeroDirection 仅由同频道区域内换区（areaSwitch）传入：官方 23 的 dir 恒 0。
    Bodies Capture(Member source, bool zeroDirection = false)
    {
        var c = source.Character;
        return new(TownPackets.Actor(c, source.PvpGrade, source.Channel, (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds(), source.AdventureName,
            premiumPcRoom: debugSettings?.PremiumPcRoom == true, returningAdventurerType: debugSettings?.AdventurerBenefits?.ReturningUntil(source.Owner.Account, (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds()) > 0 ? (ushort)1 : (ushort)0, marriage: marriage), TownPackets.ActorState(c.Id),
            TownPackets.Position(c, false, source.ScaledSpeed), TownPackets.Position(c, true, zeroDirection: zeroDirection));
    }
    RemoteTownActor Projection(Member source, Member target, Bodies bodies, bool sameScene = true) =>
        new(source.Character.Id, source.Serial, bodies.Actor, bodies.State, bodies.Position, CaptureVisibility(source, target, sameScene: sameScene))
        { Area = bodies.Area, EchonSets = DfoServer.Network.Builders.Inventory.EchonEquipmentPackets.Snapshot(source.Character) };

    long NowMs() => (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds();

    // 换区窗口：从 areaSwitch 入场算起 MarriageCatchUpDelayMs 内不接受 03F8。
    // 客户端此时正在装载场景，夫妻信息会在这批帧里重建表现对象并触发读条。
    bool InAreaSwitchWindow(Member member) =>
        member.MarriageCatchUpAt != 0 && NowMs() - member.MarriageCatchUpAt < MarriageCatchUpDelayMs;

    void LogMarriageSuppressed(Member member, string reason, string phase, bool moved)
    {
        if (log is null || member.MarriageCatchUpLog == reason) return;
        member.MarriageCatchUpLog = reason;
        log.Write("town_marriage_suppressed", new
        {
            Character = member.Character.Id, Name = member.Character.Name, Reason = reason, Phase = phase,
            DelayMs = member.MarriageCatchUpAt == 0 ? 0 : NowMs() - member.MarriageCatchUpAt, Moved = moved
        });
    }

    // 换区窗口门禁：默认按发送者判定（本人刚换区，自家对象还在装载），AlignPhase 这一类“本人重新进场景”
    // 的路径还要连接收者一起判定。接收者刚换区时其它玩家的夫妻变更不在这里拦，避免吞掉正常的婚房/家具更新。
    bool MarriageWindowAllows(Member source, Member target, string phase, bool receiverToo)
    {
        if (InAreaSwitchWindow(source))
        {
            LogMarriageSuppressed(source, "area-switch-window", phase, moved: false);
            return false;
        }
        if (receiverToo && InAreaSwitchWindow(target))
        {
            LogMarriageSuppressed(target, "area-switch-window", phase, moved: false);
            return false;
        }
        return true;
    }

    // 03F8 独立成帧、始终在 02 Actor 之后入队；只是换区窗口内一律推迟，不改报文字节布局。
    // allowSwitchWindow 只给入场那一批（Join）和窗口结束后的补发（FlushMarriageCatchUp）使用。
    bool PublishMarriage(Member source, Member target, bool clear = false, bool allowSwitchWindow = false,
        string phase = "publish", string action = "town_peer_marriage", bool receiverWindowToo = false)
    {
        if (marriage is null || !clear && source.Character.Marriage?.Active != true) return false;
        // 发送者刚换区时自家对象仍在装载；AlignPhase 会重投接收者的场景，所以那一类连接收者窗口一起判。
        if (!allowSwitchWindow && !MarriageWindowAllows(source, target, phase, receiverWindowToo)) return false;
        target.Sender.Post(0, 1016, marriage.Body(source.Character), action, CaptureVisibility(source, target));
        return true;
    }

    // 同区换区让出的夫妻信息在这里补齐：换区窗口结束后的第一次真实移动，把同场景各同伴的夫妻信息
    // 按正常投递补一次，保证功能不丢，同时不占进区那一批。一次换区只补一次（MarriageCatchUp 即刻清零），
    // 入场那一刻的位置同步（坐标没变）和窗口内的任何移动都不算。
    void FlushMarriageCatchUp(Member source, bool positionMoved)
    {
        if (!source.MarriageCatchUp) return;
        if (marriage is null)
        {
            source.MarriageCatchUp = false;
            return;
        }
        long delay = source.MarriageCatchUpAt == 0 ? 0 : NowMs() - source.MarriageCatchUpAt;
        if (delay < MarriageCatchUpDelayMs)
        {
            LogMarriageSuppressed(source, "area-switch-window", "catchup", positionMoved);
            return;
        }
        if (!positionMoved)
        {
            LogMarriageSuppressed(source, "entry-position-sync", "catchup", moved: false);
            return;
        }
        source.MarriageCatchUp = false;
        source.MarriageCatchUpLog = null;
        int recipients = 0;
        foreach (var peer in Peers(source))
            if (PublishMarriage(peer, source, allowSwitchWindow: true, action: "town_marriage_catchup")) recipients++;
        log?.Write("town_marriage_catchup", new
        {
            Character = source.Character.Id, Name = source.Character.Name, DelayMs = delay, Moved = positionMoved, Recipients = recipients
        });
    }

    // 官方 noti 0x06AB（DOODLE_JUMP）只把可跳开关挂到“当前场景对象”（处理器 0x00973A50 写 +0xC），
    // 全局 0x06317CF9 在每次切场景时由 0x02A8C5F0 依新场景对象重同步（调用点 0x27FCB67）；
    // 因此该开关属于当前城镇场景，进入城镇场景后必须重新下发，离开时补发 0（客户端也会自行重算为 0）。
    void PublishTownJump(Member member, bool enabled)
    {
        if (!townJump) return;
        var sender = member.Sender;
        bool StillMember() { lock (gate) return members.TryGetValue(sender, out var live) && ReferenceEquals(live, member); }
        Func<bool> canSend = enabled ? () => member.Owner.IsCurrent && StillMember() : () => member.Owner.IsCurrent;
        sender.Post(0, (ushort)NotiPacketType.DOODLE_JUMP, TownJumpPackets.Notice(enabled),
            enabled ? "town_jump_enable" : "town_jump_disable", canSend);
    }

    // 只枚举当前场景，固定接收者快照后入队。
    Member[] Peers(Member source) => scenes[source.Scene].Where(member => !ReferenceEquals(member, source)).ToArray();

    GameConnectionSender[] RemoveCore(GameConnectionSender sender, byte[]? departureEffect = null, byte[]? prepareEffect = null, byte[]? destinationArea = null,
        IReadOnlySet<ushort>? preserveActors = null)
    {
        if (!members.Remove(sender, out var departed))
            return [];
        characters.Remove(departed.Character.Id);
        // 离场不再补发 06AB(0)：官方 4 份抓包里 06AB 出现 0 次；客户端每次切场景会按新场景对象
        // （0x02A8C5F0，调用点 0x27FCB67）自行重算该全局，旧场景的 0 没有意义。
        expertStores?.TryClose(departed.Character.Id, out _);
        var scene = scenes[departed.Scene];
        scene.Remove(departed);
        if (scene.Count == 0)
            scenes.Remove(departed.Scene);
        sender.InvalidateScene();
        // 取消回调在异步执行时也按精确成员身份清理。
        var peers = scene.ToArray();
        foreach (var target in peers)
            target.Sender.Leave(departed.Character.Id, departed.Serial, departureEffect,
                departureEffect is null ? null : () => departed.Owner.IsCurrent, prepareEffect, destinationArea,
                hideActor: preserveActors?.Contains(target.Character.Id) == true);
        return [.. peers.Select(peer => peer.Sender)];
    }

    // areaSwitch=true 对应同频道内的普通区域迁移，官方实测有两种形态：
    // 远区（目标区域内没有对方）本人：06(对方) → 23 → 24 → 02(对方) → 23(对方区域)，对方只收 23(本人新区域)；
    // 同区（对方就在目标区域）本人：06 → 23 → 24 → 02 → 03 → 23 → 22，对方收 03 → 23 → 22（不再重投 02/06）。
    // 首次入城与团本候战区仍走默认双方完整入场。
    public void Join(AccountOwners.Lease owner, GameConnectionSender sender, Character character, ChannelIdentity? entry = null,
        string adventureName = "", DfoServer.Game.Pvp.PvpDisplayGrade pvpGrade = default, RaidTownScope? scope = null,
        bool areaSwitch = false, IReadOnlyCollection<GameConnectionSender>? previousPeers = null, bool preserveKnown = false) => owner.Execute(() =>
    {
        lock (gate)
        {
            RemoveCore(sender);
            // 同一角色被新generation选中时，只清理旧连接成员，不允许其稍后删掉新成员。
            if (characters.TryGetValue(character.Id, out var old))
                RemoveCore(old.Sender);
            var capturedScope = scope ?? RaidTownScope.Public;
            var joined = new Member(owner, sender, SceneOf(owner, character, entry ?? channel, capturedScope), character, ++serial, adventureName)
                { PvpGrade = pvpGrade, Scope = capturedScope };
            members.Add(sender, joined);
            characters.Add(character.Id, joined);
            if (!scenes.TryGetValue(joined.Scene, out var scene))
                scenes.Add(joined.Scene, scene = []);
            scene.Add(joined);
            var peers = Peers(joined);
            // 同频道换区广播的 23 与本人 23/24 一致：dir 字节写 0（官方 refload-23101 92.185）。
            var bodies = Capture(joined, zeroDirection: areaSwitch);
            // 区域内换区：06AB 只在本人 24 之后、同伴入场帧之前补一次。官方抓包里切区没有 06AB，
            // 但客户端切场景按新场景对象重算该全局，不补会让城镇跳跃在换区后失效。
            if (areaSwitch) PublishTownJump(joined, true);
            foreach (var peer in peers)
            {
                sender.Enter(Projection(peer, joined, Capture(peer, zeroDirection: areaSwitch)));
                // 同区迁移时对方已持有本人 Actor：只补 03 → 23 → 22，重投 02 会重建对象并触发资源重载。
                // 选图/副本返城这类「离开时只隐藏、客户端仍保留对象」的重入也必须保留 known：
                // membership 变化时先 06 再 02 会清掉客户端队伍槽，且客户端不会重问（永不自愈）。
                using (preserveKnown ? peer.Sender.PreserveKnownActors() : null)
                    peer.Sender.Enter(Projection(joined, peer, bodies) with
                        { Mode = areaSwitch ? TownEnterMode.Known : TownEnterMode.Full });
                // 同区换区本人那一批保持 06 → 23 → 24 → 02 → 03 → 23 → 22（参考服 117.949），
                // 夫妻信息让出这一批，改由换区窗口结束后的真实移动补发；首次入城等其它形态不变。
                if (areaSwitch) joined.MarriageCatchUp = true;
                else PublishMarriage(peer, joined, allowSwitchWindow: true, phase: "join");
                PublishMarriage(joined, peer, allowSwitchWindow: true, phase: "join");
                if (expertStores?.TryGet(peer.Character.Id, out var store) == true)
                {
                    var visible = CaptureVisibility(peer, joined);
                    sender.Post(0, (ushort)NotiPacketType.CREATE_EXPERT_JOB_STORE,
                        ExpertJobPackets.CreateStoreNotice(store), "expert_job_existing_store",
                        () => visible() && expertStores.TryGet(store.OwnerId, out var live) && live.Instance == store.Instance);
                }
            }
            // 远区重建：已被 06 清掉的旧场景同伴仍要补 02 + 23(其当前区域)，否则客户端对象被销毁且队伍槽被清。
            if (areaSwitch && previousPeers is not null)
                foreach (var previous in previousPeers)
                    if (peers.All(peer => !ReferenceEquals(peer.Sender, previous)) &&
                        members.TryGetValue(previous, out var far))
                        sender.Enter(Projection(far, joined, Capture(far, zeroDirection: true), sameScene: false) with { Mode = TownEnterMode.Location });
            // 登录/首次入城保持原位置（同伴入场之后）下发；区域内换区已在 24 之后补过，不重复。
            if (!areaSwitch) PublishTownJump(joined, true);
            // 换区窗口从这一刻开始：窗口内任何 03F8（Refresh/AlignPhase/补发）都不发，
            // 成员对象随下次 Join 重建，时间戳不会跨场景残留。
            if (areaSwitch && joined.MarriageCatchUp)
                joined.MarriageCatchUpAt = NowMs();
            return true;
        }
    });
    // 进区24只读目标场景的现有成员；不加入、不广播，也不改变任何成员或可见性关系。
    // 调用方必须在Join之前取快照，才能让24先于同场景peer的Actor/State/Area/Position写出。
    internal Character[] ScenePeers(AccountOwners.Lease owner, Character character, ChannelIdentity? entry = null,
        RaidTownScope? scope = null) =>
        owner.Execute(() =>
        {
            lock (gate)
            {
                var scene = SceneOf(owner, character, entry ?? channel, scope ?? RaidTownScope.Public);
                return scenes.TryGetValue(scene, out var members)
                    ? members.Where(member => member.Character.Id != character.Id &&
                            member.Owner.IsCurrent && member.Scope.IsCurrent)
                        .OrderBy(member => member.Serial)
                        .Select(member => member.Character)
                        .ToArray()
                    : [];
            }
        });

    public void Move(AccountOwners.Lease owner, GameConnectionSender sender, Character character, ushort scaledSpeed = 100,
        RaidTownScope? scope = null) => owner.Execute(() =>
    {
        lock (gate)
        {
            if (!members.TryGetValue(sender, out var source) || !ReferenceEquals(source.Owner, owner) || source.Character.Id != character.Id)
                throw new InvalidOperationException("Town move without current membership");
            bool positionMoved = source.Character.Position != character.Position;
            bool changed = positionMoved || source.ScaledSpeed != scaledSpeed;
            if (AlignPhase(source, character, "Town move without current membership", scope ?? source.Scope, scaledSpeed))
                return true;
            source.Character = character;
            // 实时速度只归本次场景成员，不加入角色位置或持久化快照。
            source.ScaledSpeed = scaledSpeed;
            FlushMarriageCatchUp(source, positionMoved);
            if (!changed) return true;
            var peers = Peers(source);
            if (peers.Length == 0)
                return true;
            var bodies = Capture(source);
            foreach (var target in peers)
                target.Sender.Move(Projection(source, target, bodies));
            return true;
        }
    });
    // 按角色号重算同屏可见范围（团本隔离场景用）。
    // 建团时只刷新了团长本人的场景，被同意入团的那个人还留在公开场景里，
    // 于是团长在「团内场景」、新成员在「公开场景」，两边互相看不见。
    // 加入/离队后对每个团员的会话各调用一次本方法，把他搬进/搬出团队场景。
    internal bool RefreshScopeByCharacter(ushort characterId, RaidTownScope? scope)
    {
        AccountOwners.Lease memberOwner;
        GameConnectionSender? sender;
        Character? character;
        lock (gate)
        {
            if (!characters.TryGetValue(characterId, out var member)) return false;
            memberOwner = member.Owner;
            sender = member.Sender;
            character = member.Character;
        }
        if (sender is null || character is null || scope is null) return false;
        try
        {
            Refresh(memberOwner, sender, character, broadcast: false, allowMissing: true, scope: scope, sameAreaOnly: true);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    // 同一场景换装只更新快照。完成任务换成新的 PVF 阶段时先迁场景，再按入场投递。
    public void Refresh(AccountOwners.Lease owner, GameConnectionSender sender, Character character, string? adventureName = null,
        bool broadcast = true, bool marriageOnly = false, DfoServer.Game.Pvp.PvpDisplayGrade? pvpGrade = null, bool allowMissing = false,
        RaidTownScope? scope = null, bool sameAreaOnly = false) => owner.Execute(() =>
    {
        lock (gate)
        {
            if (!members.TryGetValue(sender, out var source) || !ReferenceEquals(source.Owner, owner) || source.Character.Id != character.Id)
            {
                if (allowMissing) return false;
                throw new InvalidOperationException("外观刷新缺少当前场景成员");
            }
            // 团通知可能落在位置已提交而真实旅行尚未发布的窗口；由原旅行完成跨区清场。
            if (sameAreaOnly && (source.Scene.Town != character.Position.Town || source.Scene.Area != character.Position.Area))
                return false;
            if (adventureName is not null) source.AdventureName = adventureName;
            if (pvpGrade is { } grade) source.PvpGrade = grade;
            if (AlignPhase(source, character, "外观刷新缺少当前场景成员", scope ?? source.Scope))
                return true;
            bool clearMarriage = source.Character.Marriage?.Active == true && character.Marriage?.Active != true;
            source.Character = character;
            if (!broadcast) return true;
            var peers = Peers(source);
            if (peers.Length == 0)
                return true;
            if (marriageOnly)
            {
                // 换区窗口内只补外观/状态，03F8 留给窗口结束后的补发，避免和进区那一批挤在一起。
                foreach (var target in peers) PublishMarriage(source, target, clearMarriage, phase: "refresh");
                return true;
            }
            var bodies = Capture(source);
            foreach (var target in peers)
            {
                target.Sender.Refresh(Projection(source, target, bodies));
                PublishMarriage(source, target, clearMarriage, phase: "refresh");
            }
            return true;
        }
    });
    // 完成任务会换掉同一城镇区域的 PVF 阶段。人还在，只是地图路径变了。
    // 旧阶段同屏离场，新阶段入场；城镇或区域变了仍视为没有当前成员。
    bool AlignPhase(Member source, Character character, string mismatch, RaidTownScope scope, ushort? scaledSpeed = null)
    {
        if (source.Scope == scope && source.Character.Position.Town == character.Position.Town &&
            source.Character.Position.Area == character.Position.Area &&
            source.Character.CompletedQuests == character.CompletedQuests &&
            (source.Character.Guild?.Id ?? 0) == (character.Guild?.Id ?? 0) &&
            source.Character.Marriage == character.Marriage &&
            source.Character.WeddingHall == character.WeddingHall)
            return false;
        var next = SceneOf(source.Owner, character, source.Channel, scope);
        if (source.Scene == next && source.Scope == scope)
            return false;
        if (next.Channel != source.Channel || next.Town != source.Scene.Town || next.Area != source.Scene.Area)
            throw new InvalidOperationException(mismatch);
        if (scaledSpeed is { } speed) source.ScaledSpeed = speed;
        var previous = scenes[source.Scene];
        previous.Remove(source);
        if (previous.Count == 0)
            scenes.Remove(source.Scene);
        else
            foreach (var target in previous.ToArray())
                target.Sender.Leave(source.Character.Id, source.Serial, hideActor: true);
        // 同town/area不能借异区23隐藏实体；阶段隔离只隐藏地图实体，不销毁队伍引用。
        var cleared = source.Sender.ClearScene(SceneActorClear.Hide);
        cleared.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        source.Scene = next;
        source.Scope = scope;
        source.Serial = ++serial;
        source.Character = character;
        if (!scenes.TryGetValue(next, out var scene))
            scenes.Add(next, scene = []);
        scene.Add(source);
        PublishTownJump(source, true);
        var peers = Peers(source);
        if (peers.Length == 0)
            return true;
        var bodies = Capture(source);
        foreach (var peer in peers)
        {
            source.Sender.Enter(Projection(peer, source, Capture(peer)));
            // 同场景双方一起迁阶段时客户端仍持有旧 serial 的对象；membership 变化先 06 再 02 会清队伍槽，
            // 阶段迁移只换场景键，保留 known 并补 03/23/22 即可（旧阶段实体已由上面的 hide 处理）。
            using (peer.Sender.PreserveKnownActors())
                peer.Sender.Enter(Projection(source, peer, bodies));
            // 阶段迁移同样受换区窗口约束：本人（发送方）与刚被重投场景的同伴（接收方）都不补 03F8。
            PublishMarriage(peer, source, phase: "align-phase", receiverWindowToo: true);
            PublishMarriage(source, peer, phase: "align-phase", receiverWindowToo: true);
            if (expertStores?.TryGet(peer.Character.Id, out var store) == true)
            {
                var visible = CaptureVisibility(peer, source);
                source.Sender.Post(0, (ushort)NotiPacketType.CREATE_EXPERT_JOB_STORE,
                    ExpertJobPackets.CreateStoreNotice(store), "expert_job_existing_store",
                    () => visible() && expertStores.TryGet(store.OwnerId, out var live) && live.Instance == store.Instance);
            }
        }
        return true;
    }

    // 精确清理仅持成员锁，不获取任何账号锁。返回本次收到离场帧的旧场景同伴，供同频道区域迁移补发异区资料。
    public GameConnectionSender[] Remove(GameConnectionSender sender, byte[]? departureEffect = null, byte[]? prepareEffect = null,
        byte[]? destinationArea = null, IReadOnlySet<ushort>? preserveActors = null)
    {
        lock (gate)
            return RemoveCore(sender, departureEffect, prepareEffect, destinationArea, preserveActors);
    }
    public int Count { get { lock (gate) return members.Count; } }

    // 普雷名册行 +0x27 的地点：2=在攻坚团城镇（等待区域），1=在城镇其它区域。
    public ushort RaidLocation(ushort characterId)
    {
        lock (gate)
            return (ushort)(!characters.TryGetValue(characterId, out var member) || member.Scope.Scene.Raid is null ? 1 : 2);
    }

    // 原生宠物通知直接更新既有实体；复用同一场景及发送队列，不为此重发Actor或创建另一套在线目录。
    // 唯一例外是夫妻简易信息（1016）：换区窗口内调用方哪怕直接走通用发布，也一律拦下。
    public void Publish(AccountOwners.Lease owner, GameConnectionSender sender, ushort opcode, byte[] body, string action,
        Func<Character, Character, bool>? recipient = null) => owner.Execute(() =>
    {
        lock (gate)
        {
            if (!members.TryGetValue(sender, out var source) || !ReferenceEquals(source.Owner, owner)) return false;
            foreach (var target in Peers(source))
            {
                if (recipient?.Invoke(source.Character, target.Character) == false) continue;
                if (opcode == 1016 && !MarriageWindowAllows(source, target, "publish", receiverToo: false)) continue;
                target.Sender.Post(0, opcode, body, action, CaptureVisibility(source, target, recipient));
            }
            return true;
        }
    });

    // 只读取既有成员快照，不取目标账号锁；房间成员不能作为别人传送的落点。
    public TeleportTarget? TeleportTarget(ChannelIdentity channel, string? name = null, int characterId = -1)
    {
        lock (gate)
        {
            var member = characterId > 0 && characterId <= ushort.MaxValue ? characters.GetValueOrDefault((ushort)characterId) :
                members.Values.FirstOrDefault(value => string.Equals(value.Character.Name, name, StringComparison.OrdinalIgnoreCase));
            return member is not null && member.Owner.IsCurrent && member.Channel == channel && member.Scene.RoomAccount is null
                ? new(member.Character.Id, member.Character.Name, member.Character.Position, member.Channel, member.Serial,
                    member.Character.Level, member.Character.Job, member.Character.GrowType) : null;
        }
    }
    public bool CurrentTeleportTarget(TeleportTarget target) => TeleportTarget(target.Channel, characterId: target.CharacterId) == target;
}
