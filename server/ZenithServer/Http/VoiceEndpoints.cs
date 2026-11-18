using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ZenithServer.Accounts;
using ZenithServer.ZenFabric;

namespace ZenithServer.Http;

internal sealed class VoiceEndpoints(Uri url, string apiKey, byte[] apiSecret)
{
    internal const string TokenPath = "/api/voice/token";
    private static readonly string Header = Encode("""{"alg":"HS256","typ":"JWT"}"""u8);

    public static VoiceEndpoints? Create(VoiceOptions options, bool launcherSignIn)
    {
        if (string.IsNullOrWhiteSpace(options.Url) && string.IsNullOrWhiteSpace(options.ApiKey) &&
            string.IsNullOrWhiteSpace(options.ApiSecret))
            return null;
        if (!launcherSignIn || !Uri.TryCreate(options.Url, UriKind.Absolute, out var url) ||
            url.Scheme != "wss" || url.Host.Length == 0 || url.UserInfo.Length != 0 ||
            url.Query.Length != 0 || url.Fragment.Length != 0 ||
            string.IsNullOrWhiteSpace(options.ApiKey) || string.IsNullOrWhiteSpace(options.ApiSecret) ||
            Encoding.UTF8.GetByteCount(options.ApiSecret) < 32)
            throw new InvalidOperationException(
                "Voice needs launcher sign-in, a wss:// URL, a LiveKit API key and a secret of at least 32 bytes.");

        return new VoiceEndpoints(url, options.ApiKey, Encoding.UTF8.GetBytes(options.ApiSecret));
    }

    public void Map(WebApplication app) =>
        app.MapPost(TokenPath, async (HttpContext ctx, ZenFabricRuntime runtime, AccountStore accounts, TimeProvider clock) =>
        {
            var account = LauncherAccess.GetAccount(ctx);
            if (account is null)
                return Results.Unauthorized();

            // Worker and area state belong to the ZenFabric event loop.
            var room = new TaskCompletionSource<(string Name, VoicePeer[] Peers)?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancellation = ctx.RequestAborted;
            runtime.Post(() =>
            {
                if (cancellation.IsCancellationRequested || room.Task.IsCompleted) return;
                var worker = runtime.ReadyWorkers
                    .Where(w => w.Session?.PlayFabId == account.PlayFabId && w.SharedSpace is not null)
                    .MaxBy(w => w.WorkerEntityId);
                if (worker?.SharedSpace is not { } space)
                {
                    room.TrySetResult(null);
                    return;
                }
                var peers = runtime.ReadyWorkers.Where(other => other.SharedSpace == space && other.Session is not null)
                    .Select(other => other.Session!.PlayFabId).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(id => new VoicePeer(Identity(id), id)).ToArray();
                room.TrySetResult((RoomName(space), peers));
            });

            (string Name, VoicePeer[] Peers)? membership;
            try { membership = await room.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellation); }
            catch (TimeoutException)
            {
                room.TrySetCanceled();
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            if (membership is not { } voice)
                return Results.Conflict(new { error = "Enter the world before joining voice." });

            var identity = Identity(account.PlayFabId);
            ctx.Response.Headers.CacheControl = "no-store";
            return GameApiEndpoints.Ok(ctx, new
            {
                server_url = url.AbsoluteUri,
                room = voice.Name,
                identity,
                peers = voice.Peers,
                muted_identities = accounts.VoiceExclusions(account).Select(Identity).ToArray(),
                participant_token = IssueToken(voice.Name, identity, clock.GetUtcNow()),
            });
        });

    private string IssueToken(string room, string identity, DateTimeOffset now)
    {
        var payload = Encode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = apiKey,
            sub = identity,
            nbf = now.AddSeconds(-5).ToUnixTimeSeconds(),
            exp = now.AddSeconds(90).ToUnixTimeSeconds(),
            video = new
            {
                room,
                roomJoin = true,
                canPublish = true,
                canPublishSources = new[] { "microphone" },
                canSubscribe = true,
                canPublishData = false,
            },
        }));
        var signed = $"{Header}.{payload}";
        return $"{signed}.{Encode(HMACSHA256.HashData(apiSecret, Encoding.ASCII.GetBytes(signed)))}";
    }

    private static string RoomName((string Realm, string Area) space) =>
        "zenith-" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { space.Realm, space.Area })));

    private sealed record VoicePeer(string identity, string playfab_id);

    private string Identity(string playFabId) =>
        Encode(HMACSHA256.HashData(apiSecret, Encoding.UTF8.GetBytes(playFabId.ToUpperInvariant())));

    private static string Encode(ReadOnlySpan<byte> data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
