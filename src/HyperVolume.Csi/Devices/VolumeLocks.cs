using System.Security.Cryptography;
using System.Text;
using HyperVolume.Csi.Hosting;
using Microsoft.Win32.SafeHandles;

namespace HyperVolume.Csi.Devices;

/// <summary>The volume's cross-process lock is held; dispose to release (the lock file stays).</summary>
public sealed class VolumeLock : IDisposable
{
    private readonly SafeFileHandle _handle;

    internal VolumeLock(SafeFileHandle handle, string path)
    {
        _handle = handle;
        Path = path;
    }

    public string Path { get; }

    public void Dispose()
    {
        if (!_handle.IsClosed)
        {
            LinuxNative.TryFlock(_handle, LinuxNative.LOCK_UN, out _);
            _handle.Dispose();
        }
    }
}

/// <summary>Another process (or another holder in this one) has the lock and kept it for the whole wait.</summary>
public sealed record VolumeLockBusy;

/// <summary>The lock file couldn't be created or locked.</summary>
public sealed record VolumeLockFailed(string Reason);

public union VolumeLockResult(VolumeLock, VolumeLockBusy, VolumeLockFailed);

/// <summary>
/// Design §7: the cross-process per-volume lock, <c>flock(LOCK_EX|LOCK_NB)</c> on
/// <c>&lt;pluginDir&gt;/locks/&lt;sha256(volumeId) hex&gt;</c>. pluginDir is a hostPath shared by the old and new pod
/// during a DaemonSet rollout, so the lock holds across them. Lock files are <b>never deleted</b>: deleting one while
/// another process waits on it would let both believe they hold the lock.
/// </summary>
public sealed class VolumeLocks(string pluginDir, TimeProvider time, TimeSpan? acquireWait = null)
{
    public static readonly TimeSpan DefaultAcquireWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(50);

    public string Directory { get; } = System.IO.Path.Combine(pluginDir, "locks");

    public TimeSpan AcquireWait { get; } = acquireWait ?? DefaultAcquireWait;

