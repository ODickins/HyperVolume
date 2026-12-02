using HyperVolume.Protocol;

namespace HyperVolume.Agent.Auth;

/// <summary>
/// Failed authorisations per caller VM ID. More than <see cref="MaxFailures"/> within <see cref="Window"/> → the VM is
/// rate-limited for <see cref="LockoutDuration"/> (every request but <c>ping</c> gets <c>unauthorized</c> /
/// <c>rateLimited</c>). Failures are logged at Warning at most once per <see cref="LogInterval"/> per VM, with a count
/// of the ones suppressed. Thread-safe. Never sees or logs a key.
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

    public void RecordFailure(Guid vmId, string vmName, string pool, UnauthorizedReason reason)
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
                "VM {VmName} ({VmId}) in pool {Pool} had more than {MaxFailures} failed authorisations within {Window}; refusing its requests for {Lockout}",
                vmName, vmId, pool, MaxFailures, Window, LockoutDuration);
        }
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
