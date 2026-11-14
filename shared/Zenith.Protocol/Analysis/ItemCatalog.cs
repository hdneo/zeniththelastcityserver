using System.Buffers.Binary;
using System.Text;

namespace Zenith.Protocol.Analysis;

/// <summary>
/// Reader for Zenith.ItemCatalogComponent (1017) – the item list the server sends to every client
/// (entity "ItemManager"). Layout:
///   [field 1][int32 count] count x ([int32 len][u8 diff-op][field 1: string key][field 2: object ItemDefinition])
/// ItemDefinition field order = the C# class Zenith.ItemDefinition in the client (ItemId, Stackable, MaxStackSize,
/// AllowedEquipmentSlots, ItemDisplayName, ItemType, ItemRarity, PrimaryStat, BaseDamage, BaseArmor, BaseHeal,
/// ItemDescription, EffectId, StatModifiers, ForceRole, RoleStat, HasLevel, MinSpawnLevel, MaxSpawnLevel,
/// IsEquippable, HasQuality, ...). Fields 1–21 are decoded, the full raw definition is kept for later.
/// </summary>
public static class ItemCatalog
{
    public const uint ComponentId = 1017;

    public static readonly string[] ItemTypes =
        ["NONE", "WEAPON", "ARMOR", "CONSUMABLE", "QUEST", "CRAFTING", "ROLE", "TOOL", "MODIFIER", "GODSTONE", "LOOTBUNDLE", "BUILDING_COMPONENT"];

    public static readonly Dictionary<int, string> Rarities = new()
    {
        [0] = "COMMON", [1] = "RARE", [2] = "EPIC", [3] = "LEGENDARY", [4] = "UNCOMMON",
        [5] = "UNIQUE", [6] = "LEGENDARY_2", [7] = "LEGENDARY_3", [9] = "DEFAULT",
    };

    public static List<ItemInfo> Parse(byte[] data)
    {
        var items = new List<ItemInfo>();
        if (data.Length < 6 || data[0] != 1 || data[1] != 0) return items;
        var count = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(2));
        var p = 6;
        for (var i = 0; i < count && p + 4 <= data.Length; i++)
        {
            var len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(p));
            if (len <= 0 || p + 4 + len > data.Length) break;
            var entry = data.AsSpan(p + 4, len).ToArray();
            p += 4 + len;
            ItemInfo? item = null;
            try { item = ParseEntry(entry); }
            catch (ArgumentOutOfRangeException) { } // entry without definition (e.g. "removed" in a catalog update)
            if (item is not null) items.Add(item);
        }
        return items;
    }

    private static ItemInfo? ParseEntry(byte[] e)
    {
        // [u8 diff-op][0100 01 len key][0200 len value]
        var r = new Cursor(e, 1);
        if (r.Field() != 1) return null;
        var key = r.OptString();
        if (key is null || r.Field() != 2) return null;
        var vlen = r.Int32();
        if (vlen < 0 || r.Pos + vlen > e.Length) return null;
        var raw = e.AsSpan(r.Pos, vlen).ToArray();
        var item = new ItemInfo { Id = key, RawDefinitionHex = Convert.ToHexString(raw) };
        try { Decode(new Cursor(raw, 0), item); }
        catch (Exception) { item.DecodeIncomplete = true; }
        return item;
    }

    private static void Decode(Cursor r, ItemInfo it)
    {
        while (!r.End)
        {
            var f = r.Field();
            switch (f)
            {
                case 1: r.OptString(); break;                              // ItemId (= key)
                case 2: it.Stackable = r.Bool(); break;
                case 3: it.MaxStackSize = r.Int32(); break;
                case 4: it.EquipmentSlots = r.OptIntListObject(); break;     // option<object{1: list<enum>}>
                case 5: it.Name = r.OptString() ?? ""; break;
                case 6: it.Type = Name(ItemTypes, r.Int32()); break;
                case 7: var rar = r.Int32(); it.Rarity = Rarities.GetValueOrDefault(rar, rar.ToString()); break;
                case 8: it.PrimaryStat = r.Int32(); break;
                case 9: it.BaseDamage = r.Int32(); break;
                case 10: it.BaseArmor = r.Int32(); break;
                case 11: it.BaseHeal = r.Int32(); break;
                case 12: it.Description = r.OptString() ?? ""; break;
                case 13: it.EffectId = r.Int32(); break;
                case 14: r.SkipObjectList(); break;                         // StatModifiers
                case 15: if (r.Bool()) r.Int32(); break;                    // option<Role>
                case 16: r.Int32(); break;                                   // RoleStat
                case 17: it.HasLevel = r.Bool(); break;
                case 18: it.MinSpawnLevel = r.Int32(); break;
                case 19: it.MaxSpawnLevel = r.Int32(); break;
                case 20: it.IsEquippable = r.Bool(); break;
                case 21: it.HasQuality = r.Bool(); return;                  // later fields: not decoded yet (raw kept)
                default: it.DecodeIncomplete = true; return;
            }
        }
    }

    private static string Name(string[] names, int v) => v >= 0 && v < names.Length ? names[v] : v.ToString();

    private sealed class Cursor(byte[] d, int pos)
    {
        public int Pos = pos;
        public bool End => Pos >= d.Length;
        public int Field() { var v = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(Pos)); Pos += 2; return v; }
        public int Int32() { var v = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(Pos)); Pos += 4; return v; }
        public bool Bool() => d[Pos++] != 0;
        public string? OptString()
        {
            if (d[Pos++] == 0) return null;
            var n = Int32();
            var s = Encoding.UTF8.GetString(d, Pos, n);
            Pos += n;
            return s;
        }
        public List<int> OptIntListObject()
        {
            var list = new List<int>();
            if (d[Pos++] == 0) return list;
            var n = Int32();
            var end = Pos + n;
            if (n >= 6 && BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(Pos)) == 1)
            {
                var c = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(Pos + 2));
                for (var i = 0; i < c && Pos + 10 + i * 4 <= end; i++)
                    list.Add(BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(Pos + 6 + i * 4)));
            }
            Pos = end;
            return list;
        }
        public void SkipObjectList()
        {
            var c = Int32();
            for (var i = 0; i < c; i++) Pos += 4 + BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(Pos));
        }
    }
}

public sealed class ItemInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string Rarity { get; set; } = "";
    public bool Stackable { get; set; }
    public int MaxStackSize { get; set; }
    public List<int> EquipmentSlots { get; set; } = [];
    public int PrimaryStat { get; set; }
    public int BaseDamage { get; set; }
    public int BaseArmor { get; set; }
    public int BaseHeal { get; set; }
    public string Description { get; set; } = "";
    public int EffectId { get; set; }
    public bool HasLevel { get; set; }
    public int MinSpawnLevel { get; set; }
    public int MaxSpawnLevel { get; set; }
    public bool IsEquippable { get; set; }
    public bool HasQuality { get; set; }
    public bool DecodeIncomplete { get; set; }
    /// <summary>Complete ItemDefinition schema object (hex) – for decoding the remaining fields later.</summary>
    public string RawDefinitionHex { get; set; } = "";
}
