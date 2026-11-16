using Zenith.Protocol.Schema;
using ZenithServer.Accounts;

namespace ZenithServer.ZenFabric;

internal sealed class CharacterGear
{
    public const int Capacity = 240;
    public const int BasicBag = 0;
    public const int EquipmentBag = 1;
    public const uint MoveCommand = 3;
    public const uint ScrapCommand = 5;
    private const int DustStackSize = 64;

    internal readonly record struct Slot(int Bag, int Index);
    internal readonly record struct MoveRequest(uint Id, Slot From, Slot To, bool AllowSwap);

    private static readonly (int Slot, string ItemId)[] StarterEquipment =
    [
        (2, "armor_body_reimagined_starter"),
        (3, "armor_feet_reimagined_starter"),
        (4, "armor_hands_reimagined_starter"),
        (5, "armor_legs_reimagined_starter"),
        (StarterWeapons.ShoulderSlot, StarterWeapons.BowItemId),
    ];

    private const string BasicDust = "enhancement_dust_basic_reimagined";
    private const string SuperDust = "enhancement_dust_super_reimagined";
    private const string MegaDust = "enhancement_dust_mega_reimagined";

    // Guaranteed drops from EnhancementConfigurationReimagined's scrap tables.
    private static readonly Dictionary<int, (int Basic, int Super, int Mega)> ScrapRewards = new()
    {
        [0] = (5, 0, 0),
        [1] = (10, 0, 0),
        [2] = (15, 5, 0),
        [3] = (20, 10, 0),
        [6] = (25, 15, 5),
        [7] = (30, 20, 10),
        [5] = (35, 25, 15),
        [9] = (5, 0, 0),
    };

    private readonly Dictionary<string, StoredLootItem> _items;
    private readonly Dictionary<string, int> _starterSlots;
    // A negative position is the corresponding equipment slot.
    public Dictionary<int, string> Locations { get; }

    public CharacterGear(StoredCharacter character)
    {
        var availableStarters = character.Type == 4 ? StarterEquipment
            .Where(piece => !character.ScrappedStarterSlots.Contains(piece.Slot)).ToArray() : [];
        _starterSlots = availableStarters.ToDictionary(piece => CharacterEntities.StarterItemInstance(character.Id, piece.Slot),
            piece => piece.Slot, StringComparer.Ordinal);
        var starter = availableStarters.Select(piece =>
            new StoredLootItem(CharacterEntities.StarterItemInstance(character.Id, piece.Slot), piece.ItemId, 1, 9));
        _items = starter.Concat(character.LootInventory).ToDictionary(item => item.InstanceId, StringComparer.Ordinal);
        Locations = new(character.GearLocations);
        var assigned = Locations.Values.ToHashSet(StringComparer.Ordinal);
        foreach (var item in _items.Values)
        {
            if (assigned.Contains(item.InstanceId)) continue;
            var starterSlot = StarterEquipment.FirstOrDefault(piece => piece.ItemId == item.ItemId).Slot;
            if (starterSlot != 0 && Locations.TryAdd(-starterSlot, item.InstanceId)) continue;
            if (FirstFreeBagSlot() is { } slot) Locations.Add(slot, item.InstanceId);
        }
    }

    public int? FirstFreeBagSlot()
    {
        for (var slot = 0; slot < Capacity; slot++)
            if (!Locations.ContainsKey(slot)) return slot;
        return null;
    }

    public static int? Position(Slot slot) => slot.Bag switch
    {
        BasicBag when slot.Index is >= 0 and < Capacity => slot.Index,
        EquipmentBag when slot.Index is >= 1 and <= 5 or StarterWeapons.ShoulderSlot => -slot.Index,
        _ => null,
    };

