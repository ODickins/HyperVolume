using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Shared;
using HyperVolume.Agent.Storage;

namespace HyperVolume.Agent.HyperV;

/// <summary>
/// Bounds every <see cref="ISharedDiskHost"/> call exactly as <see cref="GuardedHyperVHost"/> bounds the exclusive
/// calls (budget = the timeout for queries, <see cref="GuardedHyperVHost.JobWaitFor"/> + the timeout for job calls,
/// awaited for at most budget + <see cref="GuardedHyperVHost.GuardMargin"/>, then abandoned), with <b>its own</b> stuck-call
/// count and breaker (plan 07 D1): a hung VHD Set call never trips the existing guard, whose behaviour was verified on
/// the real host. Also the last guard on paths, before any Hyper-V call:
/// <list type="bullet">
/// <item><see cref="AttachSharedDiskAsync"/> only for <c>VhdRoot\_shared\&lt;pool&gt;\&lt;name or _o2hb&gt;\disk.vhds</c>.</item>
/// <item><see cref="RemoveSharedDiskAsync"/> only for that <c>disk.vhds</c> or its member <c>disk_&lt;GUID&gt;.avhdx</c>
/// (when Hyper-V reports the member as the attached path): never any other <c>.avhdx</c>.</item>
/// <item>Every other call only for paths under <c>VhdRoot\_shared\</c>.</item>
/// </list>
/// A refused path is a <see cref="HyperVError"/> and no Hyper-V call is made.
/// </summary>
public sealed class GuardedSharedDiskHost : ISharedDiskHost
{
    private readonly ISharedDiskHost _inner;
    private readonly IVhdRootState _root;
    private readonly HyperVCallGuard _guard;
    private readonly PendingSharedAttaches? _pending;

    /// <param name="pending">Where attaches that may still complete (timed out, or cancelled by the caller after Hyper-V was asked) are recorded; null in tests that don't need it.</param>
    public GuardedSharedDiskHost(ISharedDiskHost inner, IVhdRootState root, TimeSpan timeout, TimeProvider timeProvider, ILogger<GuardedSharedDiskHost> logger, PendingSharedAttaches? pending = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _root = root;
        _guard = new HyperVCallGuard(timeout, timeProvider, logger);
        _pending = pending;
    }

    /// <summary>The service's guard: <c>Agent:HyperVTimeoutSeconds</c> over the CIM host.</summary>
    public GuardedSharedDiskHost(CimSharedDiskHost inner, IVhdRootState root, AgentOptions agent, TimeProvider timeProvider, ILogger<GuardedSharedDiskHost> logger, PendingSharedAttaches pending)
        : this(inner, root, (agent ?? throw new ArgumentNullException(nameof(agent))).HyperVTimeout, timeProvider, logger, pending)
    {
    }

    public TimeSpan Timeout => _guard.Timeout;

    /// <summary>Where this guard records attaches that may still complete (the DI singleton; tests check the wiring).</summary>
    internal PendingSharedAttaches? PendingAttaches => _pending;

    /// <summary>Abandoned VHD Set calls that haven't ended yet.</summary>
    public int StuckCalls => _guard.StuckCalls;

    private TimeSpan JobBudget => GuardedHyperVHost.JobWaitFor(_guard.Timeout) + _guard.Timeout;

    public Task<VhdSetCreateResult> CreateVhdSetAsync(string path, long sizeBytes, CancellationToken cancellationToken) =>
        RefuseOutside(path) is { } refused
            ? Task.FromResult<VhdSetCreateResult>(refused)
            : _guard.RunAsync($"creating VHD Set {path}", JobBudget, token => _inner.CreateVhdSetAsync(path, sizeBytes, token), e => e, r => r.Value as HyperVError, cancellationToken);

    public Task<VhdSetMembersResult> GetVhdSetMembersAsync(string path, CancellationToken cancellationToken) =>
        RefuseOutside(path) is { } refused
            ? Task.FromResult<VhdSetMembersResult>(refused)
            : _guard.RunAsync($"reading the members of {path}", JobBudget, token => _inner.GetVhdSetMembersAsync(path, token), e => e, r => r.Value as HyperVError, cancellationToken);

