using System.Collections.Concurrent;
using HyperVolume.Agent.HyperV;

namespace HyperVolume.Agent.Shared;

/// <summary>
/// Shared attaches that may still complete in Hyper-V (plan 07 review): per (volume, VM), recorded by
/// <see cref="GuardedSharedDiskHost"/> when an attach it started timed out or its caller cancelled it. While one is
/// pending, or while any abandoned attach call is still running, that VM's holder lease must never be released:
/// "attached ⇒ a holder lease exists" is what delete relies on, and a late attach would otherwise leave a disk attached
/// with no lease.
/// <list type="bullet">
/// <item>An entry is removed only when its call finished with a definite answer: attached, no free slot, or a Hyper-V
/// error that isn't a timeout. A call that ends timed out, cancelled or faulted (its job may still be running) re-arms the
/// entry for <see cref="PendingFor"/> from then.</item>
/// <item>After an agent start nothing about earlier calls is known: <see cref="SeedAfterStart"/> marks every holder lease
/// this host wrote as pending until <see cref="PendingFor"/> after the start.</item>
/// </list>
/// </summary>
public sealed class PendingSharedAttaches
{
    /// <summary>
    /// How long a possibly running attach counts as pending: past the longest job wait (5 min at the 300 s maximum
    /// <c>HyperVTimeoutSeconds</c>) plus the guard's budget and margin.
    /// </summary>
    public static readonly TimeSpan PendingFor = TimeSpan.FromMinutes(15);

    private readonly TimeProvider _time;
    private readonly DateTimeOffset _startedUtc;
    private readonly ConcurrentDictionary<(SharedVolumeKey Key, Guid VmId), Entry> _pending = new();
    private int _running;

    public PendingSharedAttaches(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _time = timeProvider;
        _startedUtc = timeProvider.GetUtcNow();
    }

    /// <summary>Attach calls recorded here that haven't ended yet (abandoned by the guard, or cancelled by their caller).</summary>
    public int RunningAttaches => Volatile.Read(ref _running);

    /// <summary>The startup window is still open (<see cref="SeedAfterStart"/> has an effect).</summary>
    public bool InStartupWindow => _time.GetUtcNow() < _startedUtc + PendingFor;

    /// <summary>
    /// Records an attach Hyper-V was asked to do that may still complete. <paramref name="call"/>: the inner call; when it
    /// ends, the entry is removed on a definite answer and re-armed otherwise.
    /// </summary>
    public void Add(SharedVolumeKey key, Guid vmId, Task<DiskAttachResult> call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var entry = new Entry(_time.GetUtcNow() + PendingFor);
        _pending[(key, vmId)] = entry;
        Interlocked.Increment(ref _running);
        call.ContinueWith(ended =>
        {
            Interlocked.Decrement(ref _running);
            if (IsDefinite(ended))
            {
                // Only this entry: a later attempt's own entry stays.
                _pending.TryRemove(new KeyValuePair<(SharedVolumeKey, Guid), Entry>((key, vmId), entry));
            }
            else
            {
                _pending.TryUpdate((key, vmId), new Entry(_time.GetUtcNow() + PendingFor), entry);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// After an agent start: every (volume, VM) of a holder lease this host wrote counts as pending until
    /// <see cref="PendingFor"/> after the start (an attach from before the restart may still complete). No-op once that
    /// window has passed; never shortens an entry.
    /// </summary>
    public void SeedAfterStart(IEnumerable<(SharedVolumeKey Key, Guid VmId)> holders)
    {
        ArgumentNullException.ThrowIfNull(holders);
        var until = _startedUtc + PendingFor;
        if (_time.GetUtcNow() >= until)
        {
            return;
        }

        foreach (var holder in holders)
        {
            _pending.AddOrUpdate(holder, new Entry(until), (_, existing) => existing.Until >= until ? existing : new Entry(until));
        }
    }

    /// <summary>A later attach of the same volume to the same VM completed: nothing pending any more.</summary>
    public void Clear(SharedVolumeKey key, Guid vmId) => _pending.TryRemove((key, vmId), out _);

    public bool IsPending(SharedVolumeKey key, Guid vmId)
    {
        if (!_pending.TryGetValue((key, vmId), out var entry))
        {
            return false;
        }

        if (_time.GetUtcNow() < entry.Until)
        {
            return true;
        }

        _pending.TryRemove(new KeyValuePair<(SharedVolumeKey, Guid), Entry>((key, vmId), entry));
        return false;
    }

    /// <summary>The VM's holder lease on <paramref name="key"/> may be released: nothing pending for it and no attach call still running.</summary>
    public bool MayRelease(SharedVolumeKey key, Guid vmId) => RunningAttaches == 0 && !IsPending(key, vmId);

    /// <summary>The call ended with an answer that settles whether the disk got attached.</summary>
    internal static bool IsDefinite(Task<DiskAttachResult> ended) =>
        ended.IsCompletedSuccessfully && ended.Result.Value is AttachedVirtualDisk or NoFreeScsiSlot or HyperVError { TimedOut: false };

    /// <summary>Reference identity: removal and re-arming touch only the entry they were made for.</summary>
    private sealed class Entry(DateTimeOffset until)
    {
        public DateTimeOffset Until { get; } = until;
    }
}
