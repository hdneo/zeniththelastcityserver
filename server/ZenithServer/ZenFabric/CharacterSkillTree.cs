using System.Text.Json;
using Zenith.Protocol.Schema;

namespace ZenithServer.ZenFabric;

internal enum TempestElement { None, Fire, Lightning, Ice }

internal readonly record struct TempestBladeUpgrade(TempestElement Element, int LongevityRank, bool HasPerk)
{
    public int LifetimeMs => 3500 + 500 * LongevityRank;
    public int Range => 30 + 5 * LongevityRank;
    public TempestElement Perk => HasPerk ? Element : TempestElement.None;
}

internal sealed class CharacterSkillTree(int levelsPerPoint)
{
    public const uint Unlock = 14;
    public const uint LevelUp = 15;
    public const uint Reset = 16;
    public const uint LevelDown = 17;

    private const int PointCost = 1;
    private const int BasicPool = 0;
    private const int LongevityMaxRank = 5;
    private static readonly Guid Fury = new("a7a1bae8-24f8-4ea5-a0b9-176018a12d87");
    private static readonly Guid TripleShot = new("0584fba6-fe80-43b3-83c5-bd678a020441");
    private static readonly Guid Tempestuous = new("f153dade-54ff-4586-8dac-490cc05c327b");

    // The classless tree and these rank values come from the stock build 56557 assets.
    private static readonly int[] FuryBonus = [0, 5, 8, 12, 19, 25];
    private static readonly int[] TempestuousReduction = [0, 30, 35, 40, 45, 50];
    private static readonly TempestBranch[] TempestBranches =
    [
        new(TempestElement.Fire, new("14ecc2f3-b4d8-4470-8ac8-600a8ee6c4cf"),
            new("a524c38f-bc87-4671-b00c-9d8a1d9443f6"), new("9c214cfd-9027-4b55-a894-d0199101a114")),
        new(TempestElement.Lightning, new("f4d62705-de72-4962-b562-5386c266ea4f"),
            new("5ff8dc3e-637b-4805-9054-c13e49538bd7"), new("8922d37a-0370-49e8-a160-ba1ca1d61068")),
        new(TempestElement.Ice, new("baae8218-299a-4f6b-9c48-7ac908e993fd"),
            new("30d66b61-b7d2-4e33-bc55-961b2d22759b"), new("fecbf60c-c839-4c59-83d0-6a6b88e8704e")),
    ];
    private static readonly Dictionary<Guid, Skill> Skills = BuildSkills();
    private static readonly int MaxPoints = PointCost * (Skills[Fury].MaxRank + Skills[TripleShot].MaxRank + Skills[Tempestuous].MaxRank +
        1 + LongevityMaxRank + 1); // One element, its Longevity ranks, and its perk.

    private static readonly Pool[] Pools = JsonSerializer.Deserialize<Pool[]>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ClientData", "skill_tree_classless.json")),
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private sealed record Pool(int PointsRequired, string GraphId, string Group, int LevelCap, Node Tree);

    private sealed record Node(string Id, int Modifier, string? Ability, bool Root, bool Split, bool StartUnlocked,
        bool AllowMultiselect, string? TargetItem, string? TargetNode, Node[]? Branches);
    private sealed record TempestBranch(TempestElement Element, Guid Choice, Guid Longevity, Guid Perk);
    private readonly record struct Skill(int MaxRank, Guid? Parent = null, bool AllowMultiselect = false);

    // The stock HUD subtracts purchased ranks from this total. Only expose points
    // that the currently implemented nodes can consume. XP still records all earned levels.
    public int PointsAt(int level) =>
        Math.Clamp((level - 1) / levelsPerPoint, 0, MaxPoints);

    public static int AbilityPowerPercent(IReadOnlyDictionary<Guid, int> ranks) => FuryBonus[Rank(ranks, Fury)];

    public static bool HasTripleShot(IReadOnlyDictionary<Guid, int> ranks) =>
        Rank(ranks, Fury) > 0 && Rank(ranks, TripleShot) > 0;

    // Store tenths internally so a 35% reduction can charge exactly 6.5 mana.
    public static int TempestBladesManaTenths(IReadOnlyDictionary<Guid, int> ranks) =>
        100 - TempestuousReduction[Rank(ranks, Tempestuous)];

