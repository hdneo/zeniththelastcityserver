using System.Text.Json.Nodes;
using ZenithServer.Accounts;
using ZenithServer.Storage;
using static ZenithServer.Http.GameApiEndpoints;

namespace ZenithServer.Http;

internal static class ClientBootstrapEndpoints
{
    internal static IEnumerable<NewsArticle> PublishedNews(IGameStorage storage)
    {
        var now = DateTimeOffset.UtcNow;
        return storage.LoadNews().Where(article => article.Time <= now)
            .OrderByDescending(article => article.Time).ThenBy(article => article.Id);
    }

    public static void Map(WebApplication app)
    {
        var store = app.Services.GetRequiredService<AccountStore>();
        var storage = app.Services.GetRequiredService<IGameStorage>();
        var clientData = Path.Combine(AppContext.BaseDirectory, "ClientData");

        void MapClientData(string route, string fileName)
        {
            var json = File.ReadAllText(Path.Combine(clientData, fileName));
            app.MapGet(route, (HttpContext ctx) =>
            {
                ctx.Items["zenith.handled"] = true;
                return Results.Text(json, "application/json");
            });
        }

        MapClientData("/api/build/56557", "build-56557.json");
        MapClientData("/api/tiny-content/prod/level_stats/public", "level_stats.json");
        MapClientData("/api/tiny-content/prod/level/public", "level.json");
        app.MapGet("/api/tiny-content/prod/reimagined_city_signage/public", (HttpContext ctx) => Ok(ctx, new
        {
            motd = "Adventures are available behind each gate.",
            ironGate = new { contentName = "Wasteland Grove", contentType = "Adventure" },
            silverGate = new { contentName = "Trials of Telos", contentType = "Boss Rush" },
            pandowlGate = new { contentName = "Shifting Isles", contentType = "Daily Session" },
        }));
        app.MapGet("/builds/ptr_meta_data.json", (HttpContext ctx) => Ok(ctx, new { }));
        app.MapGet("/api/news/{environment}", (HttpContext ctx) => Ok(ctx, PublishedNews(storage)
            .Select(article => new { time = article.Time.UtcDateTime, title = article.Title, content = article.Content })));
        app.MapGet("/api/experiment/prod/client-list", (HttpContext ctx) => Ok(ctx, new Dictionary<string, bool>()));

        Account? GetAccount(HttpContext ctx)
        {
            if (LauncherAccess.GetAccount(ctx) is { } launcherAccount)
                return launcherAccount;
            var session = store.Resolve(ctx.Request.Headers.Authorization.ToString());
            return session is null ? null : store.FindById(session.PlayFabId);
        }

        app.MapGet("/api/account/prod/relations", (HttpContext ctx) =>
        {
            ctx.Items["zenith.handled"] = true;
            ctx.Response.Headers.CacheControl = "no-store";
            var account = GetAccount(ctx);
            return account is null || AccountStore.IsBanned(account)
                ? Results.Unauthorized() : Ok(ctx, store.ReadRelations(account));
        });

        app.MapGet("/api/account/prod/preferences", (HttpContext ctx) =>
        {
            var account = GetAccount(ctx);
            return Ok(ctx, account is null ? new JsonObject() : store.ReadPreferences(account));
        });

        app.MapPost("/api/account/prod/preferences", async (HttpContext ctx) =>
        {
            var account = GetAccount(ctx);
            if (account is null) return Results.Unauthorized();

            var preferences = await ReadJson(ctx.Request);
            store.Update(account, a =>
            {
                foreach (var (key, value) in preferences)
                    a.Preferences[key] = value?.DeepClone();
            });
            return Ok(ctx, new { });
        });
    }
}
