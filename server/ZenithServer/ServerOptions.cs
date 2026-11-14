namespace ZenithServer;

public sealed class ServerOptions
{
    /// <summary>IP/host name clients can reach for UDP (ZenFabric). Written into the realm list.</summary>
    public string PublicHost { get; set; } = "127.0.0.1";

    /// <summary>Working directory for accounts, world snapshot, logs, certificates.</summary>
    public string DataDirectory { get; set; } = "data";

    /// <summary>
    /// Folder of the local certificate authority (zenith-local-ca.pfx). Empty = data/certs.
    /// Point it at the sniffer's "certs" folder to reuse the CA you already imported for the sniffer.
    /// </summary>
    public string CertificateDirectory { get; set; } = "";

    public HttpOptions Http { get; set; } = new();
    public ZenFabricOptions ZenFabric { get; set; } = new();
    public AuthOptions Auth { get; set; } = new();
    public DatabaseOptions Database { get; set; } = new();
    public WorldOptions World { get; set; } = new();
    public List<RealmOptions> Realms { get; set; } = [new()];

    /// <summary>PlayFab title ID of the client (production = 4BB7B).</summary>
    public string PlayFabTitleId { get; set; } = "4BB7B";

    /// <summary>Value for NoodleAuthResponse.projectId (from NoodleAuthConfig.ProjectID in the client).</summary>
    public string ProjectId { get; set; } = "beta_mexico_eight_889";
}

public sealed class HttpOptions
{
    public string BindAddress { get; set; } = "0.0.0.0";
    public int HttpPort { get; set; } = 80;
    /// <summary>0 = HTTPS off. Must be 443 for the hosts-file approach.</summary>
    public int HttpsPort { get; set; } = 443;
    /// <summary>Write request/response bodies to data/logs/http.jsonl.</summary>
    public bool LogBodies { get; set; } = true;
}

public sealed class ZenFabricOptions
{
    public int Port { get; set; } = 7777;
    public int DisconnectTimeoutMs { get; set; } = 30000;
    /// <summary>Write all ZenFabric payloads (decrypted) to data/logs/*.zfcap.</summary>
    public bool CapturePackets { get; set; } = true;
    /// <summary>Print every operation to the console (except ping/pong).</summary>
    public bool VerboseOps { get; set; } = true;
    /// <summary>Maximum number of remembered updates per component (for workers that join later).</summary>
    public int MaxUpdateLogPerComponent { get; set; } = 256;
    /// <summary>Worker flags sent via FlagUpdate after InitWorker.</summary>
    public Dictionary<string, string> WorkerFlags { get; set; } = new();
    /// <summary>Token an external UnityGameLogic worker can use to log in (empty = off).</summary>
    public string GameLogicWorkerToken { get; set; } = "";
    /// <summary>Spawn position for newly created player entities (placeholder).</summary>
    public double[] DefaultSpawn { get; set; } = [0, 0, 0];
}

public sealed class AuthOptions
{
    /// <summary>Create unknown platform users / logins automatically.</summary>
    public bool AutoRegister { get; set; } = true;
    /// <summary>Still allow ZenFabric connections with an unknown identity token (development).</summary>
    public bool AllowUnknownIdentityTokens { get; set; } = true;
}

public sealed class RealmOptions
{
    public string Id { get; set; } = "zenith-local-1";
    public string Name { get; set; } = "Zenith Local";
    public string Region { get; set; } = "EU";
    public string Status { get; set; } = "running";
    public float Load { get; set; } = 0.1f;
    /// <summary>Empty = use PublicHost / ZenFabric.Port.</summary>
    public string? WorkerHost { get; set; }
    public int? WorkerPort { get; set; }
    /// <summary>Shard tag the client filters for (live: "prod-build40").</summary>
    public string Tag { get; set; } = "prod-build40";
    /// <summary>Server version string shown to the client (live: "cs-56555--develop").</summary>
    public string Version { get; set; } = "cs-56555--develop";
}

public sealed class DatabaseOptions
{
    /// <summary>"Sqlite" (default, data/zenith.db) or "MySql" (MariaDB / MySQL).</summary>
    public string Provider { get; set; } = "Sqlite";
    /// <summary>Empty with Sqlite = data/zenith.db. MariaDB example: Server=localhost;Database=zenith;User=...;Password=...</summary>
    public string ConnectionString { get; set; } = "";
    /// <summary>MariaDB/MySQL only, e.g. "10.11-mariadb". Empty = detect on startup.</summary>
    public string ServerVersion { get; set; } = "";
}

/// <summary>
/// Test world built from a sniffer capture (see docs/06_Server.md, "Test world").
/// The server replays what the original server sent to the recording client: system entities, the
/// character list, the player entities and the world around the spawn point.
/// </summary>
public sealed class WorldOptions
{
    /// <summary>Capture folder (an exported sniffer capture with zenfabric.zfcap + http.jsonl). Empty = test world off.</summary>
    public string TemplateCapture { get; set; } = "";
    /// <summary>Session number inside the capture (1 = first connection).</summary>
    public int TemplateSession { get; set; } = 1;
    /// <summary>How many seconds of world traffic after the character spawn are replayed (NPCs, objects, ...).</summary>
    public int WorldSeconds { get; set; } = 20;
    /// <summary>Spawn at the last saved position instead of the recorded spawn point (experimental).</summary>
    public bool RestorePosition { get; set; } = false;
    /// <summary>Show other connected players to each other (experimental; everyone uses the recorded character).</summary>
    public bool ShowOtherPlayers { get; set; } = true;
    /// <summary>Answer unimplemented web requests with the responses recorded in the capture's http.jsonl.</summary>
    public bool ReplayHttp { get; set; } = true;
}
