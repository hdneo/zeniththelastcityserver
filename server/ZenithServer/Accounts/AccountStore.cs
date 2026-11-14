using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using ZenithServer.Database;

namespace ZenithServer.Accounts;

public sealed class Account
{
    /// <summary>15 hex characters, like the real PlayFab IDs of this title.</summary>
    public string PlayFabId { get; set; } = "";
    public string Username { get; set; } = "";
    public string? Email { get; set; }
    public string? PasswordHash { get; set; }
    /// <summary>Platform ID (e.g. Oculus/Steam user_id) -> for loginrift/checkrift and the Steam variants.</summary>
    public string? PlatformUserId { get; set; }
    public string Platform { get; set; } = "Oculus";
    public DateTime Created { get; set; } = DateTime.UtcNow;
    public DateTime LastLogin { get; set; } = DateTime.UtcNow;
    public Dictionary<string, string> UserData { get; set; } = new();
    public Dictionary<string, string> ReadOnlyData { get; set; } = new();
    public Dictionary<string, int> Statistics { get; set; } = new();
    /// <summary>Raw JSON of the Nexus account preferences (/api/account/{env}/preferences).</summary>
    public string? PreferencesJson { get; set; }
}

public sealed class Session
{
    public required string PlayFabId { get; init; }
    public required string SessionTicket { get; init; }
    public required string AuthToken { get; init; }
    public required string SessionId { get; init; }
    public string? DeploymentId { get; set; }
    public string? JoinToken { get; set; }
    public string? IdentityToken { get; set; }
    public DateTime Created { get; } = DateTime.UtcNow;
}

/// <summary>Accounts in the database (EF Core), sessions in memory.</summary>
public sealed class AccountStore(IDbContextFactory<ZenithDb> db, ILogger<AccountStore> log)
{
    private readonly ConcurrentDictionary<string, Session> _sessionsByTicket = new();
    private readonly ConcurrentDictionary<string, Session> _sessionsByToken = new();
    private readonly ConcurrentDictionary<string, Session> _sessionsByIdentity = new();

    /// <summary>15 hex characters (same length as the original PlayFab IDs, so they fit into recorded game data).</summary>
    public static string NewPlayFabId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(8))[..15];
    public static string NewToken(int bytes = 24) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 100_000, HashAlgorithmName.SHA256, 32);
        return Convert.ToBase64String(salt) + ":" + Convert.ToBase64String(hash);
    }

    public static bool VerifyPassword(string password, string stored)
    {
        var p = stored.Split(':');
        if (p.Length != 2) return false;
        var salt = Convert.FromBase64String(p[0]);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 100_000, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(hash, Convert.FromBase64String(p[1]));
    }

    public Account? FindById(string playFabId)
    {
        using var ctx = db.CreateDbContext();
        return ctx.Accounts.AsNoTracking().FirstOrDefault(a => a.PlayFabId == playFabId);
    }

    public Account? FindByPlatformUser(string platformUserId)
    {
        using var ctx = db.CreateDbContext();
        return ctx.Accounts.AsNoTracking().FirstOrDefault(a => a.PlatformUserId == platformUserId);
    }

    public Account? FindByUsername(string username)
    {
        using var ctx = db.CreateDbContext();
        var lower = username.ToLower();
        return ctx.Accounts.AsNoTracking().FirstOrDefault(a => a.Username.ToLower() == lower);
    }

    public Account Create(string username, string? platformUserId, string? email = null, string? password = null)
    {
        var a = new Account
        {
            PlayFabId = NewPlayFabId(),
            Username = string.IsNullOrWhiteSpace(username) ? "Player" + Random.Shared.Next(1000, 9999) : username,
            PlatformUserId = platformUserId,
            Email = email,
            PasswordHash = string.IsNullOrEmpty(password) ? null : HashPassword(password),
        };
        using (var ctx = db.CreateDbContext())
        {
            ctx.Accounts.Add(a);
            ctx.SaveChanges();
        }
        log.LogInformation("Account created: {Name} ({Id})", a.Username, a.PlayFabId);
        return a;
    }

    /// <summary>Changes an account and saves it.</summary>
    public void Update(Account a, Action<Account> change)
    {
        using var ctx = db.CreateDbContext();
        var tracked = ctx.Accounts.Find(a.PlayFabId);
        if (tracked is null) return;
        change(tracked);
        change(a); // keep the caller's copy in sync
        ctx.SaveChanges();
    }

    // ---- character state (test server) ----

    public CharacterState? GetCharacterState(string playFabId)
    {
        using var ctx = db.CreateDbContext();
        return ctx.Characters.AsNoTracking().FirstOrDefault(c => c.PlayFabId == playFabId);
    }

    public void SaveCharacterState(string playFabId, Action<CharacterState> change)
    {
        using var ctx = db.CreateDbContext();
        var c = ctx.Characters.FirstOrDefault(x => x.PlayFabId == playFabId);
        if (c is null) ctx.Characters.Add(c = new CharacterState { PlayFabId = playFabId });
        change(c);
        c.LastSeen = DateTime.UtcNow;
        ctx.SaveChanges();
    }

    // ---- sessions (memory only) ----

    public Session CreateSession(Account a)
    {
        var s = new Session
        {
            PlayFabId = a.PlayFabId,
            SessionTicket = $"{a.PlayFabId}-{NewToken(12)}",
            AuthToken = NewToken(),
            SessionId = Guid.NewGuid().ToString(),
        };
        _sessionsByTicket[s.SessionTicket] = s;
        _sessionsByToken[s.AuthToken] = s;
        Update(a, x => x.LastLogin = DateTime.UtcNow);
        return s;
    }

    public Session? BySessionTicket(string? ticket) => ticket is null ? null : _sessionsByTicket.GetValueOrDefault(ticket);
    public Session? ByAuthToken(string? token) => token is null ? null : _sessionsByToken.GetValueOrDefault(token);
    public Session? ByIdentityToken(string? token) => token is null ? null : _sessionsByIdentity.GetValueOrDefault(token);

    /// <summary>Issues join/identity tokens for a realm connection.</summary>
    public void IssueJoinTokens(Session s, string deploymentId)
    {
        s.DeploymentId = deploymentId;
        s.JoinToken = NewToken();
        s.IdentityToken = NewToken(32);
        _sessionsByIdentity[s.IdentityToken] = s;
    }

    /// <summary>Finds a session by bearer token, session ticket or PlayFab ID.</summary>
    public Session? Resolve(string? bearerOrTicket, string? playFabId = null)
    {
        if (!string.IsNullOrEmpty(bearerOrTicket))
        {
            var t = bearerOrTicket.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? bearerOrTicket[7..].Trim() : bearerOrTicket.Trim();
            var s = ByAuthToken(t) ?? BySessionTicket(t);
            if (s is not null) return s;
        }
        if (!string.IsNullOrEmpty(playFabId))
            return _sessionsByTicket.Values.Where(x => x.PlayFabId == playFabId).OrderByDescending(x => x.Created).FirstOrDefault();
        return null;
    }
}