    public static MoveRequest ReadMove(byte[] data)
    {
        static void Expect(ref SchemaReader reader, uint field)
        {
            if (reader.ReadFieldId() != field) throw new SchemaFormatException($"Expected inventory move field {field}");
        }

        static Slot ReadSlot(ref SchemaReader move, uint field)
        {
            Expect(ref move, field);
            var reader = new SchemaReader(move.ReadBytesSpan());
            Expect(ref reader, 1);
            var bag = reader.ReadInt32();
            Expect(ref reader, 2);
            var index = reader.ReadInt32();
            Expect(ref reader, 3);
            reader.ReadOptionalString();
            if (reader.HasMore) throw new SchemaFormatException("Unexpected inventory slot fields");
            return new(bag, index);
        }

        var reader = new SchemaReader(data);
        Expect(ref reader, 1);
        var id = reader.ReadUInt32();
        Expect(ref reader, 2);
        var move = new SchemaReader(reader.ReadBytesSpan());
        var from = ReadSlot(ref move, 1);
        var to = ReadSlot(ref move, 2);
        Expect(ref reader, 3);
        var allowSwap = reader.ReadBool();
        if (move.HasMore || reader.HasMore) throw new SchemaFormatException("Unexpected inventory move fields");
        return new(id, from, to, allowSwap);
    }

    public bool Move(int from, int to, bool allowSwap)
    {
        if (!Locations.TryGetValue(from, out var item) || !Fits(item, to)) return false;
        if (from == to) return true;
        if (Locations.TryGetValue(to, out var displaced))
        {
            if (!allowSwap || !Fits(displaced, from)) return false;
            Locations[from] = displaced;
        }
        else Locations.Remove(from);
        Locations[to] = item;
        return true;
    }

    private bool Fits(string instance, int position)
    {
        if (position >= 0) return true;
        var id = _items[instance].ItemId;
        if (id is StarterWeapons.BowItemId or StarterWeapons.DesertBowItemId)
            return position == -StarterWeapons.ShoulderSlot;

        // The client uses a bitmask for item eligibility and a separate inventory slot index.
        var mask = -position switch
        {
            1 => 1,  // Head
            2 => 2,  // Body
            3 => 8,  // Feet
            4 => 16, // Hands
            5 => 4,  // Legs
            _ => 0,
        };
        return LootGearCatalog.Find(id) is { Type: "armor" } item && (item.AllowedEquipmentSlots & mask) != 0;
    }

    public StoredLootItem? At(int position) =>
        Locations.TryGetValue(position, out var id) ? _items[id] : null;

    public static StoredCharacter? Scrap(StoredCharacter character, string instanceId, out int[] changed)
    {
        changed = [];
        var gear = new CharacterGear(character);
        var entry = gear.Locations.FirstOrDefault(location => location.Value == instanceId);
        if (entry.Value is null || entry.Key is < 0 or >= Capacity ||
            gear.At(entry.Key) is not { Quantity: 1 } item || LootGearCatalog.Find(item.ItemId) is not { CanScrap: true } ||
            !ScrapRewards.TryGetValue(item.Rarity, out var dust)) return null;

        gear.Locations.Remove(entry.Key);
        gear._items.Remove(instanceId);
        HashSet<int> slots = [entry.Key];
        if (!gear.AddDust(BasicDust, 0, dust.Basic, slots) || !gear.AddDust(SuperDust, 1, dust.Super, slots) ||
            !gear.AddDust(MegaDust, 2, dust.Mega, slots)) return null;

        changed = slots.Order().ToArray();
        return character with
        {
            LootInventory = gear._items.Values.Where(owned => !gear._starterSlots.ContainsKey(owned.InstanceId)).ToArray(),
            GearLocations = gear.Locations,
            ScrappedStarterSlots = gear._starterSlots.TryGetValue(instanceId, out var slot)
                ? [.. character.ScrappedStarterSlots, slot] : character.ScrappedStarterSlots,
        };
    }

