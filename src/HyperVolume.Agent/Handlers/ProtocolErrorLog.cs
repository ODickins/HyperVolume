namespace HyperVolume.Agent.Handlers;

/// <summary>
/// Throttles one kind of Warning per caller VM: at most once per <see cref="Interval"/> per VM, with a count of the
/// ones suppressed, so a pod looping on something can't flood the log and rotate the auth audit trail out of it. Uses
/// the monotonic clock. Thread-safe.
/// </summary>
public class VmLogThrottle(TimeProvider timeProvider)
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private sealed class VmState
    {
        public long LastLogged { get; set; }

        public int Suppressed { get; set; }
    }

    private readonly Dictionary<Guid, VmState> _vms = [];
    private readonly Lock _lock = new();

    /// <summary>True when this one should be logged; <paramref name="suppressed"/> = how many weren't since the last.</summary>
    public bool ShouldLog(Guid vmId, out int suppressed)
    {
        var now = timeProvider.GetTimestamp();
        lock (_lock)
        {
            if (_vms.TryGetValue(vmId, out var state) && timeProvider.GetElapsedTime(state.LastLogged, now) < Interval)
            {
                state.Suppressed++;
                suppressed = 0;
                return false;
            }

            // This VM's own count is taken before pruning, so it is reported by this line.
            suppressed = state?.Suppressed ?? 0;
            _vms[vmId] = new VmState { LastLogged = now };
            Prune(now);
            return true;
        }
    }

    /// <summary>VMs currently tracked (tests).</summary>
    internal int TrackedVms
    {
        get
        {
            lock (_lock)
            {
                return _vms.Count;
            }
        }
    }

    /// <summary>
    /// Forget VMs not logged for an <see cref="Interval"/>, so the table doesn't grow with VMs that come and go. Their
    /// suppressed count is dropped with them (R2-010): it would only have been reported by that VM's next log line.
    /// Runs when a line is logged (not on every suppressed call).
    /// </summary>
    private void Prune(long now)
    {
        if (_vms.Count < 64)
        {
            return;
        }

        foreach (var (id, state) in _vms.ToList())
        {
            if (timeProvider.GetElapsedTime(state.LastLogged, now) >= Interval)
            {
                _vms.Remove(id);
            }
        }
    }
}

/// <summary>
/// Throttles the Warning for messages that can't be decoded (bad JSON, unknown type, wrong field types): see
/// <see cref="VmLogThrottle"/>.
/// </summary>
public sealed class ProtocolErrorLog(TimeProvider timeProvider) : VmLogThrottle(timeProvider);
