using Xunit;
using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using ZenithServer.ZenFabric;

namespace ZenithServer.Tests;

public sealed class TempestBladeUpgradeTests
{
    private static readonly Guid Fury = new("a7a1bae8-24f8-4ea5-a0b9-176018a12d87");
    private static readonly Guid Tempestuous = new("f153dade-54ff-4586-8dac-490cc05c327b");
    private static readonly Guid Inferno = new("14ecc2f3-b4d8-4470-8ac8-600a8ee6c4cf");
    private static readonly Guid Sparking = new("f4d62705-de72-4962-b562-5386c266ea4f");
    private static readonly Guid Longevity = new("a524c38f-bc87-4671-b00c-9d8a1d9443f6");
    private static readonly Guid Brutality = new("9c214cfd-9027-4b55-a894-d0199101a114");

    [Fact]
    public void ElementalBranchRequiresItsAncestorsAndRefundsDescendants()
    {
        var tree = new CharacterSkillTree(1);
        var ranks = new Dictionary<Guid, int>();
        Assert.Null(tree.Change(ranks, 40, 0, Inferno, CharacterSkillTree.Unlock, out _));
        Assert.Null(tree.Change(ranks, 40, 2, Tempestuous, CharacterSkillTree.Unlock, out _));

        ranks = Change(tree, ranks, Fury, CharacterSkillTree.Unlock);
        ranks = Change(tree, ranks, Tempestuous, CharacterSkillTree.Unlock);
        Assert.Null(tree.Change(ranks, 40, 0, Longevity, CharacterSkillTree.Unlock, out _));
        ranks = Change(tree, ranks, Inferno, CharacterSkillTree.Unlock);
        Assert.Null(tree.Change(ranks, 40, 0, Sparking, CharacterSkillTree.Unlock, out _));
        Assert.Null(tree.Change(ranks, 40, 0, Inferno, CharacterSkillTree.LevelUp, out _));
        Assert.Null(tree.Change(ranks, 4, 0, Longevity, CharacterSkillTree.Unlock, out _));

        ranks = Change(tree, ranks, Longevity, CharacterSkillTree.Unlock);
        for (var rank = 2; rank <= 5; rank++) ranks = Change(tree, ranks, Longevity, CharacterSkillTree.LevelUp);
        Assert.Null(tree.Change(ranks, 40, 0, Longevity, CharacterSkillTree.LevelUp, out _));
        ranks = Change(tree, ranks, Brutality, CharacterSkillTree.Unlock);

        var upgrade = CharacterSkillTree.TempestBlades(ranks);
        Assert.Equal(TempestElement.Fire, upgrade.Perk);
        Assert.Equal(6_000, upgrade.LifetimeMs);
        Assert.Equal(55, upgrade.Range);
        Assert.Equal(18, tree.PointsAt(40));

        var remaining = Change(tree, ranks, Inferno, CharacterSkillTree.Reset);
        Assert.Equal(2, remaining.Count);
        remaining = Change(tree, remaining, Sparking, CharacterSkillTree.Unlock);
        Assert.Equal(TempestElement.Lightning, CharacterSkillTree.TempestBlades(remaining).Element);

        remaining = Change(tree, ranks, Tempestuous, CharacterSkillTree.Reset);
        Assert.Equal(Fury, Assert.Single(remaining).Key);
        Assert.Equal(default, CharacterSkillTree.TempestBlades(remaining));
        Assert.Equal(5, CharacterSkillTree.AbilityPowerPercent(remaining));
        Assert.Equal(100, CharacterSkillTree.TempestBladesManaTenths(remaining));
    }

    [Fact]
    public void ForearmDiscReceivesBranchAvailabilityAndRanks()
    {
        var ranks = new Dictionary<Guid, int> { [Tempestuous] = 1 };
        var nodes = ReadBasicNodes(CharacterSkillTree.WriteProgress(0, 4, ranks));
        Assert.Equal((0, 2, false), nodes[Inferno]);
        Assert.Equal((0, 2, false), nodes[Sparking]);
        Assert.Equal((0, 0, true), nodes[Longevity]);

        ranks.Add(Inferno, 1);
        ranks.Add(Brutality, 1);
        nodes = ReadBasicNodes(CharacterSkillTree.WriteProgress(0, 4, ranks));
        Assert.Equal((1, 3, false), nodes[Inferno]);
        Assert.Equal((0, 0, false), nodes[Sparking]);
        Assert.Equal((0, 2, true), nodes[Longevity]);
        Assert.Equal((1, 3, true), nodes[Brutality]);
    }

    [Theory]
    [InlineData(1, "Fire")]
    [InlineData(2, "Lightning")]
    [InlineData(3, "Ice")]
    public void ElementalCastsUseTheMatchingProjectile(int element, string name)
    {
        foreach (var (vertical, suffix) in new[] { (false, "Horizontal-"), (true, "Vertical_") })
        {
            var components = StarterWeapons.AirChopProjectile(10, 20, Guid.NewGuid(), default,
                (TempestElement)element, vertical);
            var metadata = Assert.Single(components, item => item.ComponentId == Ids.Metadata);
            Assert.Equal($"Projectile_AirChops-{suffix}{name}", StandardComponents.ReadMetadata(metadata.Data));
        }
    }

