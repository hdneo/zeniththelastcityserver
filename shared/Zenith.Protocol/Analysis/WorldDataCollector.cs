using System.Buffers.Binary;
using System.Text;
using Zenith.Protocol.Components;
using Zenith.Protocol.ZenFabric;

namespace Zenith.Protocol.Analysis;

/// <summary>
/// Collects world data from captured server traffic, for rebuilding the server later:
///   * spawn points (ECSSpawner entities – stable IDs and positions across sessions and days),
///   * mobs (name, prefab, level, health, loot tables, where they were seen),
///   * kills (health -> 0) and the loot that dropped right after at the same place,
///   * static objects (loot chests, vendors, crafting stations, ...),
///   * the item catalog.
///
/// Observed in captures: a mob entity is NOT reused after death – a respawned mob gets a new entity ID.
/// So mobs are aggregated by name + prefab and assigned to the nearest spawn point.
///
/// Usage: create one collector, call <see cref="Feed"/> for every server->client op of every session
/// (any number of captures), then read the results.
/// </summary>
public sealed class WorldDataCollector
{
    private const uint ActorInfo = 1001, PublicActorStats = 4021, Lootable = 2011, SpawnableLoot = 2014, ZSync = 4004;

    /// <summary>Entities that are not interesting as "static objects".</summary>
    private static readonly string[] IgnoredTypePrefixes =
        ["Projectile", "Player", "Head", "LeftHand", "RightHand", "Item-", "Bug-", "EnemyBase", "generic_loot_drop", "chest_loot_drop", "ECSSpawner", "Worker", "party"];

    private sealed class Tracked
    {
        public long Id;
        public string Source = "";
        public string Type = "";
        public string? Name, Group;
        public int? Level, MaxHealth, Health;
        public string? LootBundle;
        public List<string> LootTables = [];
        public double[]? FirstPos, Pos;
        public DateTimeOffset FirstSeen;
        public bool Dead, Counted;
        /// <summary>PublicActorStats field 26 "NotANewSpawn" from the first data seen.</summary>
        public bool? NotANewSpawn;
        public List<string>? LootItems;
        public DateTimeOffset? KilledAt;
    }

    private readonly Dictionary<(string, long), Tracked> _entities = new();
    private readonly List<KillRecord> _recentKills = [];
    private HashSet<string>? _itemIds;

    public Dictionary<long, SpawnerRecord> Spawners { get; } = new();
    public Dictionary<string, MobRecord> Mobs { get; } = new();
    public List<KillRecord> Kills { get; } = [];
    public List<DropRecord> UnlinkedDrops { get; } = [];
    public Dictionary<long, ObjectRecord> Objects { get; } = new();
    /// <summary>Every mob entity seen (one row per entity, even if it left and re-entered the view).</summary>
    public Dictionary<(string Source, long Entity), SightingRecord> Sightings { get; } = new();
    /// <summary>Latest item catalog seen (largest by item count).</summary>
    public List<ItemInfo> Items { get; private set; } = [];
    public byte[]? ItemCatalogRaw { get; private set; }

    /// <param name="source">Capture/session name – entity IDs are only unique within one server session.</param>
    public void Feed(string source, DateTimeOffset time, ZfOp op)
    {
        switch (op)
        {
            case AddEntityOp a:
                Get(source, a.EntityId, time);
                break;
            case RemoveEntityOp r:
                if (_entities.Remove((source, r.EntityId), out var gone)) Finish(gone);
                break;
            case AddComponentOp a:
                Component(Get(source, a.EntityId, time), a.Data.ComponentId, a.Data.Data, time, isUpdate: false);
                break;
            case ComponentSetAuthorityChangeOp c:
                var t = Get(source, c.EntityId, time);
                foreach (var cd in c.CanonicalData) Component(t, cd.ComponentId, cd.Data, time, isUpdate: false);
                break;
            case ComponentUpdateOp u:
                if (_entities.TryGetValue((source, u.EntityId), out var e)) Component(e, u.ComponentId, u.Data, time, isUpdate: true);
                break;
        }
    }

