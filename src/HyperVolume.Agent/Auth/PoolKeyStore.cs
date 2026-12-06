using System.Collections.Concurrent;

namespace HyperVolume.Agent.Auth;

/// <summary>The key file exists: its version (last-write time and length).</summary>
internal sealed record KeyFileFound(DateTime LastWriteUtc, long Length);

/// <summary>The file system confirmed there is no key file (or no <c>_keys</c> folder).</summary>
internal sealed record KeyFileNotFound;

/// <summary>The stat itself failed (I/O error, access denied, storage hiccup): whether the file exists is unknown.</summary>
internal sealed record KeyFileStatFailed(string Reason);

internal union KeyFileStat(KeyFileFound, KeyFileNotFound, KeyFileStatFailed);

/// <summary>
/// The agent's view of each pool's key file (<c>&lt;VhdRoot&gt;\_keys\&lt;pool folder&gt;.json</c>) on the request path. One rule set for every outcome:
/// <list type="number">
/// <item>Every load result is cached, negative ones included. For <see cref="FreshWindow"/> after a load, requests are
/// answered from it with <b>no file I/O at all</b>, whatever key they carry (R4-004).</item>
/// <item>After that, the next request starts one reload: single-flight per file, on the thread pool, bounded by
/// <see cref="LoadTimeout"/>. It checks the pool folder, stats the file, and reads it if it changed or was last read
/// <see cref="RefreshInterval"/> ago (every read re-checks the ACLs of the file and of <c>_keys</c>, so ACL-only changes
/// and same-size rotations are seen within 30 s).</item>
/// <item>A reload that can't tell (stat failed, file busy, load timed out) keeps using the last trusted key only while
/// the file confirmed it less than <see cref="MaxFallbackAge"/> ago; after that, retryable <see cref="PoolKeyBusy"/>
/// (R4-005, R4-006). Not when the stat showed the file changed (R5-004): a busy or slow read of a new version fails
/// closed with <see cref="PoolKeyBusy"/> at once.</item>
/// <item>A definite answer from the file (not found, untrusted, unreadable, a different key) replaces the cached one
/// at once. A confirmed-missing file is created only for a pool not in use (R2-005, R4-007), creating <c>_keys</c> if
/// needed.</item>
/// </list>
/// Each problem is logged when it starts or changes, never per request; that includes a load that throws (R5-007), which
/// is cached as a retryable <see cref="PoolKeyBusy"/> like any other result. Callers must have checked that the VHDX root
/// is available. Never logs a key.
/// </summary>
public sealed class PoolKeyStore(IPoolKeyAclVerifier acl, Pools.IPoolFolderCreator folderCreator, TimeProvider timeProvider, ILogger<PoolKeyStore> logger)
{
    /// <summary>A load's result answers requests for this long without any file I/O.</summary>
    public static readonly TimeSpan FreshWindow = TimeSpan.FromSeconds(5);

    /// <summary>The file is re-read (and its ACL re-checked) at least this often, even if its version looks unchanged.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    /// <summary>When a reload can't tell, the last trusted key is used for at most this long after the file last confirmed it.</summary>
    public static readonly TimeSpan MaxFallbackAge = TimeSpan.FromMinutes(2);

    /// <summary>How long a request waits for a reload before it gets the fallback (hung storage).</summary>
    public static readonly TimeSpan DefaultLoadTimeout = TimeSpan.FromSeconds(10);

    private const string Missing = "missing";

    /// <summary>
    /// The file's last read (its vetted result) and its version then. <paramref name="ConfirmedAt"/>: when a successful
    /// stat or read last found that version (monotonic).
    /// </summary>
    private sealed record FileRead(KeyFileFound Version, PoolKeyResult Result, long ReadAt, long ConfirmedAt);

    /// <summary>What requests get, from <paramref name="AnsweredAt"/> for <paramref name="FreshFor"/>; and the file's last read.</summary>
    private sealed record Entry(PoolKeyResult Answer, long AnsweredAt, TimeSpan FreshFor, FileRead? Read);

