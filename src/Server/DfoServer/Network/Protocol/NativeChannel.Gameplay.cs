using DfoServer.Game.Dungeons;
using DfoServer.Game.Raids;
using DfoServer.Network.Parsers;
using DfoServer.Network.Projection;

namespace DfoServer.Network.Protocol;

internal sealed partial class NativeChannel
{
    // 城镇/普通队伍：客户端用原生连接互发「连接检查」小帧（body 21B、seq 每次 +3）。
    // 服务端必须按 route 转发给同队成员，否则双方停在「连接中」并最终报网络冲突。
    // 只转发该固定信封；业务记录必须走 RelayAsync 的解析、场景、槽位与队长校验。
    bool RelayParty(NativePacket packet, NativeLease source)
    {
        // 原生「连接检查」是唯一允许原样透传给队友的信封：kind=1且body固定21B。
        // 此前按 1..64B 放行，28B 的 UDP140 好感NPC替换记录会被非队长原样送到队长客户端，
        // 客户端据帧内 NPC/颜色直接替换当前NPC，绕过服务端队长专属校验；这里按信封长度封死。
        if (packet.Kind != 1 || packet.Body.Length != 21) return false;
        if (!registrations.TryGetValue(packet.Route, out var targetEntry)) return false;
        if (ReferenceEquals(targetEntry, source.Entry)) return false;
        if (Volatile.Read(ref targetEntry.Current) is not { } target) return false;
        if (!IsRegistered(source.Entry) || !IsRegistered(targetEntry)) return false;
        var origin = source.Context.Session;
        var destination = target.Context.Session;
        var mine = origin.CurrentParty?.Invoke();
        var theirs = destination.CurrentParty?.Invoke();
        if (mine is null || theirs is null || mine.Id != theirs.Id) return false;
        bool sent = target.Post(NativeFrame.Build(source.Entry.Token, targetEntry.Token, packet.Body),
            () => IsRegistered(source.Entry) && IsRegistered(targetEntry));
        log.Write("native_party_relay", new { From = source.Context.Id, To = target.Context.Id,
            Bytes = packet.Body.Length, Sent = sent });
        return sent;
    }

