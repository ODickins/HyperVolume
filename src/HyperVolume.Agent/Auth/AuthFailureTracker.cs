using HyperVolume.Protocol;

namespace HyperVolume.Agent.Auth;

/// <summary>
/// Failed authorisations per caller VM ID. More than <see cref="MaxFailures"/> within <see cref="Window"/> → the VM is
/// rate-limited for <see cref="LockoutDuration"/>: its <b>failing</b> requests get <c>unauthorized</c> /
/// <c>rateLimited</c> instead of <c>missingKey</c>/<c>invalidKey</c> (and don't extend the limit). A request with the
/// right key is always accepted, so a co-tenant process on the same VM can't lock out its CSI pods. Failures are logged
/// at Warning at most once per <see cref="LogInterval"/> per VM, with a count of the ones suppressed (rate-limited ones
/// included). Thread-safe. Never sees or logs a key.
/// </summary>
public sealed class AuthFailureTracker(TimeProvider timeProvider, ILogger<AuthFailureTracker> logger)
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan LogInterval = TimeSpan.FromMinutes(1);

    private sealed class VmState
    {
        public Queue<DateTimeOffset> Failures { get; } = new();

        public DateTimeOffset? LimitedUntil { get; set; }

        public DateTimeOffset? LastLogged { get; set; }

        public int Suppressed { get; set; }
    }

    private readonly Dictionary<Guid, VmState> _vms = [];
    private readonly Lock _lock = new();

    public bool IsRateLimited(Guid vmId)
    {
        var now = timeProvider.GetUtcNow();
        lock (_lock)
        {
            if (!_vms.TryGetValue(vmId, out var state) || state.LimitedUntil is not { } until)
            {
                return false;
            }

            if (now < until)
            {
                return true;
            }

            state.LimitedUntil = null;
            return false;
        }
    }

    /// <summary>
    /// Records a failed authorisation. Returns true when the VM was already rate-limited: the caller then replies
    /// <c>rateLimited</c>. Such a failure only counts towards the log's suppressed count, not towards a new limit.
    /// </summary>
    public bool RecordFailure(Guid vmId, string vmName, string pool, UnauthorizedReason reason)
    {
        var now = timeProvider.GetUtcNow();
        bool log;
        int suppressed;
        bool limitedNow = false;
        lock (_lock)
        {
            Prune(now);
            if (!_vms.TryGetValue(vmId, out var state))
            {
                _vms[vmId] = state = new VmState();
            }

            if (state.LimitedUntil is { } until && now < until)
            {
                state.Suppressed++;
                return true;
            }

            state.LimitedUntil = null;

            while (state.Failures.TryPeek(out var oldest) && now - oldest >= Window)
            {
                state.Failures.Dequeue();
            }

            state.Failures.Enqueue(now);
            if (state.Failures.Count > MaxFailures)
            {
                state.LimitedUntil = now + LockoutDuration;
                state.Failures.Clear();
                limitedNow = true;
            }

            log = state.LastLogged is not { } last || now - last >= LogInterval;
            suppressed = state.Suppressed;
            if (log)
            {
                state.LastLogged = now;
                state.Suppressed = 0;
            }
            else
            {
                state.Suppressed++;
            }
        }

        if (log)
        {
            logger.LogWarning(
                "Refused a request from VM {VmName} ({VmId}) in pool {Pool}: {Reason}. Check that pool's hypervolume-auth Secret in its Kubernetes cluster. {Suppressed} similar failure(s) from this VM were not logged.",
                vmName, vmId, pool, reason, suppressed);
        }

        if (limitedNow)
        {
            logger.LogWarning(
                "VM {VmName} ({VmId}) in pool {Pool} had more than {MaxFailures} failed authorisations within {Window}; its requests without a valid key get rateLimited for {Lockout} (requests with the pool's key are still accepted)",
                vmName, vmId, pool, MaxFailures, Window, LockoutDuration);
        }

        return false;
    }

    /// <summary>Forget VMs with nothing recent, so the table doesn't grow with VMs that come and go.</summary>
    private void Prune(DateTimeOffset now)
    {
        if (_vms.Count < 64)
        {
            return;
        }

        foreach (var (id, state) in _vms.ToList())
        {
            var lastFailure = state.Failures.Count > 0 ? state.Failures.Last() : (DateTimeOffset?)null;
            var quiet = (lastFailure is null || now - lastFailure >= Window)
                && (state.LimitedUntil is null || now >= state.LimitedUntil)
                && (state.LastLogged is null || now - state.LastLogged >= LogInterval);
            if (quiet)
            {
                _vms.Remove(id);
            }
        }
    }
}
