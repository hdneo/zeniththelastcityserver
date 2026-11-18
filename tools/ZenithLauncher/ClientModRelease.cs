using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace ZenithLauncher;

internal sealed record ClientModRelease(int Size, string Sha256, int AssemblyMajor)
{
    private const string Route = "/api/launcher/mod";
    private const int MaxSize = 64 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<ClientModRelease?> CheckAsync(HttpClient http, Uri server)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var response = await http.GetAsync(new Uri(server, Route), HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();

        var bytes = new byte[1025];
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var length = await body.ReadAtLeastAsync(bytes, bytes.Length, false, timeout.Token).ConfigureAwait(false);
        if (length == bytes.Length)
            throw new InvalidDataException("The server's mod update manifest is too large.");

        var release = JsonSerializer.Deserialize<ClientModRelease>(bytes.AsSpan(0, length), JsonOptions);
        if (release is not { Size: > 0 and <= MaxSize, Sha256.Length: 64 } ||
            !release.Sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new InvalidDataException("The server's mod update manifest is invalid.");

        return release;
    }

    public async Task<MemoryStream> DownloadAsync(HttpClient http, Uri server)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var response = await http.GetAsync(new Uri(server, $"{Route}/{Sha256}"), HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var bytes = new byte[Size + 1];
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var length = await body.ReadAtLeastAsync(bytes, bytes.Length, false, timeout.Token).ConfigureAwait(false);
        if (length != Size ||
            !Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, length))).Equals(Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The server's mod update failed its size or SHA-256 check.");

        return new MemoryStream(bytes, 0, length, writable: false);
    }
}
