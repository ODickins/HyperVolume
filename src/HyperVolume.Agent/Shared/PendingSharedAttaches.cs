using System.Collections.Concurrent;

namespace HyperVolume.Agent.Shared;

/// <summary>
/// Shared attaches that timed out and may still complete in Hyper-V (plan 07 review): per (volume, VM), recorded by
/// <see cref="HyperV.GuardedSharedDiskHost"/>. While one is pending, or while the shared guard has abandoned calls still
/// stuck, that VM's holder lease must never be released: "attached ⇒ a holder lease exists" is what delete relies on, and
/// a late attach would otherwise leave a disk attached with no lease. An abandoned call's entry clears when the call
/// ends; one whose Hyper-V job outran its wait (no call left to watch) clears after <see cref="PendingFor"/>.
/// </summary>
public sealed class PendingSharedAttaches(TimeProvider timeProvider)
{
    /// <summary>How long a timed-out attach with no call left to watch counts as pending (well past any job wait).</summary>
    public static readonly TimeSpan PendingFor = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<(SharedVolumeKey Key, Guid VmId), DateTimeOffset> _pending = new();

    /// <summary>The shared guard's abandoned calls still running (set by the guard; 0 without one).</summary>
    public Func<int> StuckCalls { get; set; } = () => 0;

    /// <summary>Records a timed-out attach. <paramref name="stillRunning"/>: the abandoned call; the entry clears when it ends.</summary>
    public void Add(SharedVolumeKey key, Guid vmId, Task? stillRunning)
    {
        _pending[(key, vmId)] = timeProvider.GetUtcNow() + PendingFor;
        stillRunning?.ContinueWith(_ => _pending.TryRemove((key, vmId), out DateTimeOffset _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>A later attach of the same volume to the same VM completed: nothing pending any more.</summary>
    public void Clear(SharedVolumeKey key, Guid vmId) => _pending.TryRemove((key, vmId), out _);

    public bool IsPending(SharedVolumeKey key, Guid vmId)
    {
        if (!_pending.TryGetValue((key, vmId), out var until))
        {
            return false;
        }

        if (timeProvider.GetUtcNow() < until)
        {
            return true;
        }

        _pending.TryRemove((key, vmId), out _);
        return false;
    }

    /// <summary>The VM's holder lease on <paramref name="key"/> may be released: no pending attach and no stuck shared call.</summary>
    public bool MayRelease(SharedVolumeKey key, Guid vmId) => StuckCalls() == 0 && !IsPending(key, vmId);
}
