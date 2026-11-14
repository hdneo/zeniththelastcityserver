using System.Text.Json;

namespace ZenithServer.World;

/// <summary>
/// Answers web requests the server does not implement with the response recorded in the template
/// capture (http.jsonl of an exported sniffer capture): build info / feature flags, news, level tables,
/// account relations, ptr_meta_data.json, ...
/// Lookup: method + host + path (query ignored); falls back to method + path for other host names.
/// </summary>
public sealed class HttpReplay
{
    private sealed record Recorded(int Status, string Body, string ContentType);

    private readonly Dictionary<string, Recorded> _byHostPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Recorded> _byPath = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _byHostPath.Count;

    public HttpReplay(ServerOptions opts, ILogger<HttpReplay> log)
    {
        if (!opts.World.ReplayHttp || string.IsNullOrWhiteSpace(opts.World.TemplateCapture)) return;
        var file = Path.Combine(TemplateWorld.ResolveCaptureFolder(opts.World.TemplateCapture), "http.jsonl");
        if (!File.Exists(file))
        {
            log.LogWarning("HTTP replay: {File} not found", file);
            return;
        }
        foreach (var line in File.ReadLines(file))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var r = doc.RootElement;
                if (!r.TryGetProperty("method", out var m) || m.ValueKind != JsonValueKind.String) continue;
                if (!r.TryGetProperty("status", out var st) || st.ValueKind != JsonValueKind.Number) continue;
                var status = st.GetInt32();
                if (status is < 200 or >= 300) continue;
                if (!Uri.TryCreate(r.GetProperty("url").GetString(), UriKind.Absolute, out var url)) continue;
                var body = r.TryGetProperty("responseBody", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString()! : "";
                var type = "application/json; charset=utf-8";
                if (r.TryGetProperty("responseHeaders", out var h) && h.ValueKind == JsonValueKind.Object)
                    foreach (var p in h.EnumerateObject())
                        if (p.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) type = p.Value.GetString() ?? type;
                var rec = new Recorded(status, body, type);
                // first recording wins (later ones are usually repeats)
                _byHostPath.TryAdd(Key(m.GetString()!, url.Host, url.AbsolutePath), rec);
                _byPath.TryAdd(Key(m.GetString()!, "", url.AbsolutePath), rec);
            }
            catch (JsonException) { }
        }
        log.LogInformation("HTTP replay: {Count} recorded responses from {File}", _byHostPath.Count, file);
    }

    private static string Key(string method, string host, string path) => $"{method.ToUpperInvariant()} {host}{path}";

    /// <summary>Writes the recorded response if there is one.</summary>
    public async Task<bool> TryServe(HttpContext ctx)
    {
        var req = ctx.Request;
        if (!_byHostPath.TryGetValue(Key(req.Method, req.Host.Host, req.Path.Value ?? "/"), out var rec) &&
            !_byPath.TryGetValue(Key(req.Method, "", req.Path.Value ?? "/"), out rec))
            return false;
        ctx.Items["zenith.handled"] = true;
        ctx.Items["zenith.replayed"] = true;
        ctx.Response.StatusCode = rec.Status;
        ctx.Response.ContentType = rec.ContentType;
        await ctx.Response.WriteAsync(rec.Body);
        return true;
    }
}
