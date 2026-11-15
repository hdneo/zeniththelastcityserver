using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;

namespace ZenithServer.ZenFabric;

internal sealed class IslandPublicEvent
{
    public const uint Component = 2034;
    public enum Status { InProgress, Complete, Failed }
    private readonly EncounterCatalog.Definition _definition;
    private readonly IslandFinales.Stage _stage;
    private readonly SchemaWriter _configuration;
    private readonly string _counter;
    private readonly string _label;
    private readonly int _total;
    private readonly double _start;
    private int _progress;
    private Status _status;

    public StoredEntity Entity { get; }
    public long RemoveAt { get; private set; }
    public long StartsAt { get; }
    public long EndsAt { get; }

    public IslandPublicEvent(ZenFabricRuntime rt, (string Realm, string Area) space,
        EncounterCatalog.Definition definition, IslandFinales.Stage stage, long now)
    {
        _definition = definition;
        _stage = stage;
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
            new(Component, Snapshot(now)),
        ]);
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
        writer.AddString(12, "");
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
        config.AddInt32(1, collect is null ? 4 : 1); // Stock EventType: skirmish or collection.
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
