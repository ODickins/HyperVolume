using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// Review 4: one cache rule for every key-file state (R4-004), a bounded fallback when a reload can't tell (R4-005,
/// R4-006), and no automatic key where a key existed before (R4-007).
/// </summary>
/// <remarks>
/// Deterministic by construction: the clock drives the key store's load timeout too (a caller times out only when a test
/// advances past it, never because a thread-pool thread was late), tests that need a reload to have reached a point wait
/// for it (<c>readStarted</c>), and a rotation always gets a new last-write time (<see cref="WrittenEarlier"/>).
/// </remarks>
public sealed class PoolKeyCacheTests : IDisposable
{
    private readonly AuthTestFixture _f = new(controlsTimers: true);
    private int _stats;
    private int _reads;
    private volatile bool _statFails;
    private volatile bool _readBusy;

    public void Dispose() => _f.Dispose();

    /// <summary>
    /// A read that hangs until the test opens the gate. Waiting doesn't hold a thread-pool thread, so a starved pool can't
    /// delay the test's own continuations; the 30 s cap only keeps a regression from hanging the run.
    /// </summary>
    private sealed class ReadGate
    {
        private volatile TaskCompletionSource _open = Opened();

        private static TaskCompletionSource Opened()
        {
            var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            open.SetResult();
            return open;
        }

