using System.Collections.Concurrent;
using HyperVolume.Agent.HyperV;

namespace HyperVolume.Agent.Shared;

/// <summary>
/// Shared attaches that may still complete in Hyper-V (plan 07 review). A VM's holder lease on a shared volume must never
/// be released while an attach of that volume to that VM could still complete: "attached ⇒ a holder lease exists" is what
/// delete relies on, and a late attach would otherwise leave a disk attached with no lease. <see cref="MayRelease"/> is
/// false when any of these holds:
/// <list type="bullet">
/// <item>the agent started less than <see cref="PendingFor"/> ago (an attach from before the start may still complete;
/// nothing about it is known, so every volume and VM counts, with no seeding and no lease read);</item>
/// <item>an entry exists for that (volume, VM): <see cref="GuardedSharedDiskHost"/> adds one when an attach Hyper-V was
/// asked to do timed out or its caller cancelled it. It is removed only when that call ends with a definite answer
/// (attached, no free slot, a Hyper-V error that isn't a timeout); a call that ends timed out, cancelled or faulted (its job
/// may still run) re-arms it for <see cref="PendingFor"/> from then;</item>
/// <item>a recorded attach call for that same (volume, VM) is still running.</item>
/// </list>
/// A release decided from a VM listing must also see that no recorded call for the pair ended after it took
/// <see cref="EndSnapshot"/> (before the listing; <see cref="EndedSince"/>): a call that ended with the disk attached in
/// between would otherwise be judged from a listing that doesn't show it yet. Each end also marks the volume's
/// <see cref="SharedVolumeLocks"/> change stamp, so <c>ChangedSince</c> catches it too.
/// <para>The window bounds the agent's call, not the Hyper-V job (an accepted heuristic): a job that outlives
/// <see cref="PendingFor"/> after its call ended isn't covered.</para>
/// </summary>
public sealed class PendingSharedAttaches
{
    /// <summary>
    /// How long a possibly running attach counts as pending, and the startup window: past the longest job wait (5 min at the
    /// 300 s maximum <c>HyperVTimeoutSeconds</c>) plus the guard's budget and margin.
    /// </summary>
    public static readonly TimeSpan PendingFor = TimeSpan.FromMinutes(15);

    private readonly TimeProvider _time;
    private readonly SharedVolumeLocks? _locks;
    private readonly DateTimeOffset _startedUtc;
    private readonly ConcurrentDictionary<(SharedVolumeKey Key, Guid VmId), Entry> _pending = new();
    private readonly ConcurrentDictionary<(SharedVolumeKey Key, Guid VmId), int> _running = new();
    private readonly ConcurrentDictionary<(SharedVolumeKey Key, Guid VmId), long> _lastEnd = new();
    private long _endSequence;

    public PendingSharedAttaches(TimeProvider timeProvider, SharedVolumeLocks? locks = null)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _time = timeProvider;
        _locks = locks;
        _startedUtc = timeProvider.GetUtcNow();
    }

    /// <summary>The agent started less than <see cref="PendingFor"/> ago: no holder lease is released anywhere.</summary>
    public bool InStartupWindow => _time.GetUtcNow() < _startedUtc + PendingFor;

    /// <summary>Recorded attach calls for (volume, VM) that haven't ended yet (abandoned by the guard, or cancelled by their caller).</summary>
    public int RunningFor(SharedVolumeKey key, Guid vmId) => _running.TryGetValue((key, vmId), out var count) ? count : 0;

    /// <summary>The end counter now: take it before the VM listing a release will be decided from.</summary>
    public long EndSnapshot => Interlocked.Read(ref _endSequence);

    /// <summary>A recorded attach call for (volume, VM) ended after <paramref name="snapshot"/> was taken.</summary>
    public bool EndedSince(SharedVolumeKey key, Guid vmId, long snapshot) => _lastEnd.TryGetValue((key, vmId), out var end) && end > snapshot;

    /// <summary>
    /// Records an attach Hyper-V was asked to do that may still complete. <paramref name="call"/>: the inner call; when it
    /// ends, the entry is removed on a definite answer and re-armed otherwise, the end is counted and the volume's change
    /// stamp marked, and only then does the call stop counting as running.
    /// </summary>
    public void Add(SharedVolumeKey key, Guid vmId, Task<DiskAttachResult> call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var slot = (key, vmId);
        var entry = new Entry(_time.GetUtcNow() + PendingFor);
        _running.AddOrUpdate(slot, 1, (_, count) => count + 1);
        _pending[slot] = entry;
        call.ContinueWith(ended =>
        {
            if (IsDefinite(ended))
            {
                // Only this entry: a later attempt's own entry stays.
                _pending.TryRemove(new KeyValuePair<(SharedVolumeKey, Guid), Entry>(slot, entry));
            }
            else
            {
                _pending.TryUpdate(slot, new Entry(_time.GetUtcNow() + PendingFor), entry);
            }

            _lastEnd[slot] = Interlocked.Increment(ref _endSequence);
            _locks?.MarkChanged(key);

            // Last: until here the call counts as running, so no one sees "not running, no entry" too early.
            _running.AddOrUpdate(slot, 0, (_, count) => count - 1);
            _running.TryRemove(new KeyValuePair<(SharedVolumeKey, Guid), int>(slot, 0));
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// A later attach of the same volume to the same VM completed. Only an entry whose last outcome was definite is
    /// dropped, never one still running or re-armed after a call ended without a definite answer (its job may still add the
    /// disk again). Definite outcomes already remove their entry, so this only ever drops such leftovers.
    /// </summary>
    public void Clear(SharedVolumeKey key, Guid vmId)
    {
        if (RunningFor(key, vmId) == 0 && _pending.TryGetValue((key, vmId), out var entry) && entry.Definite)
        {
            _pending.TryRemove(new KeyValuePair<(SharedVolumeKey, Guid), Entry>((key, vmId), entry));
        }
    }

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

    /// <summary>The VM's holder lease on <paramref name="key"/> may be released: past the startup window, nothing pending and no recorded attach call running for it.</summary>
    public bool MayRelease(SharedVolumeKey key, Guid vmId) => !InStartupWindow && RunningFor(key, vmId) == 0 && !IsPending(key, vmId);

    /// <summary><see cref="MayRelease"/> and no recorded call for the pair ended since <paramref name="snapshot"/> (taken before the listing).</summary>
    public bool MayReleaseSince(SharedVolumeKey key, Guid vmId, long snapshot) => MayRelease(key, vmId) && !EndedSince(key, vmId, snapshot);

    /// <summary>The call ended with an answer that settles whether the disk got attached.</summary>
    internal static bool IsDefinite(Task<DiskAttachResult> ended) =>
        ended.IsCompletedSuccessfully && ended.Result.Value is AttachedVirtualDisk or NoFreeScsiSlot or HyperVError { TimedOut: false };

    /// <summary>Reference identity: removal and re-arming touch only the entry they were made for.</summary>
    private sealed class Entry(DateTimeOffset until, bool definite = false)
    {
        public DateTimeOffset Until { get; } = until;

        public bool Definite { get; } = definite;
    }
}
