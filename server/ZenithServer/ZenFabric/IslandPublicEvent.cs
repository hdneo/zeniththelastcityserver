using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;

namespace ZenithServer.ZenFabric;

internal sealed class IslandPublicEvent
{
    public const uint Component = 2034;
    public const uint ParticipantList = 3500;
    // The generated client serializers use one-based wire values for these enums.
    public enum Status { InProgress = 1, Complete = 2, Failed = 3 }
    private enum EventType { Collection = 2, Skirmish = 5 }
    private readonly EncounterCatalog.Definition _definition;
    private readonly IslandFinales.Stage _stage;
    private readonly SchemaWriter _configuration;
    private readonly string _counter;
    private readonly string _label;
    private readonly int _total;
    private readonly double _start;
    private long[] _participants;
    private int _progress;
    private Status _status = Status.InProgress;

    public StoredEntity Entity { get; }
    public long RemoveAt { get; private set; }
    public long StartsAt { get; }
    public long EndsAt { get; }

    public IslandPublicEvent(ZenFabricRuntime rt, (string Realm, string Area) space,
        EncounterCatalog.Definition definition, IslandFinales.Stage stage, long now, long[] participants)
    {
        _definition = definition;
        _stage = stage;
        _participants = participants;
        _counter = stage.Collect is null ? "enemies" : "wave1_collected";
        _label = stage.Collect is null ? "Enemies Defeated" : "Souls Deposited";
        _total = stage.Collect?.Orbs.Length ?? definition.Waves.Sum(wave => wave.Spawns.Length);
        StartsAt = now + stage.Preamble * 1000L;
        EndsAt = StartsAt + stage.Duration * 1000L;
        _start = StartsAt / 1000d;
        _configuration = Configuration();
        var position = definition.Center;
        Entity = rt.CreateAreaEntity(space,
        [
            new(Ids.Metadata, StandardComponents.Metadata(stage.Prefab)),
            new(Ids.Position, StandardComponents.Position(position.X, position.Y, position.Z)),
            new(ParticipantList, WriteParticipants(participants)),
            new(Component, Snapshot(now)),
        ]);
    }

    public void UpdateParticipants(ZenFabricRuntime rt, long[] participants)
    {
        if (_participants.AsSpan().SequenceEqual(participants)) return;
        _participants = participants;
        var data = WriteParticipants(participants);
        rt.ReplaceComponentSnapshot(Entity, ParticipantList, data, data);
    }

    private static byte[] WriteParticipants(long[] participants)
    {
        var writer = new SchemaWriter();
        writer.AddObjectList(1, participants.Select(character =>
        {
            // Stock public event lists identify participants by character entity ID.
            var entry = new SchemaWriter();
            entry.AddObject(1, presence =>
            {
                presence.AddInt32(1, 0);
                presence.AddEmptyOption(2);
                presence.AddEmptyOption(3);
                presence.AddInt32(4, 0);
            });
            entry.AddString(2, null);
            entry.AddEntityId(3, character);
            entry.AddBool(4, false);
            entry.AddString(5, null);
            entry.AddString(6, null);
            entry.AddInt32(7, 0);
            entry.AddString(8, null);
            entry.AddInt32(9, 0);
            entry.AddString(10, null);
            entry.AddString(11, null);
            entry.AddBool(12, false);
            entry.AddString(13, null);
            entry.AddObject(14, new SchemaWriter());
            entry.AddBool(15, false);
            entry.AddBool(16, false);
            return entry;
        }).ToArray());
        return writer.ToArray();
    }

    public void Publish(ZenFabricRuntime rt, long now, int? progress = null, Status? status = null)
    {
        _progress = progress ?? _progress;
        var update = new SchemaWriter();
        if (status is { } result)
        {
            _status = result;
            update.AddInt32(4, (int)result);
            RemoveAt = now + 3000;
        }
        WriteCounters(update, now);
        rt.ReplaceComponentSnapshot(Entity, Component, Snapshot(now), update.ToArray());
    }

    public void CompleteWave(ZenFabricRuntime rt, int wavesCompleted)
    {
        var update = new SchemaWriter();
        update.AddObject(1001, wave =>
        {
            wave.AddString(1, "dummydata"); // Stock EndWave uses this placeholder ID.
            wave.AddBool(2, true);
            wave.AddInt32(3, wavesCompleted);
        });
        rt.ReplaceComponentSnapshot(Entity, Component, Entity.Components[Component].Data, update.ToArray());
    }

    private byte[] Snapshot(long now)
    {
        var writer = new SchemaWriter();
        writer.AddString(1, _definition.Name);
        writer.AddFloat(2, _definition.StartRadius);
        writer.AddFloat(3, _stage.Duration);
        writer.AddInt32(4, (int)_status);
        writer.AddDouble(5, _start);
        writer.AddDouble(6, EndsAt / 1000d);
        WriteCounters(writer, now);
        writer.AddString(9, _stage.Quest);
        writer.AddString(10, _label);
        writer.AddObject(11, _configuration, isOption: true);
        writer.AddEmptyOption(12);
        return writer.ToArray();
    }

    private void WriteCounters(SchemaWriter writer, long now)
    {
        var remaining = (float)Math.Clamp(Math.Ceiling((EndsAt - now) / 1000d), 0, _stage.Duration);
        writer.AddObjectList(7, [Counter(_counter, _label, _progress, _total, 0, true),
            Counter("timeLeft", "Time Left", remaining, _stage.Duration, 2, false)]);
    }

    private static SchemaWriter Counter(string id, string label, float value, float max, int type, bool active)
    {
        var entry = new SchemaWriter();
        entry.AddString(1, id);
        entry.AddString(2, label);
        entry.AddFloat(3, value);
        entry.AddFloat(4, max);
        entry.AddInt32(5, type);
        entry.AddBool(6, active);
        return entry;
    }

    private SchemaWriter Configuration()
    {
        var config = new SchemaWriter();
        var collect = _stage.Collect;
        config.AddInt32(1, (int)(collect is null ? EventType.Skirmish : EventType.Collection));
        var positions = collect?.Orbs ?? _definition.Waves.SelectMany(wave => wave.Spawns.Select(spawn => spawn.Position)).ToArray();
        config.AddObjectList(2, positions.Select(SpawnPoint).ToArray());
        config.AddObject(3, SpawnPoint(_definition.Center), isOption: true);
        config.AddFloat(4, _definition.StartRadius);
        config.AddObjectList(5, collect is null ? [] : [SpawnPoint(collect.Collector)]);
        config.AddFloat(6, 5);
        config.AddEmptyList(7);
        config.AddInt32(8, _stage.Preamble);
        config.AddBool(9, false);
        config.AddBool(10, false);
        config.AddBool(11, true);
        config.AddEmptyList(12);
        return config;
    }

    private static SchemaWriter SpawnPoint((float X, float Y, float Z) position)
    {
        var point = new SchemaWriter();
        point.AddFloat(1, 0.5f);
        point.AddObject(2, coordinates => CharacterEntities.IntAbsolute(coordinates, position.X, position.Y, position.Z));
        return point;
    }
}