    private sealed record SharedLoad(long StartedAt, TaskCompletionSource<PoolKeyResult> Result);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SharedLoad> _loading = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Per key file: the request-path problem last logged (missing, fallback, unavailable, create).</summary>
    private readonly ConcurrentDictionary<string, string> _problems = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _reportedUnreadable = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (string Verdict, (DateTime, long) Version)> _aclReported = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Pool folders already checked for a legacy <c>_pool.json</c> (one Warning per pool per process).</summary>
    private readonly ConcurrentDictionary<string, byte> _legacyChecked = new(StringComparer.OrdinalIgnoreCase);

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

    /// <summary>How long a request waits for a reload (tests shorten it).</summary>
    internal TimeSpan LoadTimeout { get; init; } = DefaultLoadTimeout;

    /// <inheritdoc cref="GetAsync(string, string, Func{Pools.PoolFolderResult}?, CancellationToken)"/>
    public Task<PoolKeyResult> GetAsync(string poolPath, string pool, CancellationToken cancellationToken) =>
        GetAsync(poolPath, pool, ensureFolder: null, cancellationToken);

    /// <summary>
    /// The pool's keys as requests may use them (see the class rules). Never does file I/O on the caller's thread. A
    /// caller waits for a reload until it is <see cref="LoadTimeout"/> old (then gets the fallback; the reload carries on
    /// and later callers join it, so a hung CSV ties up one thread per pool) and stops waiting when its own
    /// <paramref name="cancellationToken"/> is cancelled; the reload itself isn't tied to any request.
    /// </summary>
    /// <param name="ensureFolder">
    /// Run first inside the reload (off the caller's thread, single-flight, under the same timeout, R3-006): checks or
    /// creates the pool folder. If it isn't ready the result is <see cref="PoolKeyFolderUnavailable"/>.
    /// </param>
    public async Task<PoolKeyResult> GetAsync(string poolPath, string pool, Func<Pools.PoolFolderResult>? ensureFolder, CancellationToken cancellationToken)
    {
        var path = PoolKeyFiles.PathFor(poolPath);
        if (_entries.TryGetValue(path, out var cached) && timeProvider.GetElapsedTime(cached.AnsweredAt) < cached.FreshFor)
        {
            return cached.Answer;
        }

        var load = StartOrJoin(poolPath, path, pool, ensureFolder);
        var wait = LoadTimeout - timeProvider.GetElapsedTime(load.StartedAt);
        try
        {
            return await load.Result.Task.WaitAsync(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return Fallback(path, pool, $"reading it has taken longer than {LoadTimeout} (the storage may be hung)", remember: false);
        }
    }

    /// <summary>The reload in flight for the pool's key file, if any (tests).</summary>
    internal Task? InFlight(string poolPath) => _loading.TryGetValue(PoolKeyFiles.PathFor(poolPath), out var load) ? load.Result.Task : null;

    /// <summary>
    /// Creates the pool's key file if the file system confirms it is missing, for a pool not in use only. Called when the
    /// agent creates a pool folder; requests create a missing file through their reload.
    /// </summary>
    public void Ensure(string poolPath, string pool)
    {
        var path = PoolKeyFiles.PathFor(poolPath);
        if (Stat(path).Value is KeyFileNotFound)
        {
            Create(poolPath, path, pool);
        }
    }

    private SharedLoad StartOrJoin(string poolPath, string path, string pool, Func<Pools.PoolFolderResult>? ensureFolder)
    {
        var candidate = new SharedLoad(timeProvider.GetTimestamp(), new(TaskCreationOptions.RunContinuationsAsynchronously));
        var load = _loading.GetOrAdd(path, candidate);
        if (ReferenceEquals(load, candidate))
        {
            // Registered first: start it. It leaves the in-flight table just before its result is published.
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await LoadAsync(poolPath, path, pool, ensureFolder).ConfigureAwait(false);
                    _loading.TryRemove(new KeyValuePair<string, SharedLoad>(path, candidate));
                    candidate.Result.SetResult(result);
                }
                catch (Exception ex)
                {
                    // R5-007: nothing expected throws here, but if something does, cache a retryable answer for the fresh
                    // window like every other outcome (no reload per request) and log it once while it persists.
                    SetProblem(path, "load failed", _ => logger.LogError(ex,
                        "Loading the key file {Path} of pool {Pool} failed unexpectedly. That pool's requests get poolKeyUnavailable until it can be loaded.",
                        path, pool));
                    var result = Remember(path, new PoolKeyBusy("loading the key file failed unexpectedly"), _entries.GetValueOrDefault(path)?.Read);
                    _loading.TryRemove(new KeyValuePair<string, SharedLoad>(path, candidate));
                    candidate.Result.SetResult(result);
                }
            });
        }

        return load;
    }

    /// <summary>One reload: folder, stat, then the last read if the file is unchanged and recent, else a read (or create).</summary>
    private async Task<PoolKeyResult> LoadAsync(string poolPath, string path, string pool, Func<Pools.PoolFolderResult>? ensureFolder)
    {
        var previous = _entries.GetValueOrDefault(path)?.Read;
        if (ensureFolder?.Invoke().Value is Pools.PoolFolderUnavailable unavailable)
        {
            return Remember(path, new PoolKeyFolderUnavailable(unavailable.Reason), previous);
        }

        WarnAboutLegacyKeyFile(poolPath, pool);

        switch (Stat(path).Value)
        {
            case KeyFileNotFound:
                return Create(poolPath, path, pool);
            case KeyFileFound version:
                var now = timeProvider.GetTimestamp();
                if (previous is not null && previous.Version == version && timeProvider.GetElapsedTime(previous.ReadAt, now) < RefreshInterval)
                {
                    return FromFile(path, pool, previous with { ConfirmedAt = now });
                }

                // R5-004: the stat shows the file is no longer the version the cached key came from. Until the new version
                // is read nothing may fall back to the old key: forget the last read now, so a timed-out caller can't either.
                var changed = previous is not null && previous.Version != version;
                if (changed && _entries.TryGetValue(path, out var current))
                {
                    _entries[path] = current with { Read = null };
                }

                var result = await Reader(poolPath, CancellationToken.None).ConfigureAwait(false);
                return result.Value switch
                {
                    PoolKeyBusy busy => Fallback(path, pool, changed ? $"it has changed but can't be read yet: {busy.Reason}" : busy.Reason, remember: true),
                    PoolKeyFound or PoolKeyUnreadable => FromFile(path, pool, Vetted(path, version, pool, result)),
                    _ => Remember(path, result, read: null),
                };
            case KeyFileStatFailed failed:
                return Fallback(path, pool, failed.Reason, remember: true);
            default:
                return Remember(path, new PoolKeyBusy("unexpected key file state"), previous);
        }
    }

    /// <summary>
    /// The file is confirmed missing: creates it (exclusively; a racing agent's file wins), and <c>_keys</c> first if
    /// needed, unless the pool is in use or has had a key (<see cref="InUse"/>), in which case it is
    /// <see cref="PoolKeyMissing"/> with one Error and only <c>auth init</c> creates it.
    /// </summary>
    private PoolKeyResult Create(string poolPath, string path, string pool)
    {
        if (InUse(poolPath) is { } evidence)
        {
            // R2-005 / R4-007: a pool that is or was in use must not silently get a new key: that would lock out every node
            // of the cluster with no hint why. A human restores the file or runs 'auth init' and updates the Secret.
            SetProblem(path, Missing, _ => logger.LogError(
                "The key file {Path} of pool {Pool} is missing, but the pool is in use or has had a key ({Evidence}). The agent won't create a new key on its own: that pool's requests get poolKeyUnavailable. Restore the key file, or run 'HyperVolume.Agent.exe auth init{PoolArgument}' on a Hyper-V host and put the new key into the cluster's {Secret} Secret ('auth show-key').",
                path, pool, evidence, PoolArgument(pool), RequestAuthoriser.SecretName));
            return Remember(path, new PoolKeyMissing(), read: null);
        }

        switch (PoolKeyFiles.EnsureKeysFolder(PoolKeyFiles.RootOf(poolPath), folderCreator).Value)
        {
            case Pools.PoolFolderUnavailable unavailable:
                SetProblem(path, "keys folder", _ => logger.LogWarning(
                    "Could not create the key folder for the key file of pool {Pool}: {Reason}. That pool's requests get vhdRootUnavailable until it can be created.",
                    pool, unavailable.Reason));
                return Remember(path, new PoolKeyFolderUnavailable(unavailable.Reason), read: null);
            case Pools.PoolFolderReady { Created: true, Path: var keysFolder }:
                logger.LogInformation("Created the key folder {KeysFolder} (SYSTEM and Administrators only) for pool {Pool}", keysFolder, pool);
                break;
        }

        var result = PoolKeyFiles.Create(poolPath, timeProvider.GetUtcNow());
        if (result.Value is PoolKeyFound { Created: true })
        {
            logger.LogInformation("Created the key file {Path} for pool {Pool}", path, pool);
        }
        else if (result.Value is PoolKeyFound)
        {
            // Another agent created it meanwhile: read it again with the ACL taken from the reading handle (R3-003).
            result = PoolKeyFiles.Read(poolPath, acl.Verify);
        }

        switch (result.Value)
        {
            case PoolKeyFound or PoolKeyUnreadable when Stat(path).Value is KeyFileFound version:
                return FromFile(path, pool, Vetted(path, version, pool, result));
            case PoolKeyWriteFailed writeFailed:
                SetProblem(path, "create", _ => logger.LogError(
                    "Could not create the key file of pool {Pool}: {Reason}. That pool's requests get poolKeyUnavailable until it can be created.",
                    pool, writeFailed.Reason));
                return Remember(path, result, read: null);
            default:
                return Remember(path, result is { Value: PoolKeyFound } ? new PoolKeyBusy("cannot check the new key file") : result, read: null);
        }
    }

    /// <summary>A read's result as requests may use it: a key is vetted (ACL); an unreadable file is reported once per version.</summary>
    private FileRead Vetted(string path, KeyFileFound version, string pool, PoolKeyResult result)
    {
        if (result.Value is PoolKeyUnreadable unreadable)
        {
            ReportUnreadable(path, version.LastWriteUtc, pool, unreadable);
        }
        else
        {
            _reportedUnreadable.TryRemove(path, out _);
            result = Vet(path, (version.LastWriteUtc, version.Length), pool, result);
        }

        var now = timeProvider.GetTimestamp();
        return new FileRead(version, result, now, now);
    }

    /// <summary>A definite answer from the file: it replaces the cached one, and any request-path problem has cleared.</summary>
    private PoolKeyResult FromFile(string path, string pool, FileRead read)
    {
        if (_problems.TryRemove(path, out var problem))
        {
            logger.LogInformation(problem == Missing ? "The key file {Path} of pool {Pool} is present again" : "The key file {Path} of pool {Pool} can be checked again", path, pool);
        }

        return Remember(path, read.Result, read);
    }

    private PoolKeyResult Remember(string path, PoolKeyResult answer, FileRead? read)
    {
        _entries[path] = new Entry(answer, timeProvider.GetTimestamp(), FreshWindow, read);
        return answer;
    }

    /// <summary>
    /// A reload couldn't tell (stat failed, file busy, timed out). Whether the file exists is unknown, so nothing is
    /// dropped, created or reported missing (R3-008). The last trusted key is used while the file confirmed it less than
    /// <see cref="MaxFallbackAge"/> ago; otherwise the request gets a retryable <see cref="PoolKeyBusy"/>. A timed-out
    /// caller doesn't <paramref name="remember"/> its answer: the reload still running will.
    /// </summary>
    private PoolKeyResult Fallback(string path, string pool, string reason, bool remember)
    {
        var read = _entries.GetValueOrDefault(path)?.Read;
        var now = timeProvider.GetTimestamp();
        var age = read is { Result.Value: PoolKeyFound } ? timeProvider.GetElapsedTime(read.ConfirmedAt, now) : MaxFallbackAge;
        if (age < MaxFallbackAge)
        {
            SetProblem(path, "fallback", _ => logger.LogWarning(
                "Could not check the key file {Path} of pool {Pool}: {Reason}. Using the key last read from it, for at most {MaxAge} after the file last confirmed it.",
                path, pool, reason, MaxFallbackAge));
            if (remember)
            {
                _entries[path] = new Entry(read!.Result, now, Min(FreshWindow, MaxFallbackAge - age), read);
            }

            return read!.Result;
        }

        SetProblem(path, "unavailable", was =>
        {
            if (was == "fallback")
            {
                logger.LogError(
                    "Still can't check the key file {Path} of pool {Pool} ({Reason}), {MaxAge} after it last confirmed the key: that key is no longer used, so that pool's requests get poolKeyUnavailable until the file can be checked.",
                    path, pool, reason, MaxFallbackAge);
            }
            else
            {
                logger.LogWarning(
                    "Could not check the key file {Path} of pool {Pool}: {Reason}. That pool's requests get poolKeyUnavailable until it can be checked.",
                    path, pool, reason);
            }
        });
        PoolKeyResult busy = new PoolKeyBusy($"cannot check '{path}': {reason}");
        return remember ? Remember(path, busy, read) : busy;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <summary>Records the key file's current problem; <paramref name="log"/> (given the previous one) runs only when it changed.</summary>
    private void SetProblem(string path, string problem, Action<string?> log)
    {
        string? previous = null;
        _problems.AddOrUpdate(path, problem, (_, old) =>
        {
            previous = old;
            return problem;
        });
        if (previous != problem)
        {
            log(previous);
        }
    }

    /// <summary>
    /// Why the pool counts as used, or null for a new or empty one, where a key may be created automatically. Used: any
    /// file in the pool folder other than <c>_quota.lock</c> (a volume, a lease, or a legacy <c>_pool.json</c> /
    /// <c>_pool.lock</c>: the pool had a key under the old layout, and its cluster's Secret holds that key), or the
    /// pool's own <c>.lock</c> or <c>.json.*.tmp</c> in <c>_keys</c>, which only a key's create or rotate leaves (R4-007).
    /// A folder whose files can't be listed counts as used (don't create a key blind).
    /// </summary>
    internal static string? InUse(string poolPath)
    {
        try
        {
            var other = Directory.EnumerateFiles(poolPath)
                .Select(Path.GetFileName)
                .FirstOrDefault(name => name is not null
                    && !string.Equals(name, Volumes.VolumeFiles.QuotaLockFileName, StringComparison.OrdinalIgnoreCase));
            if (other is not null)
            {
                return $"the pool folder contains '{other}'";
            }
        }
        catch (DirectoryNotFoundException)
        {
            // A new pool: nothing in it yet.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"the pool folder's files can't be listed: {ex.Message}";
        }

        // Plan 07: the pool's shared volumes count too. No _shared\<pool> → null, exactly as before.
        if (Shared.SharedVolumeFiles.PoolInUse(PoolKeyFiles.RootOf(poolPath), PoolKeyFiles.PoolFolderOf(poolPath)) is { } shared)
        {
            return shared;
        }

        var lockName = Path.GetFileName(PoolKeyFiles.LockPathFor(poolPath));
        var tempPrefix = Path.GetFileName(PoolKeyFiles.PathFor(poolPath)) + ".";
        try
        {
            var leftover = Directory.EnumerateFiles(PoolKeyFiles.KeysFolderFor(poolPath), PoolKeyFiles.PoolFolderOf(poolPath) + ".*")
                .Select(Path.GetFileName)
                .FirstOrDefault(name => name is not null
                    && (string.Equals(name, lockName, StringComparison.OrdinalIgnoreCase)
                        || (name.StartsWith(tempPrefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))));
            return leftover is null ? null : $"the key folder contains '{leftover}'";
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"the key folder's files can't be listed: {ex.Message}";
        }
    }

    private static string PoolArgument(string pool) => pool == Pools.PoolNames.DefaultFolder ? "" : " --pool " + pool;

    /// <summary>
    /// A <c>_pool.json</c> left in the pool folder by an older version is never read or trusted (Hyper-V re-permissions
    /// pool folders); one Warning per pool per process tells the admin it is unused, how to get a key in <c>_keys</c>,
    /// and to delete it. The agent never deletes it. Checked again on a later load only if the stat failed.
    /// </summary>
    private void WarnAboutLegacyKeyFile(string poolPath, string pool)
    {
        if (_legacyChecked.ContainsKey(poolPath))
        {
            return;
        }

        var legacy = Path.Combine(poolPath, Volumes.VolumeFiles.LegacyPoolKeyFileName);
        switch (Volumes.VolumeFiles.Stat(legacy).Value)
        {
            case Volumes.VolumeFileFound when _legacyChecked.TryAdd(poolPath, 0):
                logger.LogWarning(
                    "The pool folder of pool {Pool} has {LegacyFile} from an older HyperVolume version. It is no longer used: pool keys live in {KeysFolder} now. If the pool has no key there yet, run 'HyperVolume.Agent.exe auth init{PoolArgument}' on a Hyper-V host and put the new key into the cluster's {Secret} Secret ('auth show-key'). Then delete {LegacyFile} (and {LegacyLock}, if present); the agent never deletes them.",
                    pool, legacy, PoolKeyFiles.KeysFolderFor(poolPath), PoolArgument(pool), RequestAuthoriser.SecretName, legacy, Volumes.VolumeFiles.LegacyPoolKeyLockFileName);
                break;
            case Volumes.VolumeFileNotFound:
                _legacyChecked.TryAdd(poolPath, 0);
                break;
        }
    }

    /// <summary>
    /// Checks the ACLs of the key file and of <c>_keys</c> (R2-004), on every (re)load of the file, so an ACL-only change
    /// is seen within <see cref="RefreshInterval"/>. The key file's verdict is the one taken through the handle the key
    /// was read from (<see cref="PoolKeyFound.Acl"/>, R3-003): someone who can replace files in the folder can't get a
    /// planted key trusted by restoring the real file before the check. Only a key this agent just created (whose value
    /// didn't come from the file) is checked by path. A key file that others can modify, re-permission or own, or whose ACL
    /// can't be read, is not trusted: <see cref="PoolKeyUntrusted"/> (fail closed). The same for every key file when
    /// <c>_keys</c> is owned by someone else, others can create, delete or re-permission files in it, or its ACL can't be
    /// read: the VHDX root grants Authenticated Users Modify on a real CSV, so a <c>_keys</c> pre-created by another user
    /// must not be trusted. Read-only exposure (of the file, or listing <c>_keys</c>) is logged at Error but doesn't
    /// refuse requests. The pool folder isn't checked: Hyper-V legitimately re-permissions it. Each file problem is logged
    /// when it first appears, when it changes, and for each new version of the file; a <c>_keys</c> problem when it first
    /// appears or changes. Not on every refresh.
    /// </summary>
    private PoolKeyResult Vet(string path, (DateTime, long) version, string pool, PoolKeyResult found)
    {
        var fileAcl = found.Value is PoolKeyFound { Acl: { } fromHandle } ? fromHandle : acl.Verify(path);
        var folder = Path.GetDirectoryName(path)!;
        PoolKeyUntrusted? folderUntrusted = null;
        switch (acl.VerifyKeysFolder(folder).Value)
        {
            case PoolKeyAclUnsafe @unsafe:
                ReportAcl(folder, default, $"unsafe:{string.Join(",", @unsafe.Principals)}", () => logger.LogError(
                    "The key folder {KeysFolder} is owned by, or lets, {Principals} create, delete, replace or re-permission files in it: someone could have planted a key file. The agent doesn't trust any key in it: every pool's requests get poolKeyUnavailable. {Advice}",
                    folder, string.Join(", ", @unsafe.Principals), AuthCommand.UntrustedKeysFolderAdvice(folder)));
                folderUntrusted = new PoolKeyUntrusted($"the key folder can be modified or is owned by {string.Join(", ", @unsafe.Principals)}");
                break;
            case PoolKeyAclUnknown unknown:
                ReportAcl(folder, default, $"unknown:{unknown.Reason}", () => logger.LogError(
                    "Could not check the ACL of the key folder {KeysFolder}: {Reason}. The agent doesn't trust a key in a folder it can't check: every pool's requests get poolKeyUnavailable. {Advice}",
                    folder, unknown.Reason, AuthCommand.UntrustedKeysFolderAdvice(folder)));
                folderUntrusted = new PoolKeyUntrusted($"the key folder's ACL can't be read: {unknown.Reason}");
                break;
            case PoolKeyAclTooOpen open:
                ReportAcl(folder, default, $"open:{string.Join(",", open.Principals)}", () => logger.LogError(
                    "The key folder {KeysFolder} can be listed or read by {Principals}; only SYSTEM and Administrators should have access to it. {Advice}",
                    folder, string.Join(", ", open.Principals), AuthCommand.UntrustedKeysFolderAdvice(folder)));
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
                return folderUntrusted ?? found;
            default:
                ReportAclCleared(path, pool);
                return folderUntrusted ?? found;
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
