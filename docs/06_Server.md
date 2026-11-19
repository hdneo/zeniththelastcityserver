# ZenithServer

C# / .NET 8. One process with:

- **HTTP/HTTPS** (Kestrel): Skywave login (Oculus `…rift` and Steam `…steam`), Nexus (status, realm list, join), PlayFab emulation, stubs for everything else. HTTPS uses the public certificate configured by the operator or the local development CA in `data/certs`.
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
| `LogToFile` | also write server messages to `data/logs/server-YYYYMMDD.log` using UTC dates |
| `ZenFabric.CapturePackets` | opt-in diagnostic capture of decrypted packets to `data/logs/*.zfcap` |
| `ZenFabric.VerboseOps` | opt-in logging for individual gameplay operations |
| `ZenFabric.WorkerFlags` | worker flags sent after login |
| `ZenFabric.CharacterSpawn` | optional three coordinates that override the Neo City or Classic starter position |
| `ZenFabric.GameLogicWorkerToken` | token an external logic worker can use to log in |
| `Auth.AutoRegister` | create accounts automatically |
| `OperatorToken` | optional bearer token for the HTTPS operator API |
| `Realms` | realm entries with `Tags` for filtered lookups and optional `WorkerHost`/`WorkerPort` |

The JSON backend keeps accounts in `data/accounts.json`, persistent entities in `data/world.json`, and announcements in `data/news.json`. The data directory also holds `zenfabric_rsa.pem`, optional `titledata.json`, and `logs/http.jsonl`.

See the [Windows player guide](04_Server_Addresses.md) to connect to a public server and the [local development guide](Local_Development_Client.md) to test with the original client.

### Write diagnostics to files

Add these entries under the `zenith` service's `environment` in `docker-compose.yaml`:

```yaml
Zenith__LogToFile: "true"
Zenith__ZenFabric__VerboseOps: "true"
Zenith__ZenFabric__CapturePackets: "true"
```

Apply the Compose settings with `docker compose up -d --no-deps zenith`. The existing data mount puts the text logs and binary captures in `./data/logs/` on the host. Console logging continues, and the file logger uses the configured log levels.

With launcher sign-in enabled, captures include selected combat, movement, and encounter packets. The capture excludes the handshake, login commands, and private account components. A local development server without launcher sign-in retains the full capture mode. Captures contain decrypted traffic and can include player data. Keep them private and turn packet capture and verbose logging off when the diagnostic run is complete. Use `ZenithSniffer decode` to inspect a capture. [Sniffer guide](05_Sniffer.md)

## Simulation timing

ZenFabric aims to run one simulation tick every 100 ms. It loads the collision meshes for the combat areas and configured Shifting Isles rotation before opening UDP. Startup takes longer and keeps those meshes in memory so gate entry can reuse them. Periodic world snapshots capture the in-memory state on the simulation thread and write it on a background thread. Graceful shutdown waits for the current write and saves the final state.

The `Zenith.ZenFabric` meter exposes `zenith.tick.interval` and `zenith.tick.duration` in milliseconds. The interval measures the time between tick starts. The duration measures the simulation work, including scene-anchor replication. A rate-limited warning logs intervals of at least 150 ms or work of at least 50 ms, along with network, posted work and snapshot timing since the preceding tick.

Keep packet capture and per-operation logging off during capacity tests. Measure tick interval and duration alongside client latency and disconnects on staging with the production transport and storage. Include players arriving together, sustained combat and rewards, transfers between gates, and a crowded gate as well as a spread across realms. Players in one realm and gate share an encounter run and receive each other's public updates, so the number of players in the busiest gate matters.

## Public server for the Windows launcher

Use `docker-compose.yaml` in the published server directory. It uses host networking on Linux and mounts `./data` into the server container. Set the deployment variables in the shell or an untracked `.env` next to the Compose file. [Compose configuration](../docker-compose.yaml)

| Variable | Value |
| --- | --- |
| `ZENITH_VOICE_URL` | Public LiveKit URL, such as `wss://voice.zenith.jazzy.land` |
| `ZENITH_VOICE_API_KEY` | An operator-generated LiveKit API key |
| `ZENITH_VOICE_API_SECRET` | A random secret of at least 32 bytes. Use `openssl rand -hex 32` to generate one. |

