// ZenithCaptureTool – analysis helpers for .zfcap captures (full payloads, nothing truncated).
//
//   dump  <file.zfcap> [--session N] [--skip N] [--max N] [--hex N]   readable timeline
//   stats <file.zfcap> [--session N]                                  component / command statistics
//   gamedata <capture folders / .zfcap / parent folder ...> [-o DIR]    item catalog, spawn points, mobs,
//                                                                     kills + drops, static objects -> DIR (default gamedata)
//
// --hex N limits the hex shown per component (default 256 bytes, 0 = unlimited).

using System.Text;
using System.Text.Json;
using Zenith.Protocol.Analysis;
using Zenith.Protocol.Components;
using Zenith.Protocol.ZenFabric;

if (args.Length < 2) { Console.WriteLine("usage: dump|stats <file.zfcap> [--session N] [--skip N] [--max N] [--hex N]\n       gamedata <capture folders...> [-o DIR]"); return 1; }
if (args[0] == "gamedata") return GameData.Run(args[1..]);

var cmd = args[0];
var file = args[1];
int Opt(string name, int def) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? int.Parse(args[i + 1]) : def; }
var session = Opt("--session", -1);
var skip = Opt("--skip", 0);
var max = Opt("--max", int.MaxValue);
var hexMax = Opt("--hex", 256);

IEnumerable<(ZfCaptureRecord rec, ZfOp? op, string? err)> Records()
{
    foreach (var rec in ZfCaptureReader.Read(file))
    {
        if (session >= 0 && rec.SessionId != session) continue;
        ZfOps.TryParse(rec.Payload, out var op, out var err);
        yield return (rec, op, err);
    }
}

string Hex(byte[] d)
{
    var n = hexMax == 0 ? d.Length : Math.Min(d.Length, hexMax);
    var s = Convert.ToHexString(d, 0, n);
    return n < d.Length ? s + $"...(+{d.Length - n})" : s;
}

// printable ASCII runs (>= 4 chars) – quick look at strings inside schema data
string Strings(byte[] d)
{
    var sb = new StringBuilder(); var cur = new StringBuilder();
    foreach (var b in d)
    {
        if (b >= 0x20 && b < 0x7F) { cur.Append((char)b); continue; }
        if (cur.Length >= 4) sb.Append('"').Append(cur).Append("\" ");
        cur.Clear();
    }
    if (cur.Length >= 4) sb.Append('"').Append(cur).Append('"');
    return sb.ToString().Trim();
}

string Comp(uint id, byte[] data)
{
    var s = Strings(data);
    return $"{id} {ComponentCatalog.ShortNameOf(id)} [{data.Length}] {Hex(data)}" + (s.Length > 0 ? $"  str: {s}" : "");
}

switch (cmd)
{
    case "dump": Dump(); break;
    case "stats": Stats(); break;
    default: Console.WriteLine("unknown command"); return 1;
}
return 0;

