# ZenithCaptureTool

Offline analysis of sniffer captures (`zenfabric.zfcap`). Works on raw and exported (sanitized) captures and reads the complete data – the JSONL/text logs of the sniffer cut long values.

Nothing runs live: you record with the sniffer as usual, and the tool runs over the captures afterwards. When the tool learns to read more, simply run it again over all captures.

## Commands

```bash
# component / command / authority statistics of one session
dotnet run --project tools/ZenithCaptureTool -c Release -- stats <capture>/zenfabric.zfcap --session 1

# readable timeline (component names, full hex, strings inside)
dotnet run --project tools/ZenithCaptureTool -c Release -- dump <capture>/zenfabric.zfcap --session 1 --max 300 --hex 0 > session1.txt

# game data from any number of captures (folders are searched recursively)
dotnet run --project tools/ZenithCaptureTool -c Release -- gamedata ../zenithpacketlogs -o gamedata
```

| Option | Meaning |
|---|---|
| `--session N` | only this connection of the capture (1 = first) |
| `--skip N` / `--max N` | `dump`: start at message N / print at most N messages |
| `--hex N` | `dump`: hex bytes shown per component (default 256, 0 = all) |
| `-o DIR` | `gamedata`: output folder (default `gamedata`) |

## `gamedata` output

| File | Content |
|---|---|
| `items.tsv` / `.json` | item catalog: ID, name, type, rarity, stack size, damage/armor/heal, spawn levels, description (+ raw definition); `raw/ItemCatalogComponent.bin` = original data |
| `mobs.tsv` / `.json` | one row per mob type (name + prefab): levels, max health, seen/killed, loot bundle + loot tables, observed drops |
| `spawners.tsv` / `.json` | spawn points (`ECSSpawner`, stable ID + position) and the mobs seen near them |
| `spawns.tsv` / `.json` | **every mob seen**: first seen, position, level, nearest spawn point (≤ 40 m), killed yes/no + time |
| `kills.tsv` / `.json` | every kill with level, position and the loot that dropped |
| `drops-unlinked.tsv` | loot drops without a kill (chests, harvesting, quest rewards) |
| `objects.tsv` / `.json` | other world objects: chests, crafting stations, events, vendors, harvest nodes, … |
| `README.txt` | counts + list of the captures used |

How it is detected and what to keep in mind: [docs/06_Server.md](../../docs/06_Server.md#game-data-items-mobs-spawn-points-drops). The code lives in `shared/Zenith.Protocol/Analysis/` (`WorldDataCollector`, `ItemCatalog`) so the sniffer or the server can use it too.

## Tips for captures that help the most

- Travel through many areas – every spawn point in view is recorded.
- Stay at a spawn point after a kill until the mob respawns – that gives the respawn time.
- Note kills and drops in `content.txt` – it helps to check the extractor.
