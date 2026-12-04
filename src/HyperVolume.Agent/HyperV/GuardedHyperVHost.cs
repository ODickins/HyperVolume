using HyperVolume.Agent.Configuration;

namespace HyperVolume.Agent.HyperV;

/// <summary>How the Hyper-V calls of this process are doing (for the reconciler's "first timeout in a cycle" rule).</summary>
public interface IHyperVCallHealth
{
    /// <summary>Calls that ran out of time so far (timed out, abandoned, or refused at once while others were stuck).</summary>
    long TimedOutCalls { get; }

    /// <summary>What the last call that ran out of time was doing (for the alarm text); null before any.</summary>
    string? LastTimedOut { get; }

    /// <summary>The longest a query (a VM listing) can keep a caller waiting: the timeout + <see cref="GuardedHyperVHost.GuardMargin"/>.</summary>
    TimeSpan CallBudget { get; }
}

/// <summary>
/// Bounds every <see cref="IHyperVHost"/> call so a hung VMMS can never hang the agent (plan 06 B, amendments S2, B3;
/// owner decisions D1, D2):
/// <list type="bullet">
/// <item><b>Guard.</b> A query (VM listing, disk info) gets a token cancelled after <c>Agent:HyperVTimeoutSeconds</c>
/// (the inner host also gives every CIM operation that timeout) and is awaited for at most the timeout +
/// <see cref="GuardMargin"/>. A call that waits for a Hyper-V job (create, attach, resize, remove) may also wait up to
/// <see cref="JobWait"/> (max(2 min, the timeout)) for its job, so its budget is <see cref="JobWait"/> + the timeout. A
/// call still running past its budget + margin is <b>abandoned</b> (tracked until it ends; nothing ever waits for it,
/// service stop included) and answered with <see cref="HyperVError.Timeout"/>.</item>
/// <item><b>Breaker.</b> While an abandoned call is still stuck and no call has completed since it was abandoned, new
/// calls fail at once with a timeout, except one probe at a time; the first call that completes (success or a
/// definite Hyper-V error) closes the breaker. While <see cref="MaxStuckCalls"/> abandoned calls are still stuck, a probe
/// is started at most once every <see cref="CapProbeInterval"/> (each stuck call holds a thread in native code), so
/// the threads tied up grow by at most one per interval and the agent still recovers by itself when VMMS does.</item>
/// <item><b>Single-flight VM listing.</b> A caller joins an in-flight listing only if that listing started after the
/// caller asked (its freshness point: a request asks after taking its volume lock, the reconciler after its cycle
/// stamp), so a listing taken before a change is never served as fresh: it's not a cache. Otherwise the caller waits
/// for the older listing and then starts, or joins, a new one. A caller never waits longer than the timeout +
/// <see cref="GuardMargin"/> in all (then <see cref="HyperVError.Timeout"/>), however the listings line up.</item>
/// </list>
/// Timing comes from the injected <see cref="TimeProvider"/>, so tests drive it with a manual clock and a fake host that
/// never answers.
/// </summary>
public sealed class GuardedHyperVHost : IHyperVHost, IHyperVCallHealth
{
    /// <summary>How long past the budget the guard waits for a call that ignores its token before abandoning it.</summary>
    public static readonly TimeSpan GuardMargin = TimeSpan.FromSeconds(5);

    /// <summary>The floor of <see cref="JobWait"/>: what a job wait was capped at before plan 06.</summary>
    public static readonly TimeSpan MinJobWait = TimeSpan.FromMinutes(2);

    /// <summary>With this many abandoned calls still stuck, a probe starts at most every <see cref="CapProbeInterval"/>.</summary>
    public const int MaxStuckCalls = 3;

    public static readonly TimeSpan CapProbeInterval = TimeSpan.FromMinutes(5);

    private readonly IHyperVHost _inner;
    private readonly TimeProvider _time;
    private readonly ILogger<GuardedHyperVHost> _logger;
    private readonly Lock _lock = new();
    private int _stuck;
    private bool _recovered = true;
    private bool _probeInFlight;
    private long? _lastCapProbe;
    private long _timedOut;
    private string? _lastTimedOut;
    private long _tickets;
    private Flight? _flight;

    private sealed record Flight(long StartTicket, long StartedAt, Task<VirtualMachineQueryResult> Task);