    /// <summary>Lower-case hex SHA-256 of the volume ID's UTF-8 bytes (IDs can hold '/', and are up to 128 bytes).</summary>
    public static string FileNameFor(string volumeId) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(volumeId)));

    public string PathFor(string volumeId) => System.IO.Path.Combine(Directory, FileNameFor(volumeId));

    /// <summary>
    /// Whether another holder has the volume's lock right now (the orphan check): one non-blocking <c>flock</c> on the
    /// existing lock file, released at once. No lock file → never locked → false. Never creates anything; an error
    /// counts as held (the orphan check must not report what it can't confirm).
    /// </summary>
    public bool IsHeld(string volumeId)
    {
        var path = PathFor(volumeId);
        var handle = LinuxNative.Open(path, LinuxNative.O_RDWR | LinuxNative.O_CLOEXEC | LinuxNative.O_NOFOLLOW, out var errno);
        if (handle is null)
        {
            return errno != LinuxNative.ENOENT;
        }

        using (handle)
        {
            if (LinuxNative.TryFlock(handle, LinuxNative.LOCK_EX | LinuxNative.LOCK_NB, out _))
            {
                LinuxNative.TryFlock(handle, LinuxNative.LOCK_UN, out _);
                return false;
            }

            return true;
        }
    }

    /// <summary>Tries for up to <see cref="AcquireWait"/>. Only cancellation throws.</summary>
    public async Task<VolumeLockResult> AcquireAsync(string volumeId, CancellationToken cancellationToken)
    {
        var path = PathFor(volumeId);
        try
        {
            System.IO.Directory.CreateDirectory(Directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new VolumeLockFailed($"{Directory} can't be created: {ex.Message}");
        }

        var handle = LinuxNative.Open(
            path, LinuxNative.O_RDWR | LinuxNative.O_CREAT | LinuxNative.O_CLOEXEC | LinuxNative.O_NOFOLLOW, out var errno, mode: 0x180 /* 0600 */);
        if (handle is null)
        {
            return new VolumeLockFailed($"{path} can't be opened: {LinuxNative.Describe(errno)}");
        }

        var start = time.GetTimestamp();
        try
        {
            while (true)
            {
                if (LinuxNative.TryFlock(handle, LinuxNative.LOCK_EX | LinuxNative.LOCK_NB, out errno))
                {
                    var acquired = new VolumeLock(handle, path);
                    handle = null;
                    return acquired;
                }

                if (errno != LinuxNative.EWOULDBLOCK)
                {
                    return new VolumeLockFailed($"flock {path}: {LinuxNative.Describe(errno)}");
                }

                if (time.GetElapsedTime(start) >= AcquireWait)
                {
                    return new VolumeLockBusy();
                }

                await Task.Delay(RetryInterval, time, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            handle?.Dispose();
        }
    }
}

/// <summary>What identifies an operation for joining: the RPC and every argument that changes what it does.</summary>
public sealed record VolumeOperationKey(string Operation, string Arguments);

/// <summary>Another operation on the volume is running here, or another process holds its lock: CSI <c>Aborted</c>.</summary>
public sealed record VolumeOperationAborted(string Reason);

public union VolumeOperationResult<T>(T, VolumeOperationAborted)
    where T : class;

/// <summary>
/// Design §7, the in-process operation table over <see cref="VolumeLocks"/>: per volume at most one operation runs.
/// A call with the same <see cref="VolumeOperationKey"/> joins the running one (kubelet retries after its own timeout);
/// a different one gets <see cref="VolumeOperationAborted"/>. The operation runs detached from the calling RPC's
/// cancellation (a timed-out first call must not kill the work its retry joins) and is tracked by
/// <see cref="DetachedOperations"/>, so shutdown waits for it. It holds the volume's flock throughout.
/// </summary>
public sealed class VolumeOperations(VolumeLocks locks, DetachedOperations detached)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _running = new(StringComparer.Ordinal);

    public int Running
    {
        get
        {
            lock (_gate)
            {
                return _running.Count;
            }
        }
    }

    /// <summary>Whether an operation on <paramref name="volumeId"/> is running in this process.</summary>
    public bool IsRunning(string volumeId)
    {
        lock (_gate)
        {
            return _running.ContainsKey(volumeId);
        }
    }

    /// <param name="operation">The work; runs with the volume's flock held. Not given the caller's token on purpose.</param>
    /// <param name="cancellationToken">Stops this caller's wait only.</param>
    public Task<VolumeOperationResult<T>> RunAsync<T>(
        string volumeId, VolumeOperationKey key, Func<Task<T>> operation, CancellationToken cancellationToken)
        where T : class
    {
        Task<VolumeOperationResult<T>> task;
        lock (_gate)
        {
            if (_running.TryGetValue(volumeId, out var running))
            {
                if (running.Key != key || running.Task is not Task<VolumeOperationResult<T>> same)
                {
                    return Task.FromResult<VolumeOperationResult<T>>(new VolumeOperationAborted(
                        $"another operation ({running.Key.Operation}) is in progress on this volume"));
                }

                task = same;
            }
            else
            {
                var entry = new Entry(key);
                _running.Add(volumeId, entry);
                task = Task.Run(() => RunLockedAsync(volumeId, entry, operation), CancellationToken.None);
                entry.Task = task;
                detached.Track(task);
            }
        }

        return task.WaitAsync(cancellationToken);
    }

    private async Task<VolumeOperationResult<T>> RunLockedAsync<T>(string volumeId, Entry entry, Func<Task<T>> operation)
        where T : class
    {
        VolumeLock? held = null;
        try
        {
            switch ((await locks.AcquireAsync(volumeId, CancellationToken.None).ConfigureAwait(false)).Value)
            {
                case VolumeLock acquired:
                    held = acquired;
                    break;
                case VolumeLockBusy:
                    return new VolumeOperationAborted("another driver process holds this volume's lock (e.g. the previous pod during a rollout)");
                case VolumeLockFailed failed:
                    return new VolumeOperationAborted($"the volume's lock couldn't be taken: {failed.Reason}");
            }

            return await operation().ConfigureAwait(false);
        }
        finally
        {
            // Leave the table first, then release the flock: a new call arriving in between starts fresh (and waits
            // briefly for the flock) instead of joining work that is already finishing.
            lock (_gate)
            {
                if (_running.TryGetValue(volumeId, out var current) && ReferenceEquals(current, entry))
                {
                    _running.Remove(volumeId);
                }
            }

            held?.Dispose();
        }
    }

    private sealed class Entry(VolumeOperationKey key)
    {
        public VolumeOperationKey Key { get; } = key;

        public Task? Task { get; set; }
    }
}
