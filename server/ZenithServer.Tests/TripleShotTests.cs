using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using ZenithServer.Accounts;
using ZenithServer.Storage;
using ZenithServer.ZenFabric;

namespace ZenithServer.Tests;

public sealed class TripleShotTests
{
    private static readonly Guid Fury = new("a7a1bae8-24f8-4ea5-a0b9-176018a12d87");
    private static readonly Guid TripleShot = new("0584fba6-fe80-43b3-83c5-bd678a020441");

    [Fact]
    public void UnlockRequiresAPointAndFuryAndRestoresTheEquippedAbility()
    {
        var directory = Path.Combine(Path.GetTempPath(), "zenith-triple-shot-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = OpenStore(directory);
            var account = store.Create("Archer", null);
            var character = store.CreateCharacter(account, "Archer", 4, 0, 0, new Dictionary<uint, string>())!;
            var tree = new CharacterSkillTree(1);
            Assert.Null(tree.Change(character.SkillRanks, 3, 0, TripleShot, CharacterSkillTree.Unlock, out _));
            var fury = tree.Change(character.SkillRanks, 3, 0, Fury, CharacterSkillTree.Unlock, out _)!;
            Assert.Null(tree.Change(fury, 2, 0, TripleShot, CharacterSkillTree.Unlock, out _));
            var ranks = tree.Change(fury, 3, 0, TripleShot, CharacterSkillTree.Unlock, out _)!;
            Assert.True(CharacterSkillTree.HasTripleShot(ranks));
            Assert.Null(tree.Change(ranks, 3, 0, TripleShot, CharacterSkillTree.LevelUp, out _));
            Assert.NotNull(store.UpdateCharacter(account, character.Id, current => current with { SkillRanks = ranks }));

            store = OpenStore(directory);
            account = store.FindById(account.PlayFabId)!;
            var saved = Assert.Single(store.ListCharacters(account)).SkillRanks;
            Assert.True(CharacterSkillTree.HasTripleShot(saved));
            Assert.Contains(StarterWeapons.TripleShotItemId, EquippedGodstones(saved));

            ranks = tree.Change(saved, 3, 0, Fury, CharacterSkillTree.Reset, out _)!;
            Assert.Empty(ranks);
            Assert.DoesNotContain(StarterWeapons.TripleShotItemId, EquippedGodstones(ranks));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AChargedReleaseGrantsTwoFollowupsUntilTheWindowExpires()
    {
        var volley = new TripleShotVolley((1, 2, 3), 21, 100);
        Assert.True(volley.TryFire(700));
        Assert.True(volley.TryFire(1_099));
        Assert.False(volley.TryFire(1_099));
        Assert.Equal((1d, 2d, 3d), volley.Origin);
        Assert.Equal(21, volley.BowDamage);

        var abandoned = new TripleShotVolley(default, 21, 100);
        Assert.False(abandoned.TryFire(1_100));
    }

    [Fact]
    public void ArmorExposureCapsAtFiveStacksAndExpiresEachStackSeparately()
    {
        var exposure = new TripleShotExposure();
        for (var i = 1; i <= 6; i++) exposure.Apply(i * 100);
        Assert.Equal(150, exposure.DamageTakenPercent(600));
        Assert.Equal(140, exposure.DamageTakenPercent(8_200));
        Assert.Equal(100, exposure.DamageTakenPercent(8_600));
    }

    [Theory]
    [InlineData(StarterWeapons.TripleShotArrowPrefab)]
    [InlineData(StarterWeapons.ChargedTripleShotArrowPrefab)]
    public void TripleShotProjectilesAdvertiseSecondaryArrowType(string prefab)
    {
        var components = StarterWeapons.BowArrow(1, 2, 3, "bow", Guid.NewGuid(), default, prefab, tripleShot: true);
        Assert.Equal(prefab, StandardComponents.ReadMetadata(Assert.Single(components, c => c.ComponentId == Ids.Metadata).Data));
        var arrow = new SchemaReader(Assert.Single(components, c => c.ComponentId == StarterWeapons.Arrow).Data);
        Assert.Equal(1u, arrow.ReadFieldId());
        arrow.ReadBytesSpan();
        Assert.Equal(2u, arrow.ReadFieldId());
        Assert.False(arrow.ReadBool());
        Assert.Equal(3u, arrow.ReadFieldId());
        Assert.Equal(StarterWeapons.TripleShotArrowType, arrow.ReadInt32());
    }

    private static string[] EquippedGodstones(IReadOnlyDictionary<Guid, int> ranks)
    {
        var tree = CharacterSkillTree.WriteProgress(0, 2, ranks);
        var reader = new SchemaReader(StarterWeapons.Godstones(tree, CharacterSkillTree.HasTripleShot(ranks)));
        Assert.Equal(1u, reader.ReadFieldId());
        Assert.Equal(0, reader.ReadListCount());
        Assert.Equal(2u, reader.ReadFieldId());
        reader.ReadBytesSpan();
        Assert.Equal(3u, reader.ReadFieldId());
        reader.ReadObjectList();
        Assert.Equal(4u, reader.ReadFieldId());
        var items = new string[reader.ReadListCount()];
        for (var i = 0; i < items.Length; i++) items[i] = reader.ReadString();
        return items;
    }

    private static AccountStore OpenStore(string directory) =>
        new(new ServerOptions(), new JsonGameStorage(directory), NullLogger<AccountStore>.Instance);
}