Set `Zenith:PublicHost` to the hostname clients use for ZenFabric UDP. The supplied Compose file enables launcher sign-in and uses UDP `7777` for ZenFabric. It also sets `Zenith:Http:ReverseProxyTls` to `true`, so Kestrel listens only on loopback HTTP at `127.0.0.1:8888` and NGINX owns the public certificate and renewal.

In the existing HTTPS virtual host for the game hostname, change the Zenith upstream to `http://127.0.0.1:8888`. NGINX must supply the scheme and client IP from the actual request. Keep this HTTP listener reachable only from the server host. Avoid caching authenticated game responses. [ASP.NET Core behind NGINX](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/linux-nginx?view=aspnetcore-8.0)

```nginx
location / {
    proxy_pass http://127.0.0.1:8888;
    proxy_set_header Host $host;
    proxy_set_header X-Forwarded-Proto $scheme;
    proxy_set_header X-Forwarded-For $remote_addr;
    proxy_cache off;
}
```

Distribute the updated launcher once when switching from the WebSocket tunnel. It installs a compatible mod and gives it the signed-in session for the selected HTTPS origin. The mod sends the session as a request header to game APIs and voice grants on that origin. NGINX forwards those requests to Kestrel. Zenith checks the session on each request.

For a deployment that terminates TLS in Kestrel, set `ReverseProxyTls` to `false`, enable the HTTPS listener, and set `Zenith:Http:PublicCertificatePath` to the public hostname's PFX including its private key and chain. Set `Zenith:Http:PublicCertificatePassword` if needed. The launcher uses the authenticated WebSocket tunnel in this mode.

