namespace ZenithServer;

public sealed class ServerOptions
{
    /// <summary>IP/host name clients can reach for UDP (ZenFabric). Written into the realm list.</summary>
    public string PublicHost { get; set; } = "127.0.0.1";

    /// <summary>Working directory for accounts, world snapshot, logs, certificates.</summary>
    public string DataDirectory { get; set; } = "data";

    /// <summary>Also write server logs to dated files under the data directory.</summary>
    public bool LogToFile { get; set; }

    /// <summary>Directory containing the published Windows client mod releases.</summary>
    public string? ClientUpdatesDirectory { get; set; }

    public HttpOptions Http { get; set; } = new();
    public ZenFabricOptions ZenFabric { get; set; } = new();
    public AuthOptions Auth { get; set; } = new();
    public VoiceOptions Voice { get; set; } = new();
    public List<RealmOptions> Realms { get; set; } = [new()];

    /// <summary>PlayFab title ID of the client (production = 4BB7B).</summary>
    public string PlayFabTitleId { get; set; } = "4BB7B";

    /// <summary>Value for NoodleAuthResponse.projectId (from NoodleAuthConfig.ProjectID in the client).</summary>
    public string ProjectId { get; set; } = "beta_mexico_eight_889";

    /// <summary>One-time local balance for the Neo City cosmetic kiosk.</summary>
    public int StartingZennies { get; set; } = 5000;
}

public sealed class EnemyLootOptions
{
    /// <summary>Interval between regular drops, starting on the first defeat. Zero disables regular drops.</summary>
    public int RegularDropEvery { get; set; } = 4;
    public Dictionary<string, int>? RegularItems { get; set; }
    public Dictionary<string, int>? BossItems { get; set; }
}

public sealed class HttpOptions
{
    public string BindAddress { get; set; } = "0.0.0.0";
    public int HttpPort { get; set; } = 80;
    /// <summary>0 = HTTPS off. Must be 443 for the hosts-file approach.</summary>
    public int HttpsPort { get; set; } = 443;
    /// <summary>Serve loopback HTTP behind a same-host TLS reverse proxy and authenticate game requests by session.</summary>
    public bool ReverseProxyTls { get; set; }
    /// <summary>Optional PFX for clients that use an operator-owned API hostname.</summary>
    public string? PublicCertificatePath { get; set; }
    public string? PublicCertificatePassword { get; set; }
    /// <summary>Write request/response bodies to data/logs/http.jsonl.</summary>
    public bool LogBodies { get; set; } = true;
}

public sealed class VoiceOptions
{
    public string? Url { get; set; }
    public string? ApiKey { get; set; }
    public string? ApiSecret { get; set; }
}

public sealed class ZenFabricOptions
{
    public string BindAddress { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 7777;
    public int DisconnectTimeoutMs { get; set; } = 30000;
    /// <summary>Write decrypted ZenFabric packets to data/logs/*.zfcap. Launcher mode records selected gameplay operations.</summary>
    public bool CapturePackets { get; set; }
    /// <summary>Print every operation to the console (except ping/pong).</summary>
    public bool VerboseOps { get; set; }
    /// <summary>Maximum number of remembered updates per component (for workers that join later).</summary>
    public int MaxUpdateLogPerComponent { get; set; } = 256;
    /// <summary>Worker flags sent via FlagUpdate after InitWorker.</summary>
    public Dictionary<string, string> WorkerFlags { get; set; } = new() { ["synced"] = "1" };
    /// <summary>Token an external UnityGameLogic worker can use to log in (empty = off).</summary>
    public string GameLogicWorkerToken { get; set; } = "";
    /// <summary>Spawn position for newly created player entities (placeholder).</summary>
    public double[] DefaultSpawn { get; set; } = [0, 0, 0];
    /// <summary>Overrides the default initial character position for either game mode.</summary>
    public float[] CharacterSpawn { get; set; } = [];
    /// <summary>Base chance (0 to 1) for a cleared combat island to spawn an optional miniboss.</summary>
    public double IslandMinibossChance { get; set; } = 0.2;
    /// <summary>Pins a supported Shifting Isles layout for repeatable runs.</summary>
    public int? ShiftingIslesLayout { get; set; }
    /// <summary>Infinite Realms levels earned after level 1 per skill point.</summary>
    public int SkillPointLevelInterval { get; set; } = 1;
}

public sealed class AuthOptions
{
    /// <summary>Require launcher authentication for game traffic over the existing HTTPS listener.</summary>
    public bool RequireLauncherSignIn { get; set; }
    /// <summary>Create unknown platform users / logins automatically.</summary>
    public bool AutoRegister { get; set; } = true;
    /// <summary>Still allow ZenFabric connections with an unknown identity token (development).</summary>
    public bool AllowUnknownIdentityTokens { get; set; } = true;
}

public sealed class RealmOptions
{
    public string Id { get; set; } = "zenith-local-1";
    public string Name { get; set; } = "Zenith Local";
    public string Region { get; set; } = "eu";
    public string Status { get; set; } = "running";
    public float Load { get; set; } = 0.1f;
    public string[] Tags { get; set; } = ["4BB7B", "prod-build40", "prod-build40_rei"];
    public string Version { get; set; } = "cs-56555--develop";
    /// <summary>Empty = use PublicHost / ZenFabric.Port.</summary>
    public string? WorkerHost { get; set; }
    public int? WorkerPort { get; set; }
}
