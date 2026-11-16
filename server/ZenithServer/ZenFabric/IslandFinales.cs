using System.Text.Json;
using static ZenithServer.ZenFabric.DailyRotation;
using static ZenithServer.ZenFabric.EncounterCatalog;

namespace ZenithServer.ZenFabric;

internal static class IslandFinales
{
    internal sealed record Collection((float X, float Y, float Z) Collector, (float X, float Y, float Z)[] Orbs,
        float OrbDepositRadius);
    internal sealed record Stage(int Order, string Prefab, string Quest, (float X, float Y, float Z) Trigger,
        float TriggerRadius, string[] StartSignals, bool Boss, Collection? Collect, int Preamble, int Duration);
    internal sealed record Chest(string Prefab, (float X, float Y, float Z) Position, int LevelOffset);
    internal sealed record Route(Definition[] Encounters,
        Chest[] ThresholdChests, Chest[] PinnacleChests, int ShardsPerTier, int ShardsPerDrop)
    {
        public int LastThresholdStage => Array.FindLastIndex(Encounters,
            definition => definition.Name.StartsWith("Threshold ", StringComparison.Ordinal));

        public (float X, float Y, float Z)? CheckpointAt((double X, double Y, double Z) position)
        {
            foreach (var definition in Encounters)
            {
                if (definition.Checkpoint is not { } point) continue;
                var dx = position.X - point.X;
                var dy = position.Y - point.Y;
                var dz = position.Z - point.Z;
                if (dx * dx + dz * dz <= 225 && Math.Abs(dy) <= 9) return point;
            }
            return null;
        }
    }

    private sealed record RouteData(string Prefab, StageData[] Stages,
        ChestData[] ThresholdChests, ChestData[] PinnacleChests, int ShardsPerTier, int ShardsPerDrop = 1);
    private sealed record ChestData(string Prefab, float[] Position, int LevelOffset)
    {
        public Chest Build() => new(Prefab, DailyRotation.Position(Position), LevelOffset);
    }
    private sealed record StageData(string Name, string Prefab, string Quest, string AnchorId, float[] AnchorPosition,
        float[] Center, float Radius, float[] Trigger, float TriggerRadius, float[] Checkpoint, string? NavigationId,
        string[] StartSignals, string? ClearSignal, bool Boss, CollectionData? Collection, WaveData[] Waves,
        int Preamble, int Duration);
    private sealed record CollectionData(float[] Collector, float[][] Orbs, float OrbDepositRadius = 1.5f);
    private sealed record WaveData(int DelayMs, string? Signal, string? EndSignal, SpawnData[] Spawns);
    private sealed record SpawnData(string Prefab, float[] Position);

    private static readonly Dictionary<string, Route> Routes = Load();

    public static Route? For(string prefab) => Routes.GetValueOrDefault(prefab);

    private static Dictionary<string, Route> Load()
    {
        using var file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "ClientData", "island_finales.json"));
        var routes = JsonSerializer.Deserialize<RouteData[]>(file,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
            ?? throw new InvalidDataException("Missing island finales");
        return routes.ToDictionary(route => route.Prefab, route => new Route(
            route.Stages.Select(Build).ToArray(),
            route.ThresholdChests.Select(chest => chest.Build()).ToArray(),
            route.PinnacleChests.Select(chest => chest.Build()).ToArray(),
            route.ShardsPerTier, route.ShardsPerDrop), StringComparer.Ordinal);
    }

    private static Definition Build(StageData data, int index)
    {
        var collection = data.Collection is { } collect
            ? new Collection(Position(collect.Collector), collect.Orbs.Select(Position).ToArray(), collect.OrbDepositRadius) : null;
        var stage = new Stage(index, data.Prefab, data.Quest, Position(data.Trigger), data.TriggerRadius,
            data.StartSignals, data.Boss, collection, data.Preamble, data.Duration);
        var waves = data.Waves.Select(wave => new Wave(wave.Spawns.Select(spawn => new SpawnPoint(
            Position(spawn.Position), DailyEnemy(spawn.Prefab), 0xDFF7FDFF)).ToArray(),
            DelayMs: wave.DelayMs, StartEvent: wave.Signal, EndEvent: wave.EndSignal)).ToArray();
        return new(data.Name, Position(data.Center), data.Radius, waves,
            new(data.AnchorId, Position(data.AnchorPosition)), ClearEvent: data.ClearSignal,
            Checkpoint: Position(data.Checkpoint), NavigationId: data.NavigationId, Finale: stage);
    }

    public static Definition SelectBoss(Definition definition, int tier)
    {
        if (tier == 0) return definition;
        var stage = definition.Finale!;
        var variant = (char)('A' + tier);
        var waves = definition.Waves.Select(wave => wave with
        {
            Spawns = wave.Spawns.Select(spawn => spawn with
            {
                Kind = spawn.Kind with
                {
                    Prefab = $"EnemyBase_AvatarOfTelos_Desert_{variant}",
                    Health = spawn.Kind.Health * (4 + tier) / 4,
                    Experience = spawn.Kind.Experience * (4 + tier) / 4,
                    Damage = spawn.Kind.Damage * (4 + tier) / 4,
                },
            }).ToArray(),
        }).ToArray();
        return definition with
        {
            Waves = waves,
            Finale = stage with
            {
                Prefab = stage.Prefab.EndsWith("BossA", StringComparison.Ordinal) ? stage.Prefab[..^1] + variant : stage.Prefab,
                Quest = stage.Quest[..^1] + variant,
                StartSignals = stage.StartSignals.Select(signal =>
                    signal == "StartPinnacleTelosA" ? $"StartPinnacleTelos{variant}" : signal).ToArray(),
            },
        };
    }
}