Point the voice hostname at the server and forward its HTTPS and WebSocket traffic to `127.0.0.1:7880`. Allow public TCP `7881` and UDP `7882` to reach LiveKit directly. The supplied Compose config uses ICE/TCP fallback. Networks that block direct media connectivity may also need TURN. [LiveKit port reference](https://docs.livekit.io/transport/self-hosting/ports-firewall/)

Deploy the updated server build so voice grants include the identities used to locate speakers' avatars. Bring up both services with `docker compose up -d`. Check `https://<game-host>/api/launcher/config` from a player network. With the supplied Compose file, it should report `usePublicApi: true`, `directApiSession: true`, and `voiceEnabled: true`. Give players the [Windows launcher bundle](04_Server_Addresses.md#build-the-player-bundle) and the game API hostname.

To verify voice, join the same area using two launcher accounts. Test microphone mute, deafen, and the volume and device controls while another player is speaking. Stand on either side of the other player, turn your head, move beyond audible range, and cross a gate. Unplug and reconnect both selected devices, then check world entry with LiveKit stopped. Check `BepInEx/LogOutput.log` for the API origin and plugin load. Party and guild voice channels need further integration. The LiveKit .NET dependency emits a net6.0 compatibility warning, so verify that it loads under the shipped BepInEx version before rollout.

### Publish a client mod update

Deploy a ZenithServer build with the update endpoints and give players the launcher bundle with **Install or update mod** once. The supplied Compose file sets `Zenith__ClientUpdatesDirectory` to `/app/client-updates`, so put the release in `./client-updates` beside `docker-compose.yaml`. In a non-Compose deployment, set `ClientUpdatesDirectory` under `Zenith` in `appsettings.json`. The server reports `modUpdatesEnabled: true` when public API mode and an update directory are configured. The directory must contain `latest.json` and the archive it names for a release to be available.

Build a fresh mod archive with the .NET 8 SDK. Point `ZENITH_BEPINEX_CORE` at the extracted BepInEx build 793 `BepInEx/core` directory. Publish this archive to the server for first installs and updates. The launcher build is independent of the mod build.

```powershell
$env:ZENITH_BEPINEX_CORE = 'C:\path\to\BepInEx\core'
dotnet build tools/ZenithClientMod -c Release
./tools/publish-zenith-client-update.ps1 -OutputDirectory ./client-updates
```

Copy the hash-named ZIP to the server's `client-updates` directory first. Then place `latest.json` in the same directory using a rename so readers see the complete manifest. If building on the server, the script publishes the files in this order. Keep the previous ZIP available for downloads already in flight. The server reads this directory per request, so future mod releases take effect without rebuilding the launcher or restarting ZenithServer.

Check `https://<game-host>/api/launcher/mod` for the current manifest once the server is online. It contains the ZIP byte size and SHA-256. Treat the release directory as a software distribution path and grant write access only to release operators.

If `/api/launcher/config` returns `403` after switching to loopback HTTP, check the NGINX upstream and `X-Forwarded-Proto` header. If the launcher config reports `directApiSession: false`, check that the running server uses the current Compose file with `Zenith__Http__ReverseProxyTls`. If `modUpdatesEnabled` is `true` and the manifest returns `404`, check that `client-updates/latest.json` is in the app mount.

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

The PlayFab report call saves the reporter, target, timestamp, and comment. The operator can review reports and apply permanent or time-limited account bans. A ban ends active game connections and prevents that account from signing in or joining a realm. Use [launcher authentication](#public-server-for-the-windows-launcher) for a shared server with account bans. The local compatibility login accepts platform identifiers without verifying ownership.

Set `Zenith__OperatorToken` to a private random token in the server environment before starting it. Send `Authorization: Bearer <token>` to the server's HTTPS listener. The operator routes work directly on that listener when launcher authentication is enabled.

| Request | Purpose |
| --- | --- |
| `GET /api/operator/reports?status=pending` | List pending reports. Also accepts `resolved`, `dismissed`, or `all`. |
| `PUT /api/operator/reports/{reporterId}/{index}` | Review a report with `{"status":"resolved","note":"Reviewed"}` or use `dismissed`. Use the `ReporterId` and `Index` returned by the report list. |
| `PUT /api/operator/accounts/{id}/ban` | Ban by PlayFab ID with `{"reason":"Reason for the ban"}`. Include a future ISO 8601 `expiresAt` for a temporary ban. |
| `DELETE /api/operator/accounts/{id}/ban` | Lift the account ban. |

## Player nameplates and titles

Player nameplates use the saved character name and the account's public username. Spawn requests cannot replace either with client-supplied text. `CharacterCredentials` includes the VR platform for the stock platform icon and a public store display name for the client's platform-permission fallback. Platform permissions remain controlled by the client. `PlayerCharacter.PlayerRuntimePlatform` uses a separate device mapping: PCVR is `3`, while `0` means Quest 1. Invalid VR platform values are rejected. The character and avatar both carry the saved name, and remote players receive the guild and party reader components even when membership is empty.

Titles are unlocked per account and selected per character. They are stored with the account in either JSON or MySQL. The stock inventory title dropdown reads the unlocked titles from `PlayerAccountPersistence.Titles`; selecting an entry sends `PlayerWorldPersistence.SetTitle` (component `1151`, command `8`, string field `1`). An empty or null ID clears the title. The server rejects titles the account has not unlocked. The credentials title and colour update for players already present, and updated snapshots supply the same title to late joiners and after area changes or reconnecting. The unlocked title list and selected title ID remain owner-only.

Use the existing HTTPS operator authentication to grant, edit, inspect or revoke titles. These grants supply the available titles until gameplay rewards grant them; no official achievement catalogue is automatically unlocked.

| Request | Purpose |
| --- | --- |
| `GET /api/operator/accounts/{id}/titles` | List the account's unlocked titles, keyed by title ID. |
| `PUT /api/operator/accounts/{id}/titles/{titleId}` | Grant or edit a title with `{"title":"Explorer","description":"Explore the world","color":"#AABBCC"}`. Active players receive the change immediately. |
| `DELETE /api/operator/accounts/{id}/titles/{titleId}` | Revoke a title and clear it from characters that selected it. |

Title IDs accept 1–128 letters, digits, dots, underscores or hyphens. Title text accepts up to 80 characters and descriptions up to 500; markup and control characters are rejected. Colours may be empty, `#RRGGBB` or `#RRGGBBAA`.

```powershell
$headers = @{ Authorization = "Bearer $env:Zenith__OperatorToken" }
$title = @{ title = "Explorer"; description = "Explore the world"; color = "#AABBCC" } | ConvertTo-Json
Invoke-RestMethod -Method Put -Uri "https://localhost/api/operator/accounts/PLAYFAB_ID/titles/explorer" -Headers $headers -ContentType application/json -Body $title
```

Run `dotnet test server/ZenithServer.Tests -c Release` for platform mappings, title persistence and validation, and a real UDP replication scenario with an owner, another player, a late joiner and a reconnecting owner. The scenario checks title selection, clearing, editing, revocation, unauthorized commands, area visibility, and private-component filtering.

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

Wasteland Grove has three combat islands. The rotating Shifting Isles layouts have one to three combat islands. Each starts with its authored opening pack, then spawns up to ten reinforcements at its marked spawners. Reinforcements use a one-shot spawn effect. A dead reinforcement can be replaced after two seconds while the wave still has spawns available. Some islands roll for an optional miniboss when cleared. Set `Zenith:ZenFabric:IslandMinibossChance` to change the base chance, which defaults to 0.2.

After the combat islands, Threshold runs a skirmish or two soul collectors in sequence. Each public event has a 120-second countdown after its authored preamble. A Threshold or Pinnacle skirmish timeout clears the stage's enemies and souls and allows a retry. The successful Threshold clear spawns a chest. A clear after a Threshold timeout gives the minor chest under the local reward rules.

Wasteland Grove has a Pinnacle skirmish before the boss. The server rolls for shared Telos shards on eligible defeats and selects Avatar variant A, B, or C after the 20-second collector sequence. The selection uses 10 shards per tier in Shifting Isles and 60 in Wasteland Grove. Each successful roll credits one shard in Shifting Isles or five in Wasteland Grove under the local rules. The boss result spawns the matching chest, or a consolation chest on timeout, and opens the return portal to Neo City. Touch a chest to spawn a personal loot drop. Each character can redeem it once per run, and the loot saves to inventory when claimed.

The [finale data](../server/ZenithServer/ClientData/island_finales.json) uses the client's checkpoints, spawners, preambles, collectors, chest prefabs and positions, and portal positions. Shard credit and chest item pools use local rules. The original quest reward tables, Avatar health and attack behavior, and headset presentation still need verification.

The Trials of Telos arena uses the bundled Boss Rush sequence of two Fire Titans, two Nature Elementals, and Boulger. The next wave starts three seconds after the previous one is defeated.

The November 10 build 56557 capture gives level-200 max health of 80,000 for the Gnasher Berserker, 70,000 for the Gnasher Gunner, 1,800,000 for Ancient Aqueos and the Boulger miniboss, and 5,000,000 for the Fire Titan. The server uses those values and the bundled vulnerability ratios and stagger durations for the corresponding prefabs. Other enemy health values use local estimates. Enemy attack damage, player damage formulas and group scaling are still local approximations.

After combat defeat, players can move while downed and use the self-handshake to revive at their current position. Enemies ignore downed players and regain health when no living players remain in the arena. Falls through the map use the most recent checkpoint.

The build configuration enables the wrist HUD. When enemies enter a player's view, the server follows the initial snapshot with health and stagger updates for that player so the bars can initialize before combat.

### Enemy loot

Edit `Zenith:EnemyLoot` in `server/ZenithServer/appsettings.json` and restart the server. `RegularItems` and `BossItems` map exact client item IDs to relative weights. An item with weight `10` is ten times as likely to roll as one with weight `1` in the same pool. Set an item's weight to `0` to disable it, or set every weight in a pool to `0` to disable that pool. If a pool is omitted, the server uses the original four Desert drops for that pool.

`RegularDropEvery` defaults to `4`. The regular pool rolls on defeats 1, 5, 9, and so on within each encounter. Set it to `1` for every regular defeat or `0` to disable regular drops. Boss Rush bosses and optional island minibosses always use the boss pool. Each eligible player gets one personal roll at their character level.

The regular pool includes five Desert armor pieces and the Desert bow. The boss pool adds the Branded Reaper, Frozen Soul, Druidic Warrior, and Pirate armor sets. The named sets retain their client-defined rarity. Use the [build 56557 item catalog](data/item_catalog-56557.json) to find IDs. The server accepts visible armor that classless characters can equip in the five armor slots and the starter or Desert bow.

Gear drops carry armor, damage, and primary-stat rolls from the build 56557 item progression tables. A drop keeps the same rolls when claimed, moved or reloaded. Existing saved drops receive rolls from their item instance IDs. Starter gear uses the client's bundled base stats, and equipped bows contribute their damage to server-side arrows.

### Infinite Realms skill points

Characters earn one point per level after level 1 by default. The server calculates the total from saved XP, so existing characters receive the points for their current level. Set `Zenith:ZenFabric:SkillPointLevelInterval` to change the number of levels per point. Each rank costs one point. Rank reductions and resets refund the points on this server.

Open the skill tree from the forearm disc. **Fury** in the Base Arrow branch applies the stock five-rank ability-power bonus to the server's projectile damage calculation. **Tempestuous** reduces the 10-mana cost of Tempest Blades by 30%, 35%, 40%, 45%, or 50% and opens three elemental choices. Characters can invest in one elemental branch at a time. Mana-powered casts use the selected element in combat.

When mana is too low for a powered cast, Tempest Blades fires a weaker blade with the whiff sound. It deals half the normal cast's base damage and leaves mana regeneration running.

| Element | Follow-up perk |
| --- | --- |
| **Inferno Blades** | **Brutality** gives 10% ability power for 8 seconds after a Tempest Blade defeat, with a 15-second cooldown. |
| **Sparking Tempest Blades** | **Rampage** grants 5% ability power for 10 seconds per successful Tempest Blade hit, up to 20 independently timed stacks. |
| **Icy Blades** | **Ailment** gives a Tempest Blade hit a 60% chance to reduce the enemy's attack rate by 15% for 5 seconds. |

Each elemental branch also offers five ranks of **Longevity** alongside its perk. Each rank adds 0.5 seconds of projectile life and 5 metres of server hit range. Resetting Tempestuous also refunds its elemental branch and follow-up ranks. Resetting only the element keeps Tempestuous and lets the player switch branches.

**Triple Shot Arrows** costs one point after Fury rank 1 and adds the bow's secondary arrow mode. A normal release fires one arrow. A fully drawn release held for 2.5 seconds fires three arrows for one ammo. Each impact can damage nearby enemies. Charged hits also expose armor for eight seconds, increasing damage taken by 10% per stack up to five stacks under the server's local combat rules. Resetting Fury refunds and disables Triple Shot.

All purchased ranks save with the character. The implemented tree has room for 18 points.

Run `--character SkillProbe --skill-tree` with ZenithTestClient to check that a new character cannot spend points. On an isolated server, use a level 4 save at 24,000 XP with no ranks to exercise purchases, the Triple Shot unlock and refund, request replay, and mana cost. Run it again with that character to verify saved ranks. The `--challenges` scenario also checks projectile impacts against the current Fury rank.

## Neo City cosmetic kiosk

The wallet session, transaction start and cosmetic checkout commands support the 39 armor cosmetics in the build 56557 City Kiosk catalog. The server checks item IDs and prices against that catalog, saves purchases to the account and adds the items to the cosmetic bag. Ownership carries across characters and server restarts. Repeating a purchase keeps the existing item and balance.

Set `StartingZennies` under `Zenith` in `server/ZenithServer/appsettings.json` to change the starting balance, then restart the server. The default is 5,000. Saved balances take precedence after a purchase.

Characters can equip and unequip owned cosmetics in the five cosmetic equipment slots. Placement is saved per character and restored at login. Run `--character KioskTest --shop` with `ZenithTestClient` to check the wallet handshake, checkout, owned-item retry, and cosmetic equipment updates. This mode creates a classless character and purchases the Shin boots. On a fresh test account, set `Zenith:StartingZennies` to `1000` to also exercise the insufficient-funds response on a subsequent purchase. The kiosk UI and visible cosmetics still need a headset check.