    /// <summary>Call after the last op (records mobs that never left the view).</summary>
    public void Complete()
    {
        foreach (var t in _entities.Values) Finish(t);
        _entities.Clear();
        foreach (var s in Spawners.Values)
            s.Mobs = s.Mobs.OrderByDescending(m => m.Value).ToDictionary();
    }

    private Tracked Get(string source, long id, DateTimeOffset time)
    {
        if (!_entities.TryGetValue((source, id), out var t))
            _entities[(source, id)] = t = new Tracked { Id = id, Source = source, FirstSeen = time };
        return t;
    }

    private void Component(Tracked t, uint comp, byte[] d, DateTimeOffset time, bool isUpdate)
    {
        switch (comp)
        {
            case Ids.Metadata when !isUpdate:
                t.Type = StandardComponents.ReadMetadata(d) ?? "";
                if (t.Type == "ECSSpawner" && t.Pos is not null) AddSpawner(t);
                break;
            case Ids.Position:
                if (ReadPosition(d) is { } p) SetPos(t, p);
                break;
            case ZSync:
                if (ReadZSyncPosition(d) is { } z) SetPos(t, z);
                break;
            case ActorInfo when !isUpdate:
                ReadActorInfo(d, t);
                break;
            case PublicActorStats:
                ReadStats(d, t, isUpdate, time);
                break;
            case Lootable when !isUpdate:
                ReadLootable(d, t);
                break;
            case SpawnableLoot when !isUpdate:
                t.LootItems = ReadLootItems(d);
                if (t.Pos is not null) LinkDrop(t);
                break;
            case ItemCatalog.ComponentId when d.Length > 1000:
                // one id per item (some catalog updates contain entries twice; the later one wins)
                var items = ItemCatalog.Parse(d).GroupBy(i => i.Id).Select(g => g.Last()).ToList();
                if (items.Count >= Items.Count) { Items = items; ItemCatalogRaw = d; _itemIds = items.Select(i => i.Id).ToHashSet(); }
                break;
        }
    }

    private void SetPos(Tracked t, double[] p)
    {
        t.Pos = p;
        t.FirstPos ??= p;
        if (t.Type == "ECSSpawner") AddSpawner(t);
        if (t.LootItems is not null) LinkDrop(t);
    }

    private void AddSpawner(Tracked t)
    {
        if (!Spawners.TryGetValue(t.Id, out var s))
            Spawners[t.Id] = s = new SpawnerRecord { Id = t.Id, X = t.Pos![0], Y = t.Pos[1], Z = t.Pos[2] };
        s.Sources.Add(t.Source.Split('#')[0]);
    }

    private void ReadStats(byte[] d, Tracked t, bool isUpdate, DateTimeOffset time)
    {
        foreach (var (f, v) in LeadingStatFields(d))
        {
            switch (f)
            {
                case 7: t.Level = v; break;
                case 26 when !isUpdate: t.NotANewSpawn ??= v != 0; break;
                case 29: t.MaxHealth = v; break;
                case 9:
                    var before = t.Health;
                    t.Health = v;
                    if (isUpdate && v == 0 && before is > 0 && !t.Dead && t.Group == "monster") Killed(t, time);
                    break;
            }
        }
    }

    private void Killed(Tracked t, DateTimeOffset time)
    {
        t.Dead = true;
        var k = new KillRecord
        {
            Source = t.Source, Time = time, EntityId = t.Id, Name = t.Name ?? "?", Prefab = t.Type, Level = t.Level,
            X = t.Pos?[0] ?? 0, Y = t.Pos?[1] ?? 0, Z = t.Pos?[2] ?? 0,
        };
        Kills.Add(k);
        if (Sightings.TryGetValue((t.Source, t.Id), out var sighting)) { sighting.Killed = true; sighting.KillTime = time; }
        else t.KilledAt = time;
        _recentKills.Add(k);
        _recentKills.RemoveAll(x => time - x.Time > TimeSpan.FromSeconds(10));
        Mob(t).Kills++;

        // the drop can arrive a moment before the health update
        foreach (var d in UnlinkedDrops.Where(d => d.Source == k.Source && (time - d.Time).Duration() < TimeSpan.FromSeconds(5)
                                                   && Dist(k, [d.X, d.Y, d.Z]) < 8).ToList())
        {
            UnlinkedDrops.Remove(d);
            AddDrops(k, d.Items);
        }
    }

