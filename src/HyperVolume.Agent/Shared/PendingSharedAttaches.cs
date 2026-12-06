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
/// <item>the pair is pending (<see cref="IsPending"/>): <see cref="GuardedSharedDiskHost"/> records each attach call
/// Hyper-V was asked to do that timed out, failed without an answer or was cancelled by its caller. Each recorded call
/// protects the pair on its own: while it runs, and after it ended without a definite answer (timed out, cancelled,
/// faulted: its job may still run) for <see cref="PendingFor"/> from that end. A definite end (attached, no free slot, a
/// Hyper-V error that isn't a timeout) drops only that call's protection, never another call's, and a new call never
/// shortens what an earlier one still holds.</item>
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
    /// How long a call that ended without a definite answer keeps its pair pending, and the startup window: past the
    /// longest job wait (5 min at the 300 s maximum <c>HyperVTimeoutSeconds</c>) plus the guard's budget and margin.
    /// </summary>
    public static readonly TimeSpan PendingFor = TimeSpan.FromMinutes(15);

    private readonly TimeProvider _time;
    private readonly SharedVolumeLocks? _locks;
    private readonly DateTimeOffset _startedUtc;
    private readonly Lock _lock = new();
    private readonly Dictionary<(SharedVolumeKey Key, Guid VmId), List<RecordedCall>> _calls = [];
    private readonly Dictionary<(SharedVolumeKey Key, Guid VmId), (long Sequence, DateTimeOffset AtUtc)> _lastEnd = [];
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

    /// <summary>The end counter now: take it before the VM listing a release will be decided from.</summary>
    public long EndSnapshot
    {
        get
        {
            lock (_lock)
            {
                return _endSequence;
            }
        }
    }

    /// <summary>Recorded attach calls for (volume, VM) that haven't ended yet (abandoned by the guard, or cancelled by their caller).</summary>
    public int RunningFor(SharedVolumeKey key, Guid vmId)
    {
        lock (_lock)
        {
            return _calls.TryGetValue((key, vmId), out var calls) ? calls.Count(c => c.Running) : 0;
        }
    }

    /// <summary>A recorded attach call for (volume, VM) is running, or ended without a definite answer less than <see cref="PendingFor"/> ago.</summary>
    public bool IsPending(SharedVolumeKey key, Guid vmId)
    {
        lock (_lock)
        {
            return Prune((key, vmId)) is { Count: > 0 };
        }
    }

    /// <summary>
    /// Why (volume, VM) is pending and until when: null when it isn't. <see cref="PendingBlock.UntilUtc"/> is null while a
    /// recorded call is still running (its end, then <see cref="PendingFor"/>, decides); otherwise the latest protection's
    /// end, with that call's outcome as the reason (for the host log only: it may name paths).
    /// </summary>
    public PendingBlock? PendingUntil(SharedVolumeKey key, Guid vmId)
    {
        lock (_lock)
        {
            if (Prune((key, vmId)) is not { } calls)
            {
                return null;
            }

            if (calls.Any(c => c.Running))
            {
                return new PendingBlock(null, "an earlier attach call is still running in Hyper-V");
            }

            var latest = calls.MaxBy(c => c.Until)!;
            return new PendingBlock(latest.Until, latest.Reason);
        }
    }

    /// <summary>A recorded attach call for (volume, VM) ended after <paramref name="snapshot"/> was taken.</summary>
    public bool EndedSince(SharedVolumeKey key, Guid vmId, long snapshot)
    {
        lock (_lock)
        {
            return _lastEnd.TryGetValue((key, vmId), out var end) && end.Sequence > snapshot;
        }
    }

    /// <summary>
    /// Records an attach Hyper-V was asked to do that may still complete. <paramref name="call"/>: the inner call. When it
    /// ends: a definite answer drops this call's protection, anything else keeps it for <see cref="PendingFor"/> from then;
    /// the end is counted and the volume's change stamp marked in the same step.
    /// </summary>
    public void Add(SharedVolumeKey key, Guid vmId, Task<DiskAttachResult> call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var slot = (key, vmId);
        var recorded = new RecordedCall();
        lock (_lock)
        {
            if (!_calls.TryGetValue(slot, out var calls))
            {
                _calls[slot] = calls = [];
            }

            calls.Add(recorded);
        }

        call.ContinueWith(ended =>
        {
            var definite = IsDefinite(ended);
            lock (_lock)
            {
                var now = _time.GetUtcNow();
                if (_calls.TryGetValue(slot, out var calls))
                {
                    if (definite)
                    {
                        calls.Remove(recorded);
                    }
                    else
                    {
                        recorded.Running = false;
                        recorded.Until = now + PendingFor;
                        recorded.Reason = Outcome(ended);
                    }

                    Prune(slot);
                }

                _lastEnd[slot] = (++_endSequence, now);
                PruneEnds(now);

                // In the same step: whoever sees the call no longer running also sees the end and the change stamp.
                _locks?.MarkChanged(key);
            }
        },CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>The VM's holder lease on <paramref name="key"/> may be released: past the startup window and nothing pending for the pair.</summary>
    public bool MayRelease(SharedVolumeKey key, Guid vmId) => !InStartupWindow && !IsPending(key, vmId);

    /// <summary><see cref="MayRelease"/> and no recorded call for the pair ended since <paramref name="snapshot"/> (taken before the listing).</summary>
    public bool MayReleaseSince(SharedVolumeKey key, Guid vmId, long snapshot) => MayRelease(key, vmId) && !EndedSince(key, vmId, snapshot);

    /// <summary>The call ended with an answer that settles whether the disk got attached.</summary>
    internal static bool IsDefinite(Task<DiskAttachResult> ended) =>
        ended.IsCompletedSuccessfully && ended.Result.Value is AttachedVirtualDisk or NoFreeScsiSlot or HyperVError { TimedOut: false };

    private static string Outcome(Task<DiskAttachResult> ended) =>
        ended.IsCanceled ? "the earlier attach call was cancelled"
        : ended.IsFaulted ? $"the earlier attach call failed: {ended.Exception!.GetBaseException().Message}"
        : ended.Result.Value is HyperVError error ? $"the earlier attach call timed out: {error.Message}"
        : "the earlier attach call ended without a definite answer";

    /// <summary>Drops the pair's calls that no longer protect it (and the pair when none is left). Under the lock.</summary>
    private List<RecordedCall>? Prune((SharedVolumeKey, Guid) slot)
    {
        if (!_calls.TryGetValue(slot, out var calls))
        {
            return null;
        }

        var now = _time.GetUtcNow();
        calls.RemoveAll(c => !c.Running && c.Until <= now);
        if (calls.Count == 0)
        {
            _calls.Remove(slot);
            return null;
        }

        return calls;
    }

    /// <summary>Forgets ends older than <see cref="PendingFor"/> of pairs with nothing running. Under the lock.</summary>
    private void PruneEnds(DateTimeOffset now)
    {
        foreach (var (slot, end) in _lastEnd.ToList())
        {
            if (now - end.AtUtc > PendingFor && !(_calls.TryGetValue(slot, out var calls) && calls.Any(c => c.Running)))
            {
                _lastEnd.Remove(slot);
            }
        }
    }

    /// <summary>One recorded call: running until it ends; after an indefinite end, protecting until <see cref="Until"/>.</summary>
    private sealed class RecordedCall
    {
        public bool Running { get; set; } = true;

        public DateTimeOffset Until { get; set; }

        public string Reason { get; set; } = "";
    }
}

/// <summary>Why a (volume, VM) is pending (host log only) and until when (null: a call is still running).</summary>
public sealed record PendingBlock(DateTimeOffset? UntilUtc, string Reason);
