using System.Text.Json;
using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;

internal sealed class FinaleScenario
{
    private const uint PublicEvent = 2034;
    private const uint ParticipantList = 3500;
    private const uint Grabbable = 4001;
    private const uint Ownership = 2016;
    private const uint Blackboard = 7014;
    private const uint Lootable = 2011;
    private const string OrbPrefab = "collectevent_orb-Reimagined-01";
    private enum SoulStep { Moving, RequestingOwnership, Grabbing, Carrying, Depositing, Deposited }

    private sealed record Collection((double X, double Y, double Z) Collector, int Count, bool HasRaisedCup);
    private sealed record Stage(string Name, string Prefab, string Quest, string Anchor, string? ClearSignal,
        (double X, double Y, double Z) Trigger, bool Boss, Collection? Souls, string[][] Waves, int Duration)
    {
        public int Total => Souls?.Count ?? Waves.Sum(wave => wave.Length);
        public string Counter => Souls is null ? "enemies" : "wave1_collected";
    }

    private readonly Stage[] _stages;
    private readonly long _avatar;
    private readonly long _worker;
    private readonly long _character;
    private readonly string _characterId;
    private readonly bool _expectBossTimeout;
    private readonly int _combatIslands;
    private readonly int _shardsPerTier;
    private readonly string[] _bossChests;
    private readonly (double X, double Y, double Z) _timeoutChest;
    private readonly string _thresholdChest;
    private readonly Dictionary<long, (double X, double Y, double Z)> _orbs = [];
    private int _stage;
    private bool _started;
    private long _event;
    private long _participantListEntity;
    private long _threshold;
    private bool _thresholdBoardReady;
    private int _islandsCleared;
    private bool _thresholdActive;
    private bool _thresholdCleared;
    private long _portal;
    private bool _pinnacleReset;
    private bool _portalSignaled;
    private bool _portalActive;
    private int _progress;
    private int _wavesCompleted;
    private int _deposited;
    private int _spawned;
    private long _orb;
    private SoulStep _soulStep;
    private bool _grabReplicated;
    private bool _positionAuthority;
    private bool _syncAuthority;
    private char _bossVariant;
    private int _shards;
    private float _timeLeft;
    private bool _clockTicked;
    private long _chest;
    private (double X, double Y, double Z) _chestPosition;
    private bool _openingChest;
    private bool _chestOpened;
    private bool _chestAnimated;
    private bool _repeatedOpen;
    private long _farOpenRequest;
    private long _openRequest;
    private long _repeatRequest;
    private readonly HashSet<string> _openWavePortals = new(StringComparer.Ordinal);
    private bool _skirmishAggroChecked;
    private bool _closedPortalDuringWave;
    private long _checkSkirmishAggroBy;

