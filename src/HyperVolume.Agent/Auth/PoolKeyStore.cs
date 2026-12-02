using System.Collections.Concurrent;

namespace HyperVolume.Agent.Auth;

/// <summary>The key file exists: its version (last-write time and length).</summary>
internal sealed record KeyFileFound(DateTime LastWriteUtc, long Length);

/// <summary>The file system confirmed there is no key file (or no pool folder).</summary>
internal sealed record KeyFileNotFound;

/// <summary>The stat itself failed (I/O error, access denied, storage hiccup): whether the file exists is unknown.</summary>
internal sealed record KeyFileStatFailed(string Reason);

internal union KeyFileStat(KeyFileFound, KeyFileNotFound, KeyFileStatFailed);

/// <summary>
/// The agent's view of each pool's <c>_pool.json</c>: cached by path + last-write time + length, so a key rotated on
/// another host is picked up on the next request without a restart; and re-read at least every
/// <see cref="RefreshInterval"/> anyway, because every rotated file has the same length and a restore or copy can keep
/// the old last-write time. A missing file is created (exclusively); an
/// unreadable one is reported (Error, once per version of the file) and never overwritten. Every (re)load checks the
/// file's and the pool folder's ACLs: a key file others can modify or own is not trusted (fail closed, see
/// <see cref="Vet"/>). Callers must have checked that the VHDX root is available: this never decides that on its own.
/// Never logs a key.
/// </summary>
public sealed class PoolKeyStore(IPoolKeyAclVerifier acl, TimeProvider timeProvider, ILogger<PoolKeyStore> logger)
{
    /// <summary>A cached file is re-read after this long even if its last-write time and length look unchanged.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    /// <summary>How long a request waits for a shared key-file load before it gets <see cref="PoolKeyBusy"/> (hung storage).</summary>
    public static readonly TimeSpan DefaultLoadTimeout = TimeSpan.FromSeconds(10);

    /// <summary>A failing stat of a key file is logged at Warning at most this often per file.</summary>
    public static readonly TimeSpan StatFailureLogInterval = TimeSpan.FromMinutes(1);

    /// <summary>A key file is refreshed in the background (<see cref="RefreshInBackground"/>) at most this often.</summary>
    public static readonly TimeSpan BackgroundRefreshInterval = TimeSpan.FromSeconds(5);

    /// <param name="LoadedAt">Monotonic timestamp of the read.</param>
    private sealed record CacheEntry(DateTime LastWriteUtc, long Length, PoolKeyResult Result, long LoadedAt);

    /// <summary>One shared check/load of a key file, run on the thread pool by whoever registered it.</summary>
    private sealed class SharedLoad
    {
        private readonly TaskCompletionSource<PoolKeyResult> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _timeoutLogged;

        public Task<PoolKeyResult> Task => _result.Task;