    private bool AddDust(string itemId, int rarity, int quantity, HashSet<int> changed)
    {
        if (quantity == 0) return true;
        foreach (var (slot, id) in Locations.Where(entry => entry.Key >= 0).OrderBy(entry => entry.Key))
        {
            var stack = _items[id];
            if (stack.ItemId != itemId || stack.Quantity >= DustStackSize) continue;
            var added = Math.Min(DustStackSize - stack.Quantity, quantity);
            _items[id] = stack with { Quantity = stack.Quantity + added };
            changed.Add(slot);
            quantity -= added;
            if (quantity == 0) return true;
        }
        while (quantity > 0)
        {
            if (FirstFreeBagSlot() is not { } slot) return false;
            var added = Math.Min(DustStackSize, quantity);
            var id = Guid.NewGuid().ToString("D");
            _items.Add(id, new(id, itemId, 40, rarity) { Quantity = added });
            Locations.Add(slot, id);
            changed.Add(slot);
            quantity -= added;
        }
        return true;
    }

    public static SchemaWriter WriteItem(StoredLootItem item, int position)
    {
        var slot = Math.Max(0, -position);
        var hasDurability = LootGearCatalog.Find(item.ItemId) is { Type: "armor" };
        return CharacterEntities.Item(item.InstanceId, item.ItemId, slot, slot == 0 ? BasicBag : EquipmentBag,
            Math.Abs(position), hasDurability ? 50 : -1, item.Level, item.Rarity, GearStats.WriteModifiers(item), item.Quantity);
    }

    public IEnumerable<KeyValuePair<int, SchemaWriter>> Equipment() =>
        Locations.Where(entry => entry.Key < 0).OrderByDescending(entry => entry.Key)
            .Select(entry => KeyValuePair.Create(-entry.Key, WriteItem(_items[entry.Value], entry.Key)));

    public void WriteBasicInventory(SchemaWriter writer) =>
        writer.AddObjectList(4, Locations.Where(entry => entry.Key >= 0).OrderBy(entry => entry.Key)
            .Select(entry => CharacterEntities.InventoryEntry(entry.Key, WriteItem(_items[entry.Value], entry.Key))).ToArray());

    public void PublishInventory(ZenFabricRuntime rt, StoredEntity entity, StoredCharacter character, string accountId,
        IReadOnlyList<string> cosmetics, IReadOnlyList<int> changed)
    {
        var data = entity.Components[CharacterEntities.Inventory].Data;
        var reader = new SchemaReader(data);
        static void SkipList(ref SchemaReader reader, uint field)
        {
            if (reader.ReadFieldId() != field) throw new SchemaFormatException($"Expected inventory field {field}");
            var count = reader.ReadListCount();
            for (var i = 0; i < count; i++) reader.ReadBytesSpan();
        }
        for (uint field = 1; field <= 3; field++) SkipList(ref reader, field);
        var start = reader.Position;
        SkipList(ref reader, 4);
        SkipList(ref reader, 5);

        var equipped = CharacterEntities.EquipmentItems(character, this, accountId, cosmetics,
            CosmeticShop.Locations(character, cosmetics));
        var snapshot = new SchemaWriter();
        snapshot.WriteRaw(data.AsSpan(0, start));
        WriteBasicInventory(snapshot);
        CharacterEntities.WriteEquippedInventory(snapshot, equipped);
        snapshot.WriteRaw(reader.RemainingSpan);

        SchemaWriter Entry(int position) => CharacterEntities.InventoryEntry(Math.Abs(position),
            At(position) is { } item ? WriteItem(item, position) : null);
        var update = new SchemaWriter();
        var basic = changed.Where(position => position >= 0).Select(Entry).ToArray();
        var equipment = changed.Where(position => position < 0).Select(Entry).ToArray();
        if (basic.Length != 0) update.AddObjectList(4, basic);
        if (equipment.Length != 0) update.AddObjectList(5, equipment);
        rt.ReplaceComponentSnapshot(entity, CharacterEntities.Inventory, snapshot.ToArray(), update.ToArray());
        if (equipment.Length != 0)
            rt.ReplaceComponentSnapshot(entity, CharacterEntities.Equipment, CharacterEntities.EquipmentSnapshot(equipped),
                CharacterEntities.EquipmentSnapshot(equipped, updateOnly: true));
    }
}
