using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using ZenithServer.Accounts;
using ZenithServer.Storage;
using ZenithServer.ZenFabric;

namespace ZenithServer.Http;

internal static class OperatorEndpoints
{
    public const string Path = "/api/operator";

    public static void Map(WebApplication app)
    {
        var token = app.Configuration["Zenith:OperatorToken"];
        var expected = string.IsNullOrWhiteSpace(token) ? null : Hash("Bearer " + token);
        app.Use(async (http, next) =>
        {
            if (!http.Request.Path.StartsWithSegments(Path))
            {
                await next(http);
                return;
            }
            http.Items["zenith.handled"] = true;
            http.Response.Headers.CacheControl = "no-store";
            if (expected is null) http.Response.StatusCode = 404;
            else if (!http.Request.IsHttps) http.Response.StatusCode = 403;
            else if (!CryptographicOperations.FixedTimeEquals(expected, Hash(http.Request.Headers.Authorization.ToString())))
                http.Response.StatusCode = 401;
            else await next(http);
        });
        if (expected is null) return;

        var routes = app.MapGroup(Path);
        routes.MapFallback("/{**path}", () => Results.NotFound());

        routes.MapGet("/news", (IGameStorage storage) => Results.Json(
            storage.LoadNews().OrderByDescending(article => article.Time).ThenBy(article => article.Id)));
        routes.MapPost("/news", [RequestSizeLimit(65536)] (IGameStorage storage, NewsDraft draft) =>
        {
            var title = draft.Title?.Trim();
            var content = draft.Content?.Trim();
            if (string.IsNullOrEmpty(title) || title.Length > 200 ||
                string.IsNullOrEmpty(content) || content.Length > 10000)
                return Results.BadRequest(new { error = "Enter a title of up to 200 characters and content of up to 10,000 characters" });
            var time = (draft.Time ?? DateTimeOffset.UtcNow).ToUniversalTime();
            if (time.Year < 1000) return Results.BadRequest(new { error = "Invalid publication date" });
            var article = new NewsArticle(Guid.NewGuid(), time, title, content);
            storage.PublishNews(article);
            return Results.Json(article, statusCode: StatusCodes.Status201Created);
        });
        routes.MapDelete("/news/{id:guid}", (IGameStorage storage, Guid id) =>
            storage.DeleteNews(id) ? Results.NoContent() : Results.NotFound());

        routes.MapGet("/reports", (AccountStore accounts, string? status) =>
        {
            status ??= "pending";
            return status is "pending" or "resolved" or "dismissed" or "all"
                ? Results.Json(accounts.ListReports(status))
                : Results.BadRequest(new { error = "Invalid report status" });
        });
        routes.MapPut("/reports/{reporterId}/{index:int}", [RequestSizeLimit(8192)]
            (AccountStore accounts, string reporterId, int index, ReportReview review) =>
        {
            if (review.Status is not ("resolved" or "dismissed") || review.Note?.Length > 2000)
                return Results.BadRequest(new { error = "Use resolved or dismissed and a note of up to 2,000 characters" });
            return accounts.ReviewReport(reporterId, index, review.Status, review.Note)
                ? Results.NoContent() : Results.NotFound();
        });
        routes.MapPut("/accounts/{id}/ban", [RequestSizeLimit(8192)]
            (AccountStore accounts, ZenFabricRuntime runtime, string id, BanRequest request) =>
        {
            var reason = request.Reason?.Trim();
            if (string.IsNullOrEmpty(reason) || reason.Length > 2000 || request.ExpiresAt <= DateTimeOffset.UtcNow)
                return Results.BadRequest(new { error = "Enter a reason and, for a temporary ban, a future expiry" });
            if (accounts.FindById(id) is not { } account) return Results.NotFound();
            accounts.Update(account, a => a.Ban = new(reason, request.ExpiresAt));
            runtime.Post(() => runtime.DisconnectBannedAccount(account.PlayFabId));
            return Results.NoContent();
        });
        routes.MapDelete("/accounts/{id}/ban", (AccountStore accounts, string id) =>
        {
            if (accounts.FindById(id) is not { } account) return Results.NotFound();
            accounts.Update(account, a => a.Ban = null);
            return Results.NoContent();
        });

        routes.MapGet("/accounts/{id}/titles", (AccountStore accounts, string id) =>
            accounts.FindById(id) is { } account ? Results.Json(accounts.ReadTitles(account)) : Results.NotFound());
        routes.MapPut("/accounts/{id}/titles/{titleId}", [RequestSizeLimit(8192)]
            (AccountStore accounts, CharacterCommands characters, ZenFabricRuntime runtime, string id, string titleId, TitleDraft draft) =>
        {
            var title = new PlayerTitle(draft.Title?.Trim() ?? "", draft.Description?.Trim() ?? "", draft.Color?.Trim() ?? "");
            if (!PlayerTitle.IsValidId(titleId) || !title.IsValid)
                return Results.BadRequest(new { error = "Use a title ID of up to 128 letters, digits, dots, underscores or hyphens; plain title text (80 characters), description (500), and optional #RRGGBB or #RRGGBBAA color" });
            if (accounts.FindById(id) is not { } account) return Results.NotFound();
            accounts.GrantTitle(account, titleId, title);
            runtime.Post(() => characters.RefreshTitles(runtime, account.PlayFabId));
            return Results.NoContent();
        });
        routes.MapDelete("/accounts/{id}/titles/{titleId}",
            (AccountStore accounts, CharacterCommands characters, ZenFabricRuntime runtime, string id, string titleId) =>
        {
            if (accounts.FindById(id) is not { } account) return Results.NotFound();
            accounts.RevokeTitle(account, titleId);
            runtime.Post(() => characters.RefreshTitles(runtime, account.PlayFabId));
            return Results.NoContent();
        });
    }

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));

    private sealed record NewsDraft(string? Title, string? Content, DateTimeOffset? Time);
    private sealed record ReportReview(string? Status, string? Note);
    private sealed record BanRequest(string? Reason, DateTimeOffset? ExpiresAt);
    private sealed record TitleDraft(string? Title, string? Description, string? Color);
}
