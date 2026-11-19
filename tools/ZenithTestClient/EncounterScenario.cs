using Zenith.Protocol.Schema;

internal sealed class EncounterScenario(int route, EncounterScenario.Stop[]? dailyStops,
    (string Prefab, int PriorDefeats)[]? finaleSpawns = null)
{
    internal sealed record Stop((double X, double Y, double Z) Position, int OpeningCount, int DefeatCount,
        HashSet<string>? EnemyPrefabs = null, (double X, double Y, double Z)? ChestPosition = null);

    private static readonly Stop[][] Stops =
    [
        [],
        [
            new((-232, -3.57, -13.8735), 3, 13, ChestPosition: (-265.6208, -2.842, -11.5328)),
            new((-259.2027, 7.72, 65.3472), 3, 13, ChestPosition: (-259.2362, 7.455, 65.3639)),
            new((-385, 34, 57), 4, 14, ChestPosition: (-405.0738, 33.907, 46.0448)),
        ],
        [new((-12.4, 11.6, 444.2), 2, 5)],
    ];

    private readonly Stop[] _stops = route == 0
        ? dailyStops ?? throw new InvalidDataException("No Shifting Isles layout was preloaded")
        : Stops[route];

    internal sealed class Target(string prefab, (double X, double Y, double Z) position)
    {
        public string Prefab { get; } = prefab;
        public (double X, double Y, double Z) Position { get; set; } = position;
        public int Health { get; set; }
        public int MaxHealth { get; set; }
        public int Vulnerability { get; set; }
        public int MaxVulnerability { get; set; }
        public float StaggerSeconds { get; set; }
        public bool Staggered { get; set; }
        public bool ActionStarted { get; set; }
        public bool Sniper => Prefab.EndsWith("-Sniper", StringComparison.Ordinal);
    }

    public Dictionary<long, Target> Targets { get; } = new();
    public int StopIndex { get; private set; }
    public Stop Current => _stops[StopIndex];
    public int StopCount => _stops.Length;
    public int Added { get; private set; }
    public int Defeated { get; private set; }
    public long ClearedAt { get; private set; }
    public bool Completed => StopIndex == _stops.Length;
    public bool GroveFight => route == 1 && StopIndex == 0;
    public bool GroveSniperFight => route == 1 && StopIndex == 2;
    public bool IsFinale => finaleSpawns is not null;
    public bool ObservedStaggerRecovery { get; private set; }
    public bool PortalSignal { get; set; }
    private long _combatPortalAnchor;
    private bool _combatPortalsClosed;
    public long ChestEntity { get; private set; }
    private bool _chestLootable;

    public static EncounterScenario Finale((double X, double Y, double Z) trigger, string[][] waves)
    {
        var spawns = new List<(string Prefab, int PriorDefeats)>();
        foreach (var wave in waves)
        {
            var priorDefeats = spawns.Count;
            spawns.AddRange(wave.Select(prefab => (prefab, priorDefeats)));
        }
        var stop = new Stop(trigger, waves[0].Length, spawns.Count,
            spawns.Select(spawn => spawn.Prefab).ToHashSet(StringComparer.Ordinal));
        return new(0, [stop], spawns.ToArray());
    }

    public void NextStop()
    {
        Require(Current.ChestPosition is null || _chestLootable, "each cleared combat island has a lootable reward chest");
        StopIndex++;
        Targets.Clear();
        Added = Defeated = 0;
        ClearedAt = ChestEntity = 0;
        PortalSignal = _chestLootable = false;
        _combatPortalAnchor = 0;
        _combatPortalsClosed = false;
    }

    public void RecordCombatPortals(long anchor, bool open)
    {
        if (open)
        {
            Require(_combatPortalAnchor == 0 && Defeated == Current.OpeningCount && Added == Defeated,
                "combat portals open before the server sends reinforcements");
            _combatPortalAnchor = anchor;
        }
        else
        {
            Require(_combatPortalAnchor == anchor && !_combatPortalsClosed && Defeated == Current.DefeatCount,
                "the same combat portals close after the final reinforcement dies");
            _combatPortalsClosed = true;
        }
    }

    public void RecordChest(long id, (double X, double Y, double Z) position)
    {
        Require(ChestEntity == 0 && ClearedAt != 0 && Current.ChestPosition is { } expected &&
            Math.Abs(position.X - expected.X) < 0.001 && Math.Abs(position.Y - expected.Y) < 0.001 &&
            Math.Abs(position.Z - expected.Z) < 0.001, "one combat island chest spawns at the authored position after the clear");
        ChestEntity = id;
    }

    public void ConfirmLootableChest()
    {
        Require(!_chestLootable, "combat island chest publishes its opening component once");
        _chestLootable = true;
        Console.WriteLine("   [OK] Combat island reward chest spawned");
    }

    public void Add(long id, int health, int vulnerability, float staggerSeconds)
    {
        var target = Targets[id];
        Require(health > 0, "enemy starts alive");
        target.Health = target.MaxHealth = health;
        target.Vulnerability = target.MaxVulnerability = vulnerability;
        target.StaggerSeconds = staggerSeconds;
        var capturedStats = target.Prefab switch
        {
            "EnemyBase-Reimagined-Desert-Gnasher-Melee" => (80_000, 60_000, 2f),
            "EnemyBase-Reimagined-Desert-Gnasher-Gunner" => (70_000, 52_500, 2f),
            "EnemyBase-WaterElemental-Boss-Reimagined" => (1_800_000, 1_169_999, 4f),
            "EnemyBase-Boulger-Furnace-Miniboss-Reimagined" => (1_800_000, 1_709_999, 3f),
            "EnemyBase-FireTitan-DungeonBoss-Reimagined" => (5_000_000, 6_250_000, 3f),
            _ => (health, vulnerability, staggerSeconds),
        };
        Require((health, vulnerability, staggerSeconds) == capturedStats, "enemy health and stagger match build 56557");
        var regular = Current.EnemyPrefabs?.Contains(target.Prefab) ?? target.Prefab.Contains("Gnasher", StringComparison.Ordinal);
        if (route != 2 && !regular)
        {
            Targets.Remove(id);
            if (GroveFight && ClearedAt != 0)
                Console.WriteLine($"   [OK] Optional miniboss spawned ({target.Prefab})");
            return;
        }
        if (ClearedAt != 0)
        {
            throw new InvalidDataException("Encounter spawned another regular enemy after the clear");
        }

        if (finaleSpawns is not null)
        {
            Require(Added < finaleSpawns.Length && target.Prefab == finaleSpawns[Added].Prefab &&
                Defeated >= finaleSpawns[Added].PriorDefeats, "finale starts the authored waves in order");
        }
        else if (route == 2)
        {
            var (expected, priorKills) = Added switch
            {
                < 2 => ("EnemyBase-FireTitan-DungeonBoss-Reimagined", 0),
                < 4 => ("EnemyBase-NatureElemental-Reimagined", 2),
                _ => ("EnemyBase-Boulger-Furnace-Boss-Reimagined", 4),
            };
            Require(Added < 5 && target.Prefab == expected && Defeated >= priorKills,
                "Telos advances to the authored bosses after each wave dies");
        }
        else
        {
            Require(Added < Current.OpeningCount ||
                Added < Current.DefeatCount && Defeated >= Current.OpeningCount,
                "reinforcements start only after the opening pack dies");
        }
        Added++;
    }

    public void UpdateHealth(long id, byte[] data)
    {
        var target = Targets[id];
        var reader = new SchemaReader(data);
        var field = reader.ReadFieldId();
        if (field == 1007)
        {
            var indicator = new SchemaReader(reader.ReadBytesSpan());
            Require(indicator.ReadFieldId() == 1 && indicator.ReadInt32() is >= 0 and <= 5 &&
                indicator.ReadFieldId() == 2 && indicator.ReadFloat() > 0 &&
                indicator.ReadFieldId() == 3 && indicator.ReadFloat() > 0, "enemy sends a valid attack warning");
            return;
        }
        if (field == 18)
        {
            Require(target.Vulnerability == 0 && !target.Staggered && reader.ReadInt32() == target.MaxVulnerability &&
                reader.ReadFieldId() == 21 && reader.ReadFloat() == target.StaggerSeconds &&
                reader.ReadFieldId() == 22 && reader.ReadFloat() == 2 && !reader.HasMore,
                "stagger meter resets after the enemy recovers");
            target.Vulnerability = target.MaxVulnerability;
            ObservedStaggerRecovery = true;
            return;
        }
        Require(field == 9, "enemy health field");
        var health = reader.ReadInt32();
        Require(reader.ReadFieldId() == 18, "enemy health changes carry the stagger meter");
        var vulnerability = reader.ReadInt32();
        var nextField = reader.ReadFieldId();
        if (nextField == 21)
        {
            Require(health == target.Health && vulnerability == target.Vulnerability &&
                reader.ReadFloat() == target.StaggerSeconds && reader.ReadFieldId() == 22 && reader.ReadFloat() == 2 &&
                reader.ReadFieldId() == 28 && reader.ReadFloat() == target.StaggerSeconds * 2 &&
                reader.ReadFieldId() == 29 && reader.ReadInt32() == target.MaxHealth &&
                reader.ReadFieldId() == 30 && reader.ReadInt32() == target.MaxVulnerability && !reader.HasMore,
                "enemy HUD refresh carries current and maximum vitals without damage");
            return;
        }
        var expectedVulnerability = target.Staggered ? 0
            : Math.Clamp(target.Vulnerability + health - target.Health, 0, target.MaxVulnerability);
        Require(vulnerability == expectedVulnerability, "enemy stagger meter follows damage and regeneration");
        target.Vulnerability = vulnerability;
        if (health > target.Health)
        {
            Require(target.Health > 0 && nextField == 1003, "living enemy regeneration includes the heal event");
            var heal = new SchemaReader(reader.ReadBytesSpan());
            Require(heal.ReadFieldId() == 1 && heal.ReadInt32() == health - target.Health,
                "enemy heal matches the health increase");
            target.Health = health;
            return;
        }
        Require(health >= 0 && health < target.Health && nextField == 1001, "hit lowers enemy health");
        reader.ReadBytesSpan();
        Require(reader.ReadFieldId() == 1008, "hit replicates a damage popup");
        reader.ReadBytesSpan();
        if (health == 0)
        {
            Require(reader.ReadFieldId() == 1010, "death replicates an actor event");
            Defeated++;
        }
        target.Health = health;
    }

    public void Clear()
    {
        Require(Defeated == Current.DefeatCount && Added == Defeated, "clear signal after every required enemy dies");
        ClearedAt = Environment.TickCount64;
        if (IsFinale) return;
        if (route == 2) Require(PortalSignal, "Telos sends the enemy spawn effect");
        else Require(_combatPortalsClosed, "the combat island closes its portals before the clear signal");
        var routeName = route == 0 ? "Shifting Isles" : "Wasteland Grove";
        Console.WriteLine(route == 2
            ? "   [OK] Telos cleared after waves of two Fire Titans, two Nature Elementals, and Boulger"
            : $"   [OK] {routeName} island {StopIndex + 1} cleared after {Defeated} defeats");
    }

    private static void Require(bool valid, string detail)
    {
        if (!valid) throw new InvalidDataException($"Encounter scenario failed: {detail}");
    }
}
