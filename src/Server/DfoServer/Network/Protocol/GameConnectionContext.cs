using DfoServer.Game.Session;
using DfoServer.Game.Accounts;
using System.Net;
using DfoServer.GameWorld.Channels;
using DfoServer.Network.Builders;

namespace DfoServer.Network.Protocol;

internal sealed record DungeonSupportScene(DfoServer.Game.Dungeons.FormalDungeonReceipt Receipt, uint Serial);

internal sealed class GameConnectionContext(ConnectionContext connection, AccountOwners.Lease owner, GameSession session, GameConnectionSender sender,
    IGameConnectionActivity? activity = null, ChannelIdentity channel = default)
{
    internal MarriageAppearance? MarriageAppearance { get; init; }
    // 仅记录本连接已写出的任务期段；账号任务状态仍由原Session和仓储持有。
    internal (long Epoch, long Period)? BattlePassMissionDisplay { get; set; }
    // 只保存实际发布的活动周期；进度和领奖资格由账号账本读取。
    internal (long Epoch, int Week)? Strongway2019EventDisplay { get; set; }
    // 本连接当前目录的账号材料显示槽；余额仍只取Selected的钱包，不进入实体库存。
    internal (long Epoch, int[] ItemIds)? ActivityCalendarItems { get; set; }
    internal PartyCardScene? PartyCardScene { get; set; }
    internal DfoServer.Network.Projection.FiendwarCounterRoom? FiendwarCounterRoom { get; set; }
    internal DfoServer.Game.Dungeons.FiendwarKeyLeaseMessage? FiendwarWrittenOffer { get; set; }
    internal DfoServer.Network.Projection.AntonNativeRoom? AntonNativeRoom { get; set; }
    // 写帧回调与入站分派可在不同线程执行，整份场景身份通过单个引用发布。
    internal volatile DungeonSupportScene? SupportPartyScene;
    internal uint SupportCommandSequence { get; set; }
    internal Func<Task>? AfterDispatch { get; set; }
    internal DfoServer.Network.Projection.ServerEventProjection? ServerEvents { get; set; }
    internal DfoServer.Network.Projection.DailyAttendanceProjection? DailyAttendance { get; set; }
    internal DfoServer.Network.Projection.MonsterMockBattleProjection? MonsterMockBattle { get; set; }
    internal DfoServer.Network.Projection.Strongway2019Projection? Strongway2019 { get; set; }
    public DfoServer.Network.Projection.PartyDirectoryProjection? PartyDirectory { get; set; }
    // 仅记录本连接实际写出的攻坚展示，不拥有玩法状态；断线/新连接自然失效。
    internal DfoServer.Network.Projection.RaidCombatDisplayIdentity? RaidDisplay { get; set; }
    // 仅记录本连接已写出的开局飞鸟及登船场景，不改变原Battle准备时钟或准入。
    internal (long Epoch, ushort Character, Guid Instance)? PreyFlightDisplay { get; set; }
    internal (long Epoch, ushort Character, Guid Instance)? PreyBoardingDisplay { get; set; }
    // 重返已绑定但落位尚未完成时，原668重试必须继续位置提交与初始化。
    internal (long Epoch, ushort Character, Guid Instance)? PreyRejoinPending { get; set; }
    // 失败601和结束587各自按实际写帧去重；不保存业务终态或奖励资格。
    // 失败展示只记录本连接已写出的601、587演出、587终态，不拥有团本业务状态。
    internal (long Epoch, ushort Character, Guid Instance, int Phase, byte Stage)? PreyFailureDisplay { get; set; }
    // 601+587[3] 与回场后的 587[6] 各只发一次；用显式 latch 防止投影重入在 written 回调前重复入队（失败公告播两遍）。
    internal (Guid Instance, int Phase)? PreyFailureResultSent { get; set; }
    internal (Guid Instance, int Phase)? PreyFailureEndedSent { get; set; }
    internal (Guid Instance, long Event)? PreyWarningDisplay { get; set; }
    // 1595/op3 区域播报：本连接实际写出的 (实例, 阶段, 事件代)，不拥有战斗或播报业务状态。
    internal (Guid Instance, int Phase, long Event)? PreyNoticeDisplay { get; set; }
    internal bool PreyBoardingPending(Guid instance) => Session.Selected is { } character &&
        Session.StartedRaid?.InstanceId == instance &&
        PreyBoardingDisplay != (Session.SelectionEpoch, character.Id, instance);
    internal byte[]? RaidRosterDisplay { get; set; }
    internal DfoServer.Game.Raids.RaidWeeklyCycle? RaidClearLukeCycle { get; init; }
    internal (long Epoch, byte[] Body)? RaidClearDisplay { get; set; }
    internal byte[]? RaidParticipationBody { get; set; }
    internal DfoServer.Game.Raids.RaidRunDisplay[] RaidParticipationRows { get; set; } = [];
    internal byte[]? RaidHpBody { get; set; }
    internal (Guid Run, bool Available)? RaidRetryDisplay { get; set; }
    internal (Guid Instance, byte[] Body)? LukeCardsDisplay { get; set; }
    internal (long Epoch, int Day)? LukeChannelCardsDisplay { get; set; }
    internal Guid LukeNamedInstance { get; set; }
    internal Dictionary<int, bool> LukeNamedDisplays { get; } = [];
    internal DfoServer.Network.Projection.RaidCombatDisplayIdentity? RaidMoviePrompt { get; set; }
    internal DfoServer.Network.Projection.RaidCombatDisplayIdentity? RaidMovieCards { get; set; }
    // 同一实例/阶段一份合并个人结果及一张完整团队表，按实际写帧位图去重。
    internal (DfoServer.Network.Projection.RaidCombatDisplayIdentity Identity, byte Mask)? PreyResultDisplay { get; set; }
    internal DfoServer.Network.Projection.RaidCombatDisplayIdentity? AntonCardsDisplay { get; set; }
    internal HashSet<DfoServer.GameWorld.Raids.RaidTimer> AntonTimerDisplays { get; } = [];
    // 普雷596只在计时器代变化或场景重建时下发一次：客户端每次收596都会把start重置为now，
    // 逐秒重发会让商人进度条永远停在0%（见015B56D0/01DD06B0频道0x32）。
    internal Dictionary<DfoServer.GameWorld.Raids.RaidTimer, (long Generation, long Scene)> PreyTimerDisplays { get; } = [];
    // 鲁赫斯计时窗口由客户端逐帧的 015B5B40 按 583 的 [MERCHANT] 值建立；同一批里紧跟符号的 596
    // 可能早于该窗口而丢掉 vtable+0x10 通知。记下本连接实际写出的 [MERCHANT] 值与待补发代，
    // 下一轮投影再补写一次同代 596；不逐秒重发，不新增时间常量。
    internal int PreyMerchantSymbolShown { get; set; } = -1;
    internal (DfoServer.GameWorld.Raids.RaidTimer Timer, long Generation)? PreyMerchantTimerMakeUp { get; set; }
    // 同一代商人计时器只允许补发一次；防止 PreyTimerDisplays/scene 代变化导致每轮重复 596 把客户端进度重置为 0。
    internal (DfoServer.GameWorld.Raids.RaidTimer Timer, long Generation)? PreyMerchantMakeUpSent { get; set; }
    // 普雷 59/3↔4↔5 侧区切换按参考服 ref-tail2 只发 23/24 + 精简队伍/名册，
    // 不重投 USERINFO(0002)、583、全量591；普通组队路径不受影响。
    internal bool PreySideSwitchMinimal { get; set; }
    // 最多保留当前团本的节点展示；只在写帧成功后记录，避免重复Clear触发原生横幅。
    internal DfoServer.Network.Projection.AntonSymbolDisplay AntonSymbols { get; } = new();
    internal Guid AntonDungeonDisplayInstance { get; set; }
    // 符号2的重复1会重新播火山字幕；仅记录本人连接实际写出的值。
    internal (Guid Instance, int Value)? AntonMeteoDisplay { get; set; }
    // 当前连接、当前实例最多6个影片符号与8个孵化召唤符号；发送FIFO确认后更新。
    internal Guid AntonMovieDisplayInstance { get; set; }
    internal (Guid Instance, long Event) AntonKillAllDisplay { get; set; }
    internal Dictionary<int, long> AntonMovieDisplays { get; } = [];
    internal Guid AntonHatcheryDisplayInstance { get; set; }
    internal Dictionary<int, long> AntonHatcheryDisplays { get; } = [];
    internal System.Collections.Immutable.ImmutableDictionary<ushort, int> FiendwarUsers { get; set; } = System.Collections.Immutable.ImmutableDictionary<ushort, int>.Empty;
    internal System.Collections.Immutable.ImmutableDictionary<int, DfoServer.Game.Raids.FiendwarUnit> FiendwarEnemies { get; set; } = System.Collections.Immutable.ImmutableDictionary<int, DfoServer.Game.Raids.FiendwarUnit>.Empty;
    internal System.Collections.Immutable.ImmutableDictionary<int, DfoServer.Game.Raids.FiendwarUnit> FiendwarMonsters { get; set; } = System.Collections.Immutable.ImmutableDictionary<int, DfoServer.Game.Raids.FiendwarUnit>.Empty;
    internal System.Collections.Immutable.ImmutableDictionary<(byte Area, byte Kind), FiendwarTimerRow> FiendwarTimers { get; set; } = System.Collections.Immutable.ImmutableDictionary<(byte, byte), FiendwarTimerRow>.Empty;
    // 597仅记录当前实例实际写出的秒数；读写均沿本人owner，排队但失效的快照不占展示资格。
    internal (Guid Instance, uint Remaining)? FiendwarRemainingDisplay { get; set; }
    internal (Guid Instance, long Sequence)? FiendwarSupportDisplay { get; set; }
    // 仅八个设施符号81–88；沿发送泵本人owner记录实际写帧结果，START成功后重新同步。
    internal Guid FiendwarFacilityDisplayInstance { get; set; }
    internal Dictionary<int, int> FiendwarFacilityDisplays { get; } = [];
    internal void ResetFiendwarFacilityDisplay()
    {
        FiendwarFacilityDisplayInstance = Guid.Empty;
        FiendwarFacilityDisplays.Clear();
    }
    // 仅当前实例的五个原生影片符号和实际区域；FIFO写帧成功后才确认事件代。
    internal Guid FiendwarEventDisplayInstance { get; set; }
    internal Dictionary<int, long> FiendwarMovieDisplays { get; } = [];
    internal Dictionary<int, long> FiendwarWarningDisplays { get; } = [];
    internal Dictionary<int, DfoServer.GameWorld.Raids.RaidDungeonState> AntonDungeonDisplays { get; } = [];
    internal Dictionary<DfoServer.GameWorld.Raids.RaidTimer, DfoServer.Network.Projection.LukeTimerDisplay> LukeTimerDisplays { get; } = [];
    internal Dictionary<byte, (Guid Instance, int Phase, int Target)> PreyMarkerDisplays { get; } = [];
    internal DfoServer.Network.Projection.PreyBoardingProjection? PreyBoarding { get; set; }
    internal DfoServer.Network.Projection.FiendwarResidentEntryProjection? FiendwarResidentEntry { get; set; }
    internal DfoServer.Network.Projection.LukePhaseExitProjection? LukePhaseExit { get; set; }
    // 只重试本连接已经开过窗的引导终局回候战。断线后的新连接没有这份槽。
    internal DfoServer.Network.Projection.PreyGuideWaitingRetry PreyGuideWaiting { get; } = new();
    // 城镇同屏判定：组队增补只在接收者当前看不到该成员（异区域/异房间）时补成员 Actor，
    // 同屏时客户端已有对象，重投 02 会重建成员对象（参考服 refparty 抓包没有 0002）。
    internal Func<ushort, ushort, bool>? SharesTownScene { get; set; }
    public int Id => connection.Id;
    public IPAddress Peer => connection.Peer;
    // 客户端实际抵达的服务端本地地址；connection 模式用它向该客户端通告可达的中转地址。
    public IPAddress? LocalAddress => connection.LocalAddress;
    // 组队/竞技场UDP中转；关闭时为null，NOTI11保持客户端上报值。
    public DfoServer.Network.Relay.PartyRelayService? PartyRelay { get; init; }
    public CancellationToken Stop => connection.Stop;
    public AccountOwners.Lease Owner { get; } = owner;
    public GameSession Session { get; } = session;
    public DfoServer.Network.Projection.ChatEmoticonProjection? ChatEmoticons { get; set; }
    public GameConnectionSender Sender { get; } = sender;
    // 后台翻牌与本连接收包共用执行边界，提交后的差量发布完才允许下次资产修改。
    public SemaphoreSlim CommandGate => Session.CommandGate;
    internal DispatchGateScope? DispatchGates { get; set; }
    public DfoServer.Network.Projection.DungeonElevatorProjection? Elevator { get; set; }
    public DfoServer.Network.Projection.DungeonAltarProjection? Altar { get; set; }
    public DfoServer.Network.Projection.LostLandProjection? LostLand { get; set; }
    public ChannelIdentity Channel => Session.ChannelEntry?.Identity ?? channel;
    public DfoServer.Network.Projection.DungeonDeathProjection? Death { get; set; }
    public DfoServer.Network.Projection.DungeonCardProjection? Cards { get; set; }
    // 大会副本宝箱每行已选卡序号（255=未选），仅在发出 NOTI388 后使用。
    public DfoServer.Network.Projection.PremiumContractProjection? Premiums { get; set; }
    public DfoServer.Network.Projection.PcRoomProjection? PcRoom { get; set; }
    public DfoServer.Network.Projection.CreatureRuntimeProjection? Creatures { get; set; }
    // 每日礼盒只保存已发视图与连接时钟，不拥有角色次数。
    public DfoServer.Network.Projection.Inventory.DailyRetainedBoosterProjection? BoosterUses { get; set; }
    public DfoServer.Network.Projection.DazzlementTowerProjection? Dazzlement { get; set; }
    public DfoServer.Network.Projection.PcRoomTimePointProjection? PcRoomTimePoint { get; set; }
    public DfoServer.Network.Projection.WeeklyAttendanceProjection? WeeklyAttendance { get; set; }
    // 名册请求的协议握手状态；Selected/Ready 只保存在 GameSession。
    public bool RosterRequested { get; set; }
    // 只记录本连接的原生握手；不改变监听端点或伪造当前频道身份。
    public bool HasEnteredWorld { get; set; }
    public bool ChannelSelectionRequired { get; set; }
    internal DfoServer.Network.Projection.LukeRewardResultProjection LukeResults { get; } = new();
    internal DfoServer.Network.Projection.AntonRewardResultProjection AntonResults { get; } = new();
    internal DfoServer.Network.Projection.AntonFailureResultProjection AntonFailureResult { get; } = new();
    // 返回选角时服务端已主动推送名册；用于吞掉客户端随后重复的 C2S8，避免双重名册刷新。
    public bool SelectionRosterPushed { get; set; }
    // 可选活动只暴露操作门禁与连接收尾；具体状态由对应模块拥有。
    public IGameConnectionActivity? Activity { get; } = activity;
    public bool BlocksTownActions => Activity?.BlocksTownActions == true || Session.Strongway2019BlocksTownActions ||
        Session.Phase is SessionPhase.Loading or SessionPhase.Dungeon or SessionPhase.Settlement or SessionPhase.PvpRoom;

    // 私有包序号只在本次连接内递增；从1开始，回绕到0前必须结束连接，不能复用已发序号。
    uint monsterAiSerial;
    internal uint NextMonsterAiSerial()
    {
        uint next = Interlocked.Increment(ref monsterAiSerial);
        return next != 0 ? next : throw new InvalidOperationException("怪物AI私包序号已回绕，必须重建连接");
    }

    public void Disconnect() => connection.Disconnect();

    public Task Reply(CmdPacketType opcode, byte[] body, string action, Func<bool>? canSend = null) => Sender.Send(1, (ushort)opcode, body, action, canSend);
    public Task Reply(ClientFailurePacket packet, string action, Func<bool> canSend)
    {
        ArgumentNullException.ThrowIfNull(canSend);
        return Reply(packet.Opcode, packet.Body, action, canSend);
    }

    // 调用方仍提供原业务回执的发送资格；不会自动绕过事务、角色代次或场景校验。
    public Task NotifyNotice(ServerNoticeDisplay display, string text, string action, Func<bool> canSend)
    {
        ArgumentNullException.ThrowIfNull(canSend);
        return Notify(NotiPacketType.SERVER_NOTICE_MESSAGE, ServerNoticePackets.Message(display, text), action, canSend);
    }

    public Task Notify(NotiPacketType opcode, byte[] body, string action, Func<bool>? canSend = null) => Sender.Send(0, (ushort)opcode, body, action, canSend);
    public Task NotifyProtected(NotiPacketType opcode, byte[] body, string action, Func<bool>? canSend = null) => Sender.SendProtected(0, (ushort)opcode, body, action, canSend);
}
