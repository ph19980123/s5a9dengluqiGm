using DfoServer.Game.Characters;
using DfoServer.Game.Raids;
using DfoServer.Game.Session;
using DfoServer.GameWorld.Raids;
using DfoServer.Infrastructure;
using DfoServer.Network.Builders;
using DfoServer.Network.Parsers;
using DfoServer.Network.Projection;
using DfoServer.Network.Protocol;

namespace DfoServer.Network.Handlers;

// 招募及开战复用正式会话身份；首阶段提交与进图、战斗奖励按各自领域边界处理。
// 魔界大战不是团本：建队走 SET_PARTY_INFO(kind=5)，开战走 C2S 1652（见 DungeonHandler.EvildomWar），
// 这里不为它补建类型 6 的团本记录。
internal sealed partial class RaidHandler(ServerLog log, RaidCatalog catalog, RaidRegistry registry, OnlineSessionDirectory? online = null,
    AntonRaidStart? start = null, LukeRaidStart? lukeStart = null, AntonRaidRejoin? rejoin = null,
    Game.Party.PartyService? parties = null, LukeRaidRejoin? lukeRejoin = null, TownProjection? town = null,
    Game.Pvp.PvpRecordQuery? records = null) : IGameCommandModule
{
    public RaidHandler(ServerLog log) : this(log, RaidCatalog.Empty, new RaidRegistry()) { }

    public void Register(GameCommandRegistry commands)
    {
        commands.Register(CmdPacketType.CREATE_RAID, CreateAsync, nameof(RaidHandler));
        commands.Register(CmdPacketType.LEAVE_RAID, LeaveAsync, nameof(RaidHandler));
        commands.Register(CmdPacketType.RAID_ENTRY_COST_INFO, EntryCostAsync, nameof(RaidHandler));
        commands.Register(CmdPacketType.START_RAID, StartAsync, nameof(RaidHandler));
        commands.Register(CmdPacketType.SET_RAID_WAITING, WaitingAsync, nameof(RaidHandler));
        commands.Register(CmdPacketType.MODIFY_RAID_INFO, ModifyAsync, nameof(RaidHandler));
        commands.Register(CmdPacketType.RAID_MANAGER_WORK, ManagerAsync, nameof(RaidHandler));
        commands.Register(CmdPacketType.REQUEST_RAID_INFO, InformationAsync, nameof(RaidHandler));
        commands.Register(CmdPacketType.RAID_OTHER_CHANNEL_LIST, SearchAsync, nameof(RaidHandler));
        commands.Register(CmdPacketType.RAID_OTHER_CHANNEL_USERINFO, OtherUserAsync, nameof(RaidHandler));
        commands.Register(CmdPacketType.RAID_OTHER_CHANNEL_REQUEST_JOIN, CrossRequestAsync, nameof(RaidHandler));
        commands.Register(CmdPacketType.RAID_OTHER_CHANNEL_RESPONSE_JOIN, CrossResponseAsync, nameof(RaidHandler));
        commands.Register(CmdPacketType.RAID_USER_MOVE_CHANNEL_FAIL, CrossCancelAsync, nameof(RaidHandler));
        commands.Register(CmdPacketType.RAID_CHECK_RAID_USER, CheckUserAsync, nameof(RaidHandler));
        commands.Register(CmdPacketType.RAID_MEMBER_CHANGE_STATE, MemberStateAsync, nameof(RaidHandler), UserStateRequirement.WorldReady);
        // CMD668 REJOIN_RAID 与同号 NOTI668 REAL_ESTATE_STATE 是两套枚举，这里只注册命令。
        commands.Register(CmdPacketType.REJOIN_RAID, RejoinAsync, nameof(RaidHandler));
    }

    RaidActor? Actor(GameConnectionContext context, bool leave = false) => context.BlocksTownActions && !leave
        ? null : context.Session.CaptureRaidActor(registry, requireManage: !leave);
    // 频道类型只决定攻坚队类型；魔界大战（0x36 → 6）在 raid.lst 没有定义，不能要求目录存在。
    bool MatchesChannel(RaidActor actor, byte type) => actor.Session.ChannelEntry is { } channel &&
        RaidTypes.FromChannelType(channel.Type) == type;
    // 1361 查询只认 raid.lst 里真有定义的团本；魔界大战的组队走 SET_PARTY_INFO(kind=5)，
    // 不在这里补建类型 6 的记录，因此也不需要频道例外。
    bool MatchesType(RaidActor actor, byte type) => MatchesChannel(actor, type) && catalog.Find(type) is not null;

    async Task<CommandResult> SearchAsync(GameConnectionContext context, Packet request)
    {
        RaidSearchRequest parsed;
        try { parsed = RaidRequests.Search(request.Body); }
        catch (InvalidDataException) { return CommandResult.Unhandled; }
        // 当前查询只返回一次快照，没有后台订阅；原生mode1关闭也不回造成功包。
        if (parsed.Closed) return CommandResult.Handled;
        // 进频道瞬间客户端会自动发一次 833（参考服抓包：登录后 18.5s 自动搜索并收到 756，
        // 客户端就是靠这条 756 才知道「谁在带团」，右键菜单才会出现「参加攻坚队」）。
        // 那一刻会话还没就绪、CaptureRaidActor 取不到人；原来直接 Unhandled 丢弃 → 客户端永远等不到 756。
        // 所以这里不再要求 actor：取不到人就用频道身份作答，守卫只要求会话仍就绪。
        var actor = Actor(context);
        var channelEntry = actor?.Session.ChannelEntry ?? context.Session.ChannelEntry;
        if (channelEntry is null) return CommandResult.Unhandled;
        bool Guard() => actor is null ? context.Session.Ready : actor.IsCurrent;
        // 客户端搜索正文第 9 字节不是稳定的团本类型：普雷频道实测发 0x07（raid.lst 无此类型），而建团用 0x03。
        // 原来这里按“频道类型必须等于解析出的类型”硬拒，整个搜索被判未处理、原生窗口永远等不到 756。
        // 现在：认不出类型就回退到当前频道的团本类型，并且无论如何都回一份 756 快照。
        byte raidType = catalog.Find(parsed.RaidType) is not null
            ? parsed.RaidType
            : RaidTypes.FromChannelType(channelEntry.Type);
        var snapshot = catalog.Find(raidType) is not null ? registry.CrossList(raidType) : [];
        // 833 筛选块 +7（body[8]）=「只查看招募中的攻坚队」：勾上只回未开战的团，
        // 取消勾选后列表必须包含正在攻坚/已结束的团，行里再带 DisplayState 让客户端画绿色「进行中」。
        var candidates = parsed.RecruitingOnly ? snapshot.Where(p => p.Started is null).ToArray() : snapshot;
        var matches = candidates.Where(p => p.Title.Contains(parsed.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
        uint offset = Math.Min(parsed.Offset, (uint)matches.Length);
        // 02171960..0217196D按页号乘33发送偏移，保持同一页宽，不创建额外会话或后台查询。
        var rows = matches.Skip((int)offset).Take(33).ToArray();
        // 目录行只取团自身状态（DisplayState 的 recipient 参数是本连接自己的返城/登船状态，不属于别人的团）。
        var states = rows.ToDictionary(p => p.Key, p => RaidProjection.DisplayState(p, RaidProjection.CombatSnapshot(p)?.View));
        var body = RaidPackets.SearchResults((uint)matches.Length, offset, rows.Select(p =>
            (p.Key, p.TitleBytes, p.Type, p.Leader, CharacterName.Encoding.GetBytes(p.LeaderName),
                p.Members.Single(m => m.Actor.Character == p.Leader).Squad, RaidProjection.CanStart(p, lukeStart is not null),
                checked((byte)p.Members.Length), p.RecruitRoles)).ToArray(), rows.Where(p => p.Guide).Select(p => p.Key).ToHashSet(),
                RaidProjection.PreyLeaderPositions(rows), RaidProjection.Captains(rows), RaidProjection.PreyLeaderLocations(rows), states);
        log.Write("raid_search_request", new { Connection = context.Id, parsed.RaidType, parsed.Offset, parsed.RecruitingOnly,
            Total = matches.Length, Returned = rows.Length, Early = actor is null });
        // 查询回复是请求时的只读快照；目录并发变化不能吞掉唯一756、令原生窗口继续等待。
        await context.Notify(NotiPacketType.RAID_OTHER_CHANNEL_LIST, body, "raid_search_results", Guard);
        return CommandResult.Handled;
    }

    async Task<CommandResult> RejoinAsync(GameConnectionContext context, Packet request)
    {
        uint key;
        try { key = RaidRequests.Rejoin(request.Body); }
        catch (InvalidDataException) { return CommandResult.Unhandled; }
        if (context.Session.CaptureRaidRejoinActor(registry) is not { } actor) return CommandResult.Unhandled;
        if (registry.Find(actor) is { Type: 3, Guide: false, Started: { } currentStart } currentRaid && currentRaid.Key == key &&
            context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Prey, PreyGuide: false } currentPrey &&
            currentPrey.Instance == currentStart.InstanceId &&
            context.PreyRejoinPending != (actor.Epoch, actor.Character, currentStart.InstanceId))
        {
            // 同连接的668只恢复当前展示，不能把已经登船的人再次迁回候战区或重播飞鸟。
            RaidCombatProjection.Notice(context, currentPrey.View, actor);
            await context.Reply(CmdPacketType.REJOIN_RAID, [1], "prey_rejoin_replayed", () =>
                actor.IsCurrent && context.Session.StartedRaid?.InstanceId == currentStart.InstanceId);
            return CommandResult.Handled;
        }
        if (lukeRejoin is not null && rejoin?.Peek(actor.Character) is { Luke: { } reservation })
        {
            var before = registry.Find(key, actor.Channel);
            // Restore会立即把新actor加入战场，必须先拦截该连接Notice；迁城及落位也会产生新revision。
            // 该连接Notice必须排在重返START之后，避免断线前事件先进入空缓存。
            bool preyRejoin = reservation.Battle is { Kind: RaidKind.Prey, PreyGuide: false };
            var rejoinBattle = reservation.Battle.Kind == RaidKind.Fiendwar || preyRejoin ? reservation.Battle : null;
            Action<AntonRaidBattleView, RaidActor>? previousBattleNotice = null;
            Action<AntonRaidBattleView, RaidActor>? heldBattleNotice = null;
            int battleNoticeHeld = 0;
            if (rejoinBattle is { Kind: RaidKind.Fiendwar } || preyRejoin)
            {
                previousBattleNotice = context.Session.RaidBattleNoticeArrived;
                heldBattleNotice = (noticeView, noticeActor) =>
                {
                    if (Volatile.Read(ref battleNoticeHeld) != 0 && noticeActor == actor) return;
                    previousBattleNotice?.Invoke(noticeView, noticeActor);
                };
                context.Owner.Execute(() =>
                {
                    Volatile.Write(ref battleNoticeHeld, 1);
                    context.Session.RaidBattleNoticeArrived = heldBattleNotice;
                    return true;
                });
            }
            void ReleaseBattleNotice(bool publishCurrent)
            {
                if (Interlocked.Exchange(ref battleNoticeHeld, 0) == 0) return;
                // 旧owner不能再执行会话操作；清除拦截标记后，遗留包装委托也只会转发。
                if (!context.Owner.IsCurrent) return;
                context.Owner.Execute(() =>
                {
                    if (ReferenceEquals(context.Session.RaidBattleNoticeArrived, heldBattleNotice))
                        context.Session.RaidBattleNoticeArrived = previousBattleNotice;
                    return true;
                });
                if (publishCurrent && rejoinBattle is { Kind: RaidKind.Fiendwar } &&
                    actor.IsCurrent && context.Session.CurrentRaidBattle(actor) is { } currentBattle &&
                    ReferenceEquals(currentBattle, rejoinBattle))
                    RaidCombatProjection.Notice(context, currentBattle.View, actor);
            }
            try
            {
                var restored = lukeRejoin.Restore(actor, key, callerCommandHeld: true);
                log.Write("luke_raid_rejoin", new { Connection = context.Id, Self = actor.Character, Key = key.ToString("X8"),
                    restored.Accepted, restored.Reason, Phase = restored.Battle?.Phase, Contract = "waiting-room-rejoin" });
                if (restored is { Accepted: true, Raid: { } raid, Battle: { } view })
                {
                    if (preyRejoin) context.PreyRejoinPending = (actor.Epoch, actor.Character, view.Instance);
                    var travel = town is null ? null : context.Session.ReturnLukeRejoinToWaiting(actor);
                    if (travel is null)
                    {
                        ReleaseBattleNotice(false);
                        await context.Reply(CmdPacketType.REJOIN_RAID, RaidPackets.CreateFailure(), "luke_rejoin_travel_failed", () => actor.IsCurrent);
                        return CommandResult.Handled;
                    }
                    await town!.TravelAsync(context, travel);
                    // 漩涡落位会原子更新区域占用及revision；后续发布必须使用落位后的真实快照。
                    if (context.Session.CurrentRaidBattle(actor) is not { } landedBattle ||
                        rejoinBattle is { } expectedBattle && !ReferenceEquals(landedBattle, expectedBattle))
                    {
                        ReleaseBattleNotice(false);
                        await context.Reply(CmdPacketType.REJOIN_RAID, RaidPackets.CreateFailure(), "luke_rejoin_travel_stale", () => actor.IsCurrent);
                        return CommandResult.Handled;
                    }
                    view = landedBattle.View;
                    if (preyRejoin) context.PreyRejoinPending = null;
                    if (before is not null) registry.Publish(new(before, raid));
                    if (restored.Party is { } squad)
                        parties!.Publish(squad.Members.Select(member => new Game.Party.PartyNotice(Game.Party.PartyNoticeKind.Updated,
                            member, Party: squad)));
                    bool RejoinCurrent()
                    {
                        bool current = actor.IsCurrent && registry.Find(actor) is { Type: 2, Started: { } started } currentRaid &&
                            currentRaid.Key == raid.Key && currentRaid.Channel == raid.Channel &&
                            rejoinBattle is { Kind: RaidKind.Fiendwar } && started.InstanceId == rejoinBattle.Instance &&
                            actor.Session.CurrentRaidBattle(actor) is { } active &&
                            ReferenceEquals(active, rejoinBattle) && active.Instance == rejoinBattle.Instance;
                        if (!current) ReleaseBattleNotice(false);
                        return current;
                    }
                    bool Current() => rejoinBattle is { Kind: RaidKind.Fiendwar } ? RejoinCurrent() :
                        actor.IsCurrent && actor.Session.CanPublishRaid(actor, raid) && actor.Session.CanPublishRaidBattle(actor, view);
                    if (raid is not { Type: 3, Guide: false })
                        context.Sender.Post(0, (ushort)(raid.Type == 2 ? NotiPacketType.PREPARE_START_FIEND_WAR : NotiPacketType.PREPARE_START_RAID),
                            [], "raid_rejoin_prepare", Current);
                    if (raid.Type == 2)
                    {
                        // 释放共享/本人命令门禁后，由原reader等待真实START；补Notice可能读SQL，
                        // 不得放进发送泵的written/afterWritten回调。
                        context.AfterDispatch = async () =>
                        {
                            try
                            {
                                bool written = await context.Sender.SendConfirmedAsync(0, (ushort)NotiPacketType.START_FIEND_WAR,
                                    [], "fiendwar_rejoin_started", RejoinCurrent);
                                bool ready = written && context.Owner.Execute(() =>
                                {
                                    if (!RejoinCurrent()) return false;
                                    context.FiendwarTimers = context.FiendwarTimers.Clear();
                                    context.ResetFiendwarFacilityDisplay();
                                    // 仅捕获的历史水位被抑制；排队后新事件仍由最新Notice正常发布。
                                    var field = view.Fiendwar!;
                                    context.FiendwarEventDisplayInstance = field.Instance;
                                    context.FiendwarMovieDisplays.Clear();
                                    context.FiendwarWarningDisplays.Clear();
                                    foreach (var row in field.MovieEvents) context.FiendwarMovieDisplays[row.Key] = row.Value;
                                    foreach (var row in field.WarningEvents) context.FiendwarWarningDisplays[row.Key] = row.Value;
                                    return true;
                                });
                                if (!ready)
                                {
                                    ReleaseBattleNotice(false);
                                    if (context.Owner.IsCurrent && !context.Stop.IsCancellationRequested)
                                        await context.Reply(CmdPacketType.REJOIN_RAID, RaidPackets.CreateFailure(),
                                            "fiendwar_rejoin_start_stale", () => actor.IsCurrent);
                                    return;
                                }
                                ReleaseBattleNotice(true);
                                await context.Reply(CmdPacketType.REJOIN_RAID, [1], "luke_rejoined", RejoinCurrent);
                            }
                            finally { ReleaseBattleNotice(false); }
                        };
                        return CommandResult.Handled;
                    }
                    // 重返替换了全团view，补齐其它连接被旧view守卫过滤的排队展示。
                    if (preyRejoin) ReleaseBattleNotice(false);
                    if (context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Luke or RaidKind.Prey } battle) battle.Publish(view);
                    else if (rejoinBattle is not { Kind: RaidKind.Fiendwar }) RaidCombatProjection.Notice(context, view, actor);
                    await context.Reply(CmdPacketType.REJOIN_RAID, [1], "luke_rejoined", Current);
                }
                else
                {
                    ReleaseBattleNotice(false);
                    await context.Reply(CmdPacketType.REJOIN_RAID, RaidPackets.CreateFailure(), "luke_rejoin_rejected", () => actor.IsCurrent);
                }
            }
            catch
            {
                ReleaseBattleNotice(false);
                throw;
            }
            return CommandResult.Handled;
        }
        if (rejoin is not { Enabled: true })
        {
            // ACK668的0055D870在Luke 0x20/Anton 0x17直接返回；成功ACK不安装团本或队伍，不能冒充恢复。
            log.Write("raid_start_request", new { Connection = context.Id, Self = actor.Character, Key = key.ToString("X8"),
                Error = RaidPackets.CreateUnavailable, Reason = "formal-raid-rejoin-unavailable" });
            await context.Reply(CmdPacketType.REJOIN_RAID, RaidPackets.CreateFailure(), "raid_rejoin_rejected", () => actor.IsCurrent);
            return CommandResult.Handled;
        }
        var decision = Decide(actor, key);
        var recovery = decision.Matched && parties is not null ? registry.RestoreAnton(actor, key, rejoin, parties) : null;
        if (recovery is { Restored: true, Party: not null })
        {
            await PublishAntonRejoinAsync(context, actor, key, recovery);
            return CommandResult.Handled;
        }
        log.Write("raid_rejoin_rejected", new { Connection = context.Id, Self = actor.Character, Key = key.ToString("X8"),
            decision.Reason, decision.OldEpoch, decision.NewEpoch, decision.Slot, decision.Squad,
            decision.OldSessionReleased, OwnerReplace = recovery?.Restored == true ? "bound-new-owner" : decision.OwnerReplace,
            LoadingBarrier = recovery is { Restored: true, Run: not null } ? "original-run-awaiting-client" : decision.LoadingBarrier, decision.Unknown,
            StateRestored = recovery?.Restored ?? false, StateReason = recovery?.Reason,
            Instance = recovery?.Instance, Run = recovery?.Run, Error = RaidPackets.CreateUnavailable });
        await context.Reply(CmdPacketType.REJOIN_RAID, RaidPackets.CreateFailure(), "raid_rejoin_rejected", () => actor.IsCurrent);
        return CommandResult.Handled;
    }

    // 入城完成后下发。客户端无本地团记录且 key 高位匹配时才会自动发 668；异频道不下发，避免走到缺低 16 位的提示回调。
    internal async Task NotifyDisconnAsync(GameConnectionContext context)
    {
        if (rejoin is null || context.Session.Selected is not { } character || !rejoin.HasCandidate(character.Id)) return;
        if (Actor(context) is not { } actor)
        {
            log.Write("raid_rejoin_rejected", new { Connection = context.Id, Character = character.Id, Reason = "rejoin-actor-unavailable" });
            return;
        }
        if (lukeRejoin?.CanNotice(actor) == true && rejoin.Peek(actor.Character) is { } luke)
        {
            await context.Notify(NotiPacketType.RAID_DISCONN_INFO, RaidPackets.DisconnInfo(luke.Key), "luke_rejoin_notice", () => actor.IsCurrent);
            return;
        }
        if (!rejoin.Enabled) return;
        var notice = Describe(actor);
        if (!notice.Matched)
        {
            if (notice.Reason != "none")
                log.Write("raid_rejoin_rejected", new { Connection = context.Id, Self = actor.Character, Key = notice.Key?.ToString("X8"), notice.Reason });
            return;
        }
        uint key = notice.Key!.Value;
        log.Write("raid_rejoin_notice", new { Connection = context.Id, Self = actor.Character, Key = key.ToString("X8"),
            notice.OldEpoch, notice.NewEpoch, UnknownTail = "u8+u16", Tail = "00-0000", Reason = "835-tail-semantics-unknown" });
        await context.Notify(NotiPacketType.RAID_DISCONN_INFO, RaidPackets.DisconnInfo(key), "raid_rejoin_notice", () => actor.IsCurrent);
    }

    AntonRaidRejoinDecision Describe(RaidActor actor)
    {
        var fact = rejoin!.Peek(actor.Character);
        if (fact is null || fact.Account != actor.Owner.Account) return AntonRaidRejoinDecision.Reject("none");
        return rejoin.DescribeNotice(actor, registry.AntonBattleAlive(fact), registry.AntonMemberCurrent(fact));
    }

    AntonRaidRejoinDecision Decide(RaidActor actor, uint key)
    {
        var fact = rejoin!.Peek(actor.Character);
        bool alive = fact is not null && registry.AntonBattleAlive(fact);
        bool member = fact is not null && registry.AntonMemberCurrent(fact);
        return rejoin.Evaluate(actor, key, alive, member);
    }

    async Task<CommandResult> StartAsync(GameConnectionContext context, Packet request)
    {
        if (request.Body.Length != 0 || Actor(context) is not { } actor)
            return CommandResult.Unhandled;
        var party = registry.Find(actor);
        var definition = party is null ? null : catalog.Find(party.Type);
        if (party?.Leader == actor.Character && context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Luke } luke &&
            luke.View.State == AntonRaidBattleState.Intermission)
        {
            bool prepared = luke.PrepareLukeNextPhase(actor);
            await context.Reply(CmdPacketType.START_RAID, prepared ? [1] : RaidPackets.StartFailure(RaidPackets.StartUnavailable),
                prepared ? "luke_phase2_preparing" : "luke_phase2_unavailable", () => actor.IsCurrent);
            if (prepared)
            {
                log.Write("luke_phase2_preparing", new { Connection = context.Id, luke.Instance, Reason = "leader" });
                luke.Publish(luke.View);
            }
            return CommandResult.Handled;
        }
        if (party?.Leader == actor.Character && context.Session.CurrentRaidBattle(actor) is { Kind: RaidKind.Anton } battle &&
            battle.View.State == AntonRaidBattleState.Intermission)
        {
            if (!battle.PrepareAntonNextPhase(actor))
            {
                await context.Reply(CmdPacketType.START_RAID, RaidPackets.StartFailure(RaidPackets.StartUnavailable),
                    "anton_phase2_unavailable", () => actor.IsCurrent);
                return CommandResult.Handled;
            }
            log.Write("anton_phase2_preparing", new { Connection = context.Id, battle.Instance, Reason = "leader" });
            await context.Reply(CmdPacketType.START_RAID, [1], "anton_phase2_preparing", () => actor.IsCurrent);
            battle.Publish(battle.View);
            return CommandResult.Handled;
        }
        if (party?.Started is not null && definition?.Type == 0)
        {
            // 复用95已有666失败WORD 0x13；专用Reward错误码仍UNIMPLEMENTED。
            ushort error = party.Leader == actor.Character ? RaidPackets.StartUnavailable : RaidPackets.StartNotLeader;
            log.Write("raid_start_request", new { Connection = context.Id, Self = actor.Character, Accepted = false,
                Error = error, Reason = "anton-current-state-cannot-start",
                State = context.Session.CurrentRaidBattle(actor)?.View.State.ToString() });
            await context.Reply(CmdPacketType.START_RAID, RaidPackets.StartFailure(error),
                "anton_start_state_rejected", () => actor.IsCurrent);
            return CommandResult.Handled;
        }
        using var publication = context.Sender.QueuePublication(() => actor.IsCurrent);
        int members = party?.Members.Count(m => m.Actor.IsCurrent) ?? 0;
        bool supported = definition?.Type is 0 or 2 or 3 && start is not null && (definition.Type is 0 or 2 ||
            (party!.Guide ? definition.Resources?.EntryCatalog?.Ready == true :
                definition.Resources?.PreyTeam?.PreyTeamStartReady == true)) || definition?.Type == 1 && lukeStart is not null;
        bool mayStart = party is not null && supported && party.Leader == actor.Character &&
            (party.Started is not null || members >= definition!.StartMinimum);
        bool creating = mayStart && party!.Started is null;
        using var commands = creating && definition!.Type is 0 or 2 or 3 ? RaidStartCommands.TryEnter(party!, context.Session) : null;
        using var lukeCommands = mayStart && definition!.Type == 1 ? RaidStartCommandScope.TryEnter(context, party!) : null;
        var check = party is null ? new RaidStartCheck(RaidPackets.StartUnavailable, "no-raid") :
            RaidStartCheck.Evaluate(party.Leader == actor.Character, members, definition);
        var result = !mayStart ? new RaidStartResult(check.Error, check.Reason) : party!.Started is not null && definition!.Type is 0 or 2 or 3
            ? new RaidStartResult(0, "already-started", Replay: true)
            : definition!.Type is 0 or 2 or 3
                ? commands is null ? new RaidStartResult(19, "raid-member-command-busy") : start!.Start(actor, party!, definition)
                : lukeCommands is null ? new RaidStartResult(19, "raid-member-command-busy")
                    : lukeStart!.Start(actor, party!, definition, lukeCommands.Parties, lukeCommands.IsCurrent);
        var resources = definition?.Type == 3 && party is { Guide: false } ? definition.Resources?.PreyTeam : definition?.Resources;
        log.Write("raid_start_request", new { Connection = context.Id, Self = actor.Character, Key = party?.Key.ToString("X8"), Members = members,
            definition?.StartMinimum, Accepted = result.Error == 0, result.Error, result.Reason, result.Replay,
            Instance = result.Receipt?.Party.Started?.InstanceId, BattleInstance = result.Receipt?.Battle?.Instance,
            BattleRevision = result.Receipt?.Battle?.Revision,
            MissingDungeons = resources?.EntryCatalog?.MissingDungeons.Length, MissingMaps = resources?.EntryCatalog?.MissingMaps.Length,
            MissingFormalDungeons = resources?.MissingFormalDungeons.Length, MissingFormalMaps = resources?.MissingFormalMaps.Length,
            MissingItems = resources?.MissingItems.Length, DefinitionIssues = resources?.Issues.Length,
            TutorialScripts = resources?.Dungeons.Count(d => d.TutorialFileExists),
            DungeonSample = resources?.EntryCatalog is { } entryCatalog ? string.Join(',', entryCatalog.MissingDungeons.Take(8)) : "",
            FormalDungeonSample = resources is null ? "" : string.Join(',', resources.MissingFormalDungeons.Take(8)),
            MapSample = resources is null ? "" : string.Join(',', resources.MissingFormalMaps.Take(8)),
            ItemSample = resources is null ? "" : string.Join(',', resources.MissingItems.Take(8)),
            IssueSample = resources is null ? "" : string.Join(';', resources.Issues.Take(4).Select(i => $"{i.Code}:{i.Path}@{i.TokenIndex}")) });
        if (result.Receipt is { } receipt)
        {
            foreach (var member in receipt.Party.Members)
                member.Actor.Session.RaidStartArrived?.Invoke(receipt, member.Actor);
            registry.PublishDirectory(new(Party: receipt.Party));
        }
        await context.Reply(CmdPacketType.START_RAID, result.Error == 0 ? [1] : RaidPackets.StartFailure(result.Error),
            result.Error == 0 ? "raid_started" : "raid_start_rejected", () => actor.IsCurrent);
        return CommandResult.Handled;
    }

    async Task<CommandResult> WaitingAsync(GameConnectionContext context, Packet request)
    {
        if (request.Body.Length != 2 || request.Body[0] != 0 || Actor(context) is not { } actor || !MatchesChannel(actor, request.Body[1]))
            return CommandResult.Unhandled;
        byte type = request.Body[1];
        if (catalog.Find(type) is null) return CommandResult.Unhandled;
        ushort? error = registry.AddWaiting(actor, type);
        log.Write("raid_waiting_request", new { Connection = context.Id, Self = actor.Character, RaidType = type, Accepted = error is null, Error = error });
        var replied = context.Reply(CmdPacketType.SET_RAID_WAITING, error is { } code ? RaidPackets.CreateFailure(code) : RaidPackets.WaitingSuccess,
            error is null ? "raid_waiting" : "raid_waiting_rejected", () => actor.IsCurrent);
        if (error is null)
        {
            // 参考服抓包（ref6 67.44s）点待机只回三样：029B ACK(1B) + 0250 待机列表(给自己) + 0251 变更(给同频道其他人)。
            // 这里原来还多发了一份 0x24E 招募列表，客户端在等 667 应答时收到它会直接崩。
            var waitRows = registry.Waiting(actor.Channel, type);
            context.Sender.Post(0, (ushort)NotiPacketType.RAID_WAITING_LIST, RaidPackets.WaitingList(waitRows
                .Select(w => (w.Actor.Character, w.Type)).ToArray()), "raid_waiting_list",
                () => actor.Session.CanPublishRaidWaiting(actor, type, waitRows));
            registry.PublishWaiting(actor);
        }
        await replied;
        return CommandResult.Handled;
    }

    async Task<CommandResult> ModifyAsync(GameConnectionContext context, Packet request)
    {
        ModifyRaidRequest parsed;
        try { parsed = RaidRequests.ModifyRaid(request.Body); }
        catch (InvalidDataException) { return CommandResult.Unhandled; }
        if (Actor(context) is not { } actor) return CommandResult.Unhandled;
        var current = registry.Find(actor);
        var change = registry.Rename(actor, parsed.RaidType, parsed.Name, CharacterName.Encoding.GetBytes(parsed.Name), parsed.Field);
        if (change?.After is not { } party)
        {
            ushort error = current is not null && current.Leader != actor.Character ? RaidPackets.ModifyNotLeader : RaidPackets.ModifyNoRaid;
            log.Write("raid_modify_request", new { Connection = context.Id, parsed.RaidType, Accepted = false, Reason = "raid-or-leader-mismatch" });
            await context.Reply(CmdPacketType.MODIFY_RAID_INFO, RaidPackets.CreateFailure(error), "raid_modify_rejected", () => actor.IsCurrent);
            return CommandResult.Handled;
        }
        log.Write("raid_modify_request", new { Connection = context.Id, parsed.RaidType, Accepted = true, Key = party.Key.ToString("X8"), party.Revision });
        foreach (var member in party.Members)
            member.Actor.Session.RaidRecordNoticeArrived?.Invoke(party, member.Actor);
        registry.PublishDirectory(new(Party: party));
        await context.Reply(CmdPacketType.MODIFY_RAID_INFO, RaidPackets.ModifySuccess, "raid_modified", () => actor.IsCurrent);
        return CommandResult.Handled;
    }

    async Task<CommandResult> CreateAsync(GameConnectionContext context, Packet request)
    {
        CreateRaidRequest parsed;
        try { parsed = RaidRequests.CreateRaid(request.Body); }
        catch (InvalidDataException) { return CommandResult.Unhandled; }
        var actor = Actor(context);
        var definition = catalog.Find(parsed.RaidType);
        // raid.lst 没有类型 6：魔界大战的建队走 SET_PARTY_INFO(kind=5)，这里不再为它破例建团本记录。
        // 没有活邀请的旧占位团先回收；还有邀请的留在下面改挂到新团上，不能让"已有团"挡住建团。
        registry.PruneImplicit();
        var previousWaiting = actor is null ? null : registry.Waiting(actor);
        // 上一次「邀请」留下的静默占位团（对方一直没回应）要先撤掉，否则这里会被判成"已有团"。
        // 但邀请本身还得有效：把它改挂到马上要新建的团上，避免被邀请方之后点同意时团已不存在。
        RaidInvitation[] carried = [];
        if (actor is not null && registry.Find(actor) is { } stale && stale.Members.Length == 1 && registry.TakePendingImplicit(stale.Key))
        {
            carried = registry.RevokeInvitations(stale.Key);
            registry.Leave(actor, actor.Character);
        }
        bool guide = parsed.RaidType is 2 or 3 && parsed.Field210 == 1 && parsed.Field211 == 0 && parsed.Field214 == 0;
        bool validMode = parsed.RaidType is not (2 or 3) || parsed.Field210 <= 1 && parsed.Field211 == 0 && parsed.Field214 == 0;
        var party = !validMode || actor is null || definition is null || !MatchesType(actor, parsed.RaidType) ? null :
            registry.Create(actor, parsed.RaidType, parsed.Name, CharacterName.Encoding.GetBytes(parsed.Name), guide ? 1 : definition.MemberMax,
                guide ? 1 : definition.StartMinimum, guide, parsed.Flags);
        log.Write("raid_create_request", new { Connection = context.Id, parsed.RaidType, parsed.Name, Accepted = party is not null,
            Reason = party is null ? "raid-admission-or-membership" : null, Key = party?.Key.ToString("X8"), definition?.MemberMax, definition?.StartMinimum });
        if (party is null)
        {
            await context.Reply(CmdPacketType.CREATE_RAID, RaidPackets.CreateFailure(), "raid_create_rejected");
            return CommandResult.Handled;
        }
        bool Guard() => context.Session.CanPublishRaid(actor!, party);
        town?.RefreshRaidScope(context, actor!);
        // 把之前挂起的邀请改挂到这个新团，官服里"邀请后自己建团"邀请不会失效。
        if (carried.Length > 0) registry.RemapInvitations(carried, party.Key);
        // 参考服抓包（dnf95-raidflow-20261118-150159 / ref2）：建团只回 0x24F op0（记录+名册一体）再回 ACK664，全程没有 0x24E。
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_MODIFY, RaidProjection.Install(party, lukeStart is not null, context),
            "raid_created_install", Guard);
        // 参考服建团后紧跟 0256 门票费用（9B = 1 人）。
        context.Sender.Post(0, (ushort)NotiPacketType.RAID_ENTRY_COST_INFO,
            RaidPackets.EntryCostRows(RaidProjection.Members(party).Select(member => member.Character).ToArray()),
            "raid_created_entry_cost", Guard);
        var replied = context.Reply(CmdPacketType.CREATE_RAID, RaidPackets.CreateSuccess(party.Key), "raid_created",
            () => context.Session.HasRaidKey(actor!, party.Key));
        registry.PublishDirectory(new(Party: party));
        if (previousWaiting is not null) registry.PublishDirectory(new(Waiting: previousWaiting, Removed: true));
        await replied;
        return CommandResult.Handled;
    }

    async Task<CommandResult> LeaveAsync(GameConnectionContext context, Packet request)
    {
        if (request.Body.Length != 2) return CommandResult.Unhandled;
        if (Actor(context, leave: true) is not { } actor)
            return CommandResult.Unhandled;
        ushort target = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(request.Body);
        var change = start is null ? registry.Leave(actor, target) : start.Leave(actor, target);
        log.Write("raid_leave_request", new { Connection = context.Id, Target = target, Self = actor.Character, Accepted = change is not null,
            Key = change?.Before.Key.ToString("X8"), Leader = change?.After?.Leader, Revision = change?.After?.Revision });
        if (change is null)
            return CommandResult.Unhandled;
        // 参考服抓包（dnf2 raid2 pcap 181.129~181.134）退团顺序是：ACK665(0100) → 591/op1 删除记录 → 591/op3 名册 → ACK13。
        // 原来先 Publish（591/op1 + 城镇清场/落地，ClearScene 还会推进发送epoch）再回 ACK665：
        // 通关后客户端正处在结算/返城场景，窗口句柄先被清场重建、随后的 01DD9150 已没有"我的团本"可删，
        // 于是窗口留着、要再点一次 665 才真退。把 665 排到最前，关窗/删记录都在场景重建之前完成。
        if (target == actor.Character)
            await context.Reply(CmdPacketType.LEAVE_RAID, RaidPackets.LeaveSuccess, "raid_left",
                () => actor.IsCurrent && !context.Session.HasCurrentRaid(actor));
        registry.Publish(change);
        // 团没了或者我退了：把这个团尚未回应的邀请撤回，并通知被邀请方，
        // 否则他点「同意」时团记录已经不在，客户端只会弹「对方已退出游戏」。
        if (change.After is null || change.After.Members.Length == 0 || change.After.Leader != change.Before.Leader)
            foreach (var revoked in registry.RevokeInvitations(change.Before.Key))
                revoked.Target.Session.RaidPeerRefused?.Invoke(revoked.Source);
        // 踢人成功由被踢者消费ACK665，不能让队长的ACK关掉队长自己的团本窗口。
        return CommandResult.Handled;
    }

    // 城镇内普通离队(13/14)是否属于「已开战分队制攻坚队的普通分队退出」。
    // 只有安徒恩(0)/卢克(1)的分队等价于一支普通队伍；超时空/普雷的参战单位是开战瞬间的实际普通队伍
    //（AntonRaidStart 只在 !fiendwar && !preyTeam 时校验 Squad），拆队会破坏它们的整队入场契约。
    // 用注册表而不是 Session.StartedRaid 判定：后者只在本连接执行过团本命令后才被绑定。
    internal bool IsSquadRaidTeamLeave(GameConnectionContext context) =>
        parties is not null && context.Session.CaptureRaidActor(registry, requireManage: false) is { } actor &&
        registry.Find(actor) is { } raid && RaidTypes.SquadBased(raid);

    // 开战后退出普通分队：类型门禁 + 退队 + 清 Squad 收在一个入口里，避免各 Handler 各判一遍。
    // 攻坚队席位不动（StartedRaid/名册/Battle/门票/奖励全不受影响），只退出普通分队。
    internal (ushort Error, Game.Party.PartyNotice[] Notices, RaidChange? SquadChange) LeaveRaidSquad(
        GameConnectionContext context, byte? kickSlot, bool blocked)
    {
        if (!IsSquadRaidTeamLeave(context)) return (19, [], null);
        // 踢人目标角色号必须在 Leave 之前取：Leave 之后该成员已经不在普通队伍里。
        ushort? kicked = kickSlot is { } slot
            ? parties!.Current(context.Session)?.Members.FirstOrDefault(member => member.Slot == slot)?.Actor.Character.Id
            : null;
        if (kickSlot is not null && kicked is null) return (19, [], null);
        var result = parties!.Leave(context.Session, kickSlot, blocked, raidTeamLeave: true);
        if (!result.Accepted) return (result.Error, result.Notices, null);
        RaidChange? change = kickSlot is not null
            ? kicked is { } target && Actor(context, leave: true) is { } leader ? registry.DetachSquad(leader, target) : null
            : Actor(context, leave: true) is { } self ? registry.DetachSquad(self) : null;
        // 幂等返回(同版本)不发布：调用方只发普通队伍名册即可。
        return (0, result.Notices, change is null || ReferenceEquals(change.Before, change.After) ? null : change);
    }

    // 591 op0/op2/op3 名册重投，走 RaidProjection.Notice 的既有路径（普雷 RefreshRaidRoster 同款）。
    internal void PublishSquad(RaidChange change) => registry.Publish(change);

    // 普通队伍成立(≥2人)后按官方规则自动分配分队。单人队不占分队号：退队后客户端会先用12建单人队，
    // 若那时抢号，「团里没有分队 → 1队」永远不会成立（D3）。
    internal void OnPartyFormed(GameConnectionContext context, Game.Party.PartySnapshot party)
    {
        if (parties is null || party.Members.Length < 2) return;
        // 锚点取普通队伍队长而不是当前连接：接受邀请的连接是被邀请者，团里已有队伍时队长才是
        // 「先进分队的成员」，用当前连接会把「邀请者在4队」错判成未分队。
        if (party.Members.SingleOrDefault(member => member.Slot == party.Leader) is not { } anchor) return;
        if (Actor(context, leave: true) is not { } actor) return;
        // 只有已开战的分队制团本才需要把普通队伍并入分队。无团城镇组队、普雷/超时空等
        // 其它团里 AssignPartySquad 必然返回 null；仍调用只会在线上写一条误导性的
        // raid_squad_allocate_rejected，看起来像组队被拒（实际错误码与此处无关）。
        if (registry.Find(actor) is not { } current || !RaidTypes.SquadBased(current)) return;
        var change = registry.AssignPartySquad(actor, anchor.Actor.Character.Id,
            party.Members.Select(member => member.Actor.Character.Id).ToArray());
        // 分配失败（分队全满等）不撤销队伍：保持 Squad=0，进图会被 Squad>0 门禁拒，属明确边界。
        if (change is null)
        {
            log.Write("raid_squad_allocate_rejected", new { Connection = context.Id, Anchor = anchor.Actor.Character.Id,
                Members = party.Members.Length });
            return;
        }
        // 分队已经正确（幂等返回同版本）时不重投名册：591 是每团员4帧，重复发布会挤爆既有读包预算。
        if (ReferenceEquals(change.Before, change.After)) return;
        log.Write("raid_squad_allocated", new { Connection = context.Id, Key = change.After?.Key.ToString("X8"),
            Anchor = anchor.Actor.Character.Id, Members = party.Members.Length,
            Squads = string.Join(',', change.After?.Members.Select(member => member.Squad) ?? []) });
        registry.Publish(change);
    }

    async Task<CommandResult> ManagerAsync(GameConnectionContext context, Packet request)
    {
        RaidManagerRequest parsed;
        try { parsed = RaidRequests.Manager(request.Body); }
        catch (InvalidDataException) { return CommandResult.Unhandled; }
        if (Actor(context) is not { } actor || parsed.Character > ushort.MaxValue ||
            parsed.Operation is 0 or 2 && parsed.Argument > byte.MaxValue ||
            parsed.Operation == 1 && parsed.Argument != 0 || parsed.Operation > 2)
            return CommandResult.Unhandled;
        if (parsed.Operation == 0 && registry.Find(actor) is { Type: 3, Guide: false }) return CommandResult.Unhandled;
        // 普雷015B610C发送operation=2，argument为分队*10+座次；0只清除编队。
        var change = parsed.Operation switch
        {
            0 => registry.Assign(actor, (ushort)parsed.Character, (byte)parsed.Argument),
            1 => registry.TransferLeadership(actor, (ushort)parsed.Character),
            2 => registry.AssignPrey(actor, (ushort)parsed.Character, (byte)parsed.Argument),
            _ => null
        };
        log.Write("raid_modify_request", new { Connection = context.Id, parsed.Operation, parsed.Character, Squad = parsed.Argument,
            Accepted = change is not null, Reason = change is null ? "member-squad-or-leader-mismatch" : null,
            Leader = change?.After?.Leader, Revision = change?.After?.Revision });
        if (change is null) return CommandResult.Handled;
        registry.Publish(change);
        await context.Reply(CmdPacketType.RAID_MANAGER_WORK, [1],
            parsed.Operation == 2 ? "raid_prey_slot_changed" : parsed.Operation == 0 ? "raid_squad_changed" : "raid_leader_changed", () => actor.IsCurrent);
        return CommandResult.Handled;
    }

    async Task<CommandResult> InformationAsync(GameConnectionContext context, Packet request)
    {
        RaidInfoRequest parsed;
        try { parsed = RaidRequests.Information(request.Body); }
        catch (InvalidDataException) { return CommandResult.Unhandled; }
        if (context.Session.CaptureRaidRejoinActor(registry) is not { } actor) return CommandResult.Unhandled;
        var party = registry.Find(parsed.Key, actor.Channel);
        bool accepted = party is not null && MatchesType(actor, party.Type);
        var combat = accepted ? RaidProjection.CombatSnapshot(party!) : null;
        byte[] body = accepted ? RaidPackets.Information(parsed.Mode, party!.Key, party.TitleBytes, party.Type, party.Leader,
            CharacterName.Encoding.GetBytes(party.LeaderName), RaidProjection.Members(party),
            RaidProjection.DisplayState(party, combat?.View, context),
            checked((byte)(combat?.View.Phase ?? party.Started?.Phase ?? 0)), RaidProjection.CanStart(party, lukeStart is not null), guide: party.Guide,
            clearCounts: combat is { } snapshot ? snapshot.Battle.RosterClears(snapshot.View) : RaidProjection.ClearCounts(party),
            recruitRoles: party.RecruitRoles, preyPositions: RaidProjection.PreyPositions(party),
            preyLocations: RaidProjection.PreyLocations(party, combat?.View),
            preyRetryDeadlines: RaidProjection.PreyRetryDeadlines(party, combat?.View), captain: RaidProjection.Captain(party)) : RaidPackets.InformationFailure(parsed.Mode, parsed.Key);
        await context.Reply(CmdPacketType.REQUEST_RAID_INFO, body, "raid_information", () => actor.IsCurrent && (!accepted || registry.IsCurrent(party!)) &&
            (combat is null || combat.Value.Battle.IsCurrent(combat.Value.View)));
        return CommandResult.Handled;
    }

    public async Task<CommandResult> RequestPeerAsync(GameConnectionContext context, Packet request)
    {
        var parsed = RaidRequests.Peer(request.Body, response: false);
        var actor = Actor(context);
        // 目标先按在线目录取会话：只有"会话找不到"才是真正的「对方已退出游戏」（3）；
        // 会话在、但团本身份捕获不到（队长在副本/加载/准入门禁）是状态拒绝，回 19。
        var targetSession = online?.FindReadyCharacter(parsed.Character);
        var other = targetSession?.CaptureRaidActor(registry);
        // 没有活邀请的静默占位团只存在于注册表里：它不能以"已有团"挡住本次申请/邀请。
        if (actor is not null) registry.PruneImplicit();
        // 官方行为：双方都没团时点「邀请攻坚队」，由服务端替邀请者即时建团再发邀请。
        // 邀请与申请共用同一条 C2S10：请求层只把 body[2]==10 路由到这里（body[2]==15 是右键菜单查询，
        // 由 PlayerInteractionHandler 的 TryPeerMenu 先消费，见 CharacterRequests.TryPeerMenu）；
        // 方向由谁已有团决定（Invite 的 a/b 选择），不能再按 mode 选分支。
        // 原来按 mode15 建占位团，而该 mode 永远到不了这里，导致"两人都没团→邀请"直接回失败体。
        // 建团与首发邀请在注册表同一把锁内完成，中途不会被目录/清理路径当成孤儿占位团回收。
        RaidInvitation? reserved = null;
        if (actor is not null && other is not null && registry.Find(actor) is null && registry.Find(other) is null &&
            context.Session.ChannelEntry is { } entry && catalog.Find(Game.Raids.RaidTypes.FromChannelType(entry.Type)) is { } definition &&
            MatchesType(actor, Game.Raids.RaidTypes.FromChannelType(entry.Type)))
        {
            var name = context.Session.Selected?.Name ?? "";
            reserved = registry.ReserveInvite(actor, other, parsed.Peer, Game.Raids.RaidTypes.FromChannelType(entry.Type), name,
                CharacterName.Encoding.GetBytes(name), definition.MemberMax, definition.StartMinimum, 7);
            // 官服是「对方同意后才建团」：这里只在注册表里静默占位，**不发任何建团帧、不公布目录**，
            // 等 ResponsePeerAsync 收到同意再补 Install/ACK664/门票并把团公布出去。
        }
        RaidPeerReject reject = RaidPeerReject.Unavailable;
        var invitation = reserved ?? (actor is null || other is null ? null : registry.Invite(actor, other, parsed.Peer, out reject));
        // 申请/邀请失败按原因分型，只有目标角色真的找不到才回 3；其余统一 4/18/19。
        if (reserved is not null) reject = RaidPeerReject.None;
        else if (targetSession is null) reject = RaidPeerReject.TargetMissing;
        log.Write("raid_waiting_request", new { Connection = context.Id, Self = actor?.Character, Target = parsed.Character,
            TargetFound = targetSession is not null, TargetCaptured = other is not null,
            Accepted = invitation is not null, Reject = reject.ToString() });
        var replied = context.Reply(CmdPacketType.REQUEST_PEER,
            invitation is null ? PartyPackets.Failure((ushort)reject, 10) : [1], "raid_peer_request",
            () => actor?.IsCurrent == true);
        if (invitation is not null)
            invitation.Target.Session.RaidPeerNoticeArrived?.Invoke(invitation.Target, invitation.Source, invitation.Peer, true, parsed.Mode);
        await replied;
        return CommandResult.Handled;
    }

    public async Task<CommandResult> ResponsePeerAsync(GameConnectionContext context, Packet request)
    {
        var parsed = RaidRequests.Peer(request.Body, response: true);
        // 队长/被邀请方可能已在候战区或副本：Actor(context) 会被 BlocksTownActions 挡住，
        // 同意改成不要求 Phase==Town 的 peer 目标捕获（阶段1只放行"队长在候战区"，副本内仍由 battle/入场判据拒绝）。
        var actor = context.Session.CaptureRaidPeerTarget(registry);
        bool accept = request.Body.Length == 7;
        // 目标团已开团：不能走 Respond（只写 Members 会造成半入团），改走 JoinLate 的原子事务。
        if (accept && actor is not null && registry.PeerParty(actor, parsed.Character) is { Started: not null } startedTarget)
            return await AcceptLateJoinAsync(context, actor, startedTarget, parsed.Character, parsed.Peer);
        // 被邀请方自己等待期间也建了个单人团时，由注册表在同一把锁内撤掉他自己的团再加入；
        // 申请流程里点「同意」的是目标团团长，own 就是目标团，注册表会拒绝撤团并正常收人。
        // 原来在 Handler 里无条件 `registry.Leave(actor)`，申请→同意时先把团长的团删了，才出现"同意没反应"。
        var result = actor is null
            ? new RaidJoinResult(false, Error: (ushort)RaidPeerReject.Unavailable)
            : registry.Respond(actor, parsed.Character, accept, parsed.Peer);
        if (!result.Accepted)
        {
            // 回失败体同样不能留下未公布的占位团：被撤掉的其它邀请要通知被邀请方，客户端才不会一直等。
            foreach (var revoked in result.Aborted ?? []) revoked.Target.Session.RaidPeerRefused?.Invoke(revoked.Source);
            // 同意失败同样按原因分型：队满 4、已在别的团 18、其余 19；3 只留给申请端"目标真的不存在"。
            var error = result.Error is 0 or (ushort)RaidPeerReject.None ? (ushort)RaidPeerReject.Unavailable : result.Error;
            await context.Reply(CmdPacketType.RESPONSE_PEER, PartyPackets.Failure(error, 10), "raid_peer_response_rejected");
            return CommandResult.Handled;
        }
        if (result.Abandoned is { } abandoned)
        {
            // 被邀请方自己那个单人团被撤掉了：必须让他本机真正退掉，否则旧窗口会留下来变成幽灵团。
            // 先退旧团再回「同意」成功，客户端不会把两个团窗口叠在一起。
            registry.Publish(abandoned);
            context.Sender.Post(1, (ushort)CmdPacketType.LEAVE_RAID, RaidPackets.LeaveSuccess, "raid_peer_abandoned_own",
                () => actor!.IsCurrent);
        }
        var replied = accept
            ? context.Reply(CmdPacketType.RESPONSE_PEER, PartyPackets.Response(parsed.Character, 10), "raid_peer_accepted", () => actor!.IsCurrent)
            : Task.CompletedTask;
        if (result.Change is { } change)
        {
            var invitation = result.Invitation!;
            invitation.Source.Session.RaidPeerNoticeArrived?.Invoke(invitation.Source, invitation.Target, parsed.Peer, false, parsed.Mode);
            // 这个团是「邀请时静默占位」的：对方同意这一刻才算真正成立。建团帧（op0+门票+ACK664）
            // 必须排在成员变更帧之前，否则邀请方客户端先按 op3 建一个窗口、再按 op0 建第二个窗口。
            if (result.Promoted && change.After is { } created)
                invitation.Source.Session.RaidCreatedOnAccept?.Invoke(created, invitation.Source);
            registry.Publish(change);
        }
        else if (result.Invitation is { } declined)
            declined.Source.Session.RaidPeerRefused?.Invoke(declined.Source);
        // 拒绝或失败时撤掉的其它邀请（同一占位团的另一个被邀请者）都要收到拒绝，不能挂着等超时。
        foreach (var revoked in result.Aborted ?? []) revoked.Target.Session.RaidPeerRefused?.Invoke(revoked.Source);
        await replied;
        return CommandResult.Handled;
    }

    // 进行中团的「同意」：注册表 gate 内完成 slot/分队/普雷位置分配 + Battle.JoinLate + Members/Participants
    // 的原子提交；随后才是会话战斗绑定、门票、落点与发布。任何后置步骤失败都 DetachStart + UndoLateJoin 回滚，
    // 保证不会出现「名册 2/12、战斗里只有 1 人」或「扣了票却没入团」的分裂状态。
    async Task<CommandResult> AcceptLateJoinAsync(GameConnectionContext context, RaidActor actor, RaidParty target,
        ushort sourceCharacter, uint peer)
    {
        var leader = target.Members.FirstOrDefault(member => member.Actor.Character == target.Leader)?.Actor;
        var battle = leader?.Session.CurrentRaidBattle(leader);
        // 阶段1只支持"队长在候战区/城镇"。队长在 Loading/Dungeon/Settlement 时同意回 19（不是 3），
        // 也不消费邀请；阶段2（副本内同意）尚未开启。
        if (leader is null || !leader.Session.CanChangeTownParty)
        {
            log.Write("raid_late_join_rejected", new { Connection = context.Id, Self = actor.Character, Target = sourceCharacter,
                Raid = target.Key.ToString("X8"), Reason = "leader-not-in-town" });
            await context.Reply(CmdPacketType.RESPONSE_PEER, PartyPackets.Failure((ushort)RaidPeerReject.Unavailable, 10), "raid_late_join_leader_blocked");
            return CommandResult.Handled;
        }
        var result = battle is null
            ? new RaidJoinResult(false, Error: (ushort)RaidPeerReject.Unavailable)
            : registry.JoinLate(actor, sourceCharacter, peer, battle);
        if (!result.Accepted || result is not { Change.After: { } after, Entrant: { } entrant })
        {
            foreach (var revoked in result.Aborted ?? []) revoked.Target.Session.RaidPeerRefused?.Invoke(revoked.Source);
            var error = result.Error is 0 or (ushort)RaidPeerReject.None ? (ushort)RaidPeerReject.Unavailable : result.Error;
            log.Write("raid_late_join_rejected", new { Connection = context.Id, Self = actor.Character, Target = sourceCharacter,
                Raid = target.Key.ToString("X8"), Battle = battle?.Instance, Error = error });
            await context.Reply(CmdPacketType.RESPONSE_PEER, PartyPackets.Failure(error, 10), "raid_late_join_rejected");
            return CommandResult.Handled;
        }
        // 后置步骤：战斗绑定 → 门票。失败整体回滚（未发布任何加入帧，客户端不会看到半入团）。
        string? failure = null;
        if (!entrant.Session.AttachRaidCombatLate(entrant, battle!)) failure = "raid-combat-attach-failed";
        else if (catalog.Find(after.Type)?.Cost(after.Guide) is { } cost && !entrant.Session.CommitRaidCost(entrant, cost).Accepted)
            failure = "raid-entry-cost-rejected";
        if (failure is not null)
        {
            battle!.DetachStart(entrant);
            registry.UndoLateJoin(after.Key, entrant.Character);
            log.Write("raid_late_join_rollback", new { Connection = context.Id, Self = actor.Character, Entrant = entrant.Character,
                Raid = after.Key.ToString("X8"), Reason = failure });
            await context.Reply(CmdPacketType.RESPONSE_PEER, PartyPackets.Failure((ushort)RaidPeerReject.Unavailable, 10), "raid_late_join_rollback");
            return CommandResult.Handled;
        }
        var replied = context.Reply(CmdPacketType.RESPONSE_PEER, PartyPackets.Response(sourceCharacter, 10), "raid_peer_accepted",
            () => actor.IsCurrent);
        result.Invitation!.Source.Session.RaidPeerNoticeArrived?.Invoke(result.Invitation.Source, result.Invitation.Target, peer, false, 10);
        // 落点：位置先落库，发布时客户端按新位置重建候战场景；候战区资源缺失属阶段1边界（保留入团并记日志）。
        if (battle!.WaitingRoom is { } room && entrant.Session.MoveToRaidWaitingRoom(entrant, room.Town, room.Area) is null)
            log.Write("raid_late_join_landing_missing", new { Connection = context.Id, Entrant = entrant.Character, room.Town, room.Area });
        registry.Publish(result.Change!);
        entrant.Session.RaidLateJoinArrived?.Invoke(after, entrant);
        var joined = after.Members.Single(member => member.Actor.Character == entrant.Character);
        log.Write("raid_late_join", new { Connection = context.Id, Self = actor.Character, Entrant = entrant.Character,
            Raid = after.Key.ToString("X8"), Members = after.Members.Length, Capacity = after.Capacity, Phase = after.Started?.Phase,
            Slot = joined.Slot, Squad = joined.Squad, PreyPosition = joined.PreyPosition });        await replied;
        return CommandResult.Handled;
    }

    async Task<CommandResult> EntryCostAsync(GameConnectionContext context, Packet request)
    {
        // 01DC65B0归一化参数为0/1，02173DB0明确传0；自动费用检测另发1，均不代表扣票确认。
        if (request.Body.Length != 1 || request.Body[0] > 1) return CommandResult.Unhandled;
        log.Write("raid_entry_cost_request", new { Connection = context.Id, Flag = request.Body[0] });
        if (context.Session.CaptureRaidRejoinActor(registry) is { } actor && registry.Find(actor) is { Type: <= 3 } party &&
            catalog.Find(party.Type)?.Cost(party.Guide) is { } cost)
        {
            var rows = party.Members.Where(m => m.Actor.IsCurrent).OrderBy(m => m.Slot)
                .Select(m => AntonRaidStart.Cost(m.Actor, cost, party.Started is not null)).ToArray();
            foreach (var member in party.Members.Where(m => m.Actor.IsCurrent))
                member.Actor.Session.RaidCostArrived?.Invoke(rows, member.Actor);
        }
        else context.Sender.Post(0, (ushort)NotiPacketType.RAID_ENTRY_COST_INFO, RaidPackets.EntryCosts([]), "raid_entry_cost_empty");
        await context.Reply(CmdPacketType.RAID_ENTRY_COST_INFO, RaidPackets.EntryCostSuccess, "raid_entry_cost");
        return CommandResult.Handled;
    }
}
