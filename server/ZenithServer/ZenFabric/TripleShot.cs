namespace ZenithServer.ZenFabric;

internal sealed class TripleShotVolley((double X, double Y, double Z) origin, int bowDamage, long now)
{
    private const int FollowupWindowMs = 1_000;
    private int _remaining = 2;

    public (double X, double Y, double Z) Origin { get; } = origin;
    public int BowDamage { get; } = bowDamage;
    public long ExpiresAt { get; } = now + FollowupWindowMs;

    public bool CanFire(long now) => _remaining > 0 && now < ExpiresAt;

    public bool TryFire(long now)
    {
        if (!CanFire(now)) return false;
        _remaining--;
        return true;
    }
}

internal sealed class TripleShotExposure
{
    private readonly Queue<long> _expirations = new();

    public int DamageTakenPercent(long now)
    {
        Prune(now);
        return 100 + 10 * _expirations.Count;
    }

    public void Apply(long now)
    {
        Prune(now);
        if (_expirations.Count == 5) _expirations.Dequeue();
        _expirations.Enqueue(now + 8_000);
    }

    private void Prune(long now)
    {
        while (_expirations.TryPeek(out var expires) && expires <= now) _expirations.Dequeue();
    }
}
