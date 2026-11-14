using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using ZenithServer.Accounts;

namespace ZenithServer.Database;

/// <summary>
/// Database (EF Core). Provider is chosen in appsettings: "Sqlite" (default, file in data/) or
/// "MySql" (MariaDB / MySQL via Pomelo). Tables are created on startup (EnsureCreated).
/// </summary>
public sealed class ZenithDb(DbContextOptions<ZenithDb> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<CharacterState> Characters => Set<CharacterState>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        var a = b.Entity<Account>();
        a.ToTable("accounts");
        a.HasKey(x => x.PlayFabId);
        a.Property(x => x.PlayFabId).HasMaxLength(32);
        a.Property(x => x.Username).HasMaxLength(64);
        a.Property(x => x.Email).HasMaxLength(256);
        a.Property(x => x.PasswordHash).HasMaxLength(256);
        a.Property(x => x.PlatformUserId).HasMaxLength(128);
        a.Property(x => x.Platform).HasMaxLength(32);
        a.HasIndex(x => x.Username);
        a.HasIndex(x => x.PlatformUserId);
        JsonColumn(a.Property(x => x.UserData));
        JsonColumn(a.Property(x => x.ReadOnlyData));
        JsonColumn(a.Property(x => x.Statistics));
        a.Property(x => x.PreferencesJson).HasColumnType("longtext");

        var c = b.Entity<CharacterState>();
        c.ToTable("characters");
        c.HasKey(x => x.Id);
        c.Property(x => x.PlayFabId).HasMaxLength(32);
        c.HasIndex(x => x.PlayFabId);
    }

    /// <summary>Stores a dictionary as a JSON text column (works the same on SQLite and MariaDB).</summary>
    private static void JsonColumn<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<Dictionary<string, T>> p)
    {
        p.HasConversion(
                v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                v => string.IsNullOrEmpty(v) ? new() : JsonSerializer.Deserialize<Dictionary<string, T>>(v, (JsonSerializerOptions?)null) ?? new())
            .HasColumnType("longtext")
            .Metadata.SetValueComparer(new ValueComparer<Dictionary<string, T>>(
                (x, y) => JsonSerializer.Serialize(x, (JsonSerializerOptions?)null) == JsonSerializer.Serialize(y, (JsonSerializerOptions?)null),
                v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null).GetHashCode(),
                v => JsonSerializer.Deserialize<Dictionary<string, T>>(JsonSerializer.Serialize(v, (JsonSerializerOptions?)null), (JsonSerializerOptions?)null)!));
    }
}

/// <summary>Per-account game state the test server keeps (last position, play time).</summary>
public sealed class CharacterState
{
    public int Id { get; set; }
    public string PlayFabId { get; set; } = "";
    /// <summary>Last known position of the player avatar (world coordinates).</summary>
    public double PosX { get; set; }
    public double PosY { get; set; }
    public double PosZ { get; set; }
    public bool HasPosition { get; set; }
    public DateTime LastSeen { get; set; } = DateTime.UtcNow;
    public long PlayTimeSeconds { get; set; }
}

public static class DatabaseSetup
{
    public static void AddZenithDatabase(this IServiceCollection services, ServerOptions opts)
    {
        var db = opts.Database;
        services.AddDbContextFactory<ZenithDb>(o =>
        {
            switch (db.Provider.ToLowerInvariant())
            {
                case "mysql":
                case "mariadb":
                    var version = string.IsNullOrWhiteSpace(db.ServerVersion)
                        ? ServerVersion.AutoDetect(db.ConnectionString)
                        : ServerVersion.Parse(db.ServerVersion);
                    o.UseMySql(db.ConnectionString, version);
                    break;
                case "sqlite":
                    // a MariaDB connection string left in the config is ignored -> default file
                    var isSqlite = db.ConnectionString.Contains("Data Source", StringComparison.OrdinalIgnoreCase)
                                   || db.ConnectionString.Contains("Filename", StringComparison.OrdinalIgnoreCase);
                    var cs = isSqlite ? db.ConnectionString : $"Data Source={Path.Combine(opts.DataDirectory, "zenith.db")}";
                    o.UseSqlite(cs);
                    break;
                default:
                    throw new InvalidOperationException($"Unknown database provider '{db.Provider}' (use Sqlite or MySql)");
            }
        });
    }

    /// <summary>Creates the tables if they do not exist yet.</summary>
    public static void EnsureZenithDatabase(this IServiceProvider sp, ILogger log)
    {
        using var ctx = sp.GetRequiredService<IDbContextFactory<ZenithDb>>().CreateDbContext();
        ctx.Database.EnsureCreated();
        log.LogInformation("Database: {Provider} ({Accounts} accounts)", ctx.Database.ProviderName, ctx.Accounts.Count());
    }
}
