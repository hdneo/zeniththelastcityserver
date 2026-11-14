using System.Text.Json;
using System.Text.Json.Nodes;
using ZenithServer.Accounts;

namespace ZenithServer.Http;

/// <summary>
/// Skywave (login) + Nexus/Noodle (realm list, join) + Miso (matchmaking) + stubs.
/// Paths/field names reconstructed from the client, see docs/03_HTTP_APIs.md.
/// </summary>
public static class GameApiEndpoints
{
    public static async Task<JsonObject> ReadJson(HttpRequest req)
    {
        try
        {
            if ((req.ContentLength ?? 0) == 0 && !req.Body.CanSeek) return new JsonObject();
            req.Body.Position = 0;
            var node = await JsonNode.ParseAsync(req.Body);
            return node as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    private static string? Str(JsonObject o, string key) =>
        o.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : v?.ToString();

    private static IResult Ok(HttpContext ctx, object body)
    {
        ctx.Items["zenith.handled"] = true;
        return Results.Json(body);
    }

    public static void Map(WebApplication app)
    {
        var opts = app.Services.GetRequiredService<ServerOptions>();
        var store = app.Services.GetRequiredService<AccountStore>();
        var replay = app.Services.GetRequiredService<ZenithServer.World.HttpReplay>();
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("GameApi");

        // ------------------------------------------------------------------
        // Skywave  (ReleaseConfiguration.AuthSkywaveURL = https://skywave.zenithmmo.com/api/game)
        //   Header: Authorization: Bearer be4ba5c7-4314-48c6-8b97-9991cae08c51 (hard-coded in the client)
        // ------------------------------------------------------------------
        Account? FindOrCreatePlatform(JsonObject b, bool create)
        {
            var userId = Str(b, "user_id") ?? Str(b, "code") ?? "anonymous";
            var acc = store.FindByPlatformUser(userId);
            if (acc is null && create && opts.Auth.AutoRegister)
                acc = store.Create(Str(b, "username") ?? $"Rift{userId[^Math.Min(4, userId.Length)..]}", userId, Str(b, "email"), Str(b, "password"));
            return acc;
        }

        object AuthResponse(Account a)
        {
            var s = store.CreateSession(a);
            return new
            {
                success = true,
                sessionTicket = s.SessionTicket,
                authToken = s.AuthToken,
                sessionID = s.SessionId,
                playFabId = a.PlayFabId,
                username = a.Username,
                errorCode = 0,
                message = "",
            };
        }

        object Fail(string msg, int code = 1) => new { success = false, sessionTicket = "", authToken = "", sessionID = "", playFabId = "", username = "", errorCode = code, message = msg };

        var sky = app.MapGroup("/api/game");
        // Oculus version: ...rift, Steam version: ...steam (from captures: checksteam/loginsteam)
        void MapPlatform(string name, Delegate handler)
        {
            foreach (var platform in new[] { "rift", "steam" })
                sky.MapMethods($"/{name}{platform}", ["GET", "POST"], handler);
        }

        // CheckResponse { success, hasAccount, errorCode, message, email, username, isPTR }
        MapPlatform("check", async (HttpContext ctx) =>
        {
            var b = await ReadJson(ctx.Request);
            var acc = FindOrCreatePlatform(b, create: true);
            return Ok(ctx, new
            {
                success = true,
                hasAccount = acc is not null,
                errorCode = 0,
                message = "",
                email = acc?.Email ?? "",
                username = acc?.Username ?? "",
                isPTR = false,
            });
        });

        // TokenRequest { code, user_id, version, ps5 } -> AuthResponse
        MapPlatform("login", async (HttpContext ctx) =>
        {
            var b = await ReadJson(ctx.Request);
            var acc = FindOrCreatePlatform(b, create: true);
            return Ok(ctx, acc is null ? Fail("No account for this platform user") : AuthResponse(acc));
        });

        // RegisterRequest { code, user_id, email, username, password, referrer, ps5 } -> AuthResponse
        MapPlatform("register", async (HttpContext ctx) =>
        {
            var b = await ReadJson(ctx.Request);
            var userId = Str(b, "user_id") ?? AccountStore.NewToken(6);
            var acc = store.FindByPlatformUser(userId)
                      ?? store.Create(Str(b, "username") ?? "Player", userId, Str(b, "email"), Str(b, "password"));
            return Ok(ctx, AuthResponse(acc));
        });

        // LoginRequest { username, password, version } -> AuthResponse
        sky.MapMethods("/login", ["GET", "POST"], async (HttpContext ctx) =>
        {
            var b = await ReadJson(ctx.Request);
            var user = Str(b, "username") ?? "";
            var pass = Str(b, "password") ?? "";
            var acc = store.FindByUsername(user);
            if (acc is null && opts.Auth.AutoRegister) acc = store.Create(user, null, null, pass);
            if (acc is null) return Ok(ctx, Fail("Unknown user"));
            if (acc.PasswordHash is not null && !AccountStore.VerifyPassword(pass, acc.PasswordHash)) return Ok(ctx, Fail("Wrong password", 2));
            return Ok(ctx, AuthResponse(acc));
        });

        // LinkRequest { code, sessionTicket, user_id, ps5 } -> LinkResponse
        MapPlatform("link", async (HttpContext ctx) =>
        {
            var b = await ReadJson(ctx.Request);
            var s = store.Resolve(Str(b, "sessionTicket"));
            var acc = s is null ? null : store.FindById(s.PlayFabId);
            if (acc is not null) store.Update(acc, a => a.PlatformUserId = Str(b, "user_id") ?? a.PlatformUserId);
            return Ok(ctx, new { success = acc is not null, message = "", errorCode = 0, linkedToPlatform = "Oculus", linkedToPlatformID = Str(b, "user_id") ?? "" });
        });

        sky.MapMethods("/updateemail", ["GET", "POST"], async (HttpContext ctx) =>
        {
            var b = await ReadJson(ctx.Request);
            var s = store.Resolve(Str(b, "sessionTicket"));
            var acc = s is null ? null : store.FindById(s.PlayFabId);
            if (acc is not null) store.Update(acc, a => a.Email = Str(b, "email"));
            return Ok(ctx, new { success = acc is not null, message = "", errorCode = 0 });
        });

        sky.MapMethods("/joinPTR", ["GET", "POST"], (HttpContext ctx) => Ok(ctx, new { success = false, message = "PTR not available", errorCode = 1 }));

        // ------------------------------------------------------------------
        // Nexus / Noodle  (ReleaseConfiguration.AuthConfigURL = https://nexus.zenithmmo.com)
        // ------------------------------------------------------------------

        // AuthClientSkywave.ServiceStatusData { message, loginEnabled }  (NoodleAuthConfig.serverNewsURL)
        app.MapGet("/api/status", (HttpContext ctx) => Ok(ctx, new { message = "", loginEnabled = true }));

        // Dictionary<string, DeploymentInfo | RealmListEntry>
        //   live: { name, region, workerHost, workerPort, load, tags: ["4BB7B", "prod-build40"], version }
        //   The client asks /api/realm/list/<shard tag> (e.g. prod-build40) for normal shards and
        //   /api/realm/list for Infinite Realms – we return our realm(s) for both.
        IResult RealmList(HttpContext ctx, string? tag)
        {
            var dict = new Dictionary<string, object>();
            foreach (var r in opts.Realms)
            {
                dict[r.Id] = new
                {
                    id = r.Id,
                    name = r.Name,
                    region = r.Region,
                    status = r.Status,
                    load = r.Load,
                    workerHost = r.WorkerHost ?? opts.PublicHost,
                    workerPort = r.WorkerPort ?? opts.ZenFabric.Port,
                    tags = new[] { opts.PlayFabTitleId, tag ?? r.Tag },
                    version = r.Version,
                };
            }
            return Ok(ctx, dict);
        }
        app.MapMethods("/api/realm/list", ["GET", "POST"], (HttpContext ctx) => RealmList(ctx, null));
        app.MapMethods("/api/realm/list/{tag}", ["GET", "POST"], (HttpContext ctx, string tag) => RealmList(ctx, tag));

        // Account preferences (shard, character, comfort settings). The client always POSTs the complete object.
        app.MapGet("/api/account/{env}/preferences", async (HttpContext ctx, string env) =>
        {
            var acc = AccountFromBearer(ctx);
            if (acc?.PreferencesJson is { Length: > 0 } json)
            {
                ctx.Items["zenith.handled"] = true;
                return Results.Text(json, "application/json; charset=utf-8");
            }
            // nothing stored yet: recorded preferences from the template capture, else empty
            return await replay.TryServe(ctx) ? Results.Empty : Ok(ctx, new { });
        });
        app.MapPost("/api/account/{env}/preferences", async (HttpContext ctx, string env) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync();
            var acc = AccountFromBearer(ctx);
            if (acc is not null && body.TrimStart().StartsWith('{')) store.Update(acc, a => a.PreferencesJson = body);
            return Ok(ctx, new { });
        });

        Account? AccountFromBearer(HttpContext ctx)
        {
            var s = store.Resolve(ctx.Request.Headers.Authorization.ToString());
            return s is null ? null : store.FindById(s.PlayFabId);
        }

        // NoodleAuthZeuzRequest { projectId, playFabId, deploymentId, titleId, token } -> NoodleAuthResponse
        app.MapMethods("/api/realm/join", ["POST", "GET"], async (HttpContext ctx) =>
        {
            var b = await ReadJson(ctx.Request);
            var playFabId = Str(b, "playFabId");
            var token = Str(b, "token") ?? ctx.Request.Headers.Authorization.ToString();
            var s = store.Resolve(token, playFabId);
            if (s is null)
            {
                if (!opts.Auth.AllowUnknownIdentityTokens)
                    return Results.Json(new { error = "unknown session" }, statusCode: 401);
                var acc = (playFabId is null ? null : store.FindById(playFabId)) ?? store.Create("Guest", null);
                s = store.CreateSession(acc);
            }
            var deployment = Str(b, "deploymentId") ?? opts.Realms.FirstOrDefault()?.Id ?? "zenith-local-1";
            store.IssueJoinTokens(s, deployment);
            log.LogInformation("Realm join: {PlayFabId} -> {Deployment}", s.PlayFabId, deployment);
            return Ok(ctx, new
            {
                projectId = opts.ProjectId,
                playFabId = s.PlayFabId,
                queuePosition = 0,
                spatialPlayerIdentityToken = s.IdentityToken,
                spatialLoginToken = s.JoinToken,
                joinToken = s.JoinToken,
                identityToken = s.IdentityToken,
            });
        });

        // ------------------------------------------------------------------
        // Miso matchmaking (ReleaseConfiguration.MisoURL) – stubs only.
        // ------------------------------------------------------------------
        app.MapMethods("/api/matchmaking/{action}", ["GET", "POST"], (HttpContext ctx, string action) =>
            Ok(ctx, new { success = false, message = "matchmaking not implemented", action }));
        app.MapMethods("/api/deployment/{action}", ["GET", "POST"], (HttpContext ctx, string action) =>
            Ok(ctx, new { instances = Array.Empty<object>() }));

        // Version check (level1: https://ramenvr.sfo3.digitaloceanspaces.com/builds/client_versions.json)
        app.MapGet("/builds/client_versions.json", (HttpContext ctx) =>
        {
            var file = Path.Combine(opts.DataDirectory, "client_versions.json");
            ctx.Items["zenith.handled"] = File.Exists(file);
            return File.Exists(file) ? Results.Text(File.ReadAllText(file), "application/json") : Results.Json(new { });
        });
    }
}
