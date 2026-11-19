using System.Globalization;
using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;

namespace ZenithServer.ZenFabric;

internal static class EncounterSignals
{
    internal const string Prefab = "NOScript";
    internal const uint Activated = 4023;
    internal const uint CustomEvent = 4026;
    private const uint Blackboard = 7014;
    internal const string OpenCombatPortals = "ZenithCombatPortalsOpen";
    internal const string CloseCombatPortals = "ZenithCombatPortalsClose";

    internal sealed record Anchor(string Id, (float X, float Y, float Z) Position);

    public static StoredEntity Create(ZenFabricRuntime rt, (string Realm, string Area) space, Anchor anchor,
        int? requiredIslands = null)
    {
        var prewarm = new SchemaWriter();
        prewarm.AddString(1, anchor.Id);
        prewarm.AddEmptyOption(2);
        prewarm.AddString(3, Guid.NewGuid().ToString("D"));
        prewarm.AddBool(4, true);
        prewarm.AddBool(5, true);

        var ownership = new SchemaWriter();
        ownership.AddBool(1, false);
        ownership.AddBool(2, false);
        var board = requiredIslands is { } required ? IslandCounters(0, required) : CounterList([]);
        var progress = new SchemaWriter();
        progress.AddFloat(1, 0);
        var state = new SchemaWriter();
        state.AddInt32(1, 0);
        var server = ZenFabricRuntime.InternalWorkerEntityId;
        return rt.CreateAreaEntity(space,
        [
            new(StarterWeapons.PreWarm, prewarm.ToArray()),
            new(Ids.AuthorityDelegation, StandardComponents.AuthorityDelegation(new Dictionary<uint, long>
            {
                [Ids.AuthorityDelegationSet] = server,
                [Ids.DefaultServerSet] = server,
                [Ids.PositionSet] = server,
                [Ids.ZSyncSet] = server,
            })),
            new(Ids.Metadata, StandardComponents.Metadata(Prefab)),
            new(Ids.Position, StandardComponents.Position(anchor.Position.X, anchor.Position.Y, anchor.Position.Z)),
            new(Ids.ZSyncComponent, CharacterEntities.ZSyncSnapshot(anchor.Position, 0)),
            new(3016, ownership.ToArray()),
            new(CharacterEntities.Vfx, NoSpawnEffectOverride()),
            new(Blackboard, board),
            new(Activated, ActiveState(false)),
            new(4024, progress.ToArray()),
            new(4025, state.ToArray()),
            new(CustomEvent, []),
            new(4042, new byte[] { 1, 0, 0 }), // Empty NOS string
        ]);
    }

    public static void SetActive(ZenFabricRuntime rt, StoredEntity entity)
    {
        var state = ActiveState(true);
        rt.ReplaceComponentSnapshot(entity, Activated, state, state);
    }

    public static void SendEvent(ZenFabricRuntime rt, StoredEntity entity, string name, bool replay = true)
    {
        var update = new SchemaWriter();
        update.AddObject(1001, payload =>
        {
            payload.AddString(1, name);
            payload.AddEntityId(2, 0);
            payload.AddBool(3, false);
            payload.AddInt32(4, 0);
            payload.AddFloat(5, 0);
        });
        var data = update.ToArray();
        var history = entity.Components[CustomEvent].UpdateLog.ToArray();
        rt.ReplaceComponentSnapshot(entity, CustomEvent, [], data);
        entity.Components[CustomEvent].UpdateLog.AddRange(history);
        if (replay) entity.Components[CustomEvent].UpdateLog.Add(data);
    }

    public static void SetCombatPortals(ZenFabricRuntime rt, StoredEntity entity, bool open)
    {
        // This is the first event on a combat-island anchor. Keep it in the late-join history
        // only while the portals are open. The subsequent clear event has its own history.
        entity.Components[CustomEvent].UpdateLog.Clear();
        SendEvent(rt, entity, open ? OpenCombatPortals : CloseCombatPortals, replay: open);
    }

