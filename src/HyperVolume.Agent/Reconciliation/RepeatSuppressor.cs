namespace HyperVolume.Agent.Reconciliation;

/// <summary>
/// Lets a condition that persists across reconcile cycles be logged once, when it first appears, instead of
/// every cycle. A key not reported during a cycle is forgotten, so the condition is logged again if it returns.
/// Used only from inside a reconcile cycle (one at a time), so it needs no locking.
/// </summary>
internal sealed class RepeatSuppressor
{
    private HashSet<string> _previous = new(StringComparer.Ordinal);
    private HashSet<string> _current = new(StringComparer.Ordinal);

    /// <summary>True if <paramref name="key"/> wasn't seen in the previous cycle (i.e. it should be logged now).</summary>
    public bool IsNew(string key)
    {
        _current.Add(key);
        return !_previous.Contains(key);
    }

    public void EndCycle()
    {
        (_previous, _current) = (_current, _previous);
        _current.Clear();
    }
}
