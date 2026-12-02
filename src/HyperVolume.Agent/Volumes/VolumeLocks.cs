using System.Collections.Concurrent;

namespace HyperVolume.Agent.Volumes;

/// <summary>
/// In-process, per-volume mutual exclusion shared by the reconciler and (later) the attach/detach handlers,
/// so a lease acquired for an attach in progress is never seen as stale. Cross-host exclusion is the
/// lease file's job, not this one's.
/// </summary>
public sealed class VolumeLocks
{
    private readonly ConcurrentDictionary<VolumeKey, SemaphoreSlim> _locks = new();

    public async Task<IDisposable> AcquireAsync(VolumeKey volume, CancellationToken cancellationToken)
    {
        var semaphore = _locks.GetOrAdd(volume, static _ => new SemaphoreSlim(1, 1));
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
