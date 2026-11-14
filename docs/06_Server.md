# ZenithServer

C# / .NET 8. One process with:

- **HTTP/HTTPS** (Kestrel): Skywave login (Oculus `…rift` and Steam `…steam`), Nexus (status, realm list, join, account preferences), PlayFab emulation, recorded responses for everything else. HTTPS certificates per host name from its own CA (`data/certs`).
- **ZenFabric runtime** (LiteNetLib 1.0.1.1 with window size 512, UDP): handshake, encryption, entity database, authority, command routing, entity queries, ping/pong, log.
- **Test world** (`World/TemplateWorld.cs`): log in, pick a character and move around (walk, jump, glide) in a world rebuilt from a sniffer capture. See [Test world](#test-world).
- **Database** (EF Core): accounts, account preferences, last position. MariaDB/MySQL or SQLite.

## Starting

```bash
dotnet run --project server/ZenithServer -c Release
```

Settings in `server/ZenithServer/appsettings.json` (section `Zenith`), in `appsettings.Local.json` next to it (not committed – for passwords and local paths), or via environment variables, e.g. `Zenith__ZenFabric__Port=7777`.

| Setting | Meaning |
|---|---|
| `PublicHost` | address for UDP, written into the realm list |
| `Http.HttpPort` / `HttpsPort` | 80 / 443 (0 = off) |
| `ZenFabric.Port` | UDP port (7777) |
| `ZenFabric.CapturePackets` | all packets decrypted to `data/logs/*.zfcap` (readable with `ZenithSniffer decode`) |
| `ZenFabric.VerboseOps` | print every message (movement and clock messages are never printed) |
| `Database.Provider` | `Sqlite` (default, `data/zenith.db`) or `MySql` (MariaDB / MySQL) |
| `Database.ConnectionString` | MariaDB: `Server=localhost;Port=3306;Database=zenith;User=…;Password=…` |
| `World.TemplateCapture` | exported capture folder for the test world (empty = test world off) |
| `World.TemplateSession` | session number in that capture (default 1) |
| `World.WorldSeconds` | seconds of recorded world traffic replayed after the spawn (20) |
| `World.ShowOtherPlayers` | players see each other (true) |
| `World.RestorePosition` | spawn at the last saved position (false, experimental) |
| `World.ReplayHttp` | answer unknown web requests with the capture's recorded responses (true) |
| `Auth.AutoRegister` | create accounts automatically |
| `Realms` | realms shown to the client (`Id`, `Name`, `Region`, `Status`, `Load`, `Tag`, `Version`, optional `WorkerHost`/`WorkerPort`) |

Data in `data/`: `zenith.db` (SQLite only), `world.json`, `zenfabric_rsa.pem`, `titledata.json` (optional), `logs/http.jsonl` (every request; unimplemented ones are marked with `"handled": false`), `logs/*.zfcap`.

Connecting the game: [04_Server_Addresses.md](04_Server_Addresses.md).

## Database

EF Core with two providers – the same code runs on both:

- **SQLite** (default): nothing to set up, file `data/zenith.db`. Good for tests.
- **MariaDB / MySQL** (Pomelo provider): create a user, then put the connection in `server/ZenithServer/appsettings.Local.json`:

  ```json
  {
    "Zenith": {
      "Database": {
        "Provider": "MySql",
        "ConnectionString": "Server=localhost;Port=3306;Database=zenith;User=zenithserver;Password=<password>"
      }
    }
  }
  ```

The database and its tables are created on the first start if the user has the rights (`EnsureCreated`; there are no migrations yet – after a model change, drop the tables or the database).

| Table | Content |
|---|---|
| `accounts` | PlayFab ID (15 hex characters), user name, platform user ID, password hash, PlayFab user data / statistics (JSON), Nexus account preferences (JSON) |
| `characters` | last avatar position and play time per account |

## Test world

The original game logic ran in a server worker ("UnityGameLogic") that is not part of the client, so nothing about quests, fights or NPC behavior can be taken from the game files. What a capture *does* contain is everything the original server sent to one client. The test world replays that, triggered by the same requests the real game sends:

| Client request | Test world answer |
|---|---|
| AuthWorker | recorded InitWorker, worker entity, `synced` flag |
| EntityQuery (LoginSystem) | recorded query result |
| LoginSystem#1 | recorded response |
| PlayerCreator#1 | system entities (item catalog, day/night, character spawner, …) + player entity |
| CharacterSpawner#1 | recorded character list |
| CharacterSpawner#3 (spawn) | character, avatar, head and hand entities with authority for the client + the first `WorldSeconds` seconds of world traffic around the spawn point (NPCs, monsters, objects, markers, quest journal) |
| ServerTime#1 | generated from the server clock |
| PlayerAuth#1 / PlayerMetrics#1 | written into the player entity (like the live server) |
| everything else | first recorded successful response of the same command (+ the updates the live server sent right after it), otherwise "Timeout" (the live server also lets several commands time out) |

**Movement** – walking, jumping, gliding – is client-authoritative in Zenith: the server gives the client authority over its avatar's `Position` and `ZSyncComponent`, and the client simulates movement itself. So movement works without any server logic. Projectiles/effects the client creates (`CreateEntityRequest`) are confirmed, and the creator gets authority over them.

**Several players:** every connection gets its own entity IDs (same number of digits as in the recording, because IDs also appear as text inside components) and its own PlayFab ID in the recorded data. Players see each other's character/avatar/head/hands and movement (`ShowOtherPlayers`). Everyone uses the recorded character.

**Limits** (test world, not a game server yet): the world is frozen after `WorldSeconds` (NPCs stop, day/night stops), every player has the recorded character, inventory and quests, nothing is saved except the last position, fights/loot/quest progress have no server logic, and teleports go wherever the recording went.

### Setup

1. Pick an exported capture (e.g. from the community packet log repository) where the player logs in and spawns – sessions that start with a fresh login are best. `ZenithCaptureTool stats` shows what a session contains.
2. In `server/ZenithServer/appsettings.Local.json`:

   ```json
   {
     "Zenith": {
       "World": {
         "TemplateCapture": "C:/path/to/zenithpacketlogs/20261105-212727-proxy-export",
         "TemplateSession": 1
       }
     }
   }
   ```

3. Start the server. The log shows `Test world: … template player …, N create-player ops, N spawn/world ops` and `HTTP replay: N recorded responses`.
4. Connect the game as described in [04_Server_Addresses.md](04_Server_Addresses.md) (hosts file + local CA), log in, pick the character.

### Test without the game

```bash
# server on test ports (the test world comes from appsettings.Local.json)
set Zenith__Http__HttpPort=18080
set Zenith__Http__HttpsPort=0
set Zenith__ZenFabric__Port=17777
dotnet run --project server/ZenithServer

# second window: real login flow with the requests of the same capture
dotnet run --project tools/ZenithTestClient -- --nexus http://127.0.0.1:18080 --user alice --seconds 20 --template "C:/path/to/capture-export"

# third window at the same time: a second player
dotnet run --project tools/ZenithTestClient -- --nexus http://127.0.0.1:18080 --user bob --seconds 12 --template "C:/path/to/capture-export"
```

The test client checks: worker entity carries its PlayFab ID, player entity created, character list received, character spawned, authority over its own avatar, world entities received, server clock answers – and reports the other player's avatar and movement updates. Without `--template` it runs the old minimal flow (PlayerCreator.CreatePlayer).

## Analysing captures

`tools/ZenithCaptureTool` reads `.zfcap` files completely (the JSONL logs cut long values):

```bash
dotnet run --project tools/ZenithCaptureTool -- stats <capture>/zenfabric.zfcap --session 1
dotnet run --project tools/ZenithCaptureTool -- dump  <capture>/zenfabric.zfcap --session 1 --max 300 --hex 0 > session1.txt
```

`stats` counts components, commands and authority changes per direction; `dump` prints a timeline with component names, full hex and the readable strings inside.

### Game data (items, mobs, spawn points, drops)

```bash
dotnet run --project tools/ZenithCaptureTool -c Release -- gamedata ../zenithpacketlogs -o gamedata
```

Runs **afterwards over the recorded captures** (not live): reads every `zenfabric.zfcap` below the given folders (any number of captures, takes seconds) and writes to `gamedata/`. Tool options: [tools/ZenithCaptureTool/README.md](../tools/ZenithCaptureTool/README.md).

| File | Content |
|---|---|
| `items.tsv` / `items.json` | the item catalog the server sends to every client: ID, display name, type, rarity, stack size, damage/armor/heal, spawn levels, description (+ the raw definition for fields not decoded yet); `raw/ItemCatalogComponent.bin` is the original component |
| `mobs.tsv` / `mobs.json` | every mob type (display name + prefab): level range, max health, how often seen/killed, loot bundle + loot tables, observed drops |
| `spawners.tsv` / `spawners.json` | spawn points (`ECSSpawner` entities) with position and the mobs seen near them |
| `spawns.tsv` / `spawns.json` | every mob seen (one row per mob entity): first seen, position, level, nearest spawn point, killed + time |
| `kills.tsv` / `kills.json` | every observed kill: time, mob, level, position, drops |
| `drops-unlinked.tsv` | loot drops without a matching kill (chests, harvesting, quest rewards) |
| `objects.tsv` / `objects.json` | other world objects: loot chests, crafting stations, events, vendors, harvest nodes, … |

What the captures show (used by the extractor):

- **Mobs do not keep their entity ID.** After a kill the corpse disappears after a few seconds, and the respawned mob is a new entity with a new ID. Mobs are therefore grouped by name + prefab and assigned to the nearest spawn point (within 40 m).
- **Spawn points are stable.** `ECSSpawner` entities have the same ID and position in different sessions and on different days – collecting them while traveling the world builds the spawn map.
- **Kill** = `PublicActorStatsComponent` field 9 (CurrentHealth) drops to 0 (field 7 = level, field 29 = max health).
- **Drop** = a `generic_loot_drop` entity with `SpawnableLootComponent` (item IDs) that appears at the mob's position within a few milliseconds of the kill. A drop is linked to the nearest kill within 5 s and 8 m. When several mobs die at once in the same spot, a drop can end up at the wrong one.
- **Respawn time** can be read from `spawns.tsv`: kill at a spawn point -> next mob at the same spawn point (e.g. Essence Wolf at spawner 2305: killed 19:15:59, next one 19:17:07 ≈ 68 s) – only reliable when the player stayed there.
- `PublicActorStats` field 26 (`NotANewSpawn`) is in `spawns.tsv`, but it does **not** mark fresh spawns (mobs present at login and a freshly respawned mob both have `False`) – meaning still unclear.
- Mob entities carry their loot tables (`LootableComponent`, e.g. `Forest2_MasterLootTable`) – the actual drop chances are server-side and can only be estimated from many kills.

## Next steps

1. Record more sessions with the sniffer (until December 18) – especially fights, quests, trading, several players.
2. Replace recorded answers with real logic, one command at a time (`TemplateWorld.Command` is the place): e.g. inventory, wallet, quest journal, combat.
3. Decode component schemas (`docs/data/component_schemas.txt`) so state can be changed instead of replayed – first candidates: Position/ZSync, ActorStats, Inventory, PlayerCharacter.