void Dump()
{
    var i = -1;
    var shown = 0;
    foreach (var (rec, op, err) in Records())
    {
        i++;
        if (i < skip) continue;
        if (shown++ >= max) break;
        var dir = rec.Direction == Direction.ClientToServer ? "C>S" : "S>C";
        var head = $"#{i} {rec.Time:HH:mm:ss.fff} s{rec.SessionId} {dir}";
        if (op == null) { Console.WriteLine($"{head} PARSE ERROR {err} {Convert.ToHexString(rec.Payload)}"); continue; }
        switch (op)
        {
            case AddEntityOp a: Console.WriteLine($"{head} AddEntity {a.EntityId}"); break;
            case RemoveEntityOp a: Console.WriteLine($"{head} RemoveEntity {a.EntityId}"); break;
            case AddComponentOp a: Console.WriteLine($"{head} AddComponent e{a.EntityId} {Comp(a.Data.ComponentId, a.Data.Data)}"); break;
            case ComponentUpdateOp a: Console.WriteLine($"{head} Update e{a.EntityId} {Comp(a.ComponentId, a.Data)}"); break;
            case ComponentSetAuthorityChangeOp a:
                Console.WriteLine($"{head} Authority e{a.EntityId} set {a.ComponentSetId} {ComponentCatalog.Sets.GetValueOrDefault(a.ComponentSetId)?.Name} {a.Authority} ({a.CanonicalData.Count} comps)");
                foreach (var c in a.CanonicalData) Console.WriteLine($"      {Comp(c.ComponentId, c.Data)}");
                break;
            case CommandRequestOp a: Console.WriteLine($"{head} CmdReq r{a.RequestId} e{a.EntityId} caller{a.CallerWorkerEntityId} {a.ComponentId} {ComponentCatalog.ShortNameOf(a.ComponentId)}#{a.CommandIndex} [{a.Data.Length}] {Hex(a.Data)} {Strings(a.Data)}"); break;
            case CommandResponseOp a: Console.WriteLine($"{head} CmdResp r{a.RequestId} e{a.EntityId} {a.Status} '{a.Message}' {a.ComponentId} {ComponentCatalog.ShortNameOf(a.ComponentId)}#{a.CommandIndex} [{a.Data.Length}] {Hex(a.Data)} {Strings(a.Data)}"); break;
            case CreateEntityRequestOp a:
                Console.WriteLine($"{head} CreateEntityReq r{a.RequestId} e{a.EntityId} ({a.Components.Count} comps)");
                foreach (var c in a.Components) Console.WriteLine($"      {Comp(c.ComponentId, c.Data)}");
                break;
            case CreateEntityResponseOp a: Console.WriteLine($"{head} CreateEntityResp r{a.RequestId} {a.Status} e{a.EntityId} '{a.Message}'"); break;
            case DeleteEntityRequestOp a: Console.WriteLine($"{head} DeleteEntityReq r{a.RequestId} e{a.EntityId}"); break;
            case DeleteEntityResponseOp a: Console.WriteLine($"{head} DeleteEntityResp r{a.RequestId} e{a.EntityId} {a.Status}"); break;
            case EntityQueryRequestOp a: Console.WriteLine($"{head} QueryReq r{a.RequestId} {Convert.ToHexString(a.SerializedConstraint)}"); break;
            case EntityQueryResponseOp a:
                Console.WriteLine($"{head} QueryResp r{a.RequestId} {a.Status} ({a.Results.Count} entities)");
                foreach (var e in a.Results)
                {
                    Console.WriteLine($"    entity {e.EntityId}");
                    foreach (var c in e.Components) Console.WriteLine($"      {Comp(c.ComponentId, c.Data)}");
                }
                break;
            case PingOp or PongOp: break;
            default: Console.WriteLine($"{head} {OpDescriber.Describe(op)}"); break;
        }
    }
}

void Stats()
{
    var counts = new Dictionary<string, int>();
    void Inc(string k) => counts[k] = counts.GetValueOrDefault(k) + 1;
    foreach (var (rec, op, _) in Records())
    {
        var dir = rec.Direction == Direction.ClientToServer ? "C>S" : "S>C";
        switch (op)
        {
            case AddComponentOp a: Inc($"{dir} AddComponent {a.Data.ComponentId} {ComponentCatalog.ShortNameOf(a.Data.ComponentId)}"); break;
            case ComponentUpdateOp a: Inc($"{dir} Update {a.ComponentId} {ComponentCatalog.ShortNameOf(a.ComponentId)}"); break;
            case CommandRequestOp a: Inc($"{dir} CmdReq {a.ComponentId} {ComponentCatalog.ShortNameOf(a.ComponentId)}#{a.CommandIndex}"); break;
            case ComponentSetAuthorityChangeOp a: Inc($"{dir} Authority set {a.ComponentSetId} {ComponentCatalog.Sets.GetValueOrDefault(a.ComponentSetId)?.Name} {a.Authority}"); break;
            case CreateEntityRequestOp a: Inc($"{dir} CreateEntity [{string.Join(",", a.Components.Select(c => ComponentCatalog.ShortNameOf(c.ComponentId)).Where(n => n != "OwnableEntity" && n != "PreWarmEntity").Take(3))}]"); break;
            case null: Inc($"{dir} PARSE ERROR"); break;
            default: Inc($"{dir} {op.Code}"); break;
        }
    }
    foreach (var (k, v) in counts.OrderBy(k => k.Key)) Console.WriteLine($"{v,7}  {k}");
}