        /// <summary>Runs <paramref name="load"/> on the thread pool; <paramref name="done"/> runs before the result is published.</summary>
        public void Start(Func<Task<PoolKeyResult>> load, Action done) =>
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    var result = await load().ConfigureAwait(false);
                    done();
                    _result.SetResult(result);
                }
                catch (Exception ex)
                {
                    done();
                    _result.SetException(ex);
                }
            });

        /// <summary>True the first time a waiter timed out on this load (so it is logged once, not per request).</summary>
        public bool FirstTimeout() => Interlocked.Exchange(ref _timeoutLogged, 1) == 0;
    }

    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _reportedUnreadable = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _reportedMissing = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (string Verdict, (DateTime, long) Version)> _aclReported = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SharedLoad> _loading = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _backgroundRefreshed = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (long LastLogged, int Suppressed)> _statFailures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Stats a key file, telling "not found" from "the stat failed" (R3-008: <see cref="FileInfo.Exists"/> is false for
    /// both). Tests replace it to inject failures.
    /// </summary>
    internal Func<string, KeyFileStat> Stat { get; init; } = StatFile;

    private static KeyFileStat StatFile(string path)
    {
        try
        {
            // GetAttributes throws FileNotFound/DirectoryNotFound for a missing file and the real error otherwise.
            _ = File.GetAttributes(path);
            var info = new FileInfo(path);
            return new KeyFileFound(info.LastWriteTimeUtc, info.Length);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new KeyFileNotFound();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new KeyFileStatFailed(ex.Message);
        }
    }

    /// <summary>
    /// Reads a key file, checking its ACL through the same handle (R3-003). Tests replace it to observe or gate loads; a
    /// reader that doesn't check the ACL leaves <see cref="Vet"/> to check it by path.
    /// </summary>
    internal Func<string, CancellationToken, Task<PoolKeyResult>> Reader { get; init; } = (poolPath, ct) => PoolKeyFiles.ReadAsync(poolPath, acl.Verify, ct);

    /// <summary>How long a request waits for the shared load (tests shorten it).</summary>
    internal TimeSpan LoadTimeout { get; init; } = DefaultLoadTimeout;

    /// <summary>
    /// The pool's keys, creating the file if it doesn't exist yet. <paramref name="poolPath"/> must exist. All file I/O
    /// (the stat, the read, and creating a missing file) runs in one shared task on the thread pool per path, never on
    /// the caller's thread: concurrent requests for the same pool share it. A caller waits at most
    /// <see cref="LoadTimeout"/> (then <see cref="PoolKeyBusy"/>, retryable; the load carries on and later callers join
    /// it, so a hung CSV ties up one thread per pool, not one per request) and stops waiting when its own
    /// <paramref name="cancellationToken"/> is cancelled. The shared load itself is not tied to any request's cancellation.
    /// </summary>
    public Task<PoolKeyResult> GetAsync(string poolPath, string pool, CancellationToken cancellationToken) =>
        GetAsync(poolPath, pool, ensureFolder: null, cancellationToken);

    /// <inheritdoc cref="GetAsync(string, string, CancellationToken)"/>
    /// <param name="ensureFolder">
    /// Run first inside the shared load (so off the caller's thread, single-flight and under the same timeout, R3-006):
    /// checks or creates the pool folder. If it isn't ready the result is <see cref="PoolKeyFolderUnavailable"/>.
    /// </param>
    public async Task<PoolKeyResult> GetAsync(string poolPath, string pool, Func<Pools.PoolFolderResult>? ensureFolder, CancellationToken cancellationToken)
    {
        var load = StartOrJoin(poolPath, pool, ensureFolder);
        try
        {
            return await load.Task.WaitAsync(LoadTimeout, timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (load.FirstTimeout())
            {
                logger.LogWarning(
                    "Reading the key file of pool {Pool} has taken longer than {Timeout}; that pool's requests get poolKeyUnavailable until it completes (the storage may be hung)",
                    pool, LoadTimeout);
            }

            return new PoolKeyBusy($"reading the key file took longer than {LoadTimeout}");
        }
    }

    /// <summary>
    /// Starts the shared load of the pool's key file without waiting for it (R3-004: a rate-limited VM's request was
    /// rejected by the cached copy, which may predate a rotation, so the next request should see the file as it is now).
    /// Joins a load already in flight, and starts at most one per <see cref="BackgroundRefreshInterval"/> per file, so a
    /// flood of failing requests costs at most that much I/O. Never throws; the load's outcome lands in the cache.
    /// </summary>
    public void RefreshInBackground(string poolPath, string pool)
    {
        var path = PoolKeyFiles.PathFor(poolPath);
        var now = timeProvider.GetTimestamp();
        while (true)
        {
            if (_backgroundRefreshed.TryGetValue(path, out var last))
            {
                if (timeProvider.GetElapsedTime(last, now) < BackgroundRefreshInterval)
                {
                    return;
                }

                if (_backgroundRefreshed.TryUpdate(path, now, last))
                {
                    break;
                }
            }
            else if (_backgroundRefreshed.TryAdd(path, now))
            {
                break;
            }
        }

        // Observed here, so a failed load is never an unobserved task exception (requests report their own failures).
        _ = StartOrJoin(poolPath, pool).Task.ContinueWith(
            static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>The load in flight for the pool's key file, if any (tests).</summary>
    internal Task? InFlight(string poolPath) => _loading.TryGetValue(PoolKeyFiles.PathFor(poolPath), out var load) ? load.Task : null;

    /// <summary>
    /// The shared load for the pool's key file: the one in flight (whoever started it decided whether it checks the
    /// folder first), or a new one started on the thread pool.
    /// </summary>
    private SharedLoad StartOrJoin(string poolPath, string pool, Func<Pools.PoolFolderResult>? ensureFolder = null)
    {
        var path = PoolKeyFiles.PathFor(poolPath);
        var candidate = new SharedLoad();
        var load = _loading.GetOrAdd(path, candidate);
        if (ReferenceEquals(load, candidate))
        {
            // Registered first: start it. It leaves the in-flight table just before its result is published.
            candidate.Start(
                async () => ensureFolder?.Invoke().Value is Pools.PoolFolderUnavailable unavailable
                    ? new PoolKeyFolderUnavailable(unavailable.Reason)
                    : await RefreshAsync(poolPath, path, pool).ConfigureAwait(false),
                () => _loading.TryRemove(new KeyValuePair<string, SharedLoad>(path, candidate)));
        }

        return load;
    }

    /// <summary>
    /// The cached result for a pool folder if it was loaded less than <see cref="RefreshInterval"/> ago, without any
    /// file I/O (not even a stat); null otherwise. For callers that accept that much staleness (rate-limited VMs).
    /// </summary>
    public PoolKeyResult? TryGetFresh(string poolPath) =>
        _cache.TryGetValue(PoolKeyFiles.PathFor(poolPath), out var cached) && timeProvider.GetElapsedTime(cached.LoadedAt) < RefreshInterval
            ? (PoolKeyResult?)cached.Result
            : null;

    /// <summary>
    /// The shared load: stat, then the cached result if the file is unchanged and fresh, else a read (or create, if
    /// confirmed missing). A stat that fails (rather than finding nothing) keeps the cached result (R3-008).
    /// </summary>
    private async Task<PoolKeyResult> RefreshAsync(string poolPath, string path, string pool)
    {
        KeyFileFound file;
        switch (Stat(path).Value)
        {
            case KeyFileStatFailed failed:
                return StatFailed(path, pool, failed);
            case KeyFileNotFound:
                _cache.TryRemove(path, out _);
                return Ensure(poolPath, pool);
            case KeyFileFound found:
                file = found;
                break;
            default:
                return new PoolKeyBusy("unexpected key file state");
        }

        SeenAgain(path, pool);
        if (_cache.TryGetValue(path, out var cached) && cached.LastWriteUtc == file.LastWriteUtc && cached.Length == file.Length
            && timeProvider.GetElapsedTime(cached.LoadedAt) < RefreshInterval)
        {
            return cached.Result;
        }

        var result = await Reader(poolPath, CancellationToken.None).ConfigureAwait(false);
        return Remember(path, (file.LastWriteUtc, file.Length), pool, result);
    }

    /// <summary>
    /// The stat failed: whether the file exists is unknown, so nothing is dropped, created or reported missing. The
    /// cached result (whatever it was, an untrusted verdict included) stays in use; with none, the request gets a
    /// retryable <see cref="PoolKeyBusy"/>. A Warning at most every <see cref="StatFailureLogInterval"/> per file.
    /// </summary>
    private PoolKeyResult StatFailed(string path, string pool, KeyFileStatFailed failed)
    {
        var now = timeProvider.GetTimestamp();
        var log = false;
        var suppressed = 0;
        _statFailures.AddOrUpdate(path,
            _ =>
            {
                log = true;
                return (now, 0);
            },
            (_, state) =>
            {
                if (timeProvider.GetElapsedTime(state.LastLogged, now) >= StatFailureLogInterval)
                {
                    log = true;
                    suppressed = state.Suppressed;
                    return (now, 0);
                }

                log = false;
                return (state.LastLogged, state.Suppressed + 1);
            });

        var cached = _cache.TryGetValue(path, out var entry) ? entry.Result : (PoolKeyResult?)null;
        if (log)
        {
            logger.LogWarning(
                "Could not check the key file {Path} of pool {Pool}: {Reason}. {Action}. {Suppressed} similar failure(s) were not logged.",
                path, pool, failed.Reason, cached is null ? "That pool's requests get poolKeyUnavailable until it can be checked" : "Using the key file as last read", suppressed);
        }

        return cached ?? new PoolKeyBusy($"cannot check '{path}': {failed.Reason}");
    }

    /// <summary>The key file exists: a later loss must be reported again (R3-008), and stat failures have cleared.</summary>
    private void SeenAgain(string path, string pool)
    {
        _statFailures.TryRemove(path, out _);
        if (_reportedMissing.TryRemove(path, out _))
        {
            logger.LogInformation("The key file {Path} of pool {Pool} is present again", path, pool);
        }
    }

    /// <summary>Caches a read result; a key is vetted (ACL) on every read, so the cache holds what requests may use.</summary>
    private PoolKeyResult Remember(string path, (DateTime LastWriteUtc, long Length) version, string pool, PoolKeyResult result)
    {
        switch (result.Value)
        {
            case PoolKeyFound:
                _reportedUnreadable.TryRemove(path, out _);
                result = Vet(path, version, pool, result);
                _cache[path] = new CacheEntry(version.LastWriteUtc, version.Length, result, timeProvider.GetTimestamp());
                break;
            case PoolKeyUnreadable unreadable:
                // Cached too: a broken file isn't re-read (with retries) on every request, only when it changes (or refreshes).
                _cache[path] = new CacheEntry(version.LastWriteUtc, version.Length, result, timeProvider.GetTimestamp());
                ReportUnreadable(path, version.LastWriteUtc, pool, unreadable);
                break;
            case PoolKeyBusy busy:
                logger.LogDebug("Key file of pool {Pool} is busy: {Reason}", pool, busy.Reason);
                break;
        }

        return result;
    }

    /// <summary>
    /// Creates the pool's key file if it is missing (exclusive create; a racing agent's file wins), but only in a new or
    /// empty pool folder: in a folder already in use (volumes, leases) a missing key file is <see cref="PoolKeyMissing"/>
    /// with an Error, and only <c>auth init</c> creates one. Called whenever a pool folder is created, and by a request's
    /// load when the file is missing. Never replaces an existing file.
    /// Returns what requests may use: a key whose file fails the ACL check is <see cref="PoolKeyUntrusted"/>.
    /// </summary>
    public PoolKeyResult Ensure(string poolPath, string pool)
    {
        var path = PoolKeyFiles.PathFor(poolPath);
        var stat = Stat(path).Value;
        if (stat is KeyFileStatFailed failed)
        {
            // R3-008: unknown is not missing: never report it missing, and never create a key blind.
            return StatFailed(path, pool, failed);
        }

        if (stat is KeyFileNotFound && InUse(poolPath) is { } evidence)
        {
            // R2-005: a pool in use whose key file is gone (deleted, lost in a restore) must not silently get a new key:
            // that would lock out every node of the cluster with no hint why. A human runs 'auth init' and updates the Secret.
            if (_reportedMissing.TryAdd(path, 0))
            {
                logger.LogError(
                    "The key file {Path} of pool {Pool} is missing, but the pool folder is in use ({Evidence}). The agent won't create a new key on its own: that pool's requests get poolKeyUnavailable. If the key file can't be restored, run 'HyperVolume.Agent.exe auth init{PoolArgument}' on a Hyper-V host and put the new key into the cluster's {Secret} Secret ('auth show-key').",
                    path, pool, evidence, pool == Pools.PoolNames.DefaultFolder ? "" : " --pool " + pool, RequestAuthoriser.SecretName);
            }

            return new PoolKeyMissing();
        }

        _reportedMissing.TryRemove(path, out _);
        var result = PoolKeyFiles.Create(poolPath, timeProvider.GetUtcNow());
        switch (result.Value)
        {
            case PoolKeyFound { Created: true }:
                logger.LogInformation("Created the key file {Path} for pool {Pool}", path, pool);
                var info = new FileInfo(path);
                result = Vet(path, (info.LastWriteTimeUtc, info.Length), pool, result);
                // Cache this version, so the first request doesn't load (and check) it again.
                if (info.Exists)
                {
                    _cache[path] = new CacheEntry(info.LastWriteTimeUtc, info.Length, result, timeProvider.GetTimestamp());
                }

                break;
            case PoolKeyFound:
                // Another agent created it meanwhile: read it again with the ACL taken from the reading handle (R3-003).
                result = PoolKeyFiles.Read(poolPath, acl.Verify);
                if (result.Value is PoolKeyFound)
                {
                    var current = new FileInfo(path);
                    result = Vet(path, (current.LastWriteTimeUtc, current.Length), pool, result);
                }

                break;
            case PoolKeyUnreadable unreadable:
                ReportUnreadable(path, DateTime.MinValue, pool, unreadable);
                break;
            case PoolKeyWriteFailed writeFailed:
                logger.LogError(
                    "Could not create the key file of pool {Pool}: {Reason}. That pool's requests get poolKeyUnavailable until it can be created.",
                    pool, writeFailed.Reason);
                break;
        }

        return result;
    }

    /// <summary>
    /// Why the pool folder counts as in use (any file other than the reserved ones and leftover key temp files, e.g. a
    /// volume or a lease), or null for a new or empty folder, where a key may be created automatically.
    /// </summary>
    private static string? InUse(string poolPath)
    {
        try
        {
            var other = Directory.EnumerateFiles(poolPath)
                .Select(Path.GetFileName)
                .FirstOrDefault(name => name is not null && !Volumes.VolumeFiles.IsReservedFile(name)
                    && !(name.StartsWith(PoolKeyFiles.FileName + ".", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)));
            return other is null ? null : $"it contains '{other}'";
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Can't tell: don't create a key blind.
            return $"its files can't be listed: {ex.Message}";
        }
    }

    /// <summary>
    /// Checks the key file's and the pool folder's ACLs (R2-004), on every (re)load of the file, so an ACL-only change is
    /// seen within <see cref="RefreshInterval"/>. The key file's verdict is the one taken through the handle the key was
    /// read from (<see cref="PoolKeyFound.Acl"/>, R3-003): someone who can replace files in the folder can't get a
    /// planted key trusted by restoring the real file before the check. Only a key this agent just created (whose value
    /// didn't come from the file) is checked by path. A key file that others can modify, re-permission or own, or whose ACL
    /// can't be read, is not trusted: <see cref="PoolKeyUntrusted"/> (fail closed). Read-only exposure of the file, and a
    /// folder others can create or delete files in, are logged at Error but don't refuse requests. Each problem is logged
    /// when it first appears, when it changes, and for each new version of the file; not on every refresh.
    /// </summary>
    private PoolKeyResult Vet(string path, (DateTime, long) version, string pool, PoolKeyResult found)
    {
        var fileAcl = found.Value is PoolKeyFound { Acl: { } fromHandle } ? fromHandle : acl.Verify(path);
        var folder = Path.GetDirectoryName(path)!;
        switch (acl.VerifyFolder(folder).Value)
        {
            case PoolKeyAclTooOpen open:
                ReportAcl(folder, version, $"open:{string.Join(",", open.Principals)}", () => logger.LogError(
                    "The pool folder {PoolFolder} of pool {Pool} lets {Principals} create, delete or re-permission files in it: they could replace the key file. {Advice}",
                    folder, pool, string.Join(", ", open.Principals), AuthCommand.UntrustedKeyAdvice(pool)));
                break;
            case PoolKeyAclUnknown unknown:
                ReportAcl(folder, version, $"unknown:{unknown.Reason}", () => logger.LogWarning(
                    "Could not check the ACL of the pool folder {PoolFolder} of pool {Pool}: {Reason}", folder, pool, unknown.Reason));
                break;
            default:
                ReportAclCleared(folder, pool);
                break;
        }

        switch (fileAcl.Value)
        {
            case PoolKeyAclUnsafe @unsafe:
                ReportAcl(path, version, $"unsafe:{string.Join(",", @unsafe.Principals)}", () => logger.LogError(
                    "The key file {Path} of pool {Pool} can be changed, replaced, re-permissioned or is owned by {Principals}: someone could have planted a key they know. The agent doesn't trust it: that pool's requests get poolKeyUnavailable. {Advice}",
                    path, pool, string.Join(", ", @unsafe.Principals), AuthCommand.UntrustedKeyAdvice(pool)));
                return new PoolKeyUntrusted($"the key file can be modified or is owned by {string.Join(", ", @unsafe.Principals)}");
            case PoolKeyAclUnknown unknown:
                ReportAcl(path, version, $"unknown:{unknown.Reason}", () => logger.LogError(
                    "Could not check the ACL of the key file {Path} of pool {Pool}: {Reason}. The agent doesn't trust a key file it can't check: that pool's requests get poolKeyUnavailable. {Advice}",
                    path, pool, unknown.Reason, AuthCommand.UntrustedKeyAdvice(pool)));
                return new PoolKeyUntrusted($"the key file's ACL can't be read: {unknown.Reason}");
            case PoolKeyAclTooOpen open:
                ReportAcl(path, version, $"open:{string.Join(",", open.Principals)}", () => logger.LogError(
                    "The key file {Path} of pool {Pool} is readable by {Principals}; only SYSTEM and Administrators should be able to read, change or own it. {Advice}",
                    path, pool, string.Join(", ", open.Principals), AuthCommand.UntrustedKeyAdvice(pool)));
                return found;
            default:
                ReportAclCleared(path, pool);
                return found;
        }
    }

    private void ReportAcl(string path, (DateTime, long) version, string verdict, Action log)
    {
        if (_aclReported.TryGetValue(path, out var reported) && reported.Verdict == verdict && reported.Version == version)
        {
            return;
        }

        _aclReported[path] = (verdict, version);
        log();
    }

    private void ReportAclCleared(string path, string pool)
    {
        if (_aclReported.TryRemove(path, out _))
        {
            logger.LogInformation("The ACL of {Path} (pool {Pool}) is restricted to SYSTEM and Administrators again", path, pool);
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
