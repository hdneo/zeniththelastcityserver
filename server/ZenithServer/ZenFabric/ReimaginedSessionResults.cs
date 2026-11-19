using Zenith.Protocol.Schema;

namespace ZenithServer.ZenFabric;

internal sealed class ReimaginedSessionResults(long startedAt)
{
    private sealed class PlayerStats
    {
        public Dictionary<string, int> Kills { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> Deaths { get; } = new(StringComparer.Ordinal);
        public int EnvironmentalDeaths { get; set; }
        public long DamageDealt { get; set; }
        public long DamageTaken { get; set; }
    }

    private readonly Dictionary<string, PlayerStats> _players = new(StringComparer.Ordinal);
    private readonly Dictionary<long, PlayerStats> _characters = [];
    private long? _finishedAt;

    public void Join(long character, string playFabId)
    {
        if (_finishedAt is not null) return;
        if (!_players.TryGetValue(playFabId, out var stats)) _players.Add(playFabId, stats = new());
        _characters[character] = stats;
    }

    public void HitEnemy(long character, string enemy, int damage, bool killed)
    {
        if (_finishedAt is not null || !_characters.TryGetValue(character, out var stats)) return;
        stats.DamageDealt += damage;
        if (killed) stats.Kills[enemy] = stats.Kills.GetValueOrDefault(enemy) + 1;
    }

    public void HitPlayer(long character, string? enemy, int damage, bool killed)
    {
        if (_finishedAt is not null || !_characters.TryGetValue(character, out var stats)) return;
        stats.DamageTaken += damage;
        if (killed && enemy is not null) stats.Deaths[enemy] = stats.Deaths.GetValueOrDefault(enemy) + 1;
    }

    public void Fall(long character)
    {
        if (_finishedAt is null && _characters.TryGetValue(character, out var stats))
            stats.EnvironmentalDeaths++;
    }

    public void Finish(long now) => _finishedAt ??= now;

    public byte[]? Write(string playFabId, long now)
    {
        if (!_players.ContainsKey(playFabId)) return null;
        var response = new SchemaWriter();
        response.AddInt32(1, (int)Math.Clamp(((_finishedAt ?? now) - startedAt) / 1000, 0, int.MaxValue));
        response.AddMap(2, _players, (entry, id) => entry.AddString(1, id),
            (entry, stats) => entry.AddObject(2, row =>
            {
                row.AddMap(1, stats.Kills, (item, name) => item.AddString(1, name), (item, count) => item.AddInt32(2, count));
                row.AddMap(2, stats.Deaths, (item, name) => item.AddString(1, name), (item, count) => item.AddInt32(2, count));
                row.AddInt32(3, stats.EnvironmentalDeaths);
                row.AddInt32(4, (int)Math.Min(stats.DamageDealt, int.MaxValue));
                row.AddInt32(5, (int)Math.Min(stats.DamageTaken, int.MaxValue));
                row.AddInt32(6, 0); // The current combat rules have no healing credited to a caster.
            }));
        return response.ToArray();
    }
}
