using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Zenith.Protocol.Net;
using ZenithServer;
using ZenithServer.Accounts;
using ZenithServer.Http;
using ZenithServer.Storage;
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
var opts = builder.Configuration.GetSection("Zenith").Get<ServerOptions>() ?? new ServerOptions();
if (opts.ZenFabric.SkillPointLevelInterval < 1)
    throw new InvalidOperationException("Zenith:ZenFabric:SkillPointLevelInterval must be at least 1.");
var httpAddress = IPAddress.Parse(opts.Http.BindAddress);
// Older configurations enabled launcher authentication by setting a separate relay port.
if (builder.Configuration["Zenith:Auth:RequireLauncherSignIn"] is null &&
    builder.Configuration.GetValue<int>("Zenith:Auth:LauncherRelayPort") > 0)
    opts.Auth.RequireLauncherSignIn = true;

var reverseProxyTls = opts.Http.ReverseProxyTls;
if (reverseProxyTls && (!IPAddress.IsLoopback(httpAddress) || opts.Http.HttpPort <= 0 || !opts.Auth.RequireLauncherSignIn))
    throw new InvalidOperationException("Reverse proxy TLS requires a loopback HTTP listener and launcher sign-in.");

LauncherAccess? launcherAccess = null;
if (opts.Auth.RequireLauncherSignIn)
{
    if (!reverseProxyTls && opts.Http.HttpsPort <= 0)
        throw new InvalidOperationException("Launcher access needs HTTPS.");

    launcherAccess = new LauncherAccess(reverseProxyTls ? null : new IPEndPoint(httpAddress, opts.Http.HttpsPort));
    opts.Auth.AllowUnknownIdentityTokens = false;
    opts.Http.LogBodies = false;
    builder.Services.AddMemoryCache();
    builder.Services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.AddPolicy("launcher-sign-in", ctx => RateLimitPartition.GetFixedWindowLimiter(
            ctx.Connection.RemoteIpAddress, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 8,
                Window = TimeSpan.FromMinutes(1),
            }));
        options.AddPolicy("launcher-registration", ctx => RateLimitPartition.GetFixedWindowLimiter(
            ctx.Connection.RemoteIpAddress, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(1),
            }));
    });
}
var lootOptions = builder.Configuration.GetSection("Zenith:EnemyLoot")
    .Get<EnemyLootOptions>(binding => binding.ErrorOnUnknownConfiguration = true) ?? new();
opts.DataDirectory = Path.GetFullPath(opts.DataDirectory);
Directory.CreateDirectory(opts.DataDirectory);
if (opts.LogToFile)
    builder.Services.AddSingleton<ILoggerProvider>(_ => new ServerFileLogger(Path.Combine(opts.DataDirectory, "logs")));

var publicCertificateChain = new X509Certificate2Collection();
var usePublicCertificate = !reverseProxyTls && !string.IsNullOrWhiteSpace(opts.Http.PublicCertificatePath);
if (usePublicCertificate)
    publicCertificateChain.Import(opts.Http.PublicCertificatePath!, opts.Http.PublicCertificatePassword, X509KeyStorageFlags.DefaultKeySet);
var publicCertificate = publicCertificateChain.SingleOrDefault(certificate => certificate.HasPrivateKey);
if (usePublicCertificate && (publicCertificate is null || launcherAccess is null))
    throw new InvalidOperationException("Public API TLS needs a certificate with a private key and launcher sign-in.");
if (publicCertificate is not null)
{
    if (publicCertificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(extension => extension.CertificateAuthority))
        throw new InvalidOperationException("Zenith:Http:PublicCertificatePath points to a CA certificate. Use the public hostname's server certificate and its private key.");

    publicCertificateChain.Remove(publicCertificate);
}
var ca = !reverseProxyTls && publicCertificate is null
    ? LocalCertificateAuthority.LoadOrCreate(Path.Combine(opts.DataDirectory, "certs")) : null;
var voice = VoiceEndpoints.Create(opts.Voice, launcherAccess is not null);
var jsonStorage = new JsonGameStorage(opts.DataDirectory);
var mysqlConnection = builder.Configuration.GetConnectionString("ZenithMySql");