    [Fact]
    public void BrutalityRequiresADefeatAndHasADurationAndCooldown()
    {
        var buffs = new TempestBladeBuffs();
        buffs.RecordHit(TempestElement.Fire, defeated: false, 100);
        Assert.Equal(0, buffs.AbilityPowerPercent(100));
        buffs.RecordHit(TempestElement.Fire, defeated: true, 200);
        Assert.Equal(10, buffs.AbilityPowerPercent(8_199));
        buffs.RecordHit(TempestElement.Fire, defeated: true, 10_000);
        Assert.Equal(0, buffs.AbilityPowerPercent(10_000));
        buffs.RecordHit(TempestElement.Fire, defeated: true, 15_200);
        Assert.Equal(10, buffs.AbilityPowerPercent(15_200));
        buffs.Clear();
        Assert.Equal(0, buffs.AbilityPowerPercent(15_200));
    }

    [Fact]
    public void RampageCapsStacksAndExpiresEachHitIndependently()
    {
        var buffs = new TempestBladeBuffs();
        for (var hit = 1; hit <= 21; hit++) buffs.RecordHit(TempestElement.Lightning, defeated: false, hit * 100);
        Assert.Equal(100, buffs.AbilityPowerPercent(2_101));
        Assert.Equal(95, buffs.AbilityPowerPercent(10_200));
        Assert.Equal(0, buffs.AbilityPowerPercent(12_100));
    }

    [Theory]
    [InlineData(0, 6_000, 1_000, 0)]
    [InlineData(4_000, 6_000, 1_000, 4_300)]
    [InlineData(5_950, 6_000, 1_000, 6_000)]
    [InlineData(8_000, 6_000, 1_000, 8_000)]
    [InlineData(4_000, 6_000, 6_000, 4_000)]
    public void AilmentOnlyDelaysReadinessWhileActive(long readyAt, long expires, long now, long expected) =>
        Assert.Equal(expected, EnemyEncounters.AttackReadyWithAilment(readyAt, 1_700, expires, now));

    private static Dictionary<Guid, (int Rank, int State, bool Multiselect)> ReadBasicNodes(byte[] data)
    {
        var snapshot = new SchemaReader(data);
        Assert.Equal(5u, snapshot.ReadFieldId());
        Assert.Equal(1, snapshot.ReadListCount());
        var role = new SchemaReader(snapshot.ReadBytesSpan());
        role.ReadRaw(8); // Role value and progress field ID.
        var progress = new SchemaReader(role.ReadBytesSpan());
        Assert.Equal(1u, progress.ReadFieldId());
        Assert.Equal(4, progress.ReadListCount());
        var pool = new SchemaReader(progress.ReadBytesSpan());
        pool.ReadRaw(8); // Pool number and selection field ID.
        var selection = new SchemaReader(pool.ReadBytesSpan());
        selection.ReadRaw(8); // Pool number and group field ID.
        Assert.Equal("Basic", selection.ReadOptionalString());
        Assert.Equal(3u, selection.ReadFieldId());
        Assert.Equal(1, selection.ReadListCount());
        var graphEntry = new SchemaReader(selection.ReadBytesSpan());
        Assert.Equal(1u, graphEntry.ReadFieldId());
        Assert.Equal("Basic", graphEntry.ReadOptionalString());
        Assert.Equal(2u, graphEntry.ReadFieldId());
        var graph = new SchemaReader(graphEntry.ReadBytesSpan());
        Assert.Equal(1u, graph.ReadFieldId());
        graph.ReadOptionalString();
        Assert.Equal(2u, graph.ReadFieldId());
        graph.ReadOptionalString();
        graph.ReadRaw(18); // Graph progress, rank and level cap.
        Assert.Equal(6u, graph.ReadFieldId());
        var nodes = new Dictionary<Guid, (int, int, bool)>();
        ReadNode(graph.ReadBytesSpan(), nodes);
        return nodes;
    }

    private static void ReadNode(ReadOnlySpan<byte> data, Dictionary<Guid, (int, int, bool)> nodes)
    {
        var node = new SchemaReader(data);
        Assert.Equal(1u, node.ReadFieldId());
        var id = node.ReadOptionalString();
        Assert.Equal(2u, node.ReadFieldId());
        var rank = node.ReadInt32();
        node.ReadRaw(18); // Modifier, depth, root and split.
        Assert.Equal(8u, node.ReadFieldId());
        foreach (var child in node.ReadObjectList()) ReadNode(child, nodes);
        Assert.Equal(9u, node.ReadFieldId());
        var state = node.ReadInt32();
        Assert.Equal(10u, node.ReadFieldId());
        var multiselect = node.ReadBool();
        if (Guid.TryParse(id, out var guid)) nodes[guid] = (rank, state, multiselect);
    }

    private static Dictionary<Guid, int> Change(CharacterSkillTree tree, Dictionary<Guid, int> ranks, Guid node,
        uint command)
    {
        var changed = tree.Change(ranks, 40, 0, node, command, out var error);
        Assert.True(changed is not null, error);
        return changed!;
    }
}
