namespace HyperVolume.Agent.Reconciliation;

/// <summary>
/// How long, and for how many reconcile cycles in a row, a condition has lasted, per key: lets a condition that is
/// usually a passing moment (a lease another host holds open, a checkpoint Hyper-V hasn't finished reporting, a VM the
/// failover cluster is about to start) be logged at Debug first and only raised once it persists. A key neither
/// observed nor kept during a cycle is forgotten at <see cref="EndCycle"/>, so a condition that returns starts from
/// zero again. Used only from inside a reconcile cycle (one at a time), so it needs no locking.
/// </summary>
internal sealed class ConditionAge<TKey>(TimeProvider timeProvider) where TKey : notnull
{
    private readonly Dictionary<TKey, (DateTimeOffset Since, int Cycles)> _conditions = [];
    private readonly HashSet<TKey> _touched = [];

    /// <summary>
    /// The condition holds now. Returns how long it has held (from the first observation) and in how many cycles in a
    /// row, this one included (observing it again in the same cycle doesn't count twice).
    /// </summary>
    public (TimeSpan Age, int Cycles) Observe(TKey key)
    {
        var now = timeProvider.GetUtcNow();
        var entry = _conditions.TryGetValue(key, out var existing) ? existing : (Since: now, Cycles: 0);
        if (_touched.Add(key))
        {
            entry.Cycles++;
        }

        _conditions[key] = entry;
        return (now - entry.Since, entry.Cycles);
    }

    /// <summary>This cycle can't tell whether the condition holds: neither counts the cycle nor forgets the key.</summary>
    public void Keep(TKey key) => _touched.Add(key);

    /// <summary>The condition has stopped: forget the key now.</summary>
    public void Clear(TKey key)
    {
        _conditions.Remove(key);
        _touched.Remove(key);
    }

    /// <summary>Forgets every key that wasn't observed or kept during the cycle that just ended.</summary>
    public void EndCycle()
    {
        foreach (var key in _conditions.Keys.Where(k => !_touched.Contains(k)).ToList())
        {
            _conditions.Remove(key);
        }

        _touched.Clear();
    }
}