    private void AddDrops(KillRecord kill, List<string> items)
    {
        kill.Drops.AddRange(items);
        var mob = Mobs.GetValueOrDefault(MobKey(kill.Name, kill.Prefab));
        if (mob is not null)
            foreach (var i in items) mob.Drops[i] = mob.Drops.GetValueOrDefault(i) + 1;
    }

    /// <summary>A loot drop belongs to the latest kill within 5 s and 8 m in the same session.</summary>
    private void LinkDrop(Tracked drop)
    {
        var items = drop.LootItems!;
        drop.LootItems = null; // only once
        var kill = _recentKills
            .Where(k => k.Source == drop.Source && (drop.FirstSeen - k.Time).Duration() < TimeSpan.FromSeconds(5))
            .Select(k => (k, dist: Dist(k, drop.Pos!)))
            .Where(x => x.dist < 8)
            .OrderBy(x => x.dist)
            .Select(x => x.k)
            .FirstOrDefault();
        if (kill is null)
        {
            UnlinkedDrops.Add(new DropRecord { Source = drop.Source, Time = drop.FirstSeen, Items = items, X = drop.Pos![0], Y = drop.Pos[1], Z = drop.Pos[2] });
            return;
        }
        AddDrops(kill, items);
    }

    private static double Dist(KillRecord k, double[] p) =>
        Math.Sqrt(Math.Pow(k.X - p[0], 2) + Math.Pow(k.Y - p[1], 2) + Math.Pow(k.Z - p[2], 2));

    private static string MobKey(string name, string prefab) => $"{name}|{prefab}";

    private MobRecord Mob(Tracked t)
    {
        var key = MobKey(t.Name ?? "?", t.Type);
        if (!Mobs.TryGetValue(key, out var m)) Mobs[key] = m = new MobRecord { Name = t.Name ?? "?", Prefab = t.Type };
        return m;
    }

    /// <summary>Entity left the view (or capture ended): add it to the aggregates once.</summary>
    private void Finish(Tracked t)
    {
        if (t.Counted) return;
        t.Counted = true;
        if (t.Group == "monster")
        {
            if (Sightings.TryGetValue((t.Source, t.Id), out var again))
            {
                // the same mob came back into view: only update the sighting
                if (t.Dead) { again.Killed = true; again.KillTime ??= t.KilledAt; }
                return;
            }
            var m = Mob(t);
            m.Seen++;
            if (t.Level is { } lv) { m.MinLevel = Math.Min(m.MinLevel ?? lv, lv); m.MaxLevel = Math.Max(m.MaxLevel ?? lv, lv); }
            if (t.MaxHealth is { } hp) m.MaxHealth = Math.Max(m.MaxHealth, hp);
            if (t.LootBundle is { Length: > 0 }) m.LootBundles.Add(t.LootBundle);
            m.LootTables.UnionWith(t.LootTables);
            var pos = t.FirstPos;
            if (pos is null) return;
            m.Sources.Add(t.Source.Split('#')[0]);
            var near = Spawners.Values
                .Select(s => (s, d: Math.Sqrt(Math.Pow(s.X - pos[0], 2) + Math.Pow(s.Y - pos[1], 2) + Math.Pow(s.Z - pos[2], 2))))
                .Where(x => x.d < 40).OrderBy(x => x.d).FirstOrDefault();
            var spawner = near.s;
            Sightings[(t.Source, t.Id)] = new SightingRecord
            {
                Source = t.Source, EntityId = t.Id, Name = t.Name ?? "?", Prefab = t.Type, Level = t.Level,
                FirstSeen = t.FirstSeen, X = pos[0], Y = pos[1], Z = pos[2],
                SpawnerId = spawner?.Id, SpawnerDistance = spawner is null ? null : Math.Round(near.d, 1),
                NotANewSpawn = t.NotANewSpawn, Killed = t.Dead, KillTime = t.KilledAt,
            };
            if (spawner is not null)
            {
                var label = t.Level is { } l ? $"{t.Name} L{l}" : t.Name ?? "?";
                spawner.Mobs[label] = spawner.Mobs.GetValueOrDefault(label) + 1;
                m.Spawners.Add(spawner.Id);
            }
            else m.SeenAt.Add([Math.Round(pos[0], 1), Math.Round(pos[1], 1), Math.Round(pos[2], 1)]);
            return;
        }
        if (t.Pos is null || t.Type.Length == 0 || IgnoredTypePrefixes.Any(p => t.Type.StartsWith(p, StringComparison.Ordinal))) return;
        if (Mobs.Values.Any(m => m.Prefab == t.Type)) return; // a mob whose info never arrived
        if (!Objects.TryGetValue(t.Id, out var o))
            Objects[t.Id] = o = new ObjectRecord { Id = t.Id, Type = t.Type, Name = t.Name, X = t.Pos[0], Y = t.Pos[1], Z = t.Pos[2], LootBundle = t.LootBundle };
        o.Sources.Add(t.Source.Split('#')[0]);
    }

