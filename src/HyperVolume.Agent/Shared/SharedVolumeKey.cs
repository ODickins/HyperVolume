using System.Collections.Concurrent;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Shared;

/// <summary>
/// A shared volume's identity (plan 07): its pool folder and its name, or <see cref="SharedVolumeFiles.HeartbeatName"/>
/// (<c>_o2hb</c>) for the pool's OCFS2 heartbeat volume. Its own type, so it can never be mixed up with an exclusive
/// <see cref="VolumeKey"/> (a shared name and an exclusive name may be equal; they are different volumes).
/// </summary>
public readonly record struct SharedVolumeKey(string Pool, string Name) : IComparable<SharedVolumeKey>
{
    public bool IsHeartbeat => string.Equals(Name, SharedVolumeFiles.HeartbeatName, StringComparison.Ordinal);

    public static SharedVolumeKey Heartbeat(string pool) => new(pool, SharedVolumeFiles.HeartbeatName);

    public int CompareTo(SharedVolumeKey other)
    {
        var pool = string.CompareOrdinal(Pool, other.Pool);
        return pool != 0 ? pool : string.CompareOrdinal(Name, other.Name);
    }

    public override string ToString() => $"{Pool}/{Name}";
}

/// <summary>
/// Per-shared-volume lock shared by the shared reconciler and the shared request handler (never <see cref="VolumeLocks"/>),
/// with the same change stamp as the exclusive rule S1: a request that changed a volume (a holder lease taken or
/// released, an attach or removal attempted) marks it, and a cycle that started before skips it (only renews).
/// </summary>
public sealed class SharedVolumeLocks : KeyedLocks<SharedVolumeKey>
{
    private readonly ConcurrentDictionary<SharedVolumeKey, long> _changed = new();
    private long _stamp;

    public long CurrentStamp => Interlocked.Read(ref _stamp);

    public void MarkChanged(SharedVolumeKey volume) => _changed[volume] = Interlocked.Increment(ref _stamp);

    public bool ChangedSince(SharedVolumeKey volume, long stamp) => _changed.TryGetValue(volume, out var changed) && changed > stamp;

    /// <summary>Marks the volume changed on dispose, only once <see cref="SharedVolumeChangeMark.Set"/> was called.</summary>
    public SharedVolumeChangeMark MarkChangedOnExit(SharedVolumeKey volume) => new(this, volume);
}

/// <summary>See <see cref="SharedVolumeLocks.MarkChangedOnExit"/>.</summary>
public sealed class SharedVolumeChangeMark(SharedVolumeLocks locks, SharedVolumeKey volume) : IDisposable
{
    private bool _set;

    public void Set() => _set = true;

    public void Dispose()
    {
        if (_set)
        {
            locks.MarkChanged(volume);
        }
    }
}
