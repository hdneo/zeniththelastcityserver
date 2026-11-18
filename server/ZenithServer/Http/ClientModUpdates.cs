namespace ZenithServer.Http;

internal static class ClientModUpdates
{
    public const string Route = "/api/launcher/mod";

    public static void Map(WebApplication app, string directory)
    {
        var root = Path.GetFullPath(directory);
        app.MapGet(Route, (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return Serve(Path.Combine(root, "latest.json"), "application/json", 1024);
        });
        app.MapGet(Route + "/{sha256}", (HttpContext ctx, string sha256) =>
        {
            if (sha256.Length != 64 || !sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                return Results.NotFound();

            var file = new FileInfo(Path.Combine(root, sha256 + ".zip"));
            if (!IsAvailable(file, 64 * 1024 * 1024)) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "public, max-age=86400, immutable";
            return Results.File(file.FullName, "application/zip");
        });
    }

    private static IResult Serve(string path, string contentType, int limit)
    {
        var file = new FileInfo(path);
        return IsAvailable(file, limit) ? Results.File(path, contentType) : Results.NotFound();
    }

    private static bool IsAvailable(FileInfo file, int limit) => file.Exists && file.Length > 0 && file.Length <= limit;
}