builder.Services.AddSingleton(opts);
builder.Services.AddSingleton(lootOptions);
builder.Services.AddSingleton(TimeProvider.System);
if (ca is not null) builder.Services.AddSingleton(ca);
builder.Services.AddSingleton<IGameStorage>(services => string.IsNullOrWhiteSpace(mysqlConnection)
    ? jsonStorage
    : new MySqlGameStorage(mysqlConnection, jsonStorage, services.GetRequiredService<ILogger<MySqlGameStorage>>()));
builder.Services.AddSingleton<AccountStore>();
builder.Services.AddSingleton<CharacterCommands>();
builder.Services.AddSingleton<IGameLogic, DefaultGameLogic>();
builder.Services.AddSingleton<ZenFabricRuntime>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ZenFabricRuntime>());
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = null);

builder.WebHost.ConfigureKestrel(k =>
{
    if (opts.Http.HttpPort > 0) k.Listen(httpAddress, opts.Http.HttpPort);
    if (!reverseProxyTls && opts.Http.HttpsPort > 0)
        k.Listen(httpAddress, opts.Http.HttpsPort, l =>
        {
            if (publicCertificate is not null)
                l.UseHttps(h =>
                {
                    h.ServerCertificate = publicCertificate;
                    h.ServerCertificateChain = publicCertificateChain;
                });
            else
                l.UseHttps(h => h.ServerCertificateSelector = (_, sni) =>
                    ca!.GetServerCertificate(string.IsNullOrWhiteSpace(sni) ? opts.PublicHost : sni));
            launcherAccess?.AttachIdentity(l);
        });
});

var app = builder.Build();
if (reverseProxyTls)
    app.UseForwardedHeaders(new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
        ForwardLimit = 1,
    });
if (launcherAccess is null)
    app.UseWhen(ctx => !ctx.Request.Path.StartsWithSegments(OperatorEndpoints.Path), branch => branch.UseMiddleware<HttpLogging>());
else
{
    var usePublicApi = reverseProxyTls || publicCertificate is not null;
    var modUpdatesEnabled = usePublicApi && !string.IsNullOrWhiteSpace(opts.ClientUpdatesDirectory);
    launcherAccess.Map(app, usePublicApi, voiceEnabled: voice is not null, modUpdatesEnabled);
    if (modUpdatesEnabled)
        ClientModUpdates.Map(app, opts.ClientUpdatesDirectory!);
    app.UseWhen(ctx => LauncherAccess.GetAccount(ctx) is not null &&
        !ctx.Request.Path.StartsWithSegments(OperatorEndpoints.Path) &&
        !ctx.Request.Path.Equals(VoiceEndpoints.TokenPath, StringComparison.OrdinalIgnoreCase),
        branch => branch.UseMiddleware<HttpLogging>());
}

GameApiEndpoints.Map(app);
ClientBootstrapEndpoints.Map(app);
PlayFabEndpoints.Map(app);
OperatorEndpoints.Map(app);
voice?.Map(app);
if (ca is not null)
{
    var rootCertificate = ca.Root.Export(X509ContentType.Cert);
    app.MapGet(LauncherAccess.CertificatePath, (HttpContext ctx) => ctx.Request.IsHttps
        ? Results.File(rootCertificate, "application/pkix-cert", "zenith-local-ca.cer")
        : Results.StatusCode(StatusCodes.Status403Forbidden));
}

// Everything unknown: 200 + empty JSON, marked as not implemented in http.jsonl.
app.MapFallback((HttpContext ctx) => Results.Json(new { }));

app.Lifetime.ApplicationStarted.Register(() =>
{
    var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("ZenithServer");
    log.LogInformation("HTTP  : {Bind}:{Http} / HTTPS :{Https}", opts.Http.BindAddress, opts.Http.HttpPort,
        reverseProxyTls ? 0 : opts.Http.HttpsPort);
    log.LogInformation("Data  : {Dir}", opts.DataDirectory);
    log.LogInformation("Game storage: {Backend}", string.IsNullOrWhiteSpace(mysqlConnection) ? "JSON files" : "MySQL");
    foreach (var article in ClientBootstrapEndpoints.PublishedNews(app.Services.GetRequiredService<IGameStorage>()))
        log.LogInformation("News: {Title}", article.Title.ReplaceLineEndings(" "));
    if (ca is not null)
        log.LogInformation("Root CA for HTTPS (import it once yourself, see docs/04_Server_Addresses.md): {Cer}", ca.RootCerPath);
});

app.Run();
