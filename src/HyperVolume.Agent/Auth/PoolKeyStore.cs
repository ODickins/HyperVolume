using System.Collections.Concurrent;

namespace HyperVolume.Agent.Auth;

/// <summary>
/// The agent's view of each pool's <c>_pool.json</c>: cached by path + last-write time + length, so a key rotated on
/// another host is picked up on the next request without a restart; and re-read at least every
/// <see cref="RefreshInterval"/> anyway, because every rotated file has the same length and a restore or copy can keep
/// the old last-write time. A missing file is created (exclusively); an
/// unreadable one is reported (Error, once per version of the file) and never overwritten. Each new version of the file
/// (on creation, at first load, after a change) has its ACL checked; a too-open one is logged at Error. Callers must have checked
/// that the VHDX root is available: this never decides that on its own. Never logs a key.
/// </summary>
public sealed class PoolKeyStore(IPoolKeyAclVerifier acl, TimeProvider timeProvider, ILogger<PoolKeyStore> logger)
{
    /// <summary>A cached file is re-read after this long even if its last-write time and length look unchanged.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    /// <param name="LoadedAt">Monotonic timestamp of the read.</param>
    private sealed record CacheEntry(DateTime LastWriteUtc, long Length, PoolKeyResult Result, long LoadedAt);

    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _reportedUnreadable = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<PoolKeyResult>>> _loading = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads a key file (tests replace it to observe or gate loads).</summary>
    internal Func<string, CancellationToken, Task<PoolKeyResult>> Reader { get; init; } = PoolKeyFiles.ReadAsync;

    /// <summary>
    /// The pool's keys, creating the file if it doesn't exist yet. <paramref name="poolPath"/> must exist. A load is
    /// asynchronous (a busy file is retried with <c>Task.Delay</c>, never a blocked thread) and single-flight per path:
    /// concurrent requests for the same pool share one read.
    /// </summary>
    public async Task<PoolKeyResult> GetAsync(string poolPath, string pool, CancellationToken cancellationToken)
    {
        var path = PoolKeyFiles.PathFor(poolPath);
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            _cache.TryRemove(path, out _);
            return Ensure(poolPath, pool);
        }

        if (_cache.TryGetValue(path, out var cached) && cached.LastWriteUtc == info.LastWriteTimeUtc && cached.Length == info.Length
            && timeProvider.GetElapsedTime(cached.LoadedAt) < RefreshInterval)
        {
            return cached.Result;
        }

        var load = _loading.GetOrAdd(path, _ => new Lazy<Task<PoolKeyResult>>(() => LoadAsync(poolPath, path, info, pool)));
        return await load.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One shared load: not tied to any one request's cancellation; leaves the in-flight table when done.</summary>
    private async Task<PoolKeyResult> LoadAsync(string poolPath, string path, FileInfo info, string pool)
    {
        try
        {
            var result = await Reader(poolPath, CancellationToken.None).ConfigureAwait(false);
            Remember(path, info, pool, result);
            return result;
        }
        finally
        {
            _loading.TryRemove(path, out _);
        }
    }

    private void Remember(string path, FileInfo info, string pool, PoolKeyResult result)
    {
        switch (result.Value)
        {
            case PoolKeyFound { Key: var key }:
                _reportedUnreadable.TryRemove(path, out _);
                var unchanged = _cache.TryGetValue(path, out var previous) && previous.Result.Value is PoolKeyFound { Key: var before }
                    && before == key && previous.LastWriteUtc == info.LastWriteTimeUtc && previous.Length == info.Length;
                _cache[path] = new CacheEntry(info.LastWriteTimeUtc, info.Length, result, timeProvider.GetTimestamp());
                if (!unchanged)
                {
                    // A new version of the file (first load, or changed): its ACL may have been changed with it.
                    CheckAcl(path, pool);
                }

                break;
            case PoolKeyUnreadable unreadable:
                // Cached too: a broken file isn't re-read (with retries) on every request, only when it changes (or refreshes).
                _cache[path] = new CacheEntry(info.LastWriteTimeUtc, info.Length, result, timeProvider.GetTimestamp());
                ReportUnreadable(path, info.LastWriteTimeUtc, pool, unreadable);
                break;
            case PoolKeyBusy busy:
                logger.LogDebug("Key file of pool {Pool} is busy: {Reason}", pool, busy.Reason);
                break;
        }
    }

    /// <summary>
    /// Creates the pool's key file if it is missing (exclusive create; a racing agent's file wins). Called whenever a
    /// pool folder is created or first used. Never replaces an existing file.
    /// </summary>
    public PoolKeyResult Ensure(string poolPath, string pool)
    {
        var result = PoolKeyFiles.Create(poolPath, timeProvider.GetUtcNow());
        switch (result.Value)
        {
            case PoolKeyFound { Created: true }:
                var path = PoolKeyFiles.PathFor(poolPath);
                logger.LogInformation("Created the key file {Path} for pool {Pool}", path, pool);
                CheckAcl(path, pool);
                // Cache this version, so the first request doesn't load (and check) it again.
                var info = new FileInfo(path);
                if (info.Exists)
                {
                    _cache[path] = new CacheEntry(info.LastWriteTimeUtc, info.Length, result, timeProvider.GetTimestamp());
                }

                break;
            case PoolKeyUnreadable unreadable:
                ReportUnreadable(PoolKeyFiles.PathFor(poolPath), DateTime.MinValue, pool, unreadable);
                break;
        }

        return result;
    }

    private void CheckAcl(string path, string pool)
    {
        switch (acl.Verify(path).Value)
        {
            case PoolKeyAclTooOpen open:
                logger.LogError(
                    "The key file {Path} of pool {Pool} is accessible by {Principals}; only SYSTEM and Administrators should be able to read, change or own it. Fix the ACLs of the pool folder and the file, then rotate the key ('HyperVolume.Agent.exe auth rotate-key').",
                    path, pool, string.Join(", ", open.Principals));
                break;
            case PoolKeyAclUnknown unknown:
                logger.LogWarning("Could not check the ACL of the key file {Path} of pool {Pool}: {Reason}", path, pool, unknown.Reason);
                break;
        }
    }

    private void ReportUnreadable(string path, DateTime version, string pool, PoolKeyUnreadable unreadable)
    {
        if (_reportedUnreadable.TryGetValue(path, out var reported) && reported == version)
        {
            return;
        }

        _reportedUnreadable[path] = version;
        logger.LogError(
            "The key file of pool {Pool} can't be used: {Reason}. Requests from that pool's VMs are refused (poolKeyUnavailable) until it is fixed; the agent never overwrites it.",
            pool, unreadable.Reason);
    }
}
