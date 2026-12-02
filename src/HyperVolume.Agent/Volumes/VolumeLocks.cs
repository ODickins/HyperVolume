using System.Collections.Concurrent;

namespace HyperVolume.Agent.Volumes;

/// <summary>In-process mutual exclusion per key. Cross-host exclusion is the lease file's job, not this one's.</summary>
public abstract class KeyedLocks<TKey>
    where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, SemaphoreSlim> _locks;

    protected KeyedLocks(IEqualityComparer<TKey>? comparer = null) => _locks = new(comparer);

    public async Task<IDisposable> AcquireAsync(TKey key, CancellationToken cancellationToken)
    {
        var semaphore = _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Releaser(semaphore);
    }

    private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                semaphore.Release();
            }
        }
    }
}

/// <summary>
/// Per-volume lock shared by the reconciler and the volume request handlers, so a lease acquired for an attach in
/// progress is never seen as stale. Every volume operation holds it from start to finish.
/// <para>
/// Also a change stamp: the reconciler lists VMs once per cycle, so an attach or detach that finishes after that
/// listing would look like a stale lease (or a missing one). Handlers <see cref="MarkChanged"/> under the lock; the
/// reconciler skips any volume <see cref="ChangedSince"/> its listing and looks again next cycle.
/// </para>
/// </summary>
public sealed class VolumeLocks : KeyedLocks<VolumeKey>
{
    private readonly ConcurrentDictionary<VolumeKey, long> _changed = new();
    private long _stamp;

    public long CurrentStamp => Interlocked.Read(ref _stamp);

    public void MarkChanged(VolumeKey volume) => _changed[volume] = Interlocked.Increment(ref _stamp);

    public bool ChangedSince(VolumeKey volume, long stamp) => _changed.TryGetValue(volume, out var changed) && changed > stamp;

    /// <summary>
    /// Marks the volume changed when disposed. Dispose it before the lock, so the mark covers the whole operation:
    /// any cycle that started before the operation finished then skips the volume.
    /// </summary>
    public IDisposable MarkChangedOnExit(VolumeKey volume) => new ChangeMark(this, volume);

    private sealed class ChangeMark(VolumeLocks locks, VolumeKey volume) : IDisposable
    {
        public void Dispose() => locks.MarkChanged(volume);
    }
}

/// <summary>Per-pool lock around quota check + create/resize, so two requests can't both fit into the same headroom.</summary>
public sealed class PoolLocks() : KeyedLocks<string>(StringComparer.Ordinal);

/// <summary>Per-VM lock around attach, so two attaches never pick the same SCSI slot.</summary>
public sealed class VmLocks : KeyedLocks<Guid>;
