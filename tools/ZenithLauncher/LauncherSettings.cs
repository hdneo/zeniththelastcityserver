using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ZenithLauncher;

internal sealed record InstalledServerCertificate(string Server, string Sha256);

internal sealed record LauncherSettings(string? Game, string? Server, string? Username, byte[]? SavedPassword)
{
    public InstalledServerCertificate[]? InstalledCertificates { get; init; }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZenithLauncher", "settings.json");

    public static LauncherSettings? Load() => Load(SettingsPath);

    internal static LauncherSettings? Load(string path)
    {
        try { return JsonSerializer.Deserialize<LauncherSettings>(File.ReadAllText(path), Json); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public void Save() => Save(SettingsPath);

    internal void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, Json));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public LauncherSettings WithPassword(string password)
    {
        var plaintext = Encoding.UTF8.GetBytes(password);
        try
        {
            return this with { SavedPassword = ProtectedData.Protect(plaintext, Entropy(), DataProtectionScope.CurrentUser) };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public string? ReadPassword()
    {
        if (SavedPassword is null || string.IsNullOrWhiteSpace(Server) || string.IsNullOrWhiteSpace(Username))
            return null;

        byte[] plaintext;
        try { plaintext = ProtectedData.Unprotect(SavedPassword, Entropy(), DataProtectionScope.CurrentUser); }
        catch (CryptographicException) { return null; }
        try { return Encoding.UTF8.GetString(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private byte[] Entropy() => Encoding.UTF8.GetBytes($"ZenithLauncher\n{Server}\n{Username}");
}
