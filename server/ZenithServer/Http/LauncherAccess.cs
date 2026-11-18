using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Zenith.Protocol.Net;
using ZenithServer.Accounts;

namespace ZenithServer.Http;

internal sealed partial class LauncherAccess(IPEndPoint? httpsListener)
{
    internal const string CertificatePath = "/api/launcher/certificate";
    private const string SessionHeader = "X-Zenith-Session";

    private readonly IPEndPoint? _relayTarget = httpsListener is null ? null : new(httpsListener.Address switch
    {
        var address when address.Equals(IPAddress.Any) => IPAddress.Loopback,
        var address when address.Equals(IPAddress.IPv6Any) => IPAddress.IPv6Loopback,
        var address => address,
    }, httpsListener.Port);
    private readonly ConcurrentDictionary<(IPEndPoint Local, IPEndPoint Remote), Account> _connections = new();
    private readonly string _dummyHash = AccountStore.HashPassword(AccountStore.NewToken());

    public void AttachIdentity(IConnectionBuilder listener)
    {
        listener.Use(next => connection =>
        {
            // The relay records both TCP endpoints before forwarding the inner TLS handshake.
            if (connection.LocalEndPoint is IPEndPoint local && connection.RemoteEndPoint is IPEndPoint remote &&
                _connections.TryRemove((local, remote), out var account))
                connection.Features.Set(new LauncherIdentity(account));
            return next(connection);
        });
    }

    public void Map(WebApplication app, bool usePublicApi, bool voiceEnabled, bool modUpdatesEnabled)
    {
        var accounts = app.Services.GetRequiredService<AccountStore>();
        var sessions = app.Services.GetRequiredService<IMemoryCache>();
        var directApiSession = _relayTarget is null;
        if (!directApiSession) app.UseWebSockets();
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path;
            if (ctx.Request.IsHttps && path.StartsWithSegments(OperatorEndpoints.Path, StringComparison.OrdinalIgnoreCase))
            {
                await next(ctx);
                return;
            }
            var launcherRoute = path.Equals("/api/launcher/session", StringComparison.OrdinalIgnoreCase) ||
                                path.Equals("/api/launcher/register", StringComparison.OrdinalIgnoreCase) ||
                                path.Equals("/api/launcher/config", StringComparison.OrdinalIgnoreCase) ||
                                (!directApiSession && (path.Equals(CertificatePath, StringComparison.OrdinalIgnoreCase) ||
                                    path.Equals("/api/launcher/tunnel", StringComparison.OrdinalIgnoreCase))) ||
                                (modUpdatesEnabled && path.StartsWithSegments(ClientModUpdates.Route, StringComparison.OrdinalIgnoreCase));
            if (directApiSession && ctx.Request.IsHttps && !path.StartsWithSegments("/api/launcher", StringComparison.OrdinalIgnoreCase) &&
                ctx.Request.Headers.TryGetValue(SessionHeader, out var session) && session.Count == 1 &&
                session[0] is { Length: 43 } token && sessions.TryGetValue<Account>(token, out var player) && player is not null)
            {
                ctx.Features.Set(new LauncherIdentity(player));
                ctx.Request.Headers.Remove(SessionHeader);
                ctx.Response.Headers.CacheControl = "private, no-store";
            }
            if (ctx.Request.IsHttps && (GetAccount(ctx) is not { } account
                    ? launcherRoute
                    : !AccountStore.IsBanned(account) && !path.StartsWithSegments("/api/launcher", StringComparison.OrdinalIgnoreCase)))
            {
                await next(ctx);
                return;
            }
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        });
        app.UseRateLimiter();

        app.MapGet("/api/launcher/config", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { usePublicApi, voiceEnabled, modUpdatesEnabled, directApiSession });
        });

        app.MapPost("/api/launcher/register", [RequestSizeLimit(8192)] (Credentials credentials) =>
        {
            var username = credentials.Username?.Trim();
            var password = credentials.Password;
            if (username is null || !RegistrationUsername().IsMatch(username) ||
                string.IsNullOrWhiteSpace(password) || password.Length > 1024 || password.EnumerateRunes().Count() < 15)
                return Results.BadRequest();

            return accounts.TryRegisterLauncherAccount(username, password)
                ? Results.StatusCode(StatusCodes.Status201Created)
                : Results.Conflict();
        }).RequireRateLimiting("launcher-registration");

        app.MapPost("/api/launcher/session", [RequestSizeLimit(8192)] (HttpContext ctx, Credentials credentials) =>
        {
            if (string.IsNullOrWhiteSpace(credentials.Username) || credentials.Username.Length > 128 ||
                string.IsNullOrEmpty(credentials.Password) || credentials.Password.Length > 1024)
                return Results.BadRequest();

            var account = accounts.FindByUsername(credentials.Username);
            var hash = account?.PasswordHash;
            var valid = AccountStore.VerifyPassword(credentials.Password, hash ?? _dummyHash);
            if (!valid || hash is null || account is null)
                return Results.Unauthorized();
            if (AccountStore.IsBanned(account)) return Results.StatusCode(403);

            var token = AccountStore.NewToken(32);
            sessions.Set(token, account, TimeSpan.FromHours(12));
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { token });
        }).RequireRateLimiting("launcher-sign-in");

        if (_relayTarget is not { } relayTarget) return;

        app.MapGet("/api/launcher/tunnel", async (HttpContext ctx) =>
        {
            var bearer = ctx.Request.Headers.Authorization.ToString();
            if (!bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
                !sessions.TryGetValue<Account>(bearer[7..], out var account) || account is null || AccountStore.IsBanned(account))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var relay = new TcpClient(relayTarget.AddressFamily);
            await relay.ConnectAsync(relayTarget.Address, relayTarget.Port, ctx.RequestAborted);
            var connection = ((IPEndPoint)relay.Client.RemoteEndPoint!, (IPEndPoint)relay.Client.LocalEndPoint!);
            if (!_connections.TryAdd(connection, account))
            {
                ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            try
            {
                using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
                await WebSocketTunnel.RelayAsync(relay.GetStream(), socket, ctx.RequestAborted);
            }
            finally
            {
                _connections.TryRemove(connection, out _);
            }
        });
    }

    public static Account? GetAccount(HttpContext ctx) => ctx.Features.Get<LauncherIdentity>()?.Account;

    [GeneratedRegex(@"\A[A-Za-z0-9_]{3,24}\z")]
    private static partial Regex RegistrationUsername();

    private sealed record LauncherIdentity(Account Account);
    private sealed record Credentials(string? Username, string? Password);
}
