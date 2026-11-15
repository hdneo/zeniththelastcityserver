# ZenithServer

C# / .NET 8. One process with:

- **HTTP/HTTPS** (Kestrel): Skywave login (Oculus `…rift` and Steam `…steam`), Nexus (status, realm list, join), PlayFab emulation, stubs for everything else. HTTPS certificates per host name from its own CA (`data/certs`).
- **ZenFabric runtime** (LiteNetLib 1.0.1.1 with window size 512, UDP): handshake, encryption, entity database, shared and worker-scoped visibility, authority via `AuthorityDelegation`, command routing, entity queries, ping/pong and logging.
- **Game logic** implements login status, player creation, clock sync, a persistent character roster and travel between Infinite Realms areas. Players in the same area and realm receive each other's public character and tracked body parts. The owner receives the full character state.

## Starting

```bash
dotnet run --project server/ZenithServer -c Release
```

Settings in `server/ZenithServer/appsettings.json` (section `Zenith`) or via environment variables, e.g. `Zenith__ZenFabric__Port=7777`.

| Setting | Meaning |
|---|---|
| `PublicHost` | address for UDP, written into the realm list |
| `Http.HttpPort` / `HttpsPort` | 80 / 443 (0 = off) |
| `ZenFabric.BindAddress` / `Port` | UDP IPv4 bind address and port (0.0.0.0 / 7777) |
| `ZenFabric.CapturePackets` | all packets decrypted to `data/logs/*.zfcap` (readable with `ZenithSniffer decode`) |
| `ZenFabric.WorkerFlags` | worker flags sent after login |
| `ZenFabric.CharacterSpawn` | optional three coordinates that override the Neo City or Classic starter position |
| `ZenFabric.GameLogicWorkerToken` | token an external logic worker can use to log in |
| `Auth.AutoRegister` | create accounts automatically |
| `OperatorToken` | optional bearer token for the HTTPS operator API |
| `Realms` | realm entries with `Tags` for filtered lookups and optional `WorkerHost`/`WorkerPort` |

The JSON backend keeps accounts in `data/accounts.json`, persistent entities in `data/world.json`, and announcements in `data/news.json`. The data directory also holds `zenfabric_rsa.pem`, optional `titledata.json`, and `logs/http.jsonl`.

Connecting the game: [04_Server_Addresses.md](04_Server_Addresses.md).

## MySQL storage

Zenith uses JSON storage when `ConnectionStrings:ZenithMySql` is blank or unset.

Create the MySQL database and give the Zenith login `CREATE`, `SELECT`, `INSERT`, and `UPDATE` on it. After the first startup creates `zenith_news`, grant `DELETE` on that table to let the operator API withdraw posts. Fill in the top-level `ConnectionStrings` section of `server/ZenithServer/appsettings.json`:

```json
"ConnectionStrings": {
  "ZenithMySql": "Server=127.0.0.1;Port=3306;Database=zenith;User ID=zenith_app;Password=YOUR_PASSWORD;SslMode=Required"
}
```

Set the `ConnectionStrings__ZenithMySql` environment variable to override the file value, for example to keep credentials outside the config file.

Use the same `Zenith:DataDirectory` as the JSON-backed server for the first MySQL startup. Zenith creates the `zenith_accounts` and `zenith_world` tables in the configured database, imports any `accounts.json` and `world.json` it finds in one transaction, and records completion in MySQL. A first startup without those files initializes empty storage. Existing database records take precedence over matching JSON records. The import leaves the original files available as backups. Subsequent starts read MySQL directly. If MySQL is configured and unavailable, startup fails so the server cannot silently load an older JSON copy.

MySQL stores one record per account, including characters, preferences, PlayFab data, friends, relations, reports, bans, Zennies, and cosmetics. The world record contains the entity ID allocator and persistent entity snapshots. Zenith creates `zenith_news` for announcements. Use one running Zenith process per database because account and entity state are cached in memory. Session tokens are issued again at login after a restart. Certificates, RSA keys, and capture logs use the local data directory.

## Friends and moderation

