using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Zenith.Protocol.Schema;
using ZenithServer.Accounts;

namespace ZenithServer.ZenFabric;

internal static class GearStats
{
    public const int StarterBowDamage = 21; // ZenithItemAsset for weapon_bow_reimagined_starter
    private const int LootStatLevelOffset = 5; // DefaultItemProgressionConfiguration.maxLootPlayerLevelOffset

    private sealed record RollTable(string Prefix, int MinLevel, int MaxLevel,
        (int Min, int Max) Armor, (int Min, int Max) Damage, (int Min, int Max) Primary);

    // DefaultItemProgressionConfiguration and its ItemStatModifierSO assets, build 56557.
    private static readonly Dictionary<int, RollTable> Tables = new()
    {
        [0] = new("Common", 0, 14, (35, 50), (18, 25), (5, 7)),
        [1] = new("Rare", 1, 41, (42, 60), (50, 70), (6, 8)),
        [2] = new("Epic", 15, 62, (49, 70), (81, 115), (6, 9)),
        [3] = new("Legendary1", 25, 72, (56, 80), (110, 160), (8, 11)),
        [6] = new("Legendary2", 45, 83, (63, 90), (150, 210), (8, 12)),
        [7] = new("Legendary3", 70, 100, (70, 100), (175, 250), (9, 13)),
    };

    private readonly record struct Modifier(int Type, int Amount, float Strength, string Id)
    {
        public SchemaWriter Write()
        {
            var writer = new SchemaWriter();
            writer.AddInt32(1, Type);
            writer.AddInt32(2, Amount);
            writer.AddFloat(3, Strength);
            writer.AddString(4, Id);
            return writer;
        }
    }

    // The instance ID supplies a stable roll for both new drops and pre-existing save records.
    private static Modifier[] Roll(StoredLootItem item)
    {
        if (LootGearCatalog.Find(item.ItemId) is null || item.ItemId.EndsWith("_reimagined_starter", StringComparison.Ordinal))
            return [];
        var table = Tables.GetValueOrDefault(item.Rarity) ?? Tables[7];
        var minLevel = item.Rarity == 5 ? 83 : table.MinLevel;
        var maxLevel = item.Rarity == 5 ? 105 : table.MaxLevel;
        var span = maxLevel - minLevel;
        var level = Math.Clamp((long)item.Level + LootStatLevelOffset, minLevel, maxLevel) - minLevel;
        var low = Math.Max(0, level - 1);
        var high = Math.Min(span, level + 1);
        var seed = SHA256.HashData(Encoding.UTF8.GetBytes(item.InstanceId));

        Modifier Stat(int type, (int Min, int Max) range, string name, int offset)
        {
            var strength = (float)(BinaryPrimitives.ReadUInt32LittleEndian(seed.AsSpan(offset)) / 4294967296d);
            var levelStrength = (low + (high - low) * strength) / span;
            var amount = (int)MathF.Round(range.Min + (range.Max - range.Min) * levelStrength);
            return new(type, amount, strength, table.Prefix + name + "StatModifier");
        }

        return [Stat(2, table.Armor, "Armor", 0), Stat(1, table.Damage, "Damage", 4), Stat(4, table.Primary, "Primary", 8)];
    }

    public static SchemaWriter[] WriteModifiers(StoredLootItem item) =>
        Roll(item).Select(modifier => modifier.Write()).ToArray();

    public static int BowDamage(StoredLootItem? bow)
    {
        if (bow is null) return 0;
        return bow.ItemId == StarterWeapons.BowItemId ? StarterBowDamage : Roll(bow).FirstOrDefault(modifier => modifier.Type == 1).Amount;
    }
}
