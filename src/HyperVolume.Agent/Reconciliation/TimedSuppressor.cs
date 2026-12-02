namespace HyperVolume.Agent.Reconciliation;

/// <summary>Lets a repeating message through at most once per <paramref name="interval"/> per key.</summary>
internal sealed class TimedSuppressor(TimeProvider timeProvider, TimeSpan interval)
{
    private readonly Dictionary<string, DateTimeOffset> _lastLogged = new(StringComparer.Ordinal);

    public bool ShouldLog(string key)
    {
        var now = timeProvider.GetUtcNow();
        if (_lastLogged.TryGetValue(key, out var last) && now - last < interval)
        {
            return false;
        }

        _lastLogged[key] = now;
        return true;
    }

    /// <summary>Forget a key (its condition cleared), so the next occurrence logs straight away.</summary>
    public void Clear(string key) => _lastLogged.Remove(key);
}