    public static TempestBladeUpgrade TempestBlades(IReadOnlyDictionary<Guid, int> ranks)
    {
        if (Rank(ranks, Tempestuous) > 0)
        {
            foreach (var branch in TempestBranches)
                if (Rank(ranks, branch.Choice) > 0)
                    return new(branch.Element, Rank(ranks, branch.Longevity), Rank(ranks, branch.Perk) > 0);
        }
        return default;
    }

    public Dictionary<Guid, int>? Change(IReadOnlyDictionary<Guid, int> ranks, int level, int pool, Guid node,
        uint command, out string error)
    {
        if (pool != BasicPool || !Skills.TryGetValue(node, out var skill))
        {
            error = "This skill node is unavailable";
            return null;
        }

        var rank = Rank(ranks, node);
        var target = command switch
        {
            Unlock when rank == 0 => 1,
            LevelUp when rank > 0 && rank < skill.MaxRank => rank + 1,
            LevelDown when rank > 1 => rank - 1,
            Reset when rank > 0 => 0,
            _ => -1,
        };
        if (target < 0)
        {
            error = "This skill node cannot change rank that way";
            return null;
        }
        if (target > rank)
        {
            if (!CanPurchase(node, skill, ranks))
            {
                error = "Unlock the required parent and clear any competing branch first";
                return null;
            }
            if (PointsAt(level) - Spent(ranks) < PointCost)
            {
                error = "Not enough skill points";
                return null;
            }
        }

        var updated = new Dictionary<Guid, int>(ranks);
        if (target == 0) Refund(node, updated);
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

    private static Dictionary<Guid, Skill> BuildSkills()
    {
        var skills = new Dictionary<Guid, Skill>
        {
            [Fury] = new(FuryBonus.Length - 1),
            [TripleShot] = new(1, Fury),
            [Tempestuous] = new(TempestuousReduction.Length - 1),
        };
        foreach (var branch in TempestBranches)
        {
            skills.Add(branch.Choice, new(1, Tempestuous));
            skills.Add(branch.Longevity, new(LongevityMaxRank, branch.Choice, AllowMultiselect: true));
            skills.Add(branch.Perk, new(1, branch.Choice, AllowMultiselect: true));
        }
        return skills;
    }

    private static bool CanPurchase(Guid node, Skill skill, IReadOnlyDictionary<Guid, int> ranks)
    {
        if (skill.Parent is not { } parent) return true;
        if (Rank(ranks, parent) == 0 || !CanPurchase(parent, Skills[parent], ranks)) return false;
        return parent != Tempestuous ||
            !TempestBranches.Any(branch => branch.Choice != node && Rank(ranks, branch.Choice) > 0);
    }

    private static void Refund(Guid node, Dictionary<Guid, int> ranks)
    {
        ranks.Remove(node);
        foreach (var (id, skill) in Skills)
            if (skill.Parent == node) Refund(id, ranks);
    }

    private static int Spent(IReadOnlyDictionary<Guid, int> ranks) =>
        PointCost * Skills.Keys.Sum(id => Rank(ranks, id));

    private static int Rank(IReadOnlyDictionary<Guid, int> ranks, Guid node) =>
        Math.Clamp(ranks.GetValueOrDefault(node), 0, Skills.GetValueOrDefault(node).MaxRank);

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
        var supported = Skills.TryGetValue(id, out var skill);
        const int locked = 0, available = 2, unlocked = 3;
        var state = node.Root || node.Split || node.StartUnlocked || rank > 0 ? unlocked :
            supported && CanPurchase(id, skill, ranks) ? available : locked;
        var writer = new SchemaWriter();
        writer.AddString(1, node.Id);
        writer.AddInt32(2, rank);
        writer.AddInt32(3, node.Modifier);
        writer.AddInt32(4, Math.Max(0, depth - 1));
        writer.AddBool(6, node.Root);
        writer.AddBool(7, node.Split);
        writer.AddObjectList(8, node.Branches?.Select(child => WriteNode(child, ranks, depth + 1)).ToArray() ?? []);
        writer.AddInt32(9, state);
        writer.AddBool(10, node.AllowMultiselect || skill.AllowMultiselect);
        writer.AddBool(11, node.Ability is not null);
        writer.AddString(12, node.Ability ?? "");
        writer.AddString(13, node.TargetItem ?? "");
        writer.AddString(14, node.TargetNode ?? "");
        writer.AddBool(15, node.StartUnlocked);
        return writer;
    }
}