    public FinaleScenario(string areaPrefab, long avatar, long worker, long character, string characterId,
        int combatIslands, bool expectBossTimeout)
    {
        (_avatar, _worker, _character) = (avatar, worker, character);
        _characterId = characterId;
        _combatIslands = combatIslands;
        _expectBossTimeout = expectBossTimeout;
        using var file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "island_finales.json"));
        using var data = JsonDocument.Parse(file);
        var route = data.RootElement.EnumerateArray().Single(row => row.GetProperty("prefab").GetString() == areaPrefab);
        Exit = ChallengeScenario.ReadPosition(route.GetProperty("exit"));
        _shardsPerTier = route.GetProperty("shardsPerTier").GetInt32();
        _bossChests = route.GetProperty("pinnacleChests").EnumerateArray().Select(chest => chest.GetProperty("prefab").GetString()!).ToArray();
        _timeoutChest = ChallengeScenario.ReadPosition(route.GetProperty("pinnacleChests")[3].GetProperty("position"));
        _thresholdChest = route.GetProperty("thresholdChests")[1].GetProperty("prefab").GetString()!;
        _stages = route.GetProperty("stages").EnumerateArray().Select(row =>
        {
            var hasSouls = row.TryGetProperty("collection", out var souls) && souls.ValueKind != JsonValueKind.Null;
            return new Stage(row.GetProperty("name").GetString()!, row.GetProperty("prefab").GetString()!,
                row.GetProperty("quest").GetString()!, row.GetProperty("anchorId").GetString()!,
                row.GetProperty("clearSignal").GetString(), ChallengeScenario.ReadPosition(row.GetProperty("trigger")),
                row.TryGetProperty("boss", out var boss) && boss.GetBoolean(),
                !hasSouls ? null : new(
                    ChallengeScenario.ReadPosition(souls.GetProperty("collector")), souls.GetProperty("orbs").GetArrayLength(),
                    souls.TryGetProperty("orbDepositRadius", out _)),
                row.GetProperty("waves").EnumerateArray().Select(wave => wave.GetProperty("spawns").EnumerateArray()
                    .Select(spawn => spawn.GetProperty("prefab").GetString()!).ToArray()).ToArray(),
                row.GetProperty("duration").GetInt32());
        }).ToArray();
    }

    private Stage Current => _stages[_stage];
    public (double X, double Y, double Z) Exit { get; }
    public bool StageComplete { get; private set; }
    public bool Failed { get; private set; }
    public bool WaitingForBossTimeout => _expectBossTimeout && Current.Boss && !Failed;
    public bool BossDefeated => _started && Current.Boss && _progress == Current.Total;
    public bool PortalReady => Current.Boss && StageComplete && _portalSignaled && _portalActive;
    public bool ExpectingChestLoot => _openRequest > 0 && !_repeatedOpen;
    public bool ChestRetryChecked => _repeatedOpen;
    public bool Collecting => _started && Current.Souls is not null;
    public (double X, double Y, double Z) Trigger
    {
        get
        {
            var (x, y, z) = Current.Trigger;
            if (_stage != 0 || Current.Souls is not { } gate) return (x, y, z);

            // Fly past the collector toward the door to exercise the gate approach.
            var (gx, gy, gz) = gate.Collector;
            return (gx + (gx - x) * 0.4, gy, gz + (gz - z) * 0.4);
        }
    }

    public bool WellFollowsGate => _stage == 1 && Current.Souls is not null && _stages[0].Souls is not null;

    public EncounterScenario? StartStage()
    {
        Require(_thresholdBoardReady && _islandsCleared == _combatIslands,
            "the scene receives all island clears before the player approaches Threshold");
        Require(_pinnacleReset, "the Pinnacle scene resets on entry to a fresh area");
        _started = true;
        return Current.Souls is null && !Current.Boss ? EncounterScenario.Finale(Current.Trigger, Current.Waves) : null;
    }

    public EncounterScenario? StartBossCombat()
    {
        if (_bossVariant == '\0' || _event == 0 || !Current.Boss) return null;
        return EncounterScenario.Finale(Current.Trigger, [[$"EnemyBase_AvatarOfTelos_Desert_{_bossVariant}"]]);
    }

    public bool AdvanceAfterRemoval(long entityId)
    {
        if (_event != entityId || Current.Boss) return false;
        Require(StageComplete, "completed public event removed before the next stage");
        _stage++;
        _event = 0;
        _progress = _deposited = _spawned = _wavesCompleted = 0;
        _clockTicked = false;
        StageComplete = false;
        return true;
    }

    public ZfOp? Observe(ZfOp op, IReadOnlyDictionary<long, string> entities, long requestId)
    {
        switch (op)
        {
            case AddComponentOp { Data.ComponentId: 4022 } anchor:
                var anchorData = new SchemaReader(anchor.Data.Data);
                Require(anchorData.ReadFieldId() == 1, "scene anchor ID");
                var id = anchorData.ReadOptionalString();
                if (id == _stages[0].Anchor) _threshold = anchor.EntityId;
                if (id == _stages[^1].Anchor) _portal = anchor.EntityId;
                break;
            case ComponentSetAuthorityChangeOp { ComponentSetId: Ids.DefaultServerSet, Authority: Authority.NotAuthoritative } anchor
                when anchor.EntityId == _threshold:
                var canonical = anchor.CanonicalData.Single(component => component.ComponentId == Blackboard);
                var board = new SchemaReader(canonical.Data);
                Require(!_thresholdBoardReady && board.ReadFieldId() == 1 && board.ReadListCount() == 2 &&
                    ReadIslandCounter(ref board, "requiredNumIslands") == _combatIslands &&
                    ReadIslandCounter(ref board, "islandsCleared") == 0 && !board.HasMore,
                    "Threshold links with the required island count before combat starts");
                _thresholdBoardReady = true;
                break;
            case ComponentUpdateOp { ComponentId: Blackboard } clear when clear.EntityId == _threshold:
                var delta = new SchemaReader(clear.Data);
                Require(_thresholdBoardReady && delta.ReadFieldId() == 1 && delta.ReadListCount() == 1 &&
                    ReadIslandCounter(ref delta, "islandsCleared") == _islandsCleared + 1 && !delta.HasMore &&
                    _islandsCleared < _combatIslands, "each combat clear advances the stock Threshold scene counter once");
                if (++_islandsCleared == _combatIslands)
                    Console.WriteLine($"   [OK] Threshold approach unlocked after {_combatIslands}/{_combatIslands} island clears");
                break;
            case ComponentUpdateOp { ComponentId: 4023 } active when active.EntityId == _threshold:
                var thresholdActivation = new SchemaReader(active.Data);
                Require(thresholdActivation.ReadFieldId() == 1 && thresholdActivation.ReadBool() && !thresholdActivation.HasMore,
                    "Threshold engages its scene when the event starts");
                _thresholdActive = true;
                break;
            case ComponentUpdateOp { ComponentId: 4024 } progress when progress.EntityId == _threshold:
                var completion = new SchemaReader(progress.Data);
                Require(_thresholdActive && StageComplete && completion.ReadFieldId() == 1 &&
                    completion.ReadFloat() == 1 && !completion.HasMore, "Threshold publishes completion to its scene");
                _thresholdCleared = true;
                break;
            case AddComponentOp { Data.ComponentId: ParticipantList } participants:
                Require(_started && ReadParticipants(participants.Data.Data), "local character is on the event participant list");
                _participantListEntity = participants.EntityId;
                break;
            case AddComponentOp { Data.ComponentId: PublicEvent } added:
                var prefab = entities.GetValueOrDefault(added.EntityId);
                if (Current.Boss && Current.Prefab.EndsWith("BossA", StringComparison.Ordinal))
                    Require(prefab?.Length == Current.Prefab.Length && prefab[..^1] == Current.Prefab[..^1],
                        "stock boss event prefab");
                else Require(prefab == Current.Prefab, "stock event prefab");
                Require(_started && _event == 0 && _participantListEntity == added.EntityId,
                    "public event starts at the expected stage with its required participant reader");
                ReadInitialEvent(added.Data.Data);
                _event = added.EntityId;
                break;
            case ComponentUpdateOp { ComponentId: PublicEvent } update when update.EntityId == _event:
                ReadProgress(update.Data);
                break;
            case ComponentUpdateOp { ComponentId: ParticipantList } participants when participants.EntityId == _event:
                ReadParticipants(participants.Data);
                break;
            case AddComponentOp { Data.ComponentId: Ids.Position } added when entities.GetValueOrDefault(added.EntityId) == OrbPrefab:
                Require(Collecting && _event != 0 && ++_spawned <= Current.Total, "only the expected souls spawn");
                _orbs.Add(added.EntityId, StandardComponents.ReadPosition(added.Data.Data)!.Value);
                break;
            case AddComponentOp { Data.ComponentId: Ids.Position } added when StageComplete && Current.Boss &&
                entities.GetValueOrDefault(added.EntityId) == _bossChests[Failed ? 3 : _bossVariant - 'A']:
                _chest = added.EntityId;
                _chestPosition = StandardComponents.ReadPosition(added.Data.Data)!.Value;
                if (Failed)
                {
                    Require(Math.Abs(_chestPosition.X - _timeoutChest.X) < 0.001 &&
                        Math.Abs(_chestPosition.Y - _timeoutChest.Y) < 0.001 &&
                        Math.Abs(_chestPosition.Z - _timeoutChest.Z) < 0.001 && Math.Abs(_chestPosition.X - Exit.X) <= 7 &&
                        Math.Abs(_chestPosition.Z - Exit.Z) <= 7, "timeout chest stands on the return portal approach");
                    Console.WriteLine("   [OK] Timeout chest appears on the exit approach");
                }
                break;
            case AddComponentOp { Data.ComponentId: Lootable } added when !Current.Boss &&
                entities.GetValueOrDefault(added.EntityId) == _thresholdChest:
                Require(_thresholdCleared, "Threshold chest appears after publishing scene completion");
                Console.WriteLine("   [OK] Threshold reward chest spawned");
                break;
            case CommandResponseOp { ComponentId: Lootable, CommandIndex: 2 } opened when opened.EntityId == _chest:
                if (opened.RequestId == _farOpenRequest)
                    Require(opened.Status == StatusCode.PermissionDenied, "distant chest open denied");
                else
                {
                    Require(opened.Status == StatusCode.Success && opened.Data.Length == 0, "chest touch acknowledged");
                    if (opened.RequestId == _openRequest)
                    {
                        Require(_chestAnimated, "stock chest animation preceded its open acknowledgement");
                        _chestOpened = true;
                    }
                    else if (opened.RequestId == _repeatRequest) _repeatedOpen = true;
                }
                break;
            case ComponentUpdateOp { ComponentId: Lootable } opened when opened.EntityId == _chest:
                var animation = new SchemaReader(opened.Data);
                Require(animation.ReadFieldId() == 1002, "stock chest animation event");
                var opening = new SchemaReader(animation.ReadBytesSpan());
                Require(opening.ReadFieldId() == 1 && opening.ReadOptionalString() == _characterId &&
                    _openRequest > 0 && !_chestOpened, "chest animates for the opener once");
                _chestAnimated = true;
                break;
            case ComponentUpdateOp { ComponentId: Grabbable } grab when grab.EntityId == _orb:
                var grabData = new SchemaReader(grab.Data);
                var field = grabData.ReadFieldId();
                if (field == 1001)
                {
                    ReadDeposit(grabData.ReadBytesSpan());
                    if (_stage == 0 && _deposited == Current.Total)
                        return ChallengeScenario.Move(_avatar, Current.Trigger);
                    break;
                }
                Require(field == 1, "soul grab state");
                var state = new SchemaReader(grabData.ReadBytesSpan());
                Require(state.ReadFieldId() == 1 && state.ReadBool() && state.ReadFieldId() == 2 &&
                    state.ReadOptionHasValue() && state.ReadInt64() == _avatar, "soul grab records the stock avatar ID");
                _grabReplicated = true;
                break;
            case ComponentSetAuthorityChangeOp authority when authority.EntityId == _orb:
                if (authority.ComponentSetId == Ids.PositionSet)
                    _positionAuthority = authority.Authority == Authority.Authoritative;
                if (authority.ComponentSetId == Ids.ZSyncSet)
                    _syncAuthority = authority.Authority == Authority.Authoritative;
                break;
            case CommandResponseOp { ComponentId: Ownership, CommandIndex: 1 } ownership when ownership.EntityId == _orb:
                Require(ownership.Status == StatusCode.Success && _soulStep == SoulStep.RequestingOwnership &&
                    !_positionAuthority && !_syncAuthority, "stock ownership request arrives before the grab");
                _soulStep = SoulStep.Grabbing;
                return SpawnScenario.GrabEntity(requestId, _orb, _avatar, _worker, _character, held: true);
            case CommandResponseOp { ComponentId: Grabbable, CommandIndex: 1 } grabbed when grabbed.EntityId == _orb:
                Require(grabbed.Status == StatusCode.Success && grabbed.Data.Length == 0 && _grabReplicated &&
                    _positionAuthority && _syncAuthority, "grab grants the holder control of the soul's movement");
                _soulStep = SoulStep.Carrying;
                var collection = Current.Souls!;
                var collector = collection.Collector;
                return ChallengeScenario.Move(_avatar,
                    (collector.X + 4, collector.Y - (collection.HasRaisedCup ? 4 : 0), collector.Z));
            case RemoveEntityOp removed when _orbs.Remove(removed.EntityId):
                Require(removed.EntityId == _orb && _soulStep == SoulStep.Deposited, "soul despawns after deposit");
                _orb = 0;
                break;
            case ComponentUpdateOp { ComponentId: 4026 } signal when signal.EntityId == _portal:
                var signals = new SchemaReader(signal.Data);
                Require(signals.ReadFieldId() == 1001, "portal custom event field");
                var message = new SchemaReader(signals.ReadBytesSpan());
                Require(message.ReadFieldId() == 1, "portal custom event name field");
                var name = message.ReadOptionalString();
                if (name is not null && name.StartsWith("ActivateWave", StringComparison.Ordinal))
                    Require(_openWavePortals.Add(name), "wave portals open once");
                if (name is not null && name.StartsWith("DeactivateWave", StringComparison.Ordinal) &&
                    _openWavePortals.Remove("Activate" + name[10..]) && _wavesCompleted == 0 &&
                    _progress < Current.Waves[0].Length)
                {
                    _closedPortalDuringWave = true;
                    Console.WriteLine("   [OK] Spawn portals close while the wave is still alive");
                }
                if (name == "ResetPinnacleEvents")
                {
                    Require(!_started && !_pinnacleReset, "Pinnacle resets once before combat");
                    _pinnacleReset = true;
                }
                if (name == (Failed ? "Failed" : _stages[^1].ClearSignal))
                {
                    Require((BossDefeated || Failed) && StageComplete, "portal opens after the boss event ends");
                    _portalSignaled = true;
                }
                break;
            case ComponentUpdateOp { ComponentId: 4024 } update when update.EntityId == _portal:
                var shardProgress = new SchemaReader(update.Data);
                Require(shardProgress.ReadFieldId() == 1, "shard count field");
                var shards = shardProgress.ReadFloat();
                Require(shards > _shards && shards == (int)shards, "shared shard count increases");
                _shards = (int)shards;
                break;
            case ComponentUpdateOp { ComponentId: 4023 } activation when activation.EntityId == _portal:
                Require(_portalSignaled && activation.Data.AsSpan().SequenceEqual(new byte[] { 1, 0, 1 }),
                    "portal activates after the finale clear signal");
                _portalActive = true;
                break;
        }
        return null;
    }

    public ZfOp? PollChest(long requestId, bool lootDone)
    {
        if (!PortalReady || _chest == 0 || _repeatedOpen) return null;
        if (!_openingChest)
        {
            _openingChest = true;
            return ChallengeScenario.Move(_avatar, (Exit.X, Exit.Y + 12, Exit.Z));
        }
        if (_farOpenRequest == 0) return OpenChest(_farOpenRequest = requestId);
        if (_openRequest == 0)
        {
            _openRequest = -1;
            return ChallengeScenario.Move(_avatar, _chestPosition);
        }
        if (_openRequest < 0) return OpenChest(_openRequest = requestId);
        return lootDone && _chestOpened && _repeatRequest == 0 ? OpenChest(_repeatRequest = requestId) : null;
    }

    private CommandRequestOp OpenChest(long requestId) => new()
    {
        RequestId = requestId, EntityId = _chest, ComponentId = Lootable, CommandIndex = 2, Data = [],
    };

    public ZfOp? PollSouls(long requestId)
    {
        if (_orb == 0 && _orbs.Count > 0)
        {
            var (id, position) = _orbs.First();
            _orb = id;
            _soulStep = SoulStep.Moving;
            return ChallengeScenario.Move(_avatar, position);
        }
        if (_orb == 0) return null;
        switch (_soulStep)
        {
            case SoulStep.Moving:
                _soulStep = SoulStep.RequestingOwnership;
                _grabReplicated = _positionAuthority = _syncAuthority = false;
                var request = new SchemaWriter();
                request.AddEntityId(1, _worker, isOption: true);
                request.AddBool(2, false);
                request.AddString(3, _characterId);
                return new CommandRequestOp
                {
                    RequestId = requestId, EntityId = _orb, ComponentId = Ownership, CommandIndex = 1, Data = request.ToArray(),
                };
            case SoulStep.Carrying:
                _soulStep = SoulStep.Depositing;
                var (x, y, z) = Current.Souls!.Collector;
                if (Current.Souls.HasRaisedCup)
                {
                    var movement = new SchemaWriter();
                    movement.AddObject(1, position =>
                    {
                        position.AddFloat(1, (float)x + 3.7f);
                        position.AddFloat(2, (float)y - 2.5f);
                        position.AddFloat(3, (float)z);
                    });
                    return new ComponentUpdateOp { EntityId = _orb, ComponentId = Ids.ZSyncComponent, Data = movement.ToArray() };
                }
                return new ComponentUpdateOp
                {
                    EntityId = _orb, ComponentId = Ids.Position, Data = StandardComponents.Position(x, y, z),
                };
            default:
                return null;
        }
    }

    private void ReadDeposit(ReadOnlySpan<byte> data)
    {
        var deposit = new SchemaReader(data);
        Require(_soulStep == SoulStep.Depositing && !_positionAuthority && !_syncAuthority &&
            deposit.ReadFieldId() == 1, "soul contact counts and returns movement authority to the server");
        var location = new SchemaReader(deposit.ReadBytesSpan());
        Require(location.ReadFieldId() == 1, "collector's absolute location");
        var coords = new SchemaReader(location.ReadBytesSpan());
        var (x, y, z) = Current.Souls!.Collector;
        Require(coords.ReadFieldId() == 1 && Math.Abs(coords.ReadInt32() / 100_000d - x) < 0.001 &&
            coords.ReadFieldId() == 2 && Math.Abs(coords.ReadInt32() / 100_000d - y) < 0.001 &&
            coords.ReadFieldId() == 3 && Math.Abs(coords.ReadInt32() / 100_000d - z) < 0.001 &&
            deposit.ReadFieldId() == 2 && deposit.ReadInt64() == _orb, "deposit event animates the correct soul into the collector");
        _soulStep = SoulStep.Deposited;
        _deposited++;
    }

    private bool ReadParticipants(byte[] data)
    {
        var reader = new SchemaReader(data);
        Require(reader.ReadFieldId() == 1, "participant list field");
        var count = reader.ReadListCount();
        if (count == 0) return false;
        Require(count == 1, "one character in the test event");
        var player = new SchemaReader(reader.ReadBytesSpan());
        Require(!reader.HasMore && player.ReadFieldId() == 1 && player.ReadBytesSpan().Length == 18 &&
            player.ReadFieldId() == 2 && player.ReadOptionalString() is null &&
            player.ReadFieldId() == 3 && player.ReadInt64() == _character, "stock participant metadata and character entity");
        return true;
    }

    private static int ReadIslandCounter(ref SchemaReader board, string name)
    {
        var counter = new SchemaReader(board.ReadBytesSpan());
        Require(!counter.ReadBool() && counter.ReadFieldId() == 1 && counter.ReadOptionalString() == name &&
            counter.ReadFieldId() == 2 && counter.ReadInt32() == sizeof(int), "stock blackboard counter " + name);
        var value = counter.ReadInt32();
        Require(!counter.HasMore, "complete blackboard counter value");
        return value;
    }

    private void ReadInitialEvent(byte[] data)
    {
        var reader = new SchemaReader(data);
        Require(reader.ReadFieldId() == 1 && reader.ReadOptionalString() == Current.Name, "expected public event title");
        Require(reader.ReadFieldId() == 2 && reader.ReadFloat() > 0 && reader.ReadFieldId() == 3 &&
            reader.ReadFloat() == Current.Duration, "event radius and stock duration");
        Require(reader.ReadFieldId() == 4 && reader.ReadInt32() == 1, "stock in-progress status");
        Require(reader.ReadFieldId() == 5, "event start time");
        var start = reader.ReadDouble();
        Require(reader.ReadFieldId() == 6 && Math.Abs(reader.ReadDouble() - start - Current.Duration) < 0.01, "event deadline");
        _timeLeft = Current.Duration;
        Require(ReadCounters(ref reader, reader.ReadFieldId()) == 0 && reader.ReadFieldId() == 9, "initial event progress");
        var quest = reader.ReadOptionalString();
        if (Current.Boss)
        {
            Require(quest?.Length == Current.Quest.Length && quest[..^1] == Current.Quest[..^1] &&
                quest[^1] is >= 'A' and <= 'C', "Pinnacle chooses a stock boss quest");
            _bossVariant = quest![^1];
            Require(_bossVariant == 'A' + Math.Min(_shards / _shardsPerTier, 2), "boss tier follows the shared shard count");
            Console.WriteLine($"   [OK] Pinnacle selected Avatar of Telos {_bossVariant} from {_shards} shards");
        }
        else Require(quest == Current.Quest, "expected event quest");
        Require(reader.ReadFieldId() == 10, "public event condition text");
        reader.ReadOptionalString();
        Require(reader.ReadFieldId() == 11 && reader.ReadOptionHasValue(), "public event configuration present");
        var config = new SchemaReader(reader.ReadBytesSpan());
        Require(config.ReadFieldId() == 1 && config.ReadInt32() == (Current.Souls is null ? 5 : 2),
            "stock skirmish or collection event type");
        Require(reader.ReadFieldId() == 12 && !reader.ReadOptionHasValue() && !reader.HasMore, "no visual GUID override");
    }

    private void ReadProgress(byte[] data)
    {
        var reader = new SchemaReader(data);
        var field = reader.ReadFieldId();
        if (field == 1001)
        {
            var wave = new SchemaReader(reader.ReadBytesSpan());
            if (Current.Name == "Pinnacle Skirmish")
                Require(_openWavePortals.Count == 0 && _closedPortalDuringWave,
                    "spawn portals are closed before the next wave");
            Require(!Collecting && !Current.Boss && _wavesCompleted < Current.Waves.Length &&
                _progress == Current.Waves.Take(_wavesCompleted + 1).Sum(spawns => spawns.Length) &&
                wave.ReadFieldId() == 1 && wave.ReadOptionalString() == "dummydata" &&
                wave.ReadFieldId() == 2 && wave.ReadBool() &&
                wave.ReadFieldId() == 3 && wave.ReadInt32() == _wavesCompleted + 1 &&
                !wave.HasMore && !reader.HasMore, "stock skirmish wave completion cues its scene animation");
            _wavesCompleted++;
            return;
        }
        var complete = field == 4;
        if (complete)
        {
            var status = reader.ReadInt32();
            Failed = status == 3;
            Require(status == (_expectBossTimeout && Current.Boss ? 3 : 2), "stock terminal public event status");
            field = reader.ReadFieldId();
        }
        var progress = ReadCounters(ref reader, field);
        Require(progress >= _progress && progress <= _progress + 1 &&
            (!complete || (Failed ? progress < Current.Total && _timeLeft == 0 :
                progress == Current.Total && (_clockTicked || Collecting))) &&
            (!complete || Current.Boss || _wavesCompleted == Current.Waves.Length) &&
            (!Collecting || progress == _deposited) && !reader.HasMore,
            "each defeat or deposited soul advances the public counter to its target");
        _progress = progress;
        StageComplete = complete;
        if (Failed)
            Console.WriteLine("   [OK] Pinnacle reports failure at zero seconds");
        else if (complete)
            Console.WriteLine($"   [OK] {Current.Name}: {_progress}/{Current.Total} {(Collecting ? "souls deposited" : "enemies defeated")}");
    }

    public bool WaitingForSkirmishAggro(EncounterScenario battle, HashSet<long> aggro, long now)
    {
        if (Current.Name != "Pinnacle Skirmish" || _skirmishAggroChecked) return false;
        if (battle.Targets.Keys.All(aggro.Contains))
        {
            _skirmishAggroChecked = true;
            Console.WriteLine("   [OK] Pinnacle enemies aggro before the player attacks");
            return false;
        }
        if (_checkSkirmishAggroBy == 0) _checkSkirmishAggroBy = now + 5000;
        Require(now < _checkSkirmishAggroBy, "Pinnacle wave acquires the player at the arena entrance");
        return true;
    }

    private int ReadCounters(ref SchemaReader reader, uint field)
    {
        Require(field == 7 && reader.ReadListCount() == 2, "objective and timer counters");
        var counter = new SchemaReader(reader.ReadBytesSpan());
        Require(counter.ReadFieldId() == 1 && counter.ReadOptionalString() == Current.Counter &&
            counter.ReadFieldId() == 2, "public event counter key");
        counter.ReadOptionalString();
        Require(counter.ReadFieldId() == 3, "progress count field");
        var progress = counter.ReadFloat();
        Require(progress == (int)progress && counter.ReadFieldId() == 4 && counter.ReadFloat() == Current.Total,
            "counter target agrees with the authored event");
        var timer = new SchemaReader(reader.ReadBytesSpan());
        Require(timer.ReadFieldId() == 1 && timer.ReadOptionalString() == "timeLeft" && timer.ReadFieldId() == 2,
            "stock time-left counter");
        timer.ReadOptionalString();
        Require(timer.ReadFieldId() == 3, "remaining time field");
        var remaining = timer.ReadFloat();
        Require(remaining >= 0 && remaining <= _timeLeft && timer.ReadFieldId() == 4 &&
            timer.ReadFloat() == Current.Duration, "server countdown moves toward zero");
        _clockTicked |= remaining < _timeLeft;
        _timeLeft = remaining;
        return (int)progress;
    }

    private static void Require(bool valid, string detail)
    {
        if (!valid) throw new InvalidDataException($"Finale scenario failed: {detail}");
    }
}
