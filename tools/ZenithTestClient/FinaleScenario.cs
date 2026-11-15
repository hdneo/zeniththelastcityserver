using System.Text.Json;
using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;

internal sealed class FinaleScenario
{
    private const uint PublicEvent = 2034;
    private const uint Grabbable = 4001;
    private const uint Lootable = 2011;
    private const string OrbPrefab = "collectevent_orb-Reimagined-01";
    private enum SoulStep { Moving, Grabbing, Carrying }

    private sealed record Collection((double X, double Y, double Z) Collector, int Count);
    private sealed record Stage(string Name, string Prefab, string Quest, string Anchor, string? ClearSignal,
        (double X, double Y, double Z) Trigger, bool Boss, Collection? Souls, string[][] Waves, int Duration)
    {
        public int Total => Souls?.Count ?? Waves.Sum(wave => wave.Length);
        public string Counter => Souls is null ? "enemies" : "wave1_collected";
    }

    private readonly Stage[] _stages;
    private readonly long _avatar;
    private readonly long _hand;
    private readonly long _worker;
    private readonly long _character;
    private readonly string _characterId;
    private readonly bool _expectBossTimeout;
    private readonly int _shardsPerTier;
    private readonly string[] _bossChests;
    private readonly string _thresholdChest;
    private readonly Dictionary<long, (double X, double Y, double Z)> _orbs = [];
    private int _stage;
    private bool _started;
    private long _event;
    private long _portal;
    private bool _portalSignaled;
    private bool _portalActive;
    private int _progress;
    private int _deposited;
    private int _spawned;
    private long _orb;
    private SoulStep _soulStep;
    private bool _grabReplicated;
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