    async Task<bool> RelayAsync(NativePacket packet, NativeLease source)
    {
        if (!registrations.TryGetValue(packet.Route, out var targetEntry) || Volatile.Read(ref targetEntry.Current) is not { } target ||
            !IsRegistered(source.Entry) || !IsRegistered(targetEntry) || !ReferenceEquals(source.Entry.Current, source)) return false;
        NativeGameplayRecord[] records;
        try { records = NativeGameplayRecords.Read(packet.Body); }
        catch (InvalidDataException) { return false; }
        if (records.Length == 0) return false;
        var origin = source.Context.Session;
        var destination = target.Context.Session;
        var initial = origin.CurrentFormalDungeonScene();
        var peerScene = destination.CurrentFormalDungeonScene();
        if (initial is null || peerScene is null || initial.Snapshot.Identity.InstanceId != peerScene.Snapshot.Identity.InstanceId ||
            initial.Snapshot.CurrentMap != peerScene.Snapshot.CurrentMap || records.Any(row => row.SourceSlot != initial.PartySlot)) return false;
        // 只预解码，不改变转发接受规则；未知/坏Native5仍按既有中继合同处理。
        var observations = initial.Entry.RaidEntry is { Kind: RaidKind.Luke }
            ? records.Select(row => (Row: row, State: NativeObjectStates.TryRead(row,
                initial.Snapshot.CurrentMap.Position, out var state) ? state : null)).Where(x => x.State is not null).ToArray()
            : [];
        var objectSpawns = initial.Entry.RaidEntry is { Kind: RaidKind.Anton }
            ? records.Select(row => NativePassiveObjectSpawns.TryRead(row, initial.Snapshot.CurrentMap.Position, out var batch)
                ? batch : null).Where(batch => batch is not null).Select(batch => new AntonNativeObjectSpawnBatch(
                    batch!.RoomX, batch.RoomY, [.. batch.Rows.Select(row => new AntonNativeObjectSpawn(row.Template,
                        row.ObjectKind, row.ObjectKey, row.PositionMode, row.X, row.Y, row.Z))])
                    { SourceKind = batch.SourceKind, SourceKey = batch.SourceKey, ParentKind = batch.ParentKind,
                        ParentKey = batch.ParentKey, Mode = batch.Mode, Tick = batch.Tick }).ToArray()
            : [];
        var objectDestructions = initial.Entry.RaidEntry is { Kind: RaidKind.Anton }
            ? records.Select(row => NativeObjectDestructions.TryRead(row, initial.Snapshot.CurrentMap.Position, out var destruction)
                ? destruction : null).Where(row => row is not null).Select(row =>
                    new AntonNativeObjectDestruction(row!.ObjectKind, row.ObjectKey, row.Room)).ToArray()
            : [];
        var party = origin.PartyDungeon;
        if (party is null && (!ReferenceEquals(origin, destination) || records.Any(row => row.Appearance is null && row.Kind != 0))) return false;
        if (party is not null && !ReferenceEquals(party, destination.PartyDungeon)) return false;
        // UDP140好感NPC出场/替换是队长专属操作：非队长来源的记录在捕获、门禁和发布前就拒绝，
        // 既不写入共享实例，也不得作为中继发布给队长或其它队员（官方语义由队长客户端唯一决定）。
        if (party is not null && records.Any(row => row.Appearance is not null) &&
            !ReferenceEquals(party.Members.SingleOrDefault(member => member.Slot == party.Leader)?.Actor.Session, origin))
            return false;
        var capture = records.Any(row => row.Appearance is not null) ? origin.CaptureNpcFavorDungeon() : null;
        if (records.Any(row => row.Appearance is { } appearance && (capture is null ||
            row.Position is { } position && position != capture.Snapshot.CurrentMap.Position || !favorNpcs!.Validate(capture, appearance))))
            return false;
        var partyGate = party is null ? null : origin.CurrentParty?.Invoke()?.Commands;
        if (party is not null && partyGate is null) return false;
        bool energyChanged = false, published = false;
        if (partyGate is not null) await partyGate.WaitAsync(source.Context.Stop);
        try
        {
            await source.Context.CommandGate.WaitAsync(source.Context.Stop);
            try
            {
                using var peers = party is null ? null : await PartyDungeonProjection.AcquirePeersAsync(source.Context, party.Members);
                bool Publish()
                {
                    if (!Current() || !origin.CanPublishNativeScene(initial) || !destination.CanPublishNativeScene(peerScene)) return false;
                    if (party is null && capture is null && (origin.CaptureNpcFavorDungeon() is not { } cleared ||
                        !origin.HasNpcFavorAppearance(cleared))) return false;
                    using var bytes = new MemoryStream();
                    foreach (var row in records)
                    {
                        if (row.Appearance is not { } appearance) { bytes.Write(row.Wire.Span); continue; }
                        var selected = party?.ReadNpcFavorAppearance() ?? origin.ReadNpcFavorAppearance(capture!) ?? appearance;
                        if (party is null ? !origin.ConfirmNpcFavorAppearance(capture!, selected) :
                            !party.ConfirmNpcFavorAppearance(origin, destination, capture!, selected)) return false;
                        bytes.Write(NativeGameplayRecords.WithAppearance(row, selected));
                    }
                    var body = bytes.ToArray();
                    bool CanSend() => Current() && origin.CanPublishNativeScene(initial) && destination.CanPublishNativeScene(peerScene);
                    bool sent = target.Post(NativeFrame.Build(source.Entry.Token, targetEntry.Token, body), CanSend);
                    if (sent)
                    {
                        if (party is not null && (objectSpawns.Length != 0 || objectDestructions.Length != 0))
                            energyChanged |= party.ObserveNativeObjects(origin, initial, objectSpawns, objectDestructions).EnergyChanged;
                        foreach (var observation in observations)
                        {
                            var result = source.StateObservations.Observe(initial.Snapshot.Identity,
                                initial.Snapshot.CurrentMap, observation.Row, observation.State!);
                            var counts = source.StateObservations.Snapshot();
                            // 仅新增计数的2次幂输出汇总，重传/冲突不制造逐包热点日志。
                            if (result == NativeObservationResult.Added && (counts.Added & (counts.Added - 1)) == 0)
                                log.Write("luke_native_state_observation", new { Queued = true, counts.Added,
                                    counts.Duplicates, counts.Conflicts, counts.Retained });
                        }
                    }
                    if (records.Any(row => row.Appearance is not null))
                        log.Write("npc_favor_dungeon", new { Source = source.Context.Id, Target = target.Context.Id,
                            Instance = initial.Snapshot.Identity.InstanceId, Map = initial.Snapshot.CurrentMap.Id, Sent = sent,
                            Npc = origin.ReadNpcFavorAppearance(capture!)?.NpcId });
                    return sent;
                }
                published = party is null ? Publish() : party.Execute(_ => Publish());
            }
            finally { source.Context.CommandGate.Release(); }
        }
        finally { partyGate?.Release(); }
        // 阶段发布可能取得全团owner；退出共享副本Execute及本次peer/command门禁后再发布。
        if (energyChanged) origin.PublishRaidCombat();
        return published;

        bool Current() => IsRegistered(source.Entry) && IsRegistered(targetEntry) && ReferenceEquals(source.Entry.Current, source) &&
            ReferenceEquals(targetEntry.Current, target) && ReferenceEquals(origin.PartyDungeon, party) &&
            ReferenceEquals(destination.PartyDungeon, party);
    }
}