        public void Close()
        {
            if (_open.Task.IsCompleted)
            {
                _open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void Open() => _open.TrySetResult();

        public Task PassAsync() => _open.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// An authoriser over its own key store that counts stats and reads, and fails them on demand. A read releases
    /// <paramref name="readStarted"/> (the reload has stat'ed the file and is reading it), then waits for <paramref name="readGate"/>.
    /// </summary>
    private (RequestAuthoriser Authoriser, PoolKeyStore Store) Counting(TimeSpan? loadTimeout = null, ReadGate? readGate = null, SemaphoreSlim? readStarted = null)
    {
        var store = new PoolKeyStore(_f.Acl, _f.KeysFolderCreator, _f.Clock, _f.KeyLog)
        {
            Stat = path =>
            {
                Interlocked.Increment(ref _stats);
                return _statFails ? new KeyFileStatFailed("The specified network name is no longer available (test)")
                    : File.Exists(path) ? new KeyFileFound(File.GetLastWriteTimeUtc(path), new FileInfo(path).Length) : new KeyFileNotFound();
            },
            Reader = async (path, ct) =>
            {
                Interlocked.Increment(ref _reads);
                readStarted?.Release();
                if (readGate is not null)
                {
                    await readGate.PassAsync();
                }

                return _readBusy ? new PoolKeyBusy("held by a backup (test)") : await PoolKeyFiles.ReadAsync(path, _f.Acl.Verify, ct);
            },
            LoadTimeout = loadTimeout ?? PoolKeyStore.DefaultLoadTimeout,
        };
        var folders = new PoolFolders(_f.RootState, new PlainPoolFolderCreator(), store, new ListLogger<PoolFolders>());
        return (new RequestAuthoriser(_f.Reads, _f.RootState, folders, store, _f.Clock, _f.AuthoriserLog), store);
    }

    private static ErrorCode? CodeOf(AuthorisationResult result) => (result.Value as ErrorResponse)?.Code;

    /// <summary>
    /// Dates the pool's key file a minute back, as if it had been written long before the test rotates it. Otherwise the
    /// rotated file can get the very same last-write time (NTFS stamps writes with a clock that ticks every ~15.6 ms) and
    /// the same length, and the store rightly treats it as unchanged until <see cref="PoolKeyStore.RefreshInterval"/>.
    /// </summary>
    private static string WrittenEarlier(string poolPath, string key)
    {
        File.SetLastWriteTimeUtc(PoolKeyFiles.PathFor(poolPath), DateTime.UtcNow.AddMinutes(-1));
        return key;
    }

    /// <summary>Waits until the reload in flight is reading the key file (its stat has run), with a generous limit.</summary>
    private static async Task ReadHasStarted(SemaphoreSlim readStarted) =>
        Assert.True(await readStarted.WaitAsync(TimeSpan.FromSeconds(30)), "the reload never reached the read");

    [Theory]
    [InlineData("found")]
    [InlineData("missing-in-use")]
    [InlineData("untrusted")]
    [InlineData("unreadable")]
    [InlineData("stat-failing")]
    [InlineData("create-failing")]
    public async Task AnyKey_IsAnsweredWithoutFileIo_WithinTheFreshWindow_WhateverTheKeyFileState(string state)
    {
        // R4-004: R2-006's "failing requests cost no I/O" held only while the file was Found and the VM rate-limited.
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", pool);
        var poolPath = _f.PoolPath(pool);
        Directory.CreateDirectory(poolPath);
        var key = "garbage";
        switch (state)
        {
            case "found": _f.Keys.Ensure(poolPath, pool.Name); key = TestKeys.KeyIn(poolPath); break;
            case "missing-in-use": File.WriteAllText(Path.Combine(poolPath, "pvc-a.vhdx"), ""); break;
            case "untrusted": _f.Keys.Ensure(poolPath, pool.Name); _f.Acl.Result = new PoolKeyAclUnsafe(["BUILTIN\\Users"]); break;
            case "unreadable": Directory.CreateDirectory(_f.KeysFolder); File.WriteAllText(PoolKeyFiles.PathFor(poolPath), "not json"); break;
            case "stat-failing": _statFails = true; break;
            default:
                if (OperatingSystem.IsWindows())
                {
                    return; // needs a folder the test can't write to: Unix permissions (Linux CI) only
                }

                Directory.CreateDirectory(_f.KeysFolder);
                File.SetUnixFileMode(_f.KeysFolder, UnixFileMode.UserRead | UnixFileMode.UserExecute); // no key can be created
                break;
        }

        try
        {
            var (authoriser, _) = Counting();
            var first = await authoriser.AuthoriseAsync(new AuthKey("garbage"), vm, CancellationToken.None);
            Assert.Equal(state == "found" ? null : ErrorCode.PoolKeyUnavailable, CodeOf(first));
            Assert.Equal(1, _stats);
            var reads = _reads;

            for (var i = 0; i < 1000; i++)
            {
                await authoriser.AuthoriseAsync(new AuthKey(i % 2 == 0 ? "garbage" : key), vm, CancellationToken.None);
                _f.Clock.Advance(TimeSpan.FromMilliseconds(4)); // 4 s in all: still inside the fresh window
            }

            Assert.Equal(1, _stats);
            Assert.Equal(reads, _reads);

            _f.Clock.Advance(PoolKeyStore.FreshWindow);
            await authoriser.AuthoriseAsync(new AuthKey("garbage"), vm, CancellationToken.None);
            Assert.Equal(2, _stats); // one reload per window, whatever the requests
            Assert.False(File.Exists(PoolKeyFiles.PathFor(poolPath)) && state is "missing-in-use" or "create-failing");
        }
        finally
        {
            if (!OperatingSystem.IsWindows() && Directory.Exists(_f.KeysFolder))
            {
                File.SetUnixFileMode(_f.KeysFolder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    [Fact]
    public async Task PersistentStatFailure_StopsUsingTheLastKey_AfterTheMaximumAge_SoARevokedKeyStopsWorking()
    {
        // R4-005: with every stat failing, the cached key stayed valid for ever, including one revoked elsewhere.
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", pool);
        var leaked = _f.KeyFor(pool);
        File.WriteAllText(Path.Combine(_f.PoolPath(pool), "pvc-a.vhdx"), "");
        var (authoriser, _) = Counting();
        Assert.IsType<Authorised>((await authoriser.AuthoriseAsync(new AuthKey(leaked), vm, CancellationToken.None)).Value);

        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Rotate(_f.PoolPath(pool), _f.Clock.GetUtcNow(), TimeSpan.Zero, force: true).Value);
        _statFails = true;
        var elapsed = TimeSpan.Zero;
        while (elapsed + PoolKeyStore.FreshWindow < PoolKeyStore.MaxFallbackAge)
        {
            _f.Clock.Advance(PoolKeyStore.FreshWindow);
            elapsed += PoolKeyStore.FreshWindow;
            Assert.IsType<Authorised>((await authoriser.AuthoriseAsync(new AuthKey(leaked), vm, CancellationToken.None)).Value);
        }

        _f.Clock.Advance(PoolKeyStore.FreshWindow);
        Assert.Equal(ErrorCode.PoolKeyUnavailable, CodeOf(await authoriser.AuthoriseAsync(new AuthKey(leaked), vm, CancellationToken.None)));
        _f.Clock.Advance(TimeSpan.FromHours(6));
        Assert.Equal(ErrorCode.PoolKeyUnavailable, CodeOf(await authoriser.AuthoriseAsync(new AuthKey(leaked), vm, CancellationToken.None)));

        // R3-008 still holds: never reported missing, nothing created; one Warning when it started, one Error when the key expired.
        Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Using the key last read", StringComparison.Ordinal));
        var error = Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains("no longer used", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_f.KeyLog.Entries, e => e.Message.Contains("is missing", StringComparison.Ordinal));

        _statFails = false;
        _f.Clock.Advance(PoolKeyStore.FreshWindow);
        Assert.IsType<UnauthorizedResponse>((await authoriser.AuthoriseAsync(new AuthKey(leaked), vm, CancellationToken.None)).Value);
        Assert.IsType<Authorised>((await authoriser.AuthoriseAsync(new AuthKey(TestKeys.KeyIn(_f.PoolPath(pool))), vm, CancellationToken.None)).Value);
        Assert.Single(_f.KeyLog.Entries, e => e.Message.Contains("can be checked again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ABusyRead_FallsBackToTheRecentlyConfirmedKey_ThenFailsClosed()
    {
        // R4-006: a busy read (backup or antivirus handle) ignored a key confirmed seconds earlier.
        var pool = AuthTestFixture.DefaultPool;
        var vm = _f.AddVm("node-1", pool);
        var key = _f.KeyFor(pool);
        var (authoriser, _) = Counting();
        Assert.IsType<Authorised>((await authoriser.AuthoriseAsync(new AuthKey(key), vm, CancellationToken.None)).Value);

        _readBusy = true;
        _f.Clock.Advance(PoolKeyStore.RefreshInterval); // due for a read
        Assert.IsType<Authorised>((await authoriser.AuthoriseAsync(new AuthKey(key), vm, CancellationToken.None)).Value);
        Assert.IsType<UnauthorizedResponse>((await authoriser.AuthoriseAsync(new AuthKey("wrong"), vm, CancellationToken.None)).Value);

        _f.Clock.Advance(PoolKeyStore.MaxFallbackAge);
        Assert.Equal(ErrorCode.PoolKeyUnavailable, CodeOf(await authoriser.AuthoriseAsync(new AuthKey(key), vm, CancellationToken.None)));
    }

    [Fact]
    public async Task ASlowReload_FallsBackToTheRecentlyConfirmedKey_AndLaterCallersDontWaitAgain()
    {
        // R4-006: a 10 s storage pause gave every request of the pool poolKeyUnavailable despite a fresh key.
        var pool = AuthTestFixture.DefaultPool;
        var vm = _f.AddVm("node-1", pool);
        var key = _f.KeyFor(pool);
        var gate = new ReadGate();
        using var readStarted = new SemaphoreSlim(0);
        var loadTimeout = TimeSpan.FromMilliseconds(200);
        var (authoriser, store) = Counting(loadTimeout, readGate: gate, readStarted: readStarted);
        Assert.IsType<Authorised>((await authoriser.AuthoriseAsync(new AuthKey(key), vm, CancellationToken.None)).Value);
        await ReadHasStarted(readStarted);

        gate.Close();
        _f.Clock.Advance(PoolKeyStore.RefreshInterval);
        var waiting = authoriser.AuthoriseAsync(new AuthKey(key), vm, CancellationToken.None);
        await ReadHasStarted(readStarted);              // the reload is stuck reading
        Assert.False(waiting.IsCompleted);              // and the caller waits for it until its timeout
        Assert.True(_f.Clock.PendingTimers > 0);
        _f.Clock.Advance(loadTimeout);
        Assert.IsType<Authorised>((await waiting).Value);
        Assert.IsType<UnauthorizedResponse>((await authoriser.AuthoriseAsync(new AuthKey(key + "x"), vm, CancellationToken.None)).Value);

        _f.Clock.Advance(PoolKeyStore.FreshWindow); // the stuck reload is now older than its timeout: nobody waits for it again
        var joined = authoriser.AuthoriseAsync(new AuthKey(key), vm, CancellationToken.None);
        Assert.True(joined.IsCompleted, "a caller joining a reload past its timeout waited for it");
        Assert.IsType<Authorised>((await joined).Value);

        _f.Clock.Advance(PoolKeyStore.MaxFallbackAge);
        Assert.Equal(ErrorCode.PoolKeyUnavailable, CodeOf(await authoriser.AuthoriseAsync(new AuthKey(key), vm, CancellationToken.None)));
        Assert.Equal(2, _reads);                         // one stuck reload, joined by everyone after it
        gate.Open();
        await (store.InFlight(_f.PoolPath(pool)) ?? Task.CompletedTask);
        Assert.IsType<Authorised>((await authoriser.AuthoriseAsync(new AuthKey(key), vm, CancellationToken.None)).Value);
    }

    [Fact]
    public async Task ARotatedFile_ThatCantBeReadYet_DoesNotKeepTheOldKeyAlive()
    {
        // R5-004: after 'rotate-key --grace-minutes 0 --force' (a leaked key), a busy read of the new file fell back to
        // the old key for up to 2 min although the stat showed the file had changed.
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", pool);
        var poolPath = _f.PoolPath(pool);
        var leaked = WrittenEarlier(poolPath, _f.KeyFor(pool));
        var (authoriser, _) = Counting();
        Assert.IsType<Authorised>((await authoriser.AuthoriseAsync(new AuthKey(leaked), vm, CancellationToken.None)).Value);

        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Rotate(poolPath, _f.Clock.GetUtcNow(), TimeSpan.Zero, force: true).Value);
        _readBusy = true;
        _f.Clock.Advance(PoolKeyStore.FreshWindow);
        Assert.Equal(ErrorCode.PoolKeyUnavailable, CodeOf(await authoriser.AuthoriseAsync(new AuthKey(leaked), vm, CancellationToken.None)));

        _statFails = true;                                // and a later stat failure has no confirmed key to fall back to
        _f.Clock.Advance(PoolKeyStore.FreshWindow);
        Assert.Equal(ErrorCode.PoolKeyUnavailable, CodeOf(await authoriser.AuthoriseAsync(new AuthKey(leaked), vm, CancellationToken.None)));
        _f.Clock.Advance(TimeSpan.FromSeconds(100));
        Assert.Equal(ErrorCode.PoolKeyUnavailable, CodeOf(await authoriser.AuthoriseAsync(new AuthKey(leaked), vm, CancellationToken.None)));
        Assert.Contains(_f.KeyLog.Entries, e => e.Message.Contains("has changed but can't be read yet", StringComparison.Ordinal));
        Assert.DoesNotContain(_f.KeyLog.Entries, e => e.Message.Contains("Using the key last read", StringComparison.Ordinal));

        _statFails = _readBusy = false;
        _f.Clock.Advance(PoolKeyStore.FreshWindow);
        Assert.IsType<UnauthorizedResponse>((await authoriser.AuthoriseAsync(new AuthKey(leaked), vm, CancellationToken.None)).Value);
        Assert.IsType<Authorised>((await authoriser.AuthoriseAsync(new AuthKey(TestKeys.KeyIn(poolPath)), vm, CancellationToken.None)).Value);
    }

    [Fact]
    public async Task ARotatedFile_WhoseReadHangs_DoesNotKeepTheOldKeyAlive_ForATimedOutCaller()
    {
        // R5-004, timeout path: the caller gave up waiting and fell back to the old key, though the stat had shown a change.
        // The caller times out only after the reload's stat has seen the new version (until then nothing shows a change,
        // and a timed-out caller rightly gets the bounded fallback of rule 3, as for a hung stat).
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", pool);
        var poolPath = _f.PoolPath(pool);
        var leaked = WrittenEarlier(poolPath, _f.KeyFor(pool));
        var gate = new ReadGate();
        using var readStarted = new SemaphoreSlim(0);
        var loadTimeout = TimeSpan.FromMilliseconds(200);
        var (authoriser, store) = Counting(loadTimeout, readGate: gate, readStarted: readStarted);
        Assert.IsType<Authorised>((await authoriser.AuthoriseAsync(new AuthKey(leaked), vm, CancellationToken.None)).Value);
        await ReadHasStarted(readStarted);

        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Rotate(poolPath, _f.Clock.GetUtcNow(), TimeSpan.Zero, force: true).Value);
        gate.Close();
        _f.Clock.Advance(PoolKeyStore.FreshWindow);
        var waiting = authoriser.AuthoriseAsync(new AuthKey(leaked), vm, CancellationToken.None);
        await ReadHasStarted(readStarted);              // the stat has shown the change; the read of the new file hangs
        Assert.False(waiting.IsCompleted);
        Assert.True(_f.Clock.PendingTimers > 0);
        _f.Clock.Advance(loadTimeout);                  // the caller times out
        Assert.Equal(ErrorCode.PoolKeyUnavailable, CodeOf(await waiting));
        Assert.Equal(ErrorCode.PoolKeyUnavailable, CodeOf(await authoriser.AuthoriseAsync(new AuthKey(leaked), vm, CancellationToken.None)));

        gate.Open();
        await (store.InFlight(poolPath) ?? Task.CompletedTask);
        Assert.IsType<UnauthorizedResponse>((await authoriser.AuthoriseAsync(new AuthKey(leaked), vm, CancellationToken.None)).Value);
        Assert.IsType<Authorised>((await authoriser.AuthoriseAsync(new AuthKey(TestKeys.KeyIn(poolPath)), vm, CancellationToken.None)).Value);
    }

    [Theory]
    [InlineData("untrusted")]
    [InlineData("unreadable")]
    [InlineData("deleted")]
    [InlineData("rotated")]
    public async Task ADefiniteAnswerFromTheFile_ReplacesTheCachedKey_AtTheNextReload_WithoutFallback(string change)
    {
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", pool);
        var key = _f.KeyFor(pool);
        var poolPath = _f.PoolPath(pool);
        File.WriteAllText(Path.Combine(poolPath, "pvc-a.vhdx"), "");
        var (authoriser, _) = Counting();
        Assert.IsType<Authorised>((await authoriser.AuthoriseAsync(new AuthKey(key), vm, CancellationToken.None)).Value);

        switch (change)
        {
            case "untrusted": _f.Acl.Result = new PoolKeyAclUnsafe(["BUILTIN\\Users"]); break;
            case "unreadable": File.WriteAllText(PoolKeyFiles.PathFor(poolPath), "{"); break;
            case "deleted": File.Delete(PoolKeyFiles.PathFor(poolPath)); break;
            default: PoolKeyFiles.Rotate(poolPath, _f.Clock.GetUtcNow(), TimeSpan.Zero, force: true); break;
        }

        _f.Clock.Advance(PoolKeyStore.RefreshInterval);
        var result = await authoriser.AuthoriseAsync(new AuthKey(key), vm, CancellationToken.None);

        Assert.IsNotType<Authorised>(result.Value);
        _readBusy = true;                                 // a later busy read must not bring the old key back
        _f.Clock.Advance(PoolKeyStore.RefreshInterval);
        Assert.IsNotType<Authorised>((await authoriser.AuthoriseAsync(new AuthKey(key), vm, CancellationToken.None)).Value);
    }

    [Fact]
    public async Task AKeyLoadThatThrows_IsCachedAsRetryable_ForTheFreshWindow_AndLoggedOnce()
    {
        // R5-007: an exception from a load was not cached: every request started a new reload and the dispatcher logged
        // an unthrottled Error per request.
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", pool);
        _f.KeyFor(pool);
        var loads = 0;
        var store = new PoolKeyStore(_f.Acl, _f.KeysFolderCreator, _f.Clock, _f.KeyLog)
        {
            Reader = (_, _) =>
            {
                Interlocked.Increment(ref loads);
                throw new InvalidOperationException("unexpected (test)");
            },
        };
        var folders = new PoolFolders(_f.RootState, new PlainPoolFolderCreator(), store, new ListLogger<PoolFolders>());
        var authoriser = new RequestAuthoriser(_f.Reads, _f.RootState, folders, store, _f.Clock, _f.AuthoriserLog);

        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(ErrorCode.PoolKeyUnavailable, CodeOf(await authoriser.AuthoriseAsync(new AuthKey("anything"), vm, CancellationToken.None)));
        }

        Assert.Equal(1, loads);
        _f.Clock.Advance(PoolKeyStore.FreshWindow);
        Assert.Equal(ErrorCode.PoolKeyUnavailable, CodeOf(await authoriser.AuthoriseAsync(new AuthKey("anything"), vm, CancellationToken.None)));
        Assert.Equal(2, loads);
        var error = Assert.Single(_f.KeyLog.Entries, e => e.Level >= LogLevel.Error);
        Assert.Contains("failed unexpectedly", error.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(error.Exception);
    }

    [Theory]
    [InlineData(true, "cluster-a" + PoolKeyFiles.LockExtension)]
    [InlineData(true, "cluster-a" + PoolKeyFiles.KeyExtension + ".0123456789abcdef0123456789abcdef.tmp")]
    [InlineData(false, VolumeFiles.LegacyPoolKeyFileName)]
    [InlineData(false, VolumeFiles.LegacyPoolKeyLockFileName)]
    [InlineData(false, "pvc-1.vhdx")]
    [InlineData(false, "pvc-1.lease")]
    public async Task MissingKeyFile_WhereThePoolIsInUseOrHadAKey_IsNotCreated(bool inKeysFolder, string evidence)
    {
        // R4-007: the pool's .lock in _keys (left by every create and rotate) or one of its key temp files proves the pool
        // had a key; a volume or lease that it is in use; a legacy _pool.json / _pool.lock that it had a key (whose value
        // its cluster's Secret still holds) under the old layout.
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", pool);
        var poolPath = _f.PoolPath(pool);
        Directory.CreateDirectory(poolPath);
        Directory.CreateDirectory(_f.KeysFolder);
        File.WriteAllText(Path.Combine(inKeysFolder ? _f.KeysFolder : poolPath, evidence), "");

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(ErrorCode.PoolKeyUnavailable, Assert.IsType<ErrorResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", "some-key"), vm)).Value).Code);
            _f.Clock.Advance(PoolKeyStore.FreshWindow);
        }

        Assert.False(File.Exists(PoolKeyFiles.PathFor(poolPath)));
        var error = Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Error).Message;
        Assert.Contains("auth init --pool cluster-a", error, StringComparison.Ordinal);
        Assert.Contains(PoolKeyFiles.PathFor(poolPath), error, StringComparison.Ordinal);
        Assert.Contains(evidence, error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingKeyFile_AnotherPoolsLeftoversInTheKeyFolder_DontCount()
    {
        // The in-use evidence in _keys is scoped to the pool: another pool's lock or temp file says nothing about this one.
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", pool);
        Directory.CreateDirectory(_f.PoolPath(pool));
        Directory.CreateDirectory(_f.KeysFolder);
        File.WriteAllText(Path.Combine(_f.KeysFolder, "cluster-ab" + PoolKeyFiles.LockExtension), "");
        File.WriteAllText(Path.Combine(_f.KeysFolder, "cluster-b" + PoolKeyFiles.KeyExtension + ".0123456789abcdef0123456789abcdef.tmp"), "");

        await _f.SendAsync(AuthTestFixture.WithKey("capacity", "wrong"), vm);

        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(_f.PoolPath(pool)).Value);
    }

    [Fact]
    public async Task MissingKeyFile_InAFolderWithOnlyAQuotaLock_IsCreated()
    {
        // A folder from a pre-auth agent without volumes still gets a key automatically.
        var pool = AuthTestFixture.DefaultPool;
        var vm = _f.AddVm("node-1", pool);
        var poolPath = _f.PoolPath(pool);
        Directory.CreateDirectory(poolPath);
        File.WriteAllText(Path.Combine(poolPath, "_quota.lock"), "");

        await _f.SendAsync(AuthTestFixture.WithKey("capacity", "wrong"), vm);

        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(poolPath).Value);
    }
}