static class GameData
{
    public static int Run(string[] args)
    {
        var outDir = "gamedata";
        var inputs = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "-o" or "--out") outDir = args[++i];
            else inputs.Add(args[i]);
        }
        var files = inputs.SelectMany(Find).Distinct().OrderBy(f => f).ToList();
        if (files.Count == 0) { Console.WriteLine("no zenfabric.zfcap found"); return 1; }

        var c = new WorldDataCollector();
        foreach (var f in files)
        {
            var name = CaptureName(f);
            var n = 0;
            foreach (var rec in ZfCaptureReader.Read(f))
            {
                if (rec.Direction != Direction.ServerToClient) continue;
                if (!ZfOps.TryParse(rec.Payload, out var op, out _) || op is null) continue;
                c.Feed($"{name}#{rec.SessionId}", rec.Time, op);
                n++;
            }
            Console.WriteLine($"  {name}: {n} server messages");
        }
        c.Complete();
        Write(c, outDir, files);
        return 0;
    }

    static string CaptureName(string file) => Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(file))) ?? file;

    static IEnumerable<string> Find(string path)
    {
        if (File.Exists(path)) return [path];
        if (!Directory.Exists(path)) { Console.WriteLine($"  not found: {path}"); return []; }
        return Directory.EnumerateFiles(path, "zenfabric.zfcap", SearchOption.AllDirectories);
    }

    static string F(double v) => v.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
    static string Clean(string? s) => (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

    static void Write(WorldDataCollector c, string dir, List<string> files)
    {
        Directory.CreateDirectory(Path.Combine(dir, "raw"));
        var json = new JsonSerializerOptions { WriteIndented = true };
        var names = c.Items.GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First().Name);
        string ItemLabel(string id) => names.TryGetValue(id, out var n) && n.Length > 0 ? $"{n} ({id})" : id;

        // items
        if (c.Items.Count > 0)
        {
            File.WriteAllText(Path.Combine(dir, "items.json"), JsonSerializer.Serialize(c.Items, json));
            File.WriteAllBytes(Path.Combine(dir, "raw", "ItemCatalogComponent.bin"), c.ItemCatalogRaw!);
            var sb = new StringBuilder("id\tname\ttype\trarity\tstackable\tmax_stack\tdamage\tarmor\theal\tmin_spawn_level\tmax_spawn_level\tequippable\tdescription\n");
            foreach (var i in c.Items.OrderBy(i => i.Id))
                sb.Append($"{i.Id}\t{Clean(i.Name)}\t{i.Type}\t{i.Rarity}\t{i.Stackable}\t{i.MaxStackSize}\t{i.BaseDamage}\t{i.BaseArmor}\t{i.BaseHeal}\t{i.MinSpawnLevel}\t{i.MaxSpawnLevel}\t{i.IsEquippable}\t{Clean(i.Description)}\n");
            File.WriteAllText(Path.Combine(dir, "items.tsv"), sb.ToString());
        }

        // mobs
        var mobs = c.Mobs.Values.OrderBy(m => m.Name).ThenBy(m => m.Prefab).ToList();
        File.WriteAllText(Path.Combine(dir, "mobs.json"), JsonSerializer.Serialize(mobs, json));
        var ms = new StringBuilder("name\tprefab\tlevels\tmax_health\tseen\tkills\tspawners\tloot_bundles\tloot_tables\tobserved_drops\n");
        foreach (var m in mobs)
        {
            var levels = m.MinLevel == m.MaxLevel ? $"{m.MinLevel}" : $"{m.MinLevel}-{m.MaxLevel}";
            var drops = string.Join(", ", m.Drops.OrderByDescending(d => d.Value).Select(d => $"{ItemLabel(d.Key)} x{d.Value}"));
            ms.Append($"{m.Name}\t{m.Prefab}\t{levels}\t{m.MaxHealth}\t{m.Seen}\t{m.Kills}\t{m.Spawners.Count}\t{string.Join(", ", m.LootBundles)}\t{string.Join(", ", m.LootTables)}\t{drops}\n");
        }
        File.WriteAllText(Path.Combine(dir, "mobs.tsv"), ms.ToString());

        // spawners
        var spawners = c.Spawners.Values.OrderBy(s => s.Id).ToList();
        File.WriteAllText(Path.Combine(dir, "spawners.json"), JsonSerializer.Serialize(spawners, json));
        var ss = new StringBuilder("spawner_id\tx\ty\tz\tmobs_seen_nearby\tcaptures\n");
        foreach (var s in spawners)
            ss.Append($"{s.Id}\t{F(s.X)}\t{F(s.Y)}\t{F(s.Z)}\t{string.Join(", ", s.Mobs.Select(m => $"{m.Key} x{m.Value}"))}\t{s.Sources.Count}\n");
        File.WriteAllText(Path.Combine(dir, "spawners.tsv"), ss.ToString());

        // every mob sighting
        var sightings = c.Sightings.Values.OrderBy(x => x.Source).ThenBy(x => x.FirstSeen).ToList();
        File.WriteAllText(Path.Combine(dir, "spawns.json"), JsonSerializer.Serialize(sightings, json));
        var sp = new StringBuilder("capture\tfirst_seen_utc\tentity\tname\tprefab\tlevel\tx\ty\tz\tspawner_id\tspawner_distance\tnot_a_new_spawn\tkilled\tkill_time_utc\n");
        foreach (var x in sightings)
            sp.Append($"{x.Source}\t{x.FirstSeen:yyyy-MM-dd HH:mm:ss}\t{x.EntityId}\t{x.Name}\t{x.Prefab}\t{x.Level}\t{F(x.X)}\t{F(x.Y)}\t{F(x.Z)}\t{x.SpawnerId}\t{x.SpawnerDistance}\t{x.NotANewSpawn}\t{x.Killed}\t{x.KillTime:yyyy-MM-dd HH:mm:ss}\n");
        File.WriteAllText(Path.Combine(dir, "spawns.tsv"), sp.ToString());

        // kills
        File.WriteAllText(Path.Combine(dir, "kills.json"), JsonSerializer.Serialize(c.Kills, json));
        var ks = new StringBuilder("capture\ttime_utc\tentity\tname\tprefab\tlevel\tx\ty\tz\tdrops\n");
        foreach (var k in c.Kills)
            ks.Append($"{k.Source}\t{k.Time:yyyy-MM-dd HH:mm:ss}\t{k.EntityId}\t{k.Name}\t{k.Prefab}\t{k.Level}\t{F(k.X)}\t{F(k.Y)}\t{F(k.Z)}\t{string.Join(", ", k.Drops.Select(ItemLabel))}\n");
        File.WriteAllText(Path.Combine(dir, "kills.tsv"), ks.ToString());

        // drops without a kill (chests, harvesting, quest rewards, ...)
        var ds = new StringBuilder("capture\ttime_utc\tx\ty\tz\titems\n");
        foreach (var d in c.UnlinkedDrops)
            ds.Append($"{d.Source}\t{d.Time:yyyy-MM-dd HH:mm:ss}\t{F(d.X)}\t{F(d.Y)}\t{F(d.Z)}\t{string.Join(", ", d.Items.Select(ItemLabel))}\n");
        File.WriteAllText(Path.Combine(dir, "drops-unlinked.tsv"), ds.ToString());

        // static objects
        var objects = c.Objects.Values.OrderBy(o => o.Type).ThenBy(o => o.Id).ToList();
        File.WriteAllText(Path.Combine(dir, "objects.json"), JsonSerializer.Serialize(objects, json));
        var os = new StringBuilder("entity_id\ttype\tname\tx\ty\tz\tloot_bundle\tcaptures\n");
        foreach (var o in objects)
            os.Append($"{o.Id}\t{o.Type}\t{Clean(o.Name)}\t{F(o.X)}\t{F(o.Y)}\t{F(o.Z)}\t{o.LootBundle}\t{o.Sources.Count}\n");
        File.WriteAllText(Path.Combine(dir, "objects.tsv"), os.ToString());

        var lines = new List<string>
        {
            $"Zenith game data extracted from {files.Count} capture(s) on {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC",
            $"items.tsv / items.json        {c.Items.Count} items (item catalog; raw/ItemCatalogComponent.bin = original component data)",
            $"mobs.tsv / mobs.json          {c.Mobs.Count} mob types (name + prefab), levels, loot tables, observed drops",
            $"spawners.tsv / spawners.json  {c.Spawners.Count} spawn points (ECSSpawner, stable IDs) with the mobs seen nearby",
            $"spawns.tsv / spawns.json      {c.Sightings.Count} mob sightings (one row per mob entity)",
            $"kills.tsv / kills.json        {c.Kills.Count} observed kills with their drops",
            $"drops-unlinked.tsv            {c.UnlinkedDrops.Count} loot drops without a matching kill",
            $"objects.tsv / objects.json    {c.Objects.Count} other world objects (chests, vendors, stations, ...)",
            "",
            "Sources:",
        };
        lines.AddRange(files.Select(f => "  " + CaptureName(f)));
        File.WriteAllText(Path.Combine(dir, "README.txt"), string.Join("\n", lines) + "\n");
        Console.WriteLine();
        foreach (var l in lines.Take(8)) Console.WriteLine(l);
    }
}