    public FinaleScenario(string areaPrefab, long avatar, long hand, long worker, long character, string characterId,
        bool expectBossTimeout)
    {
        (_avatar, _hand, _worker, _character) = (avatar, hand, worker, character);
        _characterId = characterId;
        _expectBossTimeout = expectBossTimeout;
        using var file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "island_finales.json"));
        using var data = JsonDocument.Parse(file);
        var route = data.RootElement.EnumerateArray().Single(row => row.GetProperty("prefab").GetString() == areaPrefab);
        Exit = ChallengeScenario.ReadPosition(route.GetProperty("exit"));
        _shardsPerTier = route.GetProperty("shardsPerTier").GetInt32();
        _bossChests = route.GetProperty("pinnacleChests").EnumerateArray().Select(chest => chest.GetProperty("prefab").GetString()!).ToArray();
        _thresholdChest = route.GetProperty("thresholdChests")[1].GetProperty("prefab").GetString()!;
        _stages = route.GetProperty("stages").EnumerateArray().Select(row =>
        {
            var hasSouls = row.TryGetProperty("collection", out var souls) && souls.ValueKind != JsonValueKind.Null;
            return new Stage(row.GetProperty("name").GetString()!, row.GetProperty("prefab").GetString()!,
                row.GetProperty("quest").GetString()!, row.GetProperty("anchorId").GetString()!,
                row.GetProperty("clearSignal").GetString(), ChallengeScenario.ReadPosition(row.GetProperty("trigger")),
                row.TryGetProperty("boss", out var boss) && boss.GetBoolean(),
                !hasSouls ? null : new(
                    ChallengeScenario.ReadPosition(souls.GetProperty("collector")), souls.GetProperty("orbs").GetArrayLength()),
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
    public (double X, double Y, double Z) Trigger => Current.Trigger;

    public EncounterScenario? StartStage()
    {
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
        _progress = _deposited = _spawned = 0;
        _clockTicked = false;
        StageComplete = false;
        return true;
    }

    public ZfOp? Observe(ZfOp op, IReadOnlyDictionary<long, string> entities)
    {
        switch (op)
        {
            case AddComponentOp { Data.ComponentId: 4022 } anchor:
                var anchorData = new SchemaReader(anchor.Data.Data);
                if (anchorData.ReadFieldId() == 1 && anchorData.ReadOptionalString() == _stages[^1].Anchor)
                    _portal = anchor.EntityId;
                break;
            case AddComponentOp { Data.ComponentId: PublicEvent } added:
                var prefab = entities.GetValueOrDefault(added.EntityId);
                if (Current.Boss && Current.Prefab.EndsWith("BossA", StringComparison.Ordinal))
                    Require(prefab?.Length == Current.Prefab.Length && prefab[..^1] == Current.Prefab[..^1],
                        "stock boss event prefab");
                else Require(prefab == Current.Prefab, "stock event prefab");
                Require(_started && _event == 0,
                    "public event starts only at the expected stage");
                ReadInitialEvent(added.Data.Data);
                _event = added.EntityId;
                break;
            case ComponentUpdateOp { ComponentId: PublicEvent } update when update.EntityId == _event:
                ReadProgress(update.Data);
                break;
            case AddComponentOp { Data.ComponentId: Ids.Position } added when entities.GetValueOrDefault(added.EntityId) == OrbPrefab:
                Require(Collecting && _event != 0 && ++_spawned <= Current.Total, "only the expected souls spawn");
                _orbs.Add(added.EntityId, StandardComponents.ReadPosition(added.Data.Data)!.Value);
                break;
            case AddComponentOp { Data.ComponentId: Ids.Position } added when StageComplete && Current.Boss &&
                entities.GetValueOrDefault(added.EntityId) == _bossChests[Failed ? 3 : _bossVariant - 'A']:
                _chest = added.EntityId;
                _chestPosition = StandardComponents.ReadPosition(added.Data.Data)!.Value;
                break;
            case AddComponentOp { Data.ComponentId: Lootable } added when !Current.Boss &&
                entities.GetValueOrDefault(added.EntityId) == _thresholdChest:
                Require(StageComplete, "Threshold chest appears after clearing Threshold");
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
                Require(grabData.ReadFieldId() == 1, "soul grab state");
                var state = new SchemaReader(grabData.ReadBytesSpan());
                Require(state.ReadFieldId() == 1 && state.ReadBool() && state.ReadFieldId() == 2 &&
                    state.ReadOptionHasValue() && state.ReadInt64() == _hand, "soul attaches to the registered hand");
                _grabReplicated = true;
                break;
            case CommandResponseOp { ComponentId: Grabbable, CommandIndex: 1 } grabbed when grabbed.EntityId == _orb:
                Require(grabbed.Status == StatusCode.Success && grabbed.Data.Length == 0 && _grabReplicated, "soul grab acknowledged");
                _soulStep = SoulStep.Carrying;
                return ChallengeScenario.Move(_avatar, Current.Souls!.Collector);
            case RemoveEntityOp removed when _orbs.Remove(removed.EntityId):
                Require(removed.EntityId == _orb && _soulStep == SoulStep.Carrying, "held soul despawns at the collector");
                _orb = 0;
                _deposited++;
                break;
            case ComponentUpdateOp { ComponentId: 4026 } signal when signal.EntityId == _portal:
                var signals = new SchemaReader(signal.Data);
                Require(signals.ReadFieldId() == 1001, "portal custom event field");
                var message = new SchemaReader(signals.ReadBytesSpan());
                Require(message.ReadFieldId() == 1, "portal custom event name field");
                if (message.ReadOptionalString() == (Failed ? "Failed" : _stages[^1].ClearSignal))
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
        if (_orb == 0 || _soulStep != SoulStep.Moving) return null;
        _soulStep = SoulStep.Grabbing;
        _grabReplicated = false;
        return SpawnScenario.GrabEntity(requestId, _orb, _hand, _worker, _character, held: true);
    }

    private void ReadInitialEvent(byte[] data)
    {
        var reader = new SchemaReader(data);
        Require(reader.ReadFieldId() == 1 && reader.ReadOptionalString() == Current.Name, "expected public event title");
        Require(reader.ReadFieldId() == 2 && reader.ReadFloat() > 0 && reader.ReadFieldId() == 3 &&
            reader.ReadFloat() == Current.Duration, "event radius and stock duration");
        Require(reader.ReadFieldId() == 4 && reader.ReadInt32() == 0, "public event starts in progress");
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
    }

    private void ReadProgress(byte[] data)
    {
        var reader = new SchemaReader(data);
        var field = reader.ReadFieldId();
        var complete = field == 4;
        if (complete)
        {
            var status = reader.ReadInt32();
            Failed = status == 2;
            Require(status == (_expectBossTimeout && Current.Boss ? 2 : 1), "expected terminal public event status");
            field = reader.ReadFieldId();
        }
        var progress = ReadCounters(ref reader, field);
        Require(progress >= _progress && progress <= _progress + 1 &&
            (!complete || (Failed ? progress < Current.Total && _timeLeft == 0 :
                progress == Current.Total && (_clockTicked || Collecting))) &&
            (!Collecting || progress == _deposited) && !reader.HasMore,
            "each defeat or deposited soul advances the public counter to its target");
        _progress = progress;
        StageComplete = complete;
        if (Failed)
            Console.WriteLine("   [OK] Pinnacle reports failure at zero seconds");
        else if (complete)
            Console.WriteLine($"   [OK] {Current.Name}: {_progress}/{Current.Total} {(Collecting ? "souls deposited" : "enemies defeated")}");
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
