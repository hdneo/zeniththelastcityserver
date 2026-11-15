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

internal sealed partial class LauncherAccess(IPEndPoint httpsListener)
{
    internal const string CertificatePath = "/api/launcher/certificate";

    private readonly IPEndPoint _relayTarget = new(httpsListener.Address switch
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

    public void Map(WebApplication app)
    {
        app.UseWebSockets();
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
                                path.Equals(CertificatePath, StringComparison.OrdinalIgnoreCase) ||
                                path.Equals("/api/launcher/tunnel", StringComparison.OrdinalIgnoreCase);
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

        var accounts = app.Services.GetRequiredService<AccountStore>();
        var sessions = app.Services.GetRequiredService<IMemoryCache>();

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

            using var relay = new TcpClient(_relayTarget.AddressFamily);
            await relay.ConnectAsync(_relayTarget.Address, _relayTarget.Port, ctx.RequestAborted);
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