    public GuardedHyperVHost(IHyperVHost inner, TimeSpan timeout, TimeProvider timeProvider, ILogger<GuardedHyperVHost> logger)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        Timeout = timeout;
        _time = timeProvider;
        _logger = logger;
    }

    /// <summary>The service's guard: <c>Agent:HyperVTimeoutSeconds</c> over the CIM host.</summary>
    public GuardedHyperVHost(CimHyperVHost inner, AgentOptions agent, TimeProvider timeProvider, ILogger<GuardedHyperVHost> logger)
        : this(inner, (agent ?? throw new ArgumentNullException(nameof(agent))).HyperVTimeout, timeProvider, logger)
    {
    }

    public TimeSpan Timeout { get; }

    /// <summary>How long a call may wait for a Hyper-V job to finish: max(2 min, the timeout) (D2).</summary>
    public TimeSpan JobWait => JobWaitFor(Timeout);

    public static TimeSpan JobWaitFor(TimeSpan timeout) => timeout > MinJobWait ? timeout : MinJobWait;

    public TimeSpan CallBudget => Timeout + GuardMargin;

    public long TimedOutCalls => Interlocked.Read(ref _timedOut);

    public string? LastTimedOut => Volatile.Read(ref _lastTimedOut);

    /// <summary>Abandoned calls that haven't ended yet (they hold a thread each, in native code).</summary>
    public int StuckCalls
    {
        get
        {
            lock (_lock)
            {
                return _stuck;
            }
        }
    }

    public async Task<VirtualMachineQueryResult> GetVirtualMachinesAsync(CancellationToken cancellationToken)
    {
        // Tickets order callers against listings: a listing serves a caller only if it started after the caller's ticket.
        var ticket = Interlocked.Increment(ref _tickets);
        var asked = _time.GetTimestamp();
        while (true)
        {
            Flight flight;
            bool join;
            lock (_lock)
            {
                if (_flight is { } current && !current.Task.IsCompleted)
                {
                    flight = current;
                    join = current.StartTicket >= ticket;
                }
                else
                {
                    // Never tied to one caller's token: it is bounded by the guard, and later callers may join it.
                    var task = GuardAsync("listing the VMs", Timeout, token => _inner.GetVirtualMachinesAsync(token), error => error, r => r.Value as HyperVError, CancellationToken.None);
                    flight = _flight = new Flight(Interlocked.Read(ref _tickets), _time.GetTimestamp(), task);
                    join = true;
                }
            }

            // Item 9: never more than the timeout + margin in all, even when a listing is joined late.
            var left = CallBudget - _time.GetElapsedTime(asked);
            if (left <= TimeSpan.Zero)
            {
                return CallerCapReached();
            }

            if (join)
            {
                try
                {
                    return await flight.Task.WaitAsync(left, _time, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return flight.Task.IsCompletedSuccessfully ? flight.Task.Result : CallerCapReached();
                }
            }

            // An older listing (started before we asked) is running: its answer may predate our change. Wait for it
            // (never longer than it may run, nor than our own budget), then start or join a newer one.
            var remaining = Timeout - _time.GetElapsedTime(flight.StartedAt);
            if (remaining <= TimeSpan.Zero)
            {
                return TimedOut("listing the VMs", $"a VM listing has been running for over {Timeout.TotalSeconds:0} s");
            }

            try
            {
                await flight.Task.WaitAsync(remaining < left ? remaining : left, _time, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return TimedOut("listing the VMs", $"a VM listing has been running for over {Timeout.TotalSeconds:0} s");
            }
        }
    }

    public Task<DiskRemovalResult> RemoveDiskAsync(Guid vmId, AttachedVirtualDisk disk, CancellationToken cancellationToken) =>
        GuardAsync($"removing a disk from VM {vmId}", JobWait + Timeout, token => _inner.RemoveDiskAsync(vmId, disk, token), error => error, r => r.Value as HyperVError, cancellationToken);

    public Task<VirtualDiskSizeResult> GetVirtualDiskSizeAsync(string path, CancellationToken cancellationToken) =>
        GuardAsync($"reading the size of {path}", Timeout, token => _inner.GetVirtualDiskSizeAsync(path, token), error => error, r => r.Value as HyperVError, cancellationToken);

    public Task<VirtualDiskInfoResult> GetVirtualDiskInfoAsync(string path, CancellationToken cancellationToken) =>
        GuardAsync($"reading {path}", Timeout, token => _inner.GetVirtualDiskInfoAsync(path, token), error => error, r => r.Value as HyperVError, cancellationToken);

    public Task<DiskCreateResult> CreateVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken) =>
        GuardAsync($"creating {path}", JobWait + Timeout, token => _inner.CreateVirtualDiskAsync(path, sizeBytes, token), error => error, r => r.Value as HyperVError, cancellationToken);

    public Task<DiskAttachResult> AttachDiskAsync(Guid vmId, string path, CancellationToken cancellationToken) =>
        GuardAsync($"attaching {path} to VM {vmId}", JobWait + Timeout, token => _inner.AttachDiskAsync(vmId, path, token), error => error, r => r.Value as HyperVError, cancellationToken);

    public Task<DiskResizeResult> ResizeVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken) =>
        GuardAsync($"resizing {path}", JobWait + Timeout, token => _inner.ResizeVirtualDiskAsync(path, sizeBytes, token), error => error, r => r.Value as HyperVError, cancellationToken);

    /// <summary>
    /// A caller's own wait cap (item 9) ran out while the listing it waits for is still running: a timeout for this
    /// caller, not counted again in <see cref="TimedOutCalls"/> (the listing itself is counted when the guard gives up).
    /// </summary>
    private HyperVError CallerCapReached() =>
        HyperVError.Timeout($"Hyper-V didn't answer: no VM listing answered within {CallBudget.TotalSeconds:0} s");

    private HyperVError TimedOut(string what, string message)
    {
        Volatile.Write(ref _lastTimedOut, what);
        Interlocked.Increment(ref _timedOut);
        return HyperVError.Timeout($"Hyper-V didn't answer: {message}");
    }

    private async Task<TResult> GuardAsync<TResult>(
        string what,
        TimeSpan budget,
        Func<CancellationToken, Task<TResult>> call,
        Func<HyperVError, TResult> fail,
        Func<TResult, HyperVError?> errorOf,
        CancellationToken cancellationToken)
    {
        var probe = false;
        var capped = 0;
        lock (_lock)
        {
            if (_stuck > 0 && !_recovered)
            {
                var atCap = _stuck >= MaxStuckCalls;
                var capProbeDue = !atCap || _lastCapProbe is not { } last || _time.GetElapsedTime(last) >= CapProbeInterval;
                if (_probeInFlight || !capProbeDue)
                {
                    return fail(TimedOut(what, $"{_stuck} earlier call(s) are still stuck; not {what} until one call answers"));
                }

                if (atCap)
                {
                    _lastCapProbe = _time.GetTimestamp();
                    capped = _stuck;
                }

                _probeInFlight = probe = true;
            }
        }

        if (capped > 0)
        {
            _logger.LogError(
                "{Count} Hyper-V calls are still stuck; restart the agent to free them. Probing Hyper-V once now ({What}); the next probe in {Minutes} min",
                capped, what, CapProbeInterval.TotalMinutes);
        }

        var deadline = new CancellationTokenSource(budget, _time);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        Task<TResult> task;
        try
        {
            task = call(linked.Token);
        }
        catch
        {
            EndProbe(probe);
            Dispose(deadline, linked);
            throw;
        }

        // The token sources live until the call itself ends (an abandoned call may still be using its token).
        _ = task.ContinueWith(_ => Dispose(deadline, linked), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            var result = await task.WaitAsync(budget + GuardMargin, _time, cancellationToken).ConfigureAwait(false);
            if (errorOf(result) is { TimedOut: true })
            {
                Volatile.Write(ref _lastTimedOut, what);
                Interlocked.Increment(ref _timedOut);
            }
            else
            {
                MarkRecovered();
            }

            return result;
        }
        catch (TimeoutException)
        {
            // The call ignored its timeout (stuck in native code): leave it to finish on its own, and remember it.
            lock (_lock)
            {
                _stuck++;
                _recovered = false;
            }

            _ = task.ContinueWith(_ =>
            {
                lock (_lock)
                {
                    _stuck--;
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            _logger.LogWarning(
                "Hyper-V call ({What}) didn't return within {Seconds} s and was abandoned; until Hyper-V answers again, other calls fail at once except one probe at a time",
                what, (budget + GuardMargin).TotalSeconds);
            return fail(TimedOut(what, $"{what} didn't return within {(budget + GuardMargin).TotalSeconds:0} s"));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The inner call honoured its deadline by cancelling.
            return fail(TimedOut(what, $"{what} didn't finish within {budget.TotalSeconds:0} s"));
        }
        finally
        {
            EndProbe(probe);
        }
    }

    private void MarkRecovered()
    {
        lock (_lock)
        {
            _recovered = true;
        }
    }

    private void EndProbe(bool probe)
    {
        if (probe)
        {
            lock (_lock)
            {
                _probeInFlight = false;
            }
        }
    }

    private static void Dispose(CancellationTokenSource deadline, CancellationTokenSource linked)
    {
        linked.Dispose();
        deadline.Dispose();
    }
}
