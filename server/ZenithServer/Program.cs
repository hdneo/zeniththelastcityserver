using System.Net;
using Zenith.Protocol.Net;
using ZenithServer;
using ZenithServer.Accounts;
using ZenithServer.Database;
using ZenithServer.World;
using ZenithServer.Http;
using ZenithServer.ZenFabric;

// =====================================================================================
//  ZenithServer – community server skeleton for "Zenith: The Last City" (Unity/IL2CPP client)
//
//  Services:
//   * HTTP/HTTPS : Skywave login, Nexus (realm list/join), PlayFab emulation, stubs
//   * UDP        : ZenFabric runtime (LiteNetLib 1.0, RSA+XOR handshake, SpatialOS-style ops)
//
//  Start:  dotnet run --project server/ZenithServer
//  Config: appsettings.json (section "Zenith")
// =====================================================================================

var builder = WebApplication.CreateBuilder(args);
// Local overrides (database password, capture paths) – not committed, see .gitignore.
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);
builder.Configuration.AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.Local.json"), optional: true, reloadOnChange: false);
builder.Configuration.AddEnvironmentVariables();
builder.Configuration.AddCommandLine(args);
var opts = builder.Configuration.GetSection("Zenith").Get<ServerOptions>() ?? new ServerOptions();
opts.DataDirectory = Path.GetFullPath(opts.DataDirectory);
Directory.CreateDirectory(opts.DataDirectory);

var ca = LocalCertificateAuthority.LoadOrCreate(string.IsNullOrWhiteSpace(opts.CertificateDirectory)
    ? Path.Combine(opts.DataDirectory, "certs")
    : Path.GetFullPath(opts.CertificateDirectory));

builder.Services.AddSingleton(opts);
builder.Services.AddSingleton(ca);
builder.Services.AddZenithDatabase(opts);
builder.Services.AddSingleton<AccountStore>();
builder.Services.AddSingleton<TemplateWorld>();
builder.Services.AddSingleton<HttpReplay>();
builder.Services.AddSingleton<IGameLogic, DefaultGameLogic>();
builder.Services.AddSingleton<ZenFabricRuntime>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ZenFabricRuntime>());
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = null);

builder.WebHost.ConfigureKestrel(k =>
{
    var ip = IPAddress.Parse(opts.Http.BindAddress);
    if (opts.Http.HttpPort > 0) k.Listen(ip, opts.Http.HttpPort);
    if (opts.Http.HttpsPort > 0)
        k.Listen(ip, opts.Http.HttpsPort, l => l.UseHttps(h =>
            h.ServerCertificateSelector = (_, sni) => ca.GetServerCertificate(sni ?? opts.PublicHost)));
});

var app = builder.Build();
var startLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("ZenithServer");
app.Services.EnsureZenithDatabase(startLog);
app.Services.GetRequiredService<TemplateWorld>().Load();
app.UseMiddleware<HttpLogging>();

GameApiEndpoints.Map(app);
PlayFabEndpoints.Map(app);

// Everything unknown: recorded response from the template capture if there is one,
// otherwise 200 + empty JSON (marked as not implemented in http.jsonl).
var httpReplay = app.Services.GetRequiredService<HttpReplay>();
app.MapFallback(async (HttpContext ctx) => await httpReplay.TryServe(ctx) ? Results.Empty : Results.Json(new { }));

app.Lifetime.ApplicationStarted.Register(() =>
{
    var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("ZenithServer");
    log.LogInformation("HTTP  : {Bind}:{Http} / HTTPS :{Https}", opts.Http.BindAddress, opts.Http.HttpPort, opts.Http.HttpsPort);
    log.LogInformation("Data  : {Dir}", opts.DataDirectory);
    log.LogInformation("Root CA for HTTPS (import it once yourself, see docs/04_Server_Addresses.md): {Cer}", ca.RootCerPath);
});

app.Run();
