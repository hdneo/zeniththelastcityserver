namespace ZenithServer.ZenFabric;

internal sealed class TempestBladeBuffs
{
    private readonly Queue<long> _rampageExpires = new();
    private long _brutalityExpires;
    private long _nextBrutality;

    public int AbilityPowerPercent(long now)
    {
        ExpireRampage(now);
        return (_brutalityExpires > now ? 10 : 0) + 5 * _rampageExpires.Count;
    }

    public void RecordHit(TempestElement perk, bool defeated, long now)
    {
        if (perk == TempestElement.Fire && defeated && now >= _nextBrutality)
        {
            _brutalityExpires = now + 8_000;
            _nextBrutality = now + 15_000;
        }
        if (perk == TempestElement.Lightning)
        {
            ExpireRampage(now);
            if (_rampageExpires.Count == 20) _rampageExpires.Dequeue();
            _rampageExpires.Enqueue(now + 10_000);
        }
    }

    public void Clear()
    {
        _brutalityExpires = 0;
        _rampageExpires.Clear();
    }

    private void ExpireRampage(long now)
    {
        while (_rampageExpires.TryPeek(out var expires) && expires <= now) _rampageExpires.Dequeue();
    }
}