Friend invitations are account-wide and appear on the recipient's selected character. Accepting adds both players to each other's lists. Blocking removes an existing friendship or invitation and prevents a new invitation in either direction. Unblocking allows a fresh invitation. The stock client uses saved mute and block relations for its player controls. Live voice transport still depends on the client’s external voice service.

The PlayFab report call saves the reporter, target, timestamp, and comment. The operator can review reports and apply permanent or time-limited account bans. A ban ends active game connections and prevents that account from signing in or joining a realm. Use [launcher authentication](04_Server_Addresses.md#windows-launcher-window) for a shared server with account bans. The local compatibility login accepts platform identifiers without verifying ownership.

Set `Zenith__OperatorToken` to a private random token in the server environment before starting it. Send `Authorization: Bearer <token>` to the server's HTTPS listener. The operator routes work directly on that listener when launcher authentication is enabled.

| Request | Purpose |
| --- | --- |
| `GET /api/operator/reports?status=pending` | List pending reports. Also accepts `resolved`, `dismissed`, or `all`. |
| `PUT /api/operator/reports/{reporterId}/{index}` | Review a report with `{"status":"resolved","note":"Reviewed"}` or use `dismissed`. Use the `ReporterId` and `Index` returned by the report list. |
| `PUT /api/operator/accounts/{id}/ban` | Ban by PlayFab ID with `{"reason":"Reason for the ban"}`. Include a future ISO 8601 `expiresAt` for a temporary ban. |
| `DELETE /api/operator/accounts/{id}/ban` | Lift the account ban. |

## Publishing launch news

The stock game's news panel loads published items from `/api/news/prod` at launch. The server logs published headlines on startup and reads the current feed on each request. Posts appear newest first. A future `time` schedules publication.

Publish over HTTPS using the operator token. This example assumes the server's local CA is trusted and the token is available in your PowerShell environment.

```powershell
$headers = @{ Authorization = "Bearer $env:Zenith__OperatorToken" }
$post = @{ title = "Welcome to Zenith"; content = "The community realm is open." } | ConvertTo-Json
Invoke-RestMethod -Method Post -Uri https://localhost/api/operator/news -Headers $headers -ContentType application/json -Body $post
```

Use `GET /api/operator/news` to list published and scheduled posts and `DELETE /api/operator/news/{id}` to withdraw a post using its returned `Id`. In MySQL mode you can also publish directly in the configured database. Supply UTC in `published_at`.

```sql
INSERT INTO zenith_news (id, published_at, title, content)
VALUES (UUID(), UTC_TIMESTAMP(6), 'Welcome to Zenith', 'The community realm is open.');
```

## Test without the game

```bash
# server on test ports
set Zenith__Http__HttpPort=18080
set Zenith__Http__HttpsPort=0
set Zenith__ZenFabric__Port=17777
dotnet run --project server/ZenithServer

# second window
dotnet run --project tools/ZenithTestClient -- --nexus http://127.0.0.1:18080
```

The test client exercises Skywave login, realm join and the ZenFabric connection through CreatePlayer. It reports `[OK]` for ProtocolSettings, InitWorker, Pong, EntityQuery and CreatePlayer.

Add `--user roster-test --character Wirecheck` to the test client arguments to exercise name validation, character creation and roster retrieval. Run it again with the same arguments to retrieve the existing character.

Also pass `--spawn` to check invalid tickets, unknown characters, entity links and authority, and duplicate requests. The same test acknowledges avatar and world readiness, checks the teleport event, and confirms the destination.

Use `--character IslesTest --challenges` to create a classless test character and check the starting stats, shoulder bow, Air Chops projectile and all three gate routes over UDP. Allow up to 20 minutes for the full combat run, including Trials of Telos.

Use `--character FinaleTest --finales` to run Shifting Isles and Wasteland Grove through Threshold and Pinnacle, open each boss chest, claim its reward, and return through both portals. The test checks the event clock and objective counters, distant chest opens, and duplicate redemption. Use `--finale-timeout` to let the Shifting Isles boss timer expire and exercise the consolation chest and return portal. Run against an isolated realm with the relevant loot pools enabled. The full finale run allows 15 minutes. The timeout scenario allows six minutes.

For a repeatable skirmish run, start the test server with `Zenith__ZenFabric__ShiftingIslesLayout=2`. Use layout `4` to test the Shifting Isles collection variant. Wasteland Grove runs both collection stages followed by Pinnacle skirmish and the boss in either case.

## Capture references

The six sanitized exports show the client requesting `prod-build40`, waiting for `synced=1`, querying component 2018 and calling `CheckPlayerStatus` before `PlayerCreator.CreatePlayer` on entity 2. The player then requests clock samples (5011) and lists characters on entity 4 (2010). In the November 4 export, requests 96, 101 and 113 show name validation, creation and roster retrieval. The November 8 export supplies the build 56557 flags and level tables in `ClientData/`. The private server keeps Unity logging enabled for connection diagnostics.

November 4 request 119 and November 8 request 13 show `CharacterSpawner.InstantiateCharacter` (2010 #3). The empty success response precedes the entity additions and the `PlayerCharacterComponent` link update on the player entity. The private server builds the rig from the local roster and the level-one stat table, then removes it when the worker disconnects.

November 4 requests 135, 143 and 156 show `TeleportComponent.PlayerInitialized` (2017 #3), `PlayerWorldComponent.WorldLoaded` (4007 #2) and `TeleportComponent.UpdatePosition` (2017 #1). The server sends the login teleport event after the avatar and world are ready.

The November 10 capture (`20261110-195218-proxy`, session 1, request 700) shows `PlayerLifecycleComponent` (2013) moving from downed to recovering to alive. The server now uses that sequence when an avatar falls below the world, restores health after the recovery teleport is confirmed and uses the realm's spawn as the recovery point. The `--spawn` test exercises both the client recovery command (2013 #1) and automatic recovery if the command is absent.

In the same session, `SpawnableLootComponent` (2014 #1) has six successful claims. Requests 2206, 3250, 3567, 4307 and 4705 are followed immediately by `InventoryComponent` (1015) updates. Request 3794 instead has an empty result list and removes the loot entity. These examples give us the claim and inventory sequence for the NPC loot implementation.

## Infinite Realms areas

Classless characters start in Neo City. The server publishes the city's bundled prefab and all three destination prefabs at login so the client can load the maps before the player reaches the gates. Walk or glide through a city gate to travel to Shifting Isles (Daily Session, east), Wasteland Grove (Adventure, west), or Trials of Telos (Boss Rush, north). At the gate, the server updates `PlayerWorldComponent` while the client continues moving along the path. Walk back along the entrance path or use the return command to go back to Neo City.

The November 10 capture supplies the area template IDs, prefab paths and city signage. The installed client supplies the prefab addresses, checkpoint transforms, and encounter graphs. Each realm has one shared encounter run per area. The run resets when the area becomes empty.

Shifting Isles selects one layout per UTC day from a shuffled rotation. Everyone entering on the same day gets the same layout, and restarting the server preserves the selection. At midnight UTC the city gate switches to the new layout. Players already inside can finish their run and get the new layout after returning to the city. The [rotation data](../server/ZenithServer/ClientData/daily_layouts.json) covers layouts 2, 4, 5, 9, 14, 16, 18, 21, and 22 from the build 56557 client. Set `Zenith:ZenFabric:ShiftingIslesLayout` to one of those numbers to pin it across the UTC rollover. The remaining bundled layouts use additional encounter sequences that still need server support.

Wasteland Grove has three combat islands. The rotating Shifting Isles layouts have one to three combat islands. Each starts with its authored opening pack, then spawns up to ten reinforcements at its marked spawners. A dead reinforcement can be replaced after two seconds while the wave still has spawns available. Some islands roll for an optional miniboss when cleared. Set `Zenith:ZenFabric:IslandMinibossChance` to change the base chance, which defaults to 0.2.

After the combat islands, Threshold runs a skirmish or two soul collectors in sequence. Each public event has a 120-second countdown after its authored preamble. A Threshold or Pinnacle skirmish timeout clears the stage's enemies and souls and allows a retry. The successful Threshold clear spawns a chest. A clear after a Threshold timeout gives the minor chest under the local reward rules.

Wasteland Grove has a Pinnacle skirmish before the boss. The server rolls for shared Telos shards on eligible defeats and selects Avatar variant A, B, or C after the 20-second collector sequence. The selection uses 10 shards per tier in Shifting Isles and 60 in Wasteland Grove. Each successful roll credits one shard in Shifting Isles or five in Wasteland Grove under the local rules. The boss result spawns the matching chest, or a consolation chest on timeout, and opens the return portal to Neo City. Touch a chest to spawn a personal loot drop. Each character can redeem it once per run, and the loot saves to inventory when claimed.

The [finale data](../server/ZenithServer/ClientData/island_finales.json) uses the client's checkpoints, spawners, preambles, collectors, chest prefabs and positions, and portal positions. Shard credit and chest item pools use local rules. The original quest reward tables, Avatar health and attack behavior, and headset presentation still need verification.

The Trials of Telos arena uses the bundled Boss Rush sequence of two Fire Titans, two Nature Elementals, and Boulger. The next wave starts three seconds after the previous one is defeated.

The November 10 build 56557 capture gives level-200 max health of 80,000 for the Gnasher Berserker, 70,000 for the Gnasher Gunner, 1,800,000 for Ancient Aqueos and the Boulger miniboss, and 5,000,000 for the Fire Titan. The server uses those values and the bundled vulnerability ratios and stagger durations for the corresponding prefabs. Other enemy health values use local estimates. Enemy attack damage, player damage formulas and group scaling are still local approximations.

After combat defeat, players can move while downed and use the self-handshake to revive at their current position. Enemies ignore downed players and regain health when no living players remain in the arena. Falls through the map use the most recent checkpoint.

### Enemy loot

Edit `Zenith:EnemyLoot` in `server/ZenithServer/appsettings.json` and restart the server. `RegularItems` and `BossItems` map exact client item IDs to relative weights. An item with weight `10` is ten times as likely to roll as one with weight `1` in the same pool. Set an item's weight to `0` to disable it, or set every weight in a pool to `0` to disable that pool. If a pool is omitted, the server uses the original four Desert drops for that pool.

`RegularDropEvery` defaults to `4`. The regular pool rolls on defeats 1, 5, 9, and so on within each encounter. Set it to `1` for every regular defeat or `0` to disable regular drops. Boss Rush bosses and optional island minibosses always use the boss pool. Each eligible player gets one personal roll at their character level.

The regular pool includes five Desert armor pieces and the Desert bow. The boss pool adds the Branded Reaper, Frozen Soul, Druidic Warrior, and Pirate armor sets. The named sets retain their client-defined rarity. Use the [build 56557 item catalog](data/item_catalog-56557.json) to find IDs. The server accepts visible armor that classless characters can equip in the five armor slots and the starter or Desert bow.

Gear drops carry armor, damage, and primary-stat rolls from the build 56557 item progression tables. A drop keeps the same rolls when claimed, moved or reloaded. Existing saved drops receive rolls from their item instance IDs. Starter gear uses the client's bundled base stats, and equipped bows contribute their damage to server-side arrows.

## Neo City cosmetic kiosk

The wallet session, transaction start and cosmetic checkout commands support the 39 armor cosmetics in the build 56557 City Kiosk catalog. The server checks item IDs and prices against that catalog, saves purchases to the account and adds the items to the cosmetic bag. Ownership carries across characters and server restarts. Repeating a purchase keeps the existing item and balance.

Set `StartingZennies` under `Zenith` in `server/ZenithServer/appsettings.json` to change the starting balance, then restart the server. The default is 5,000. Saved balances take precedence after a purchase.

Characters can equip and unequip owned cosmetics in the five cosmetic equipment slots. Placement is saved per character and restored at login. Run `--character KioskTest --shop` with `ZenithTestClient` to check the wallet handshake, checkout, owned-item retry, and cosmetic equipment updates. This mode creates a classless character and purchases the Shin boots. On a fresh test account, set `Zenith:StartingZennies` to `1000` to also exercise the insufficient-funds response on a subsequent purchase. The kiosk UI and visible cosmetics still need a headset check.