    // =====================================================================
    //  Component readers
    // =====================================================================

    /// <summary>Position: [0100][int32 30][0100 double x][0200 double y][0300 double z]</summary>
    public static double[]? ReadPosition(byte[] d)
    {
        if (d.Length != 36 || d[0] != 1 || d[6] != 1 || d[16] != 2 || d[26] != 3) return null;
        return [BinaryPrimitives.ReadDoubleLittleEndian(d.AsSpan(8)), BinaryPrimitives.ReadDoubleLittleEndian(d.AsSpan(18)), BinaryPrimitives.ReadDoubleLittleEndian(d.AsSpan(28))];
    }

    /// <summary>ZSyncComponent field 1 = position object [0100 float][0200 float][0300 float].</summary>
    public static double[]? ReadZSyncPosition(byte[] d)
    {
        if (d.Length < 24 || d[0] != 1 || d[1] != 0 || BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(2)) != 18 || d[6] != 1 || d[12] != 2 || d[18] != 3) return null;
        return [BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(8)), BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(14)), BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(20))];
    }

    /// <summary>ActorInfo: [1: int64 entity][2: opt string DisplayName][3: int32 ActorType][4: opt string Group]</summary>
    private static void ReadActorInfo(byte[] d, Tracked t)
    {
        try
        {
            var p = 0;
            while (p + 2 <= d.Length)
            {
                var f = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(p)); p += 2;
                switch (f)
                {
                    case 1: p += 8; break;
                    case 3: p += 4; break;
                    case 2 or 4:
                        string? s = null;
                        if (d[p++] != 0)
                        {
                            var n = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(p)); p += 4;
                            s = Encoding.UTF8.GetString(d, p, n); p += n;
                        }
                        if (f == 2) t.Name = string.IsNullOrEmpty(s) ? t.Name : s; else t.Group = s;
                        break;
                    default: return;
                }
            }
        }
        catch (ArgumentOutOfRangeException) { }
    }

    /// <summary>Lootable: [1: opt string BundleId][2: bool][3: int32][4: list string LootTableIds]...</summary>
    private static void ReadLootable(byte[] d, Tracked t)
    {
        var strings = Strings(d);
        if (strings.Count > 0) t.LootBundle = strings[0];
        t.LootTables = strings.Skip(1).ToList();
    }

    private List<string> ReadLootItems(byte[] d)
    {
        var strings = Strings(d);
        if (_itemIds is not null) return strings.Where(_itemIds.Contains).ToList();
        // without catalog: item IDs are lower-case with underscores; owner character IDs are 16 mixed-case chars
        return strings.Where(s => s.Contains('_') || s == s.ToLowerInvariant()).ToList();
    }

    /// <summary>All length-prefixed UTF-8 strings ([int32 len][printable bytes]) inside a schema object.</summary>
    public static List<string> Strings(byte[] d)
    {
        var list = new List<string>();
        for (var i = 0; i + 4 < d.Length; i++)
        {
            var n = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(i));
            if (n < 2 || n > 200 || i + 4 + n > d.Length) continue;
            var ok = true;
            for (var j = 0; j < n && ok; j++) ok = d[i + 4 + j] is >= 0x20 and < 0x7F;
            if (!ok) continue;
            list.Add(Encoding.ASCII.GetString(d, i + 4, n));
            i += 3 + n;
        }
        return list;
    }

    /// <summary>
    /// Leading fixed-size fields of PublicActorStatsComponent (data or update):
    /// 7 Level, 8 Xp, 9 CurrentHealth, 18 Vulnerability, 19 RoleXp (int32), 21/22 (float), 25 (object list),
    /// 26 (bool), 28 (float), 29 MaxHealth, 30 MaxVulnerability (int32), ... Stops at the first unknown field.
    /// </summary>
    public static IEnumerable<(int Field, int Value)> LeadingStatFields(byte[] d)
    {
        var result = new List<(int, int)>();
        var p = 0;
        while (p + 2 <= d.Length)
        {
            var f = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(p));
            p += 2;
            if (f is 7 or 8 or 9 or 18 or 19 or 29 or 30 or 33 or 36 or 21 or 22 or 28 or 31 or 32 or 37)
            {
                if (p + 4 > d.Length) break;
                result.Add((f, BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(p))));
                p += 4;
            }
            else if (f is 26 or 35 or 38 or 39 or 40 or 41 or 42)
            {
                if (p >= d.Length) break;
                result.Add((f, d[p]));
                p += 1;
            }
            else if (f is 25 or 34)
            {
                if (p + 4 > d.Length) break;
                var c = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(p)); p += 4;
                for (var i = 0; i < c && p + 4 <= d.Length; i++) p += 4 + BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(p));
            }
            else break;
        }
        return result;
    }
}