    public Task<SharedStorageResult> ValidateSharedStorageAsync(string path, CancellationToken cancellationToken) =>
        RefuseOutside(path) is { } refused
            ? Task.FromResult<SharedStorageResult>(refused)
            : _guard.RunAsync($"validating persistent reservations for {path}", JobBudget, token => _inner.ValidateSharedStorageAsync(path, token), e => e, r => r.Value as HyperVError, cancellationToken);

    public async Task<DiskAttachResult> AttachSharedDiskAsync(Guid vmId, string path, CancellationToken cancellationToken)
    {
        if (_root.Path is not { } root || SharedVolumeFiles.ParseDisk(root, path) is not { IsMember: false } parsed)
        {
            return new HyperVError($"Refusing to attach {path} as a shared disk: only VhdRoot\\_shared\\<pool>\\<name>\\{SharedVolumeFiles.DiskFileName} is ever attached with persistent reservations.");
        }

        Task<DiskAttachResult>? call = null;
        DiskAttachResult result;
        try
        {
            result = await _guard.RunAsync($"attaching shared disk {path} to VM {vmId}", JobBudget, token => call = _inner.AttachSharedDiskAsync(vmId, path, token),
                e => e, r => r.Value as HyperVError, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (call is not null)
        {
            // The caller gave up, but Hyper-V was asked: the attach may still complete.
            _pending?.Add(parsed.Key, vmId, call);
            throw;
        }
        catch (Exception ex) when (call is not null)
        {
            // Hyper-V was asked and the call failed without an answer: the attach may still have taken effect.
            _pending?.Add(parsed.Key, vmId, call);
            return HyperVError.Timeout($"attaching shared disk {path} to VM {vmId} failed without an answer ({ex.Message}); it may still complete");
        }

        // A timed-out attach Hyper-V was asked to do may still complete: until it provably can't, the VM's holder lease is
        // never released. A breaker refusal (the call never started) records nothing.
        if (_pending is not null && call is not null && result.Value is HyperVError { TimedOut: true })
        {
            _pending.Add(parsed.Key, vmId, call);
        }

        return result;
    }

    public Task<DiskRemovalResult> RemoveSharedDiskAsync(Guid vmId, AttachedVirtualDisk disk, IReadOnlyCollection<string> recordedMembers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(recordedMembers);
        if (_root.Path is not { } root || !SharedVolumeFiles.IsRemovable(root, disk.Path, recordedMembers))
        {
            return Task.FromResult<DiskRemovalResult>(new HyperVError($"Refusing to remove {disk.Path} from VM {vmId} as a shared disk: it isn't a shared volume's disk.vhds, or a VHD Set member its volume.json records, under VhdRoot\\_shared\\."));
        }

        return _guard.RunAsync($"removing shared disk {disk.Path} from VM {vmId}", JobBudget, token => _inner.RemoveSharedDiskAsync(vmId, disk, recordedMembers, token), e => e, r => r.Value as HyperVError, cancellationToken);
    }

    /// <summary>Reads the live size first and refuses any shrink (and a resize whose size can't be read) before the job.</summary>
    public async Task<DiskResizeResult> ResizeVhdSetAsync(string path, long sizeBytes, CancellationToken cancellationToken)
    {
        if (RefuseOutside(path) is { } refused)
        {
            return refused;
        }

        switch ((await GetVhdSetInfoAsync(path, cancellationToken).ConfigureAwait(false)).Value)
        {
            case VirtualDiskInfo info when sizeBytes < info.VirtualSizeBytes:
                return new HyperVError($"Refusing to shrink VHD Set {path} from {info.VirtualSizeBytes} to {sizeBytes} bytes.");
            case HyperVError error:
                return new HyperVError($"Not resizing VHD Set {path}: its size can't be read first ({error.Message})", error.WmiCode, error.TimedOut);
        }

        return await _guard.RunAsync($"resizing VHD Set {path}", JobBudget, token => _inner.ResizeVhdSetAsync(path, sizeBytes, token), e => e, r => r.Value as HyperVError, cancellationToken).ConfigureAwait(false);
    }

    public Task<VirtualDiskInfoResult> GetVhdSetInfoAsync(string path, CancellationToken cancellationToken) =>
        RefuseOutside(path) is { } refused
            ? Task.FromResult<VirtualDiskInfoResult>(refused)
            : _guard.RunAsync($"reading VHD Set {path}", _guard.Timeout, token => _inner.GetVhdSetInfoAsync(path, token), e => e, r => r.Value as HyperVError, cancellationToken);

    public Task<CriticalErrorActionResult> GetCriticalErrorActionAsync(Guid vmId, CancellationToken cancellationToken) =>
        _guard.RunAsync($"reading the critical error action of VM {vmId}", _guard.Timeout, token => _inner.GetCriticalErrorActionAsync(vmId, token), e => e, r => r.Value as HyperVError, cancellationToken);

    private HyperVError? RefuseOutside(string path) =>
        _root.Path is { } root && SharedVolumeFiles.IsUnderShared(root, path)
            ? null
            : new HyperVError($"Refusing a VHD Set call for {path}: it isn't under VhdRoot\\_shared\\.");
}

/// <summary>
/// The guard and breaker of <see cref="GuardedHyperVHost"/>, duplicated for the shared code's own instances (plan 07:
/// existing classes untouched, a new instance never shares the existing guard's stuck-call count). See
/// <see cref="GuardedHyperVHost"/> for the rules.
/// </summary>
internal sealed class HyperVCallGuard(TimeSpan timeout, TimeProvider time, ILogger logger)
{
    private readonly Lock _lock = new();
    private int _stuck;
    private bool _recovered = true;
    private bool _probeInFlight;
    private long? _lastCapProbe;

    public TimeSpan Timeout => timeout;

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

    public async Task<TResult> RunAsync<TResult>(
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
                var atCap = _stuck >= GuardedHyperVHost.MaxStuckCalls;
                var capProbeDue = !atCap || _lastCapProbe is not { } last || time.GetElapsedTime(last) >= GuardedHyperVHost.CapProbeInterval;
                if (_probeInFlight || !capProbeDue)
                {
                    return fail(HyperVError.Timeout($"Hyper-V didn't answer: {_stuck} earlier VHD Set call(s) are still stuck; not {what} until one call answers"));
                }

                if (atCap)
                {
                    _lastCapProbe = time.GetTimestamp();
                    capped = _stuck;
                }

                _probeInFlight = probe = true;
            }
        }

        if (capped > 0)
        {
            logger.LogError(
                "{Count} Hyper-V VHD Set calls are still stuck; restart the agent to free them. Probing Hyper-V once now ({What}); the next probe in {Minutes} min",
                capped, what, GuardedHyperVHost.CapProbeInterval.TotalMinutes);
        }

        var deadline = new CancellationTokenSource(budget, time);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        Task<TResult> task;
        try
        {
            task = call(linked.Token);
        }
        catch
        {
            EndProbe(probe);
            linked.Dispose();
            deadline.Dispose();
            throw;
        }

        _ = task.ContinueWith(_ =>
        {
            linked.Dispose();
            deadline.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            var result = await task.WaitAsync(budget + GuardedHyperVHost.GuardMargin, time, cancellationToken).ConfigureAwait(false);
            if (errorOf(result) is not { TimedOut: true })
            {
                lock (_lock)
                {
                    _recovered = true;
                }
            }

            return result;
        }
        catch (TimeoutException)
        {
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
            logger.LogWarning(
                "Hyper-V VHD Set call ({What}) didn't return within {Seconds} s and was abandoned; until Hyper-V answers again, other VHD Set calls fail at once except one probe at a time",
                what, (budget + GuardedHyperVHost.GuardMargin).TotalSeconds);
            return fail(HyperVError.Timeout($"Hyper-V didn't answer: {what} didn't return within {(budget + GuardedHyperVHost.GuardMargin).TotalSeconds:0} s"));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return fail(HyperVError.Timeout($"Hyper-V didn't answer: {what} didn't finish within {budget.TotalSeconds:0} s"));
        }
        finally
        {
            EndProbe(probe);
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
}