    public static void PlayEffect(ZenFabricRuntime rt, StoredEntity entity, string bank, uint index,
        (float X, float Y, float Z) position, float? yaw = null)
    {
        var update = new SchemaWriter();
        update.AddObject(1001, effect =>
        {
            effect.AddObject(1, location =>
            {
                location.AddObject(1, absolute => CharacterEntities.IntAbsolute(absolute, position.X, position.Y, position.Z));
                if (yaw is { } angle)
                {
                    EnemyAttack.WriteAreaFacing(location, angle);
                    location.AddFloat(3, 0, isOption: true);
                }
                else
                {
                    location.AddEmptyOption(2);
                    location.AddEmptyOption(3);
                }
                for (uint field = 4; field <= 9; field++) location.AddEmptyOption(field);
            });
            effect.AddUInt32(2, index);
            effect.AddString(3, bank);
            effect.AddBool(4, true);
            effect.AddString(5, null);
            effect.AddEntityId(6, 0);
            effect.AddFloat(7, 1);
            effect.AddInt64(8, -1);
        });
        rt.ReplaceComponentSnapshot(entity, CharacterEntities.Vfx, entity.Components[CharacterEntities.Vfx].Data, update.ToArray());
    }

    private static byte[] NoSpawnEffectOverride()
    {
        var snapshot = new SchemaWriter();
        snapshot.AddEmptyOption(1);
        return snapshot.ToArray();
    }

    public static void SetIslandCount(ZenFabricRuntime rt, StoredEntity entity, int cleared, int required)
    {
        var update = CounterList([Counter("islandsCleared", cleared)]);
        rt.ReplaceComponentSnapshot(entity, Blackboard, IslandCounters(cleared, required), update);
    }

    public static void SetShardProgress(ZenFabricRuntime rt, StoredEntity entity, int count,
        (float X, float Y, float Z) position)
    {
        var coordinates = new SchemaWriter();
        coordinates.AddString(1, string.Create(CultureInfo.InvariantCulture, $"{position.X},{position.Y},{position.Z}"));
        var location = coordinates.ToArray();
        rt.ReplaceComponentSnapshot(entity, 4042, location, location);
        SetProgress(rt, entity, count);
    }

    public static void SetProgress(ZenFabricRuntime rt, StoredEntity entity, float value)
    {
        var progress = new SchemaWriter();
        progress.AddFloat(1, value);
        var data = progress.ToArray();
        rt.ReplaceComponentSnapshot(entity, 4024, data, data);
    }

    public static void SetBossRushWave(ZenFabricRuntime rt, StoredEntity entity, int waveIndex, IReadOnlyList<int> counts)
    {
        var counters = new List<SchemaWriter>
        {
            Counter("numberOfWaves", counts.Count),
            Counter("currentWave", waveIndex + 1),
            Counter("spawnCount", counts[waveIndex]),
        };
        for (var i = 0; i < counts.Count; i++) counters.Add(Counter($"boss{i + 1}SpawnCount", counts[i]));
        PublishCounters(rt, entity, counters);
    }

    private static void PublishCounters(ZenFabricRuntime rt, StoredEntity entity, IReadOnlyList<SchemaWriter> counters)
    {
        var data = CounterList(counters);
        rt.ReplaceComponentSnapshot(entity, Blackboard, data, data);
    }

    private static byte[] IslandCounters(int cleared, int required) =>
        CounterList([Counter("requiredNumIslands", required), Counter("islandsCleared", cleared)]);

    private static byte[] CounterList(IReadOnlyList<SchemaWriter> counters)
    {
        var writer = new SchemaWriter();
        writer.AddObjectList(1, counters);
        return writer.ToArray();
    }

    private static SchemaWriter Counter(string name, int value)
    {
        var counter = new SchemaWriter();
        counter.WriteBool(false); // DiffDictionary entry is an upsert.
        counter.AddString(1, name);
        var bytes = new byte[sizeof(int)];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        counter.AddBytes(2, bytes);
        return counter;
    }

    private static byte[] ActiveState(bool active)
    {
        var w = new SchemaWriter();
        w.AddBool(1, active);
        return w.ToArray();
    }
}