public sealed class SpawnerRecord
{
    public long Id { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }
    /// <summary>"Name L14" -> how often seen near this spawner.</summary>
    public Dictionary<string, int> Mobs { get; set; } = new();
    public HashSet<string> Sources { get; set; } = [];
}

public sealed class MobRecord
{
    public string Name { get; set; } = "";
    public string Prefab { get; set; } = "";
    public int? MinLevel { get; set; }
    public int? MaxLevel { get; set; }
    public int MaxHealth { get; set; }
    public int Seen { get; set; }
    public int Kills { get; set; }
    public HashSet<string> LootBundles { get; set; } = [];
    public HashSet<string> LootTables { get; set; } = [];
    /// <summary>item id -> how often dropped (over all observed kills).</summary>
    public Dictionary<string, int> Drops { get; set; } = new();
    public HashSet<long> Spawners { get; set; } = [];
    /// <summary>First positions of mobs with no spawner within 40 m.</summary>
    public List<double[]> SeenAt { get; set; } = [];
    public HashSet<string> Sources { get; set; } = [];
}

public sealed class SightingRecord
{
    public string Source { get; set; } = "";
    public long EntityId { get; set; }
    public string Name { get; set; } = "";
    public string Prefab { get; set; } = "";
    public int? Level { get; set; }
    /// <summary>When the mob entered the view for the first time.</summary>
    public DateTimeOffset FirstSeen { get; set; }
    /// <summary>Position when first seen.</summary>
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }
    public long? SpawnerId { get; set; }
    public double? SpawnerDistance { get; set; }
    /// <summary>PublicActorStats "NotANewSpawn" (false = freshly spawned while the player watched?)</summary>
    public bool? NotANewSpawn { get; set; }
    public bool Killed { get; set; }
    public DateTimeOffset? KillTime { get; set; }
}

public sealed class KillRecord
{
    public string Source { get; set; } = "";
    public DateTimeOffset Time { get; set; }
    public long EntityId { get; set; }
    public string Name { get; set; } = "";
    public string Prefab { get; set; } = "";
    public int? Level { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }
    public List<string> Drops { get; set; } = [];
}

public sealed class DropRecord
{
    public string Source { get; set; } = "";
    public DateTimeOffset Time { get; set; }
    public List<string> Items { get; set; } = [];
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }
}

public sealed class ObjectRecord
{
    public long Id { get; set; }
    public string Type { get; set; } = "";
    public string? Name { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }
    public string? LootBundle { get; set; }
    public HashSet<string> Sources { get; set; } = [];
}
