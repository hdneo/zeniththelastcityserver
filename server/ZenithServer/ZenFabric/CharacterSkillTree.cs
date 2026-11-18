using System.Text.Json;
using Zenith.Protocol.Schema;

namespace ZenithServer.ZenFabric;

internal sealed class CharacterSkillTree(int levelsPerPoint)
{
    public const uint Unlock = 14;
    public const uint LevelUp = 15;
    public const uint Reset = 16;
    public const uint LevelDown = 17;

    private const int PointCost = 1;
    private const int BasicPool = 0;
    private static readonly Guid Fury = new("a7a1bae8-24f8-4ea5-a0b9-176018a12d87");
    private static readonly Guid Tempestuous = new("f153dade-54ff-4586-8dac-490cc05c327b");

    // The classless tree and these rank values come from the stock build 56557 assets.
    private static readonly int[] FuryBonus = [0, 5, 8, 12, 19, 25];
    private static readonly int[] TempestuousReduction = [0, 30, 35, 40, 45, 50];
    private static readonly Pool[] Pools = JsonSerializer.Deserialize<Pool[]>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ClientData", "skill_tree_classless.json")),
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private sealed record Pool(int PointsRequired, string GraphId, string Group, int LevelCap, Node Tree);

    private sealed record Node(string Id, int Modifier, string? Ability, bool Root, bool Split, bool StartUnlocked,
        bool AllowMultiselect, string? TargetItem, string? TargetNode, Node[]? Branches);

    // The stock HUD subtracts purchased ranks from this total. Only expose points
    // that the currently implemented nodes can consume. XP still records all earned levels.
    public int PointsAt(int level) =>
        Math.Clamp((level - 1) / levelsPerPoint, 0, PointCost * (MaxRank(Fury) + MaxRank(Tempestuous)));

    public static int AbilityPowerPercent(IReadOnlyDictionary<Guid, int> ranks) => FuryBonus[Rank(ranks, Fury)];

    // Store tenths internally so a 35% reduction can charge exactly 6.5 mana.
    public static int TempestBladesManaTenths(IReadOnlyDictionary<Guid, int> ranks) =>
        100 - TempestuousReduction[Rank(ranks, Tempestuous)];

    public Dictionary<Guid, int>? Change(IReadOnlyDictionary<Guid, int> ranks, int level, int pool, Guid node,
        uint command, out string error)
    {
        var maxRank = MaxRank(node);
        if (pool != BasicPool || maxRank == 0)
        {
            error = "This skill node is unavailable";
            return null;
        }

        // Both supported nodes branch directly from starting abilities that are already unlocked.
        var rank = Rank(ranks, node);
        var target = command switch
        {
            Unlock when rank == 0 => 1,
            LevelUp when rank > 0 && rank < maxRank => rank + 1,
            LevelDown when rank > 1 => rank - 1,
            Reset when rank > 0 => 0,
            _ => -1,
        };
        if (target < 0)
        {
            error = "This skill node cannot change rank that way";
            return null;
        }
        if (target > rank && PointsAt(level) - Spent(ranks) < PointCost)
        {
            error = "Not enough skill points";
            return null;
        }

        var updated = new Dictionary<Guid, int>(ranks);
        if (target == 0) updated.Remove(node);
        else updated[node] = target;
        error = string.Empty;
        return updated;
    }

    public static byte[] WriteProgress(uint role, int totalPoints, IReadOnlyDictionary<Guid, int> ranks)
    {
        var writer = new SchemaWriter();
        var entry = new SchemaWriter();
        entry.AddUInt32(1, role);
        entry.AddObject(2, progress =>
        {
            progress.AddObjectList(1, Pools.Select(pool => WritePool(pool, ranks)).ToArray());
            progress.AddInt32(2, Math.Max(totalPoints, Spent(ranks)));
        });
        writer.AddObjectList(5, [entry]);
        return writer.ToArray();
    }

    private static int Spent(IReadOnlyDictionary<Guid, int> ranks) =>
        PointCost * (Rank(ranks, Fury) + Rank(ranks, Tempestuous));

    private static int MaxRank(Guid node) => node == Fury ? FuryBonus.Length - 1 :
        node == Tempestuous ? TempestuousReduction.Length - 1 : 0;

    private static int Rank(IReadOnlyDictionary<Guid, int> ranks, Guid node) =>
        Math.Clamp(ranks.GetValueOrDefault(node), 0, MaxRank(node));

    private static SchemaWriter WritePool(Pool pool, IReadOnlyDictionary<Guid, int> ranks)
    {
        var graph = new SchemaWriter();
        graph.AddString(1, pool.Group);
        graph.AddObject(2, data =>
        {
            data.AddString(1, pool.GraphId);
            data.AddString(2, pool.Group);
            data.AddInt32(3, 0);
            data.AddInt32(4, 0);
            data.AddInt32(5, pool.LevelCap);
            data.AddObject(6, WriteNode(pool.Tree, ranks, depth: 0));
            data.AddEmptyList(7);
        });
        var entry = new SchemaWriter();
        entry.AddInt32(1, pool.PointsRequired);
        entry.AddObject(2, data =>
        {
            data.AddInt32(1, pool.PointsRequired);
            // Infinite Realms indexes the graph map with SelectedGodstoneItemId.
            data.AddString(2, pool.Group);
            data.AddObjectList(3, [graph]);
        });
        return entry;
    }

    private static SchemaWriter WriteNode(Node node, IReadOnlyDictionary<Guid, int> ranks, int depth)
    {
        var id = Guid.TryParse(node.Id, out var guid) ? guid : Guid.Empty;
        var rank = Rank(ranks, id);
        const int locked = 0, available = 2, unlocked = 3;
        var state = node.Root || node.Split || node.StartUnlocked || rank > 0 ? unlocked :
            MaxRank(id) > 0 ? available : locked;
        var writer = new SchemaWriter();
        writer.AddString(1, node.Id);
        writer.AddInt32(2, rank);
        writer.AddInt32(3, node.Modifier);
        writer.AddInt32(4, Math.Max(0, depth - 1));
        writer.AddBool(6, node.Root);
        writer.AddBool(7, node.Split);
        writer.AddObjectList(8, node.Branches?.Select(child => WriteNode(child, ranks, depth + 1)).ToArray() ?? []);
        writer.AddInt32(9, state);
        writer.AddBool(10, node.AllowMultiselect);
        writer.AddBool(11, node.Ability is not null);
        writer.AddString(12, node.Ability ?? "");
        writer.AddString(13, node.TargetItem ?? "");
        writer.AddString(14, node.TargetNode ?? "");
        writer.AddBool(15, node.StartUnlocked);
        return writer;
    }
}
