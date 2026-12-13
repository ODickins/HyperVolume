using System.Text.Json;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Agent.Tests;

public sealed class PoolKeyFileTests : IDisposable
{
    // The clock drives timers too: a request times out on a hung load only when a test advances past the load timeout.
    private readonly AuthTestFixture _f = new(controlsTimers: true);

    public void Dispose() => _f.Dispose();

    [Fact]
    public void KeyFile_IsCreatedWithThePoolFolder_AsALowercaseUuid_AndItsAclChecked()
    {
        var pool = AuthTestFixture.Pool("team-a");

        var ready = Assert.IsType<PoolFolderReady>(_f.Folders.Ensure(pool).Value);

        Assert.True(ready.Created);
        var path = PoolKeyFiles.PathFor(ready.Path);
        Assert.Equal(Path.Combine(_f.Root, "_keys", "team-a.json"), path); // not in the pool folder: Hyper-V re-permissions it
        Assert.Equal([_f.KeysFolder], _f.KeysFolderCreator.Created);    // _keys made by the restricted creator
        Assert.Empty(Directory.GetFiles(ready.Path));
        var key = Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(ready.Path).Value).Key;
        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", key.AuthKey);
        Assert.Equal(_f.Clock.GetUtcNow(), key.AuthKeyCreatedUtc);
        Assert.Null(key.PreviousAuthKey);
        Assert.Equal([path], _f.Acl.Checked);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(["authKey", "authKeyCreatedUtc", "previousAuthKey", "previousAuthKeyExpiresUtc"], doc.RootElement.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task ExistingEmptyPoolFolderWithoutKey_GetsOneOnTheFirstRequest()
    {
        var pool = AuthTestFixture.Pool("legacy");
        var vm = _f.AddVm("node-1", pool);
        Directory.CreateDirectory(_f.PoolPath(pool));

        Assert.IsType<PoolFolderReady>(_f.Folders.Ensure(pool).Value);
        Assert.False(File.Exists(PoolKeyFiles.PathFor(_f.PoolPath(pool)))); // not on the folder check (R2-002: request thread)

        Assert.Equal(UnauthorizedReason.InvalidKey, Assert.IsType<UnauthorizedResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", "wrong"), vm)).Value).Reason);
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(_f.PoolPath(pool)).Value);
    }

    [Theory]
    [InlineData("pvc-a.vhdx")]
    [InlineData("pvc-a.lease")]
    [InlineData("notes.txt")]
    public async Task MissingKeyFile_InAPoolInUse_IsNotReplacedByANewKey(string inUse)
    {
        // R2-005: a deleted or lost _pool.json in a pool with volumes used to get a brand-new key silently, locking the
        // whole cluster out with only an Information line.
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", pool);
        var key = _f.KeyFor(pool);
        var poolPath = _f.PoolPath(pool);
        File.WriteAllText(Path.Combine(poolPath, inUse), "");
        File.Delete(PoolKeyFiles.PathFor(poolPath));
        _f.Clock.Advance(PoolKeyStore.RefreshInterval);

        for (var i = 0; i < 3; i++)
        {
            var error = Assert.IsType<ErrorResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", key), vm)).Value);
            Assert.Equal(ErrorCode.PoolKeyUnavailable, error.Code);
        }

        Assert.False(File.Exists(PoolKeyFiles.PathFor(poolPath)));
        var logged = Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains("auth init --pool cluster-a", logged.Message, StringComparison.Ordinal);
        Assert.Contains(inUse, logged.Message, StringComparison.Ordinal);
        Assert.Single(_f.KeyLog.Entries, e => e.Message.StartsWith("Created the key file", StringComparison.Ordinal)); // the original only
    }

    /// <summary>An authoriser over its own key store whose stat fails while <paramref name="failing"/> says so.</summary>
    private (RequestAuthoriser Authoriser, PoolKeyStore Store) WithFlakyStat(Func<bool> failing)
    {
        var store = new PoolKeyStore(_f.Acl, _f.KeysFolderCreator, _f.Clock, _f.KeyLog)
        {
            Stat = path => failing() ? new KeyFileStatFailed("The specified network name is no longer available (test)") : DefaultStat(path),
        };
        var folders = new PoolFolders(_f.RootState, new PlainPoolFolderCreator(), store, new ListLogger<PoolFolders>());
        return (new RequestAuthoriser(_f.Reads, _f.RootState, folders, store, _f.Clock, _f.AuthoriserLog), store);
    }

    private static KeyFileStat DefaultStat(string path) =>
        File.Exists(path) ? new KeyFileFound(File.GetLastWriteTimeUtc(path), new FileInfo(path).Length) : new KeyFileNotFound();

    [Fact]
    public async Task TransientStatFailure_KeepsTheCachedKey_AndIsNeverReportedAsMissing()
    {
        // R3-008: FileInfo.Exists is false on any error, so a CSV hiccup dropped the cached key and logged the file as
        // missing (telling the admin to run 'auth init'), which also suppressed the message for a real loss later.
        // (How long the key is kept: PoolKeyCacheTests.PersistentStatFailure_StopsUsingTheLastKey_….)
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", pool);
        var key = _f.KeyFor(pool);
        File.WriteAllText(Path.Combine(_f.PoolPath(pool), "pvc-a.vhdx"), "");
        var failing = false;
        var (authoriser, _) = WithFlakyStat(() => failing);
        Assert.IsType<Authorised>((await authoriser.AuthoriseAsync(new AuthKey(key), vm, CancellationToken.None)).Value);

        failing = true;
        for (var i = 0; i < 5; i++)
        {
            _f.Clock.Advance(PoolKeyStore.FreshWindow);
            Assert.IsType<Authorised>((await authoriser.AuthoriseAsync(new AuthKey(key), vm, CancellationToken.None)).Value);
        }

        Assert.DoesNotContain(_f.KeyLog.Entries, e => e.Level == LogLevel.Error);
        var warning = Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Warning); // when it started, not per request
        Assert.Contains("Using the key last read", warning.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(PoolKeyFiles.PathFor(_f.PoolPath(pool))));

        failing = false;
        _f.Clock.Advance(PoolKeyStore.FreshWindow);
        Assert.IsType<Authorised>((await authoriser.AuthoriseAsync(new AuthKey(key), vm, CancellationToken.None)).Value);
        Assert.DoesNotContain(_f.KeyLog.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task StatFailure_WithNothingCached_IsPoolKeyUnavailable_AndCreatesNoKey()
    {
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", pool);
        Directory.CreateDirectory(_f.PoolPath(pool)); // empty: a confirmed-missing key would be created here
        var (authoriser, _) = WithFlakyStat(() => true);

        var result = await authoriser.AuthoriseAsync(new AuthKey("some-key"), vm, CancellationToken.None);

        Assert.Equal(ErrorCode.PoolKeyUnavailable, Assert.IsType<ErrorResponse>(result.Value).Code);
        Assert.False(File.Exists(PoolKeyFiles.PathFor(_f.PoolPath(pool))));
        Assert.DoesNotContain(_f.KeyLog.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains("requests get poolKeyUnavailable", Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Warning).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AKeyFileLostAgain_AfterItCameBack_IsReportedAgain()
    {
        // R3-008: the "missing" Error was throttled for good: once the file was back, a later real loss went unreported.
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", pool);
        var key = _f.KeyFor(pool);
        var poolPath = _f.PoolPath(pool);
        var path = PoolKeyFiles.PathFor(poolPath);
        File.WriteAllText(Path.Combine(poolPath, "pvc-a.vhdx"), "");
        var content = File.ReadAllText(path);

        async Task LoseIt()
        {
            File.Delete(path);
            _f.Clock.Advance(PoolKeyStore.RefreshInterval);
            Assert.Equal(ErrorCode.PoolKeyUnavailable, Assert.IsType<ErrorResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", key), vm)).Value).Code);
            Assert.Equal(ErrorCode.PoolKeyUnavailable, Assert.IsType<ErrorResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", key), vm)).Value).Code);
        }

        await LoseIt();
        Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Error);

        File.WriteAllText(path, content); // restored from a backup
        _f.Clock.Advance(PoolKeyStore.FreshWindow); // the next reload sees it
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", key), vm)).Value);
        Assert.Single(_f.KeyLog.Entries, e => e.Message.Contains("is present again", StringComparison.Ordinal));

        await LoseIt();
        Assert.Equal(2, _f.KeyLog.Entries.Count(e => e.Level == LogLevel.Error && e.Message.Contains("is missing", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task NoKeyFile_IsCreated_WhileTheRootIsUnavailable()
    {
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("team-a"));
        _f.RootState.Available = false;

        Assert.Equal(ErrorCode.VhdRootUnavailable, Assert.IsType<ErrorResponse>((await _f.Authoriser.AuthoriseAsync(new AuthKey("x"), vm, CancellationToken.None)).Value).Code);
        Assert.False(Directory.Exists(_f.PoolPath(AuthTestFixture.Pool("team-a"))));
        Assert.False(Directory.Exists(_f.KeysFolder));
    }

    [Fact]
    public async Task KeysFolder_IsNotCreated_WithoutTheRootMarker_AndTheRequestGetsVhdRootUnavailable()
    {
        // With a CSV offline its path can resolve to the system drive: _keys, like every reserved folder, is created only
        // while the marker exists (re-checked right before creating, as the monitor's view can be a poll interval old).
        var pool = AuthTestFixture.Pool("team-a");
        var vm = _f.AddVm("node-1", pool);
        Directory.CreateDirectory(_f.PoolPath(pool)); // an existing, empty pool folder: its key would be created now
        File.Delete(Storage.VhdRootMarker.PathFor(_f.Root));

        var result = await _f.Authoriser.AuthoriseAsync(new AuthKey("x"), vm, CancellationToken.None);

        Assert.Equal(ErrorCode.VhdRootUnavailable, Assert.IsType<ErrorResponse>(result.Value).Code);
        Assert.False(Directory.Exists(_f.KeysFolder));
        Assert.Empty(_f.KeysFolderCreator.Created);
    }

    [Fact]
    public async Task LegacyPoolJson_IsNeverRead_WarnedOncePerPool_AndNeverDeleted()
    {
        // Keys used to live in <pool folder>\_pool.json. No migration (pre-release): it is never read or trusted, one
        // Warning per pool says so, and it counts as "the pool had a key", so no new key is created behind the admin's back.
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", pool);
        var poolPath = _f.PoolPath(pool);
        Directory.CreateDirectory(poolPath);
        var legacyKey = PoolKeyFiles.NewKey();
        var legacy = Path.Combine(poolPath, "_pool.json");
        var content = PoolKeyFiles.Serialise(new PoolKey(legacyKey, _f.Clock.GetUtcNow(), null, null));
        File.WriteAllText(legacy, content);
        File.WriteAllText(Path.Combine(poolPath, "_pool.lock"), "");

        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(ErrorCode.PoolKeyUnavailable, Assert.IsType<ErrorResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", legacyKey), vm)).Value).Code);
            _f.Clock.Advance(PoolKeyStore.RefreshInterval);
        }

        Assert.False(File.Exists(PoolKeyFiles.PathFor(poolPath)));
        var warning = Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Warning).Message;
        Assert.Contains(legacy, warning, StringComparison.Ordinal);
        Assert.Contains("no longer used", warning, StringComparison.Ordinal);
        Assert.Contains("auth init --pool cluster-a", warning, StringComparison.Ordinal);
        Assert.Contains("Secret", warning, StringComparison.Ordinal);
        Assert.Contains("delete", warning, StringComparison.Ordinal);
        Assert.Contains(_f.KeysFolder, warning, StringComparison.Ordinal);
        Assert.Contains("the pool folder contains '_pool.", Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Error).Message, StringComparison.Ordinal); // had a key: none created

        // The admin runs 'auth init': the new key in _keys works, the legacy one never does, and the old file stays.
        Assert.IsType<PoolFolderReady>(PoolKeyFiles.EnsureKeysFolder(_f.Root, _f.KeysFolderCreator).Value);
        Assert.True(Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(poolPath, _f.Clock.GetUtcNow()).Value).Created);
        var key = TestKeys.KeyIn(poolPath);
        _f.Clock.Advance(PoolKeyStore.FreshWindow);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", key), vm)).Value);
        Assert.Equal(UnauthorizedReason.InvalidKey, Assert.IsType<UnauthorizedResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", legacyKey), vm)).Value).Reason);
        Assert.Equal(content, File.ReadAllText(legacy));
        Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Warning);
        Assert.DoesNotContain(_f.AllLogMessages, m => m.Contains(legacyKey[..8], StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RacingAgents_EndUpWithExactlyOneKey()
    {
        var poolPath = _f.PoolPath(AuthTestFixture.Pool("race"));
        Directory.CreateDirectory(poolPath);
        Directory.CreateDirectory(_f.KeysFolder);
        using var start = new ManualResetEventSlim();

        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            start.Wait();
            return PoolKeyFiles.Create(poolPath, DateTimeOffset.UnixEpoch);
        })).ToList();
        start.Set();
        var results = await Task.WhenAll(tasks);

        // A loser may get Busy: it couldn't take the lock within its retry budget (~0.2-0.8 s) while the winner was still
        // writing the key, which a loaded Windows runner hit (CI, 2026-12-13). That is the documented, retryable outcome;
        // a retry then finds the winner's key. What must never happen is a second key.
        Assert.All(results, r => Assert.True(r.Value is PoolKeyFound or PoolKeyBusy, $"Unexpected result {r.Value}"));
        var found = results.Select(r => r.Value).OfType<PoolKeyFound>().ToList();
        Assert.Single(found, f => f.Created);
        foreach (var _ in results.Where(r => r.Value is PoolKeyBusy))
        {
            var retried = Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(poolPath, DateTimeOffset.UnixEpoch).Value);
            Assert.False(retried.Created);
            found.Add(retried);
        }

        Assert.Equal(8, found.Count);
        Assert.Single(found.Select(f => f.Key.AuthKey).Distinct());
        Assert.Equal(found[0].Key.AuthKey, TestKeys.KeyIn(poolPath));
    }

    [Fact]
    public void ExistingKey_IsNeverReplaced_ExceptByRotation()
    {
        var pool = AuthTestFixture.Pool("team-a");
        var key = _f.KeyFor(pool);

        Assert.False(Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(_f.PoolPath(pool), DateTimeOffset.UnixEpoch).Value).Created);
        _f.Folders.Ensure(pool);
        _f.Keys.Ensure(_f.PoolPath(pool), pool.Name);

        Assert.Equal(key, TestKeys.KeyIn(_f.PoolPath(pool)));
        var rotated = Assert.IsType<PoolKeyFound>(PoolKeyFiles.Rotate(_f.PoolPath(pool), _f.Clock.GetUtcNow(), TimeSpan.FromMinutes(5)).Value).Key;
        Assert.NotEqual(key, rotated.AuthKey);
        Assert.Equal(key, rotated.PreviousAuthKey);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{ "authKey": "" , "authKeyCreatedUtc": "2026-12-02T12:00:00Z" }""")]
    [InlineData("""{ "authKey": "abc" }""")]
    [InlineData("""{ "authKey": "abc", "authKeyCreatedUtc": "2026-12-02T12:00:00Z", "previousAuthKey": "def" }""")]
    [InlineData("")]
    [InlineData("""{ "authKey": "0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a", "authKey": "0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2b", "authKeyCreatedUtc": "2026-12-02T12:00:00Z" }""")]
    [InlineData("""{ "authKey": "0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a", "AUTHKEY": "x", "authKeyCreatedUtc": "2026-12-02T12:00:00Z", "authKeyCreatedUtc": "2026-12-02T12:00:00Z" }""")]
    public async Task UnreadableKeyFile_GivesPoolKeyUnavailable_IsLoggedOnce_AndIsNeverOverwritten(string content)
    {
        var pool = AuthTestFixture.Pool("broken");
        var vm = _f.AddVm("node-1", pool);
        Directory.CreateDirectory(_f.PoolPath(pool));
        Directory.CreateDirectory(_f.KeysFolder);
        var path = PoolKeyFiles.PathFor(_f.PoolPath(pool));
        File.WriteAllText(path, content);

        for (var i = 0; i < 3; i++)
        {
            var response = await _f.SendAsync(AuthTestFixture.WithKey("capacity", "abc"), vm);
            var error = Assert.IsType<ErrorResponse>(response.Value);
            Assert.Equal(ErrorCode.PoolKeyUnavailable, error.Code);
        }

        _f.Folders.Ensure(pool);
        Assert.IsType<PoolKeyUnreadable>(PoolKeyFiles.Rotate(_f.PoolPath(pool), _f.Clock.GetUtcNow(), TimeSpan.Zero).Value);
        Assert.Equal(content, File.ReadAllText(path));
        Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public void KeyReadableByOthers_IsLoggedAsError()
    {
        _f.Acl.Result = new PoolKeyAclTooOpen(["BUILTIN\\Users"]);

        _f.Folders.Ensure(AuthTestFixture.Pool("team-a"));

        Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("BUILTIN\\Users", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExistingKeyFile_HasItsAclCheckedOnFirstLoad_AndAgainWhenItChanges_LoggedOncePerVersion()
    {
        // AUTH-006: a key file the agent didn't create was never checked. (ACL-only changes: see AclOnlyChange_….)
        var poolPath = _f.PoolPath(AuthTestFixture.Pool("team-a"));
        Directory.CreateDirectory(poolPath);
        Directory.CreateDirectory(_f.KeysFolder);
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(poolPath, DateTimeOffset.UnixEpoch).Value);
        _f.Acl.Result = new PoolKeyAclTooOpen(["BUILTIN\\Users"]);

        Assert.IsType<PoolKeyFound>((await _f.Keys.GetAsync(poolPath, "team-a", CancellationToken.None)).Value);
        Assert.IsType<PoolKeyFound>((await _f.Keys.GetAsync(poolPath, "team-a", CancellationToken.None)).Value);
        Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("BUILTIN\\Users", StringComparison.Ordinal));

        PoolKeyFiles.Rotate(poolPath, _f.Clock.GetUtcNow(), TimeSpan.Zero);
        File.SetLastWriteTimeUtc(PoolKeyFiles.PathFor(poolPath), DateTime.UtcNow.AddSeconds(5));
        _f.Clock.Advance(PoolKeyStore.FreshWindow); // the next reload sees it
        Assert.IsType<PoolKeyFound>((await _f.Keys.GetAsync(poolPath, "team-a", CancellationToken.None)).Value);

        Assert.Equal(2, _f.KeyLog.Entries.Count(e => e.Level == LogLevel.Error));
    }

    [Fact]
    public async Task NewKeyFile_IsCheckedOnce_NotAgainOnItsFirstRequest()
    {
        var pool = AuthTestFixture.Pool("team-a");
        var ready = Assert.IsType<PoolFolderReady>(_f.Folders.Ensure(pool).Value);

        Assert.IsType<PoolKeyFound>((await _f.Keys.GetAsync(ready.Path, pool.Name, CancellationToken.None)).Value);

        Assert.Single(_f.Acl.Checked);
    }

    /// <summary>
    /// A store whose reads block their thread <b>synchronously</b> until <paramref name="gate"/> is set, as a hung file
    /// open does (the 30 s cap only keeps a regression from hanging the run). A read releases <paramref name="readStarted"/>
    /// first; one that runs on a request's own thread (<paramref name="caller"/>) is recorded and doesn't block.
    /// </summary>
    private PoolKeyStore BlockingStore(ManualResetEventSlim gate, SemaphoreSlim readStarted, Action? onRead = null, TimeSpan? loadTimeout = null, CallerThread? caller = null) =>
        new(_f.Acl, _f.KeysFolderCreator, _f.Clock, _f.KeyLog)
        {
            Reader = (path, ct) =>
            {
                onRead?.Invoke();
                if (caller?.IsCaller() != true)
                {
                    readStarted.Release();
                    gate.Wait(TimeSpan.FromSeconds(30));
                }

                return PoolKeyFiles.ReadAsync(path, ct);
            },
            LoadTimeout = loadTimeout ?? PoolKeyStore.DefaultLoadTimeout,
        };

    /// <summary>Waits (with a generous cap) until the hung I/O has been reached, i.e. the shared load is running and stuck.</summary>
    private static async Task Reached(SemaphoreSlim point, string what) =>
        Assert.True(await point.WaitAsync(TimeSpan.FromSeconds(30)), $"never reached {what}");

    /// <summary>
    /// Marks the test's thread while it makes requests, so a fake's file I/O can tell whether a request ran it
    /// synchronously on its caller's thread (R2-002, R3-006) instead of in the shared load on the thread pool. This
    /// replaces "the requests returned within N ms", which a slow runner could fail and a fast regression could pass.
    /// </summary>
    private sealed class CallerThread : IDisposable
    {
        private readonly ThreadLocal<bool> _calling = new();
        private int _violations;

        public int Violations => Volatile.Read(ref _violations);

        public T Call<T>(Func<T> requests)
        {
            _calling.Value = true;
            try
            {
                return requests();
            }
            finally
            {
                _calling.Value = false;
            }
        }

        /// <summary>True (and counted) when called synchronously from within <see cref="Call"/>, on the requests' thread.</summary>
        public bool IsCaller()
        {
            if (!_calling.Value)
            {
                return false;
            }

            Interlocked.Increment(ref _violations);
            return true;
        }

        public void Dispose() => _calling.Dispose();
    }

    [Fact]
    public async Task ConcurrentRequests_ShareOneKeyFileLoad_WithoutBlockingTheirThreads()
    {
        // AUTH-011 / R2-002: N concurrent requests while the file is being (re)loaded must mean one read, and no caller's
        // thread may block on it (the reader here blocks synchronously, like a hung FileStream open).
        var poolPath = _f.PoolPath(AuthTestFixture.DefaultPool);
        Directory.CreateDirectory(poolPath);
        Directory.CreateDirectory(_f.KeysFolder);
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(poolPath, DateTimeOffset.UnixEpoch).Value);
        using var gate = new ManualResetEventSlim();
        using var readStarted = new SemaphoreSlim(0);
        using var caller = new CallerThread();
        var reads = 0;
        var store = BlockingStore(gate, readStarted, () => Interlocked.Increment(ref reads), caller: caller);

        var requests = caller.Call(() => Enumerable.Range(0, 50).Select(_ => store.GetAsync(poolPath, "_default", CancellationToken.None)).ToList());
        Assert.Equal(0, caller.Violations);              // no request read the file on its own thread
        await Reached(readStarted, "the shared read");
        Assert.All(requests, r => Assert.False(r.IsCompleted)); // all wait for the one hung read (timers follow the manual clock)
        gate.Set();
        var results = await Task.WhenAll(requests);

        Assert.Equal(1, reads);
        Assert.All(results, r => Assert.IsType<PoolKeyFound>(r.Value));
        Assert.IsType<PoolKeyFound>((await store.GetAsync(poolPath, "_default", CancellationToken.None)).Value);
        Assert.Equal(1, reads); // cached now
    }

    [Fact]
    public async Task WaitingForAHungKeyFileLoad_HonoursTheCallersCancellation()
    {
        // R2-002: a cancelled request must stop waiting, even though the shared load is stuck in a synchronous open. The
        // load never finishes and no timeout fires while the test waits (the manual clock drives timers), so only the
        // caller's cancellation can end these waits.
        var poolPath = _f.PoolPath(AuthTestFixture.DefaultPool);
        Directory.CreateDirectory(poolPath);
        Directory.CreateDirectory(_f.KeysFolder);
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(poolPath, DateTimeOffset.UnixEpoch).Value);
        using var gate = new ManualResetEventSlim();
        using var readStarted = new SemaphoreSlim(0);
        var store = BlockingStore(gate, readStarted);

        var first = store.GetAsync(poolPath, "_default", CancellationToken.None);
        await Reached(readStarted, "the shared read");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.GetAsync(poolPath, "_default", cancelled.Token).WaitAsync(TimeSpan.FromSeconds(30)));

        using var cancelledWhileWaiting = new CancellationTokenSource();
        var waiting = store.GetAsync(poolPath, "_default", cancelledWhileWaiting.Token);
        Assert.False(waiting.IsCompleted);
        await cancelledWhileWaiting.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.False(first.IsCompleted);
        gate.Set();
        Assert.IsType<PoolKeyFound>((await first).Value);
    }

    [Fact]
    public async Task AHungKeyFileLoad_TimesOutAsBusy_LoggedOnce_AndLaterRequestsJoinIt()
    {
        var pool = AuthTestFixture.DefaultPool;
        var poolPath = _f.PoolPath(pool);
        Directory.CreateDirectory(poolPath);
        Directory.CreateDirectory(_f.KeysFolder);
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(poolPath, DateTimeOffset.UnixEpoch).Value);
        using var gate = new ManualResetEventSlim();
        using var readStarted = new SemaphoreSlim(0);
        var reads = 0;
        var loadTimeout = TimeSpan.FromMilliseconds(200);
        var store = BlockingStore(gate, readStarted, () => Interlocked.Increment(ref reads), loadTimeout);

        var first = store.GetAsync(poolPath, "_default", CancellationToken.None);
        await Reached(readStarted, "the shared read");  // the load is running and stuck in its read
        Assert.False(first.IsCompleted);
        Assert.True(_f.Clock.PendingTimers > 0);
        _f.Clock.Advance(loadTimeout);                  // the caller's wait times out
        Assert.IsType<PoolKeyBusy>((await first).Value);
        var stuck = store.InFlight(poolPath);
        Assert.NotNull(stuck);
        Assert.IsType<PoolKeyBusy>((await store.GetAsync(poolPath, "_default", CancellationToken.None)).Value);

        Assert.Same(stuck, store.InFlight(poolPath));   // the second request joined the stuck load instead of starting another
        Assert.Equal(1, reads);
        Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("longer than", StringComparison.Ordinal));
        gate.Set();
        await stuck;

        Assert.IsType<PoolKeyFound>((await store.GetAsync(poolPath, "_default", CancellationToken.None)).Value);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task AHungPoolFolderCheck_BlocksNoRequestThread_AndOneLoadAtMost()
    {
        // R3-006: the folder existence check ran synchronously on the request thread before the shared key load, so a
        // hung CSV tied up one thread per request (wrong keys included). It now runs inside that load.
        var vm = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        var key = _f.KeyFor(AuthTestFixture.DefaultPool);
        using var gate = new ManualResetEventSlim();
        using var checkStarted = new SemaphoreSlim(0);
        using var caller = new CallerThread();
        var checks = 0;
        var loadTimeout = TimeSpan.FromMilliseconds(200);
        var store = new PoolKeyStore(_f.Acl, _f.KeysFolderCreator, _f.Clock, _f.KeyLog) { LoadTimeout = loadTimeout };
        var folders = new PoolFolders(_f.RootState, new PlainPoolFolderCreator(), store, new ListLogger<PoolFolders>())
        {
            DirectoryExists = path =>
            {
                Interlocked.Increment(ref checks);
                if (!caller.IsCaller())
                {
                    checkStarted.Release();
                    gate.Wait(TimeSpan.FromSeconds(30)); // a hung stat (bounded so a regression can't hang the run)
                }

                return Directory.Exists(path);
            },
        };
        var authoriser = new RequestAuthoriser(_f.Reads, _f.RootState, folders, store, _f.Clock, _f.AuthoriserLog);

        var requests = caller.Call(() => Enumerable.Range(0, 10).Select(_ => authoriser.AuthoriseAsync(new AuthKey("wrong"), vm, CancellationToken.None)).ToList());
        Assert.Equal(0, caller.Violations);              // no request checked the folder on its own thread
        await Reached(checkStarted, "the folder check in the shared load");
        Assert.All(requests, r => Assert.False(r.IsCompleted));
        _f.Clock.Advance(loadTimeout);                  // every waiter times out; the load stays stuck

        var results = await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.All(results, r => Assert.Equal(ErrorCode.PoolKeyUnavailable, Assert.IsType<ErrorResponse>(r.Value).Code));
        Assert.Equal(1, Volatile.Read(ref checks));

        gate.Set();
        await (store.InFlight(_f.PoolPath(AuthTestFixture.DefaultPool)) ?? Task.CompletedTask);
        Assert.IsType<Authorised>((await authoriser.AuthoriseAsync(new AuthKey(key), vm, CancellationToken.None)).Value);
        Assert.Equal(1, Volatile.Read(ref checks));
    }

    [Fact]
    public async Task APoolFolderThatCantBeCreated_IsVhdRootUnavailable_FromTheSharedLoad()
    {
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("cluster-a"));
        File.Delete(Storage.VhdRootMarker.PathFor(_f.Root)); // the monitor's view is stale: the folder isn't created

        var result = await _f.Authoriser.AuthoriseAsync(new AuthKey("some-key"), vm, CancellationToken.None);

        Assert.Equal(ErrorCode.VhdRootUnavailable, Assert.IsType<ErrorResponse>(result.Value).Code);
        Assert.False(Directory.Exists(_f.PoolPath(AuthTestFixture.Pool("cluster-a"))));
    }

    [Fact]
    public async Task AHungKeyFileLoad_GivesTheRequestPoolKeyUnavailable()
    {
        var vm = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        var key = _f.KeyFor(AuthTestFixture.DefaultPool);
        using var gate = new ManualResetEventSlim();
        using var readStarted = new SemaphoreSlim(0);
        var loadTimeout = TimeSpan.FromMilliseconds(200);
        var store = BlockingStore(gate, readStarted, loadTimeout: loadTimeout);
        var authoriser = new RequestAuthoriser(_f.Reads, _f.RootState, _f.Folders, store, _f.Clock, _f.AuthoriserLog);

        var request = authoriser.AuthoriseAsync(new AuthKey(key), vm, CancellationToken.None);
        await Reached(readStarted, "the shared read");
        Assert.False(request.IsCompleted);
        _f.Clock.Advance(loadTimeout);

        Assert.Equal(ErrorCode.PoolKeyUnavailable, Assert.IsType<ErrorResponse>((await request).Value).Code);
        gate.Set();
        await (store.InFlight(_f.PoolPath(AuthTestFixture.DefaultPool)) ?? Task.CompletedTask);
    }

    [Fact]
    public async Task BusyKeyFile_IsReportedBusy_ByTheAsyncRead()
    {
        // Needs share-mode enforcement (Windows, the CSV); Linux emulates FileShare.None with advisory locks.
        var poolPath = _f.PoolPath(AuthTestFixture.DefaultPool);
        _f.KeyFor(AuthTestFixture.DefaultPool);
        using (new FileStream(PoolKeyFiles.PathFor(poolPath), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.IsType<PoolKeyBusy>((await PoolKeyFiles.ReadAsync(poolPath, CancellationToken.None)).Value);
        }

        Assert.IsType<PoolKeyFound>((await PoolKeyFiles.ReadAsync(poolPath, CancellationToken.None)).Value);
    }

    [Fact]
    public void ReservedFiles_AreExplicit()
    {
        // The IsReservedFile filter is what the scan, listing, quota usage and checkpoint scans rely on first; a reserved
        // name dropped from the list is caught here (the end-to-end tests below can't see it, see the next test).
        // The legacy key file and lock stay reserved in pool folders (never read; scans skip them).
        Assert.True(VolumeFiles.IsReservedFile("_pool.json"));
        Assert.True(VolumeFiles.IsReservedFile("_POOL.JSON"));
        Assert.True(VolumeFiles.IsReservedFile("_pool.lock"));
        Assert.True(VolumeFiles.IsReservedFile("_quota.lock"));
        Assert.False(VolumeFiles.IsReservedFile("pvc-a.vhdx"));
        Assert.Equal("_pool.json", VolumeFiles.LegacyPoolKeyFileName);
        Assert.Equal("_pool.lock", VolumeFiles.LegacyPoolKeyLockFileName);

        // Keys live in the reserved folder _keys: never a pool.
        Assert.True(VolumeFiles.IsReservedFolder("_keys"));
        Assert.True(VolumeFiles.IsReservedFolder("_KEYS"));
        Assert.Null(VolumeFiles.PoolFolderOrNull("_keys"));
        var root = Path.Combine(Path.GetTempPath(), "root");
        Assert.Equal(Path.Combine(root, "_keys", "_default.json"), PoolKeyFiles.PathFor(Path.Combine(root, "_default")));
        Assert.Equal(Path.Combine(root, "_keys", "prod.json"), PoolKeyFiles.PathFor(Path.Combine(root, "prod") + Path.DirectorySeparatorChar));
        Assert.Equal(Path.Combine(root, "_keys", "prod.lock"), PoolKeyFiles.LockPathFor(Path.Combine(root, "prod")));
    }

    [Fact]
    public void ReservedAndTempFiles_CanNeverParseAsVolumesOrLeases_EvenWithoutTheFilter()
    {
        // Why the end-to-end "is ignored" tests pass with or without IsReservedFile: every reserved name (and every key
        // temp file) starts with '_' and/or has neither a .vhdx nor a .lease extension, so Parse never yields a volume or
        // lease from it. The filter is defence in depth; this test pins the second guard.
        foreach (var name in VolumeFiles.ReservedFiles)
        {
            Assert.StartsWith("_", name, StringComparison.Ordinal);
            Assert.False(VolumeFiles.Parse(name) is { Kind: VolumeFileKind.Disk or VolumeFileKind.Lease, Name: not null }, name);
            Assert.False(VolumeFiles.Parse(Path.ChangeExtension(name, VolumeFiles.DiskExtension)) is { Name: not null }, name);
        }
    }

    [Fact]
    public async Task KeyFile_IsIgnored_ByListingAndQuotaUsage()
    {
        // End to end only: listing and usage enumerate *.vhdx, so this can't fail on an IsReservedFile regression
        // (ReservedFiles_AreExplicit covers that); it guards the whole path, e.g. a change to what gets enumerated.
        var vm = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        var key = _f.KeyFor(AuthTestFixture.DefaultPool);

        var list = Assert.IsType<VolumeListResponse>((await _f.SendAsync(AuthTestFixture.WithKey("listVolumes", key), vm)).Value);
        var capacity = Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", key), vm)).Value);

        Assert.Empty(list.Volumes);
        Assert.Equal(0, capacity.UsedVirtualBytes);
    }

    [Fact]
    public void Rotate_WithZeroGrace_DropsThePreviousKeyWhenWritten()
    {
        var poolPath = _f.PoolPath(AuthTestFixture.DefaultPool);
        _f.KeyFor(AuthTestFixture.DefaultPool);

        var rotated = Assert.IsType<PoolKeyFound>(PoolKeyFiles.Rotate(poolPath, _f.Clock.GetUtcNow(), TimeSpan.Zero).Value).Key;

        Assert.Null(rotated.PreviousAuthKey);
        Assert.Null(Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(poolPath).Value).Key.PreviousAuthKey);
    }

    private sealed class SimulatedCrashException : Exception;

    [Fact]
    public void Create_InterruptedBeforeCommit_LeavesNoKeyFile_AndTheNextCreateSucceeds()
    {
        // AUTH-003: an interrupted create must never leave an empty or partial _pool.json (a permanent poolKeyUnavailable).
        var poolPath = _f.PoolPath(AuthTestFixture.Pool("crash"));
        Directory.CreateDirectory(poolPath);
        Directory.CreateDirectory(_f.KeysFolder);

        Assert.Throws<SimulatedCrashException>(() => PoolKeyFiles.Create(poolPath, DateTimeOffset.UnixEpoch, () => throw new SimulatedCrashException()));

        Assert.False(File.Exists(PoolKeyFiles.PathFor(poolPath)));
        Assert.IsType<PoolKeyMissing>(PoolKeyFiles.Read(poolPath).Value);
        Assert.True(Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(poolPath, DateTimeOffset.UnixEpoch).Value).Created);
        Assert.Empty(Directory.GetFiles(_f.KeysFolder, "*.tmp"));
    }

    [Fact]
    public void Rotate_InterruptedBeforeCommit_KeepsTheOldKey_AndCanBeRetried()
    {
        var poolPath = _f.PoolPath(AuthTestFixture.DefaultPool);
        var key = _f.KeyFor(AuthTestFixture.DefaultPool);
        var before = File.ReadAllText(PoolKeyFiles.PathFor(poolPath));

        Assert.Throws<SimulatedCrashException>(() => PoolKeyFiles.Rotate(poolPath, _f.Clock.GetUtcNow(), TimeSpan.FromMinutes(5), force: false, () => throw new SimulatedCrashException()));

        Assert.Equal(before, File.ReadAllText(PoolKeyFiles.PathFor(poolPath)));
        Assert.Equal(key, Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(poolPath).Value).Key.AuthKey);
        var rotated = Assert.IsType<PoolKeyFound>(PoolKeyFiles.Rotate(poolPath, _f.Clock.GetUtcNow(), TimeSpan.FromMinutes(5)).Value).Key;
        Assert.Equal(key, rotated.PreviousAuthKey);
        Assert.Equal(rotated, Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(poolPath).Value).Key);
        Assert.Empty(Directory.GetFiles(_f.KeysFolder, "*.tmp"));
    }

    [Fact]
    public void Rotate_RemovesStaleTempFiles_ButNotFreshOnes()
    {
        // R2-007: a leftover temp holds a key and the previous key; nothing ever removed it.
        var poolPath = _f.PoolPath(AuthTestFixture.DefaultPool);
        _f.KeyFor(AuthTestFixture.DefaultPool);
        var stale = Path.Combine(_f.KeysFolder, "_default.json.0123456789abcdef0123456789abcdef.tmp");
        var fresh = Path.Combine(_f.KeysFolder, "_default.json.fedcba9876543210fedcba9876543210.tmp");
        var otherPools = Path.Combine(_f.KeysFolder, "other.json.0123456789abcdef0123456789abcdef.tmp");
        File.WriteAllText(stale, "{}");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-1));
        File.WriteAllText(fresh, "{}");
        File.WriteAllText(otherPools, "{}");
        File.SetLastWriteTimeUtc(otherPools, DateTime.UtcNow.AddHours(-1));

        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Rotate(poolPath, _f.Clock.GetUtcNow(), TimeSpan.Zero).Value);

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(otherPools)); // swept only under that pool's own lock
    }

    [Fact]
    public void Create_RemovesStaleTempFiles()
    {
        var poolPath = _f.PoolPath(AuthTestFixture.Pool("crashed"));
        Directory.CreateDirectory(poolPath);
        Directory.CreateDirectory(_f.KeysFolder);
        var stale = Path.Combine(_f.KeysFolder, "crashed.json.0123456789abcdef0123456789abcdef.tmp");
        File.WriteAllText(stale, "{}");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-1));

        Assert.True(Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(poolPath, DateTimeOffset.UnixEpoch).Value).Created);

        Assert.Empty(Directory.GetFiles(_f.KeysFolder, "*.tmp"));
    }

    [Fact]
    public async Task LeftoverTempAndLockFiles_AreNeitherVolumesNorKeys()
    {
        // End to end (see KeyFile_IsIgnored_ByListingAndQuotaUsage); the reserved-name guards are tested directly above.
        var vm = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        var key = _f.KeyFor(AuthTestFixture.DefaultPool);
        var poolPath = _f.PoolPath(AuthTestFixture.DefaultPool);
        File.WriteAllText(Path.Combine(_f.KeysFolder, "_default.json.0123456789abcdef0123456789abcdef.tmp"), "{");
        File.WriteAllText(Path.Combine(poolPath, VolumeFiles.LegacyPoolKeyFileName), """{ "authKey": "legacy-key", "authKeyCreatedUtc": "2026-12-02T12:00:00Z" }""");
        File.WriteAllText(Path.Combine(poolPath, VolumeFiles.LegacyPoolKeyLockFileName), "");

        Assert.True(VolumeFiles.IsReservedFile(VolumeFiles.LegacyPoolKeyLockFileName));
        Assert.Empty(Assert.IsType<VolumeListResponse>((await _f.SendAsync(AuthTestFixture.WithKey("listVolumes", key), vm)).Value).Volumes);
        Assert.Equal(key, TestKeys.KeyIn(poolPath));
    }

    [Theory]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(IOException))]
    public void Rotate_RetriesAReplaceThatIsDeniedOrShared_ThenSucceeds(Type failure)
    {
        // R2-003: Windows reports a reader without FILE_SHARE_DELETE as access denied on the replace; that was never retried.
        var poolPath = _f.PoolPath(AuthTestFixture.DefaultPool);
        var key = _f.KeyFor(AuthTestFixture.DefaultPool);
        var attempts = 0;

        var result = PoolKeyFiles.Rotate(poolPath, _f.Clock.GetUtcNow(), TimeSpan.FromMinutes(5), force: false, beforeCommit: null, move: (from, to) =>
        {
            if (++attempts < 3)
            {
                throw (Exception)Activator.CreateInstance(failure, "simulated")!;
            }

            File.Move(from, to, overwrite: true);
        });

        var rotated = Assert.IsType<PoolKeyFound>(result.Value).Key;
        Assert.Equal(3, attempts);
        Assert.Equal(key, rotated.PreviousAuthKey);
        Assert.Equal(rotated.AuthKey, TestKeys.KeyIn(poolPath));
        Assert.Empty(Directory.GetFiles(_f.KeysFolder, "*.tmp"));
    }

    [Theory]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(IOException))]
    public void Rotate_WhoseReplaceKeepsFailing_IsBusy_AndLeavesTheOldKeyAndNoTempFile(Type failure)
    {
        var poolPath = _f.PoolPath(AuthTestFixture.DefaultPool);
        var key = _f.KeyFor(AuthTestFixture.DefaultPool);
        var attempts = 0;

        var result = PoolKeyFiles.Rotate(poolPath, _f.Clock.GetUtcNow(), TimeSpan.FromMinutes(5), force: false, beforeCommit: null,
            move: (_, _) => throw (Exception)Activator.CreateInstance(failure, "simulated " + ++attempts)!);

        Assert.IsType<PoolKeyBusy>(result.Value);
        Assert.True(attempts > 1);
        Assert.Equal(key, TestKeys.KeyIn(poolPath));
        Assert.Empty(Directory.GetFiles(_f.KeysFolder, "*.tmp"));
    }

    [Fact]
    public void Rotate_WhoseTempFileCantBeWritten_IsWriteFailed_NotUnreadable()
    {
        var poolPath = _f.PoolPath(AuthTestFixture.DefaultPool);
        var key = _f.KeyFor(AuthTestFixture.DefaultPool);
        // A directory squatting on every temp name isn't possible (they're unique), so make _keys refuse new files.
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(_f.KeysFolder);
            File.SetUnixFileMode(_f.KeysFolder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                Assert.IsType<PoolKeyWriteFailed>(PoolKeyFiles.Rotate(poolPath, _f.Clock.GetUtcNow(), TimeSpan.Zero).Value);
            }
            finally
            {
                File.SetUnixFileMode(_f.KeysFolder, mode);
            }

            Assert.Equal(key, TestKeys.KeyIn(poolPath));
        }
    }

    [Fact]
    public void Rotate_WhileAnotherHandleHoldsTheFileExclusively_IsBusy()
    {
        // Needs real share-mode enforcement (Windows, the CSV). Linux only emulates it with advisory locks.
        var poolPath = _f.PoolPath(AuthTestFixture.DefaultPool);
        var key = _f.KeyFor(AuthTestFixture.DefaultPool);
        using (new FileStream(PoolKeyFiles.PathFor(poolPath), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.IsType<PoolKeyBusy>(PoolKeyFiles.Rotate(poolPath, _f.Clock.GetUtcNow(), TimeSpan.Zero).Value);
        }

        Assert.Equal(key, TestKeys.KeyIn(poolPath));
    }
}

public sealed class RequestAuthorisationTests : IDisposable
{
    private readonly AuthTestFixture _f = new();

    public void Dispose() => _f.Dispose();

    public static TheoryData<string, string> Requests => new()
    {
        { "handshake", "" },
        { "createVolume", ",\"name\":\"pvc-a\",\"sizeBytes\":1073741824" },
        { "attachVolume", ",\"name\":\"pvc-a\"" },
        { "detachVolume", ",\"name\":\"pvc-a\"" },
        { "resizeVolume", ",\"name\":\"pvc-a\",\"sizeBytes\":2147483648" },
        { "deleteVolume", ",\"name\":\"pvc-a\"" },
        { "capacity", "" },
        { "listVolumes", "" },
        { "getVolume", ",\"name\":\"pvc-a\"" },
    };

    private static UnauthorizedResponse Unauthorized(AgentResponse response) => Assert.IsType<UnauthorizedResponse>(response.Value);

    [Fact]
    public async Task Ping_NeedsNoKey_EvenForAnUnknownVmOrOneWithFailures()
    {
        var known = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        for (var i = 0; i < 6; i++)
        {
            await _f.SendAsync(AuthTestFixture.WithKey("capacity", "wrong"), known);
        }

        foreach (var vm in new[] { Guid.NewGuid(), known })
        {
            var pong = Assert.IsType<PongResponse>((await _f.SendAsync("""{"type":"ping"}""", vm)).Value);
            Assert.True(pong.AuthRequired);
        }
    }

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task EveryOtherRequest_IsRejectedWithoutTheKey_AndAcceptedWithIt(string type, string fields)
    {
        var vm = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        var key = _f.KeyFor(AuthTestFixture.DefaultPool);
        var wrong = Guid.NewGuid().ToString();

        Assert.Equal(UnauthorizedReason.MissingKey, Unauthorized(await _f.SendAsync(AuthTestFixture.WithKey(type, null, fields), vm)).Reason);
        Assert.Equal(UnauthorizedReason.MissingKey, Unauthorized(await _f.SendAsync(AuthTestFixture.WithKey(type, "", fields), vm)).Reason);
        Assert.Equal(UnauthorizedReason.InvalidKey, Unauthorized(await _f.SendAsync(AuthTestFixture.WithKey(type, wrong, fields), vm)).Reason);
        Assert.Equal(UnauthorizedReason.InvalidKey, Unauthorized(await _f.SendAsync(AuthTestFixture.WithKey(type, key.ToUpperInvariant(), fields), vm)).Reason);
        Assert.Equal(UnauthorizedReason.InvalidKey, Unauthorized(await _f.SendAsync(AuthTestFixture.WithKey(type, key + "x", fields), vm)).Reason);

        var accepted = await _f.SendAsync(AuthTestFixture.WithKey(type, key, fields), vm);
        Assert.IsNotType<UnauthorizedResponse>(accepted.Value);
        Assert.False(accepted.Value is ErrorResponse { Code: ErrorCode.PoolKeyUnavailable or ErrorCode.PoolRefused });
    }

    [Fact]
    public async Task UnauthorizedMessage_PointsAtTheSecret_ButNamesNoPool()
    {
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("secret-pool"));
        _f.KeyFor(AuthTestFixture.Pool("other-pool"));

        var response = Unauthorized(await _f.SendAsync(AuthTestFixture.WithKey("handshake", "wrong"), vm));

        Assert.Contains("hypervolume-auth", response.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-pool", response.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("other-pool", response.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeyFromAnotherPool_IsRejected()
    {
        var a = AuthTestFixture.Pool("cluster-a");
        var b = AuthTestFixture.Pool("cluster-b");
        var vmA = _f.AddVm("a-node", a);
        var vmB = _f.AddVm("b-node", b);
        var keyA = _f.KeyFor(a);
        var keyB = _f.KeyFor(b);

        Assert.Equal(UnauthorizedReason.InvalidKey, Unauthorized(await _f.SendAsync(AuthTestFixture.WithKey("capacity", keyA), vmB)).Reason);
        Assert.Equal(UnauthorizedReason.InvalidKey, Unauthorized(await _f.SendAsync(AuthTestFixture.WithKey("capacity", keyB), vmA)).Reason);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", keyB), vmB)).Value);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", keyA), vmA)).Value);
    }

    [Fact]
    public async Task UnknownVm_IsNotReady_RefusedVm_GetsTheExistingRefusal()
    {
        var refused = Guid.NewGuid();
        _f.AddVm(refused, "stray", new PoolRefused(PoolRefusalReason.NoPool, "no pool (test)"));

        var unknown = Assert.IsType<ErrorResponse>((await _f.SendAsync(AuthTestFixture.WithKey("handshake", "x"), Guid.NewGuid())).Value);
        var handshake = Assert.IsType<HandshakeRefusedResponse>((await _f.SendAsync(AuthTestFixture.WithKey("handshake", null), refused)).Value);
        var create = Assert.IsType<ErrorResponse>((await _f.SendAsync(AuthTestFixture.WithKey("createVolume", null, ",\"name\":\"pvc-a\",\"sizeBytes\":1073741824"), refused)).Value);

        Assert.Equal(ErrorCode.NotReady, unknown.Code);
        Assert.Equal(PoolRefusalReason.NoPool, handshake.Reason);
        Assert.Equal(ErrorCode.PoolRefused, create.Code);
    }

    [Fact]
    public async Task KeylessCaller_LearnsOnlyTheRefusalReason_NoHostPoolOrRootDetail()
    {
        // AUTH-013 (decision): replies sent before a successful key check carry no host name and no pool/tag/root detail.
        var refused = Guid.NewGuid();
        _f.AddVm(refused, "stray", new PoolRefused(PoolRefusalReason.ConflictingTags, "VM stray has conflicting tags 'hypervolume:pool=secret-a' and 'hypervolume:pool=secret-b'"));

        var handshake = await _f.SendAsync(AuthTestFixture.WithKey("handshake", null), refused);
        var create = await _f.SendAsync(AuthTestFixture.WithKey("createVolume", "wrong", ",\"name\":\"pvc-a\",\"sizeBytes\":1073741824"), refused);

        using var doc = JsonDocument.Parse(ProtocolCodec.Encode(handshake));
        Assert.Equal(["type", "protocolVersion", "agentVersion", "callerVmId", "reason", "message"], doc.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("conflictingTags", doc.RootElement.GetProperty("reason").GetString());
        Assert.Equal(HandshakeHandler.RefusalMessage, doc.RootElement.GetProperty("message").GetString());
        var error = Assert.IsType<ErrorResponse>(create.Value);
        Assert.Equal(ErrorCode.PoolRefused, error.Code);
        Assert.Equal(HandshakeHandler.RefusalMessage, error.Message);
        foreach (var text in new[] { System.Text.Encoding.UTF8.GetString(ProtocolCodec.Encode(handshake)), error.Message })
        {
            Assert.DoesNotContain("secret-", text, StringComparison.Ordinal);
            Assert.DoesNotContain(Environment.MachineName, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task KeylessCaller_WhileStorageIsDown_GetsARetryableCode_ButNoRootPath()
    {
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("cluster-a"));
        _f.RootState.Available = false;

        var error = Assert.IsType<ErrorResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", null), vm)).Value);

        Assert.Equal(ErrorCode.VhdRootUnavailable, error.Code);
        Assert.Equal(RequestAuthoriser.StorageUnavailableMessage, error.Message);
        Assert.DoesNotContain(_f.Root, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cluster-a", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PreviousKey_IsAcceptedDuringGrace_LoggedOnce_AndRejectedAfter()
    {
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("a-node", pool);
        var old = _f.KeyFor(pool);
        var current = Assert.IsType<PoolKeyFound>(PoolKeyFiles.Rotate(_f.PoolPath(pool), _f.Clock.GetUtcNow(), TimeSpan.FromMinutes(60)).Value).Key.AuthKey;
        _f.Clock.Advance(PoolKeyStore.FreshWindow); // the next reload sees it

        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", old), vm)).Value);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", old), vm)).Value);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", current), vm)).Value);
        var info = Assert.Single(_f.AuthoriserLog.Entries, e => e.Level == LogLevel.Information);
        Assert.Contains("a-node", info.Message, StringComparison.Ordinal);

        _f.Clock.Advance(TimeSpan.FromMinutes(60));

        Assert.Equal(UnauthorizedReason.InvalidKey, Unauthorized(await _f.SendAsync(AuthTestFixture.WithKey("capacity", old), vm)).Reason);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", current), vm)).Value);
    }

    [Fact]
    public async Task RotatingOnePool_DoesNotAffectAnother()
    {
        var a = AuthTestFixture.Pool("cluster-a");
        var b = AuthTestFixture.Pool("cluster-b");
        var vmB = _f.AddVm("b-node", b);
        _f.KeyFor(a);
        var keyB = _f.KeyFor(b);

        PoolKeyFiles.Rotate(_f.PoolPath(a), _f.Clock.GetUtcNow(), TimeSpan.Zero);

        Assert.Equal(keyB, TestKeys.KeyIn(_f.PoolPath(b)));
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", keyB), vmB)).Value);
    }

    [Fact]
    public async Task KeyChangedByAnotherHost_IsPickedUpWithoutRestart()
    {
        var vm = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        var old = _f.KeyFor(AuthTestFixture.DefaultPool);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", old), vm)).Value); // cached now

        // Another host rewrites the file (rotation with no grace).
        var path = PoolKeyFiles.PathFor(_f.PoolPath(AuthTestFixture.DefaultPool));
        var replacement = new PoolKey(PoolKeyFiles.NewKey(), _f.Clock.GetUtcNow(), null, null);
        File.WriteAllText(path, PoolKeyFiles.Serialise(replacement));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
        _f.Clock.Advance(PoolKeyStore.FreshWindow); // the next reload sees it

        Assert.Equal(UnauthorizedReason.InvalidKey, Unauthorized(await _f.SendAsync(AuthTestFixture.WithKey("capacity", old), vm)).Reason);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", replacement.AuthKey), vm)).Value);
    }

    [Fact]
    public async Task KeyRotatedOnAnotherHost_ThroughTheRealRotatePath_IsPickedUpWithoutRestart()
    {
        // Same as above, but the way a real rotation lands: PoolKeyFiles.Rotate (temp file + rename) from a second
        // host's store, not an in-place File.WriteAllText.
        var vm = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        var old = _f.KeyFor(AuthTestFixture.DefaultPool);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", old), vm)).Value); // cached now
        var otherHost = new PoolKeyStore(new FakeAclVerifier(), new PlainPoolFolderCreator(), _f.Clock, new ListLogger<PoolKeyStore>());
        var poolPath = _f.PoolPath(AuthTestFixture.DefaultPool);
        Assert.IsType<PoolKeyFound>((await otherHost.GetAsync(poolPath, "_default", CancellationToken.None)).Value);

        var rotated = Assert.IsType<PoolKeyFound>(PoolKeyFiles.Rotate(poolPath, _f.Clock.GetUtcNow(), TimeSpan.Zero).Value).Key.AuthKey;
        _f.Clock.Advance(PoolKeyStore.RefreshInterval); // whatever the file system's timestamp resolution

        Assert.Equal(UnauthorizedReason.InvalidKey, Unauthorized(await _f.SendAsync(AuthTestFixture.WithKey("capacity", old), vm)).Reason);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", rotated), vm)).Value);
        Assert.Equal(rotated, Assert.IsType<PoolKeyFound>((await otherHost.GetAsync(poolPath, "_default", CancellationToken.None)).Value).Key.AuthKey);
    }

    [Fact]
    public async Task KeyChangedWithTheSameLengthAndLastWriteTime_IsPickedUpWithinTheRefreshInterval()
    {
        // AUTH-012: rotated files all have the same length; a restore/copy can keep the cached last-write time.
        var vm = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        var old = _f.KeyFor(AuthTestFixture.DefaultPool);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", old), vm)).Value); // cached now
        var path = PoolKeyFiles.PathFor(_f.PoolPath(AuthTestFixture.DefaultPool));
        var lastWrite = File.GetLastWriteTimeUtc(path);
        var length = new FileInfo(path).Length;

        var replacement = new PoolKey(PoolKeyFiles.NewKey(), _f.Clock.GetUtcNow(), null, null);
        File.WriteAllText(path, PoolKeyFiles.Serialise(replacement));
        File.SetLastWriteTimeUtc(path, lastWrite);
        Assert.Equal(length, new FileInfo(path).Length);

        _f.Clock.Advance(PoolKeyStore.RefreshInterval);

        Assert.Equal(UnauthorizedReason.InvalidKey, Unauthorized(await _f.SendAsync(AuthTestFixture.WithKey("capacity", old), vm)).Reason);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", replacement.AuthKey), vm)).Value);
    }

    [Fact]
    public async Task PeriodicRefresh_RechecksTheAcl_ButAProblemIsLoggedOnlyOnce()
    {
        // R2-004: the ACL is checked on every refresh (an ACL-only change touches neither content nor last-write time).
        var vm = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        var key = _f.KeyFor(AuthTestFixture.DefaultPool);
        _f.Acl.Result = new PoolKeyAclTooOpen(["BUILTIN\\Users"]);

        for (var i = 0; i < 3; i++)
        {
            _f.Clock.Advance(PoolKeyStore.RefreshInterval);
            Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", key), vm)).Value);
        }

        Assert.Equal(4, _f.Acl.Checked.Count);   // created, then three refreshes
        Assert.Equal(4, _f.Acl.FoldersChecked.Count);
        Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Error);
    }

    [Theory]
    [InlineData("S-1-5-21-1-2-3-1001 (owner)")]
    [InlineData("BUILTIN\\Users")]
    public async Task KeyFileOthersCanModifyOrOwn_IsNotTrusted_EvenWithTheRightKey(string principal)
    {
        // R2-004: a planted or tampered key file used to be logged and then trusted.
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("cluster-a"));
        _f.Acl.Result = new PoolKeyAclUnsafe([principal]);
        var key = _f.KeyFor(AuthTestFixture.Pool("cluster-a"));

        for (var i = 0; i < 3; i++)
        {
            var error = Assert.IsType<ErrorResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", key), vm)).Value);
            Assert.Equal(ErrorCode.PoolKeyUnavailable, error.Code);
            _f.Clock.Advance(PoolKeyStore.RefreshInterval);
        }

        var logged = Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains(principal, logged.Message, StringComparison.Ordinal);
        Assert.Contains("cluster-a", logged.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(key[..8], string.Join("\n", _f.AllLogMessages), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task KeyFileWhoseAclCantBeRead_IsNotTrusted()
    {
        var vm = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        _f.Acl.Result = new PoolKeyAclUnknown("access denied (test)");
        var key = _f.KeyFor(AuthTestFixture.DefaultPool);

        Assert.Equal(ErrorCode.PoolKeyUnavailable, Assert.IsType<ErrorResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", key), vm)).Value).Code);
        Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task AclOnlyChange_IsSeenOnTheNextRefresh_AndFailsClosed_UntilRestricted()
    {
        // R2-004: only the ACL changes (content and last-write time don't); it was never re-checked.
        var vm = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        var key = _f.KeyFor(AuthTestFixture.DefaultPool);
        var path = PoolKeyFiles.PathFor(_f.PoolPath(AuthTestFixture.DefaultPool));
        var lastWrite = File.GetLastWriteTimeUtc(path);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", key), vm)).Value);

        _f.Acl.Result = new PoolKeyAclUnsafe(["BUILTIN\\Users"]);
        _f.Clock.Advance(PoolKeyStore.RefreshInterval);

        Assert.Equal(ErrorCode.PoolKeyUnavailable, Assert.IsType<ErrorResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", key), vm)).Value).Code);
        Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal(lastWrite, File.GetLastWriteTimeUtc(path));

        _f.Acl.Result = new PoolKeyAclRestricted();
        _f.Clock.Advance(PoolKeyStore.RefreshInterval);

        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", key), vm)).Value);
        Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("restricted to SYSTEM and Administrators again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FollowingTheAdvice_ForAPlantedKey_LeavesThePlantedKeyValidForNoMoreThanOneRefresh()
    {
        // R3-002: the advice was "restrict, then rotate"; with the default grace the planted key stayed valid as the
        // previous key for an hour. The advice is now to rotate with no grace period, and rotate-key refuses a grace
        // period while the ACL is still unsafe.
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("cluster-a"));
        var poolPath = _f.PoolPath(AuthTestFixture.Pool("cluster-a"));
        _f.Acl.Result = new PoolKeyAclUnsafe(["CONTOSO\\mallory (owner)"]);
        var planted = _f.KeyFor(AuthTestFixture.Pool("cluster-a"));
        Assert.Equal(ErrorCode.PoolKeyUnavailable, Assert.IsType<ErrorResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", planted), vm)).Value).Code);
        var advice = Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Error).Message;
        Assert.Contains("auth rotate-key --pool cluster-a --confirm --grace-minutes 0", advice, StringComparison.Ordinal);

        // The admin fixes the ACL and rotates as advised.
        _f.Acl.Result = new PoolKeyAclRestricted();
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Rotate(poolPath, _f.Clock.GetUtcNow(), TimeSpan.Zero).Value);
        var fresh = TestKeys.KeyIn(poolPath);
        _f.Clock.Advance(PoolKeyStore.RefreshInterval);

        Assert.Equal(UnauthorizedReason.InvalidKey, Assert.IsType<UnauthorizedResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", planted), vm)).Value).Reason);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", fresh), vm)).Value);
    }

    [Theory]
    [InlineData("file-unsafe")]
    [InlineData("file-open")]
    [InlineData("file-unknown")]
    [InlineData("folder-open")]
    [InlineData("folder-unsafe")]
    [InlineData("folder-unknown")]
    public async Task AclAdvice_InTheAgentLog_IsToRotateWithoutAGracePeriod(string problem)
    {
        var vm = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        switch (problem)
        {
            case "file-unsafe": _f.Acl.Result = new PoolKeyAclUnsafe(["BUILTIN\\Users"]); break;
            case "file-open": _f.Acl.Result = new PoolKeyAclTooOpen(["BUILTIN\\Users"]); break;
            case "file-unknown": _f.Acl.Result = new PoolKeyAclUnknown("access denied (test)"); break;
            case "folder-open": _f.Acl.FolderResult = new PoolKeyAclTooOpen(["BUILTIN\\Users"]); break;
            case "folder-unsafe": _f.Acl.FolderResult = new PoolKeyAclUnsafe(["BUILTIN\\Users"]); break;
            default: _f.Acl.FolderResult = new PoolKeyAclUnknown("access denied (test)"); break;
        }

        var key = _f.KeyFor(AuthTestFixture.DefaultPool);
        await _f.SendAsync(AuthTestFixture.WithKey("capacity", key), vm);

        var error = Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Error).Message;
        Assert.Contains(problem.StartsWith("folder", StringComparison.Ordinal)
            ? "'HyperVolume.Agent.exe auth rotate-key [--pool <name>] --confirm --grace-minutes 0' for every pool"
            : "'HyperVolume.Agent.exe auth rotate-key --confirm --grace-minutes 0'", error, StringComparison.Ordinal);
        Assert.DoesNotContain(key[..8], error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PlantedKeyFile_SwappedBackBeforeTheAclCheck_IsStillNotTrusted()
    {
        // R3-003: the key was read through one open and the ACL checked through later path opens. Someone who can create
        // and delete files in the key folder could plant their file for the read and restore the real one (owned by
        // Administrators) before the check, and the planted key was trusted and cached. The ACL now comes from the
        // reading handle.
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("cluster-a"));
        var genuine = _f.KeyFor(AuthTestFixture.Pool("cluster-a"));
        var poolPath = _f.PoolPath(AuthTestFixture.Pool("cluster-a"));
        var path = PoolKeyFiles.PathFor(poolPath);
        var aside = path + ".aside";
        var planted = PoolKeyFiles.NewKey();
        _f.Acl.FolderResult = new PoolKeyAclTooOpen(["BUILTIN\\Users"]);
        _f.Acl.ByContent = content => content.Contains(planted, StringComparison.Ordinal)
            ? new PoolKeyAclUnsafe(["CONTOSO\\mallory (owner)"])  // the attacker owns the file they wrote
            : new PoolKeyAclRestricted();
        _f.Acl.DuringFolderCheck = _ =>
        {
            if (File.Exists(aside))
            {
                File.Move(aside, path, overwrite: true);       // restore the real file between the read and the file check
            }
        };

        var lastWrite = File.GetLastWriteTimeUtc(path);
        File.Move(path, aside);
        File.WriteAllText(path, PoolKeyFiles.Serialise(new PoolKey(planted, _f.Clock.GetUtcNow(), null, null)));
        File.SetLastWriteTimeUtc(path, lastWrite);
        _f.Clock.Advance(PoolKeyStore.RefreshInterval);

        var reply = await _f.SendAsync(AuthTestFixture.WithKey("capacity", planted), vm);

        Assert.Equal(ErrorCode.PoolKeyUnavailable, Assert.IsType<ErrorResponse>(reply.Value).Code);
        Assert.False(File.Exists(aside));
        Assert.Contains(path, _f.Acl.CheckedByHandle);
        for (var i = 0; i < 3; i++)
        {
            Assert.IsNotType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", planted), vm)).Value);
            _f.Clock.Advance(TimeSpan.FromSeconds(10));
        }

        _f.Clock.Advance(PoolKeyStore.RefreshInterval);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", genuine), vm)).Value);
    }

    [Fact]
    public async Task KeysFolderOthersCanOnlyListOrRead_IsLoggedAtErrorOnce_ButRequestsAreStillServed()
    {
        // Read-only exposure of _keys (like PoolKeyAclTooOpen for a file): reported, key still used. The folder is shared by
        // every pool, so it is reported once, not once per pool.
        var a = _f.AddVm("node-a", AuthTestFixture.Pool("cluster-a"));
        var b = _f.AddVm("node-b", AuthTestFixture.Pool("cluster-b"));
        _f.Acl.FolderResult = new PoolKeyAclTooOpen(["BUILTIN\\Users"]);
        var keyA = _f.KeyFor(AuthTestFixture.Pool("cluster-a"));
        var keyB = _f.KeyFor(AuthTestFixture.Pool("cluster-b"));

        for (var i = 0; i < 2; i++)
        {
            Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", keyA), a)).Value);
            Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", keyB), b)).Value);
            _f.Clock.Advance(PoolKeyStore.RefreshInterval);
        }

        var logged = Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains("BUILTIN\\Users", logged.Message, StringComparison.Ordinal);
        Assert.Contains(_f.KeysFolder, logged.Message, StringComparison.Ordinal);
        Assert.All(_f.Acl.FoldersChecked, f => Assert.Equal(_f.KeysFolder, f));
    }

    [Theory]
    [InlineData("unsafe")]
    [InlineData("unknown")]
    public async Task KeysFolderOthersCanModifyOrOwn_OrItsAclCantBeRead_EveryPoolsKeyIsUntrusted(string problem)
    {
        // The VHDX root grants Authenticated Users Modify on a real CSV: a _keys created (or re-permissioned) by someone
        // else could hold a planted key file for any pool. Fail closed: no key in it is used, retryable poolKeyUnavailable,
        // one Error naming the principals (never key material).
        var a = _f.AddVm("node-a", AuthTestFixture.Pool("cluster-a"));
        var b = _f.AddVm("node-b", AuthTestFixture.Pool("cluster-b"));
        var keyA = _f.KeyFor(AuthTestFixture.Pool("cluster-a"));
        var keyB = _f.KeyFor(AuthTestFixture.Pool("cluster-b"));
        _f.Clock.Advance(PoolKeyStore.RefreshInterval);
        _f.Acl.FolderResult = problem == "unsafe"
            ? new PoolKeyAclUnsafe(["CONTOSO\\mallory (owner)", "NT AUTHORITY\\Authenticated Users"])
            : new PoolKeyAclUnknown("access denied (test)");

        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(ErrorCode.PoolKeyUnavailable, Assert.IsType<ErrorResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", keyA), a)).Value).Code);
            Assert.Equal(ErrorCode.PoolKeyUnavailable, Assert.IsType<ErrorResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", keyB), b)).Value).Code);
            _f.Clock.Advance(PoolKeyStore.FreshWindow);
        }

        var error = Assert.Single(_f.KeyLog.Entries, e => e.Level == LogLevel.Error).Message;
        Assert.Contains(_f.KeysFolder, error, StringComparison.Ordinal);
        Assert.Contains(problem == "unsafe" ? "CONTOSO\\mallory (owner), NT AUTHORITY\\Authenticated Users" : "access denied (test)", error, StringComparison.Ordinal);
        Assert.DoesNotContain(keyA[..8], error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(keyB[..8], error, StringComparison.OrdinalIgnoreCase);

        // Fixed: trusted again at the next read, and that is logged.
        _f.Acl.FolderResult = new PoolKeyAclRestricted();
        _f.Clock.Advance(PoolKeyStore.RefreshInterval);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", keyA), a)).Value);
        Assert.Contains(_f.KeyLog.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("restricted to SYSTEM and Administrators again", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PoolFolderAcl_IsNeverChecked_HyperVsEntriesThereDontMatter()
    {
        // Verified on a real host: Hyper-V re-permissions a pool folder when it attaches a disk from it (a capability SID
        // with Full control, NT VIRTUAL MACHINE\Virtual Machines). With the key in the pool folder that locked the pool
        // out ~30 s after the first attach. The key is in _keys now, and only _keys and the key file are checked.
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", pool);
        var key = _f.KeyFor(pool);
        File.WriteAllText(Path.Combine(_f.PoolPath(pool), "pvc-a.vhdx"), ""); // attached: Hyper-V has been at the folder
        _f.Acl.DuringFolderCheck = folder => Assert.NotEqual(_f.PoolPath(pool), folder);

        for (var i = 0; i < 3; i++)
        {
            Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", key), vm)).Value);
            _f.Clock.Advance(PoolKeyStore.RefreshInterval);
        }

        Assert.NotEmpty(_f.Acl.FoldersChecked);
        Assert.All(_f.Acl.FoldersChecked, f => Assert.Equal(_f.KeysFolder, f));
        Assert.DoesNotContain(_f.PoolPath(pool), _f.Acl.Checked);
        Assert.DoesNotContain(_f.KeyLog.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task KeylessRequests_AreAnsweredWithoutAnyFileIo()
    {
        // R2-006: a keyless request used to stat the pool folder and key file (and create them) before missingKey.
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", pool);
        var reads = 0;
        var store = new PoolKeyStore(_f.Acl, _f.KeysFolderCreator, _f.Clock, _f.KeyLog) { Reader = (path, ct) => { Interlocked.Increment(ref reads); return PoolKeyFiles.ReadAsync(path, ct); } };
        var folders = new PoolFolders(_f.RootState, new PlainPoolFolderCreator(), store, new ListLogger<PoolFolders>());
        var authoriser = new RequestAuthoriser(_f.Reads, _f.RootState, folders, store, _f.Clock, _f.AuthoriserLog);

        for (var i = 0; i < 1000; i++)
        {
            var result = await authoriser.AuthoriseAsync(i % 2 == 0 ? null : new AuthKey(""), vm, CancellationToken.None);
            Assert.IsType<UnauthorizedResponse>(result.Value);
        }

        Assert.Equal(0, reads);
        Assert.False(Directory.Exists(_f.PoolPath(pool))); // not even the folder check created anything
        Assert.Empty(_f.Acl.Checked);
    }

    [Fact]
    public async Task EveryFailingRequest_GetsItsRealReason_HoweverManyFail_AndTheRightKeyIsAlwaysAccepted()
    {
        // AUTH-002: a pod with no key on the same node VM must not be able to lock that node's CSI pods out.
        // R2-008: a co-tenant's failures used to turn a stale-key pod's invalidKey into rateLimited. There is no per-VM
        // lockout any more: every failing request says what was wrong with it, and connections pay for failures instead.
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", pool);
        var other = _f.AddVm("node-2", pool);
        var old = _f.KeyFor(pool);
        PoolKeyFiles.Rotate(_f.PoolPath(pool), _f.Clock.GetUtcNow(), TimeSpan.Zero);
        var key = TestKeys.KeyIn(_f.PoolPath(pool));
        _f.Clock.Advance(PoolKeyStore.FreshWindow);

        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(UnauthorizedReason.MissingKey, Unauthorized(await _f.SendAsync(AuthTestFixture.WithKey("handshake", null), vm)).Reason);
            Assert.Equal(UnauthorizedReason.InvalidKey, Unauthorized(await _f.SendAsync(AuthTestFixture.WithKey("capacity", "wrong"), vm)).Reason);
        }

        Assert.Equal(UnauthorizedReason.InvalidKey, Unauthorized(await _f.SendAsync(AuthTestFixture.WithKey("capacity", old), vm)).Reason);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", key), vm)).Value);
        Assert.IsType<HandshakeResponse>((await _f.SendAsync(AuthTestFixture.WithKey("handshake", key), vm)).Value);
        Assert.IsType<CapacityResponse>((await _f.SendAsync(AuthTestFixture.WithKey("capacity", key), other)).Value);
    }

    [Theory]
    [InlineData(-60)]
    [InlineData(60)]
    public async Task FailureLog_FollowsTheMonotonicClock_NotWallClockSteps(int stepMinutes)
    {
        // AUTH-009: a time-sync step of the host's wall clock must neither stretch nor cut short the log throttle.
        var vm = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        _f.KeyFor(AuthTestFixture.DefaultPool);
        await _f.SendAsync(AuthTestFixture.WithKey("capacity", "wrong"), vm);

        _f.Clock.StepWallClock(TimeSpan.FromMinutes(stepMinutes));
        await _f.SendAsync(AuthTestFixture.WithKey("capacity", "wrong"), vm);
        Assert.Single(_f.AuthoriserLog.Entries, e => e.Level == LogLevel.Warning);

        _f.Clock.Advance(VmLogThrottle.Interval);
        await _f.SendAsync(AuthTestFixture.WithKey("capacity", "wrong"), vm);
        Assert.Equal(2, _f.AuthoriserLog.Entries.Count(e => e.Level == LogLevel.Warning));
    }

    [Fact]
    public async Task FailedAuthorisation_IsLoggedAtMostOncePerMinutePerVm_WithASuppressedCount()
    {
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("cluster-a"));
        _f.KeyFor(AuthTestFixture.Pool("cluster-a"));

        for (var i = 0; i < 3; i++)
        {
            await _f.SendAsync(AuthTestFixture.WithKey("capacity", "wrong"), vm);
        }

        var first = Assert.Single(_f.AuthoriserLog.Entries);
        Assert.Equal(LogLevel.Warning, first.Level);
        Assert.Contains("node-1", first.Message, StringComparison.Ordinal);
        Assert.Contains(vm.ToString(), first.Message, StringComparison.Ordinal);
        Assert.Contains("cluster-a", first.Message, StringComparison.Ordinal);

        _f.Clock.Advance(TimeSpan.FromMinutes(1));
        await _f.SendAsync(AuthTestFixture.WithKey("capacity", "wrong"), vm);

        Assert.Equal(2, _f.AuthoriserLog.Entries.Count);
        Assert.Contains("2 similar", _f.AuthoriserLog.Entries[1].Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_f.AuthoriserLog.Entries, e => e.Level == LogLevel.Information); // success isn't logged per request
    }

    [Fact]
    public async Task NoKey_EverAppearsInTheLogs()
    {
        var secrets = await DriveKeyScenarioAsync(_f);

        var logs = _f.AllLogMessages.ToList();
        Assert.Contains(_f.VolumesLog.Entries[0].Message, logs);   // the handlers' and admission's logs are checked too
        Assert.Contains(_f.AdmissionLog.Entries[0].Message, logs);
        AssertNoKeyIn(logs, secrets);
    }

    /// <summary>
    /// The same scenario through the real service logger (live levels: switch + filter, key redaction) at Verbose, as
    /// 'logs level verbose' would set it: every event the pipeline writes, rendered with the file template and with every
    /// property, holds no key. (<see cref="ListLogger{T}"/> enables every level by itself, so it can't show this.)
    /// </summary>
    [Fact]
    public async Task NoKey_EverAppearsInTheLogs_ThroughTheServiceLoggerAtVerbose()
    {
        var sink = new ListLogSink();
        var levels = LogLevelState.ForBootstrap(Serilog.Events.LogEventLevel.Verbose);
        using var logger = LoggingSetup.ServiceConfiguration(levels).WriteTo.Sink(sink).CreateLogger();
        using var factory = new Serilog.Extensions.Logging.SerilogLoggerFactory(logger);
        using var fixture = new AuthTestFixture(logsTo: factory);
        Assert.True(factory.CreateLogger<VolumeRequestHandler>().IsEnabled(LogLevel.Trace));

        var secrets = await DriveKeyScenarioAsync(fixture);

        // Count the captured entries first: ListLogger records an entry and then forwards it, and background work (the key
        // store reloads on the thread pool) may still be logging, so the sink can trail the capture by a moment.
        var captured = fixture.AllLogMessages.Count();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30); // generous for a busy CI runner: ends once the sink has caught up
        while (sink.Events.Count < captured && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        var template = new Serilog.Formatting.Display.MessageTemplateTextFormatter(LoggingSetup.FileTemplate, System.Globalization.CultureInfo.InvariantCulture);
        var written = sink.Events.Select(e =>
        {
            using var text = new StringWriter();
            template.Format(e, text);
            return text + " " + string.Join(" ", e.Properties.Select(p => $"{p.Key}={p.Value}"));
        }).ToList();
        Assert.True(written.Count >= captured, "every captured entry reached the real pipeline");
        Assert.Contains(sink.Events, e => e.Level == Serilog.Events.LogEventLevel.Debug);
        AssertNoKeyIn(written, secrets);
    }

    private static void AssertNoKeyIn(IReadOnlyList<string> logs, IEnumerable<string> secrets)
    {
        Assert.NotEmpty(logs);
        foreach (var secret in secrets)
        {
            for (var i = 0; i + 8 <= secret.Length; i++)
            {
                var part = secret.Substring(i, 8);
                Assert.DoesNotContain(logs, m => m.Contains(part, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    /// <summary>Every path that logs near a key: good, old, wrong and malformed keys, listener, key files. Returns the keys.</summary>
    private static async Task<string[]> DriveKeyScenarioAsync(AuthTestFixture f)
    {
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = f.AddVm("node-1", pool);
        var old = f.KeyFor(pool);
        var current = Assert.IsType<PoolKeyFound>(PoolKeyFiles.Rotate(f.PoolPath(pool), f.Clock.GetUtcNow(), TimeSpan.FromMinutes(60)).Value).Key.AuthKey;
        f.Clock.Advance(PoolKeyStore.FreshWindow); // the next reload sees it
        var nearMiss = current[..^1] + (current[^1] == '0' ? '1' : '0');

        await f.SendAsync(AuthTestFixture.WithKey("capacity", old), vm);                       // previous key (Information)
        await f.SendAsync(AuthTestFixture.WithKey("capacity", current), vm);
        for (var i = 0; i < 7; i++)
        {
            await f.SendAsync(AuthTestFixture.WithKey("capacity", nearMiss), vm);              // failures
        }

        await f.SendAsync("{\"type\":\"capacity\",\"authKey\":" + JsonSerializer.Serialize(current) + ",\"bogus\":", vm); // invalid JSON
        await f.SendAsync("{\"type\":\"createVolume\",\"authKey\":" + JsonSerializer.Serialize(current) + ",\"name\":7}", vm); // invalid message

        // An unreadable key file holding a key-like value.
        var broken = AuthTestFixture.Pool("broken");
        var brokenVm = f.AddVm("node-2", broken);
        Directory.CreateDirectory(f.PoolPath(broken));
        File.WriteAllText(PoolKeyFiles.PathFor(f.PoolPath(broken)), "{ \"authKey\": \"" + current + "\" ");
        await f.SendAsync(AuthTestFixture.WithKey("capacity", current), brokenVm);

        // Through the listener (admission, evictions, sessions) and a handler that logs (create).
        var (listener, _) = f.Listener(maxConnectionsPerVm: 1);
        using var stop = new CancellationTokenSource();
        var create = new FakeClient(vm, AuthTestFixture.WithKey("createVolume", current, ",\"name\":\"pvc-a\",\"sizeBytes\":1073741824") + "\n");
        listener.Accept(create, stop.Token);
        Assert.Equal("volume", FakeClient.TypeOf(await create.FirstLine.WaitAsync(TimeSpan.FromSeconds(10))));
        var otherVm = f.AddVm("node-3", pool);
        foreach (var guess in new[] { nearMiss, old, current[..8] })
        {
            listener.Accept(new FakeClient(otherVm, AuthTestFixture.WithKey("handshake", guess) + "\n"), stop.Token); // each evicts the one before, or is refused while it is fresh (R5-002)
        }

        await stop.CancelAsync();
        await listener.WhenAllServed().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotEmpty(f.VolumesLog.Entries);
        Assert.NotEmpty(f.AdmissionLog.Entries);
        Assert.NotEmpty(f.SessionLog.Entries);
        Assert.Contains(f.VolumesLog, f.AllLoggers);
        Assert.Contains(f.FoldersLog, f.AllLoggers);
        Assert.Contains(f.LeasesLog, f.AllLoggers);
        Assert.Contains(f.QuotaLockLog, f.AllLoggers);
        Assert.Contains(f.PoolsLog, f.AllLoggers);
        Assert.Contains(f.ListenerLog, f.AllLoggers);

        // A legacy _pool.json holding a key (never read; one Warning) and an untrusted _keys (an Error naming principals).
        var legacy = AuthTestFixture.Pool("legacy");
        var legacyVm = f.AddVm("node-4", legacy);
        Directory.CreateDirectory(f.PoolPath(legacy));
        File.WriteAllText(Path.Combine(f.PoolPath(legacy), "_pool.json"), PoolKeyFiles.Serialise(new PoolKey(current, f.Clock.GetUtcNow(), old, f.Clock.GetUtcNow())));
        await f.SendAsync(AuthTestFixture.WithKey("capacity", current), legacyVm);
        f.Acl.FolderResult = new PoolKeyAclUnsafe(["CONTOSO\\mallory (owner)"]);
        f.Clock.Advance(PoolKeyStore.RefreshInterval);
        await f.SendAsync(AuthTestFixture.WithKey("capacity", current), vm);
        Assert.Contains(f.KeyLog.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("_pool.json", StringComparison.Ordinal));
        Assert.Contains(f.KeyLog.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("mallory", StringComparison.Ordinal));

        return [old, current, nearMiss];
    }

    [Fact]
    public async Task MalformedMessages_AreLoggedAtMostOncePerMinutePerVm_WithASuppressedCount()
    {
        // AUTH-005: a pod looping on garbage must not flood the log (and rotate the auth audit trail out of it).
        var vm = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        var other = Guid.NewGuid();

        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(ErrorCode.InvalidJson, Assert.IsType<ErrorResponse>((await _f.SendAsync("not json", vm)).Value).Code);
        }

        await _f.SendAsync("""{"type":"deleteEverything"}""", other);
        Assert.Equal(2, _f.DispatcherLog.Entries.Count(e => e.Level == LogLevel.Warning));

        _f.Clock.Advance(TimeSpan.FromMinutes(1));
        await _f.SendAsync("not json", vm);

        var warnings = _f.DispatcherLog.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.Equal(3, warnings.Count);
        Assert.Contains("99 similar", warnings[2].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MalformedMessage_LogNeverQuotesTheParsersDetail_SoNoKeyCharacterLeaks()
    {
        var vm = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        var key = _f.KeyFor(AuthTestFixture.DefaultPool);

        // An invalid escape inside the key: the parser's message quotes the offending character and its position.
        var reply = Assert.IsType<ErrorResponse>((await _f.SendAsync("{\"type\":\"capacity\",\"authKey\":\"" + key[..9] + "\\q" + key[9..] + "\"}", vm)).Value);
        await _f.SendAsync("{\"type\":\"createVolume\",\"authKey\":\"" + key + "\",\"name\":7}", Guid.NewGuid());

        Assert.Equal(ErrorCode.InvalidJson, reply.Code);
        var logged = Assert.Single(_f.DispatcherLog.Entries, e => e.Message.Contains("InvalidJson", StringComparison.Ordinal)).Message;
        Assert.DoesNotContain("'q'", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("BytePosition", logged, StringComparison.Ordinal);
        Assert.All(_f.DispatcherLog.Entries, e => Assert.DoesNotContain(key[..8], e.Message, StringComparison.Ordinal));
        Assert.All(_f.DispatcherLog.Entries, e => Assert.DoesNotContain("$.name", e.Message, StringComparison.Ordinal));
    }

    [Fact]
    public void KeysAreRedacted_WhenRequestsOrKeyRecordsAreFormatted()
    {
        var secret = PoolKeyFiles.NewKey();

        Assert.DoesNotContain(secret, new CreateVolumeRequest { Name = "pvc-a", SizeBytes = 1, AuthKey = new AuthKey(secret) }.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, new AgentRequest(new HandshakeRequest { AuthKey = new AuthKey(secret) }).ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, new PoolKey(secret, DateTimeOffset.UnixEpoch, secret, DateTimeOffset.UnixEpoch).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void PoolChangedAfterAuthorisation_IsNotReady()
    {
        var a = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", a);
        var pools = new CallerPools(_f.Inventory, _f.RootState, _f.Folders);

        var result = pools.Resolve(new CallerContext(vm, AuthorisedPool: "cluster-b"));

        Assert.Equal(ErrorCode.NotReady, Assert.IsType<ErrorResponse>(result.Value).Code);
        Assert.IsType<CallerPool>(pools.Resolve(new CallerContext(vm, AuthorisedPool: "cluster-a")).Value);
    }

    [Fact]
    public void UnauthorisedContext_IsAuthorisedForNothing_AndHandlersFailClosed()
    {
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("cluster-a"));
        var unauthorised = new CallerContext(vm);
        var handshake = new HandshakeHandler(_f.RootState, _f.Inventory, _f.Folders, new Hosting.HostIdentity(), TestCluster.Configured, new FakeHostSync());

        Assert.False(unauthorised.IsAuthorisedFor("cluster-a"));
        Assert.False(unauthorised.IsAuthorisedFor(""));
        Assert.IsType<ErrorResponse>(new CallerPools(_f.Inventory, _f.RootState, _f.Folders).Resolve(unauthorised).Value);
        Assert.IsType<ErrorResponse>(handshake.Handle(new HandshakeRequest(), unauthorised).Value);
        Assert.IsType<ErrorResponse>(handshake.Handle(new HandshakeRequest(), new CallerContext(Guid.NewGuid())).Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong")]
    public async Task Handshake_FromARefusedVm_WhoseAssignmentLandsBetweenReads_GetsNoPoolDetails(string? key)
    {
        // AUTH-001: the authoriser sees the refusal, a reconcile then assigns the VM before the handler reads again.
        var id = Guid.NewGuid();
        _f.AddVm(id, "node-1", new PoolRefused(PoolRefusalReason.NoPool, "no pool (test)"));
        var refused = _f.Inventory.Current;
        _f.AddVm(id, "node-1", new PoolAssigned(AuthTestFixture.Pool("secret-pool"), PoolSource.Tag));
        _f.KeyFor(AuthTestFixture.Pool("secret-pool"));
        _f.Reads.NextReads.Enqueue(refused);

        var response = await _f.SendAsync(AuthTestFixture.WithKey("handshake", key), id);

        Assert.IsNotType<HandshakeResponse>(response.Value);
        Assert.IsType<HandshakeRefusedResponse>(response.Value);
        Assert.DoesNotContain("secret-pool", System.Text.Encoding.UTF8.GetString(ProtocolCodec.Encode(response)), StringComparison.Ordinal);
    }
}

public class AclNameLookupTests
{
    [Fact]
    public void SidNames_AreLookedUpOncePerSid()
    {
        // R2-011: SecurityIdentifier.Translate can block on a domain controller; the ACL check runs on every refresh.
        var calls = 0;
        var verifier = new WindowsPoolKeyAclVerifier { Translate = sid => { Interlocked.Increment(ref calls); return "CONTOSO\\" + sid; } };
        const string users = "S-1-5-32-545";
        const string other = "S-1-5-21-1-2-3-1001";

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal("CONTOSO\\S-1-5-32-545", verifier.NameOf(users));
            verifier.NameOf(other);
        }

        Assert.Equal(2, calls);
    }

    [Fact]
    public void AnUnmappableSid_FallsBackToTheSidString()
    {
        var verifier = new WindowsPoolKeyAclVerifier { Translate = _ => throw new System.Security.Principal.IdentityNotMappedException() };

        Assert.Equal("S-1-5-21-1-2-3-1001", verifier.NameOf("S-1-5-21-1-2-3-1001"));
    }
}

public class KeyComparerTests
{
    [Theory]
    [InlineData("0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a", "0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a", true)]
    [InlineData("0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a", "0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2b", false)]
    [InlineData("0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a", "0F3C2A9E-1B4D-4C5E-8F6A-7B8C9D0E1F2A", false)]
    [InlineData("0f3c2a9e", "0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a", false)]
    [InlineData("0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a-and-more", "0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a", false)]
    [InlineData("", "0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a", false)]
    [InlineData("é", "é", true)]
    public void Matches_OnlyIdenticalUtf8(string presented, string expected, bool match)
    {
        Assert.Equal(match, KeyComparer.Matches(presented, expected));
    }

    [Fact]
    public void Null_NeverMatches()
    {
        Assert.False(KeyComparer.Matches(null, "a"));
        Assert.False(KeyComparer.Matches("a", null));
        Assert.False(KeyComparer.Matches(null, null));
    }
}

/// <summary>AUTH-010: keys must not reach the log through structured destructuring either, only <c>ToString</c> was covered.</summary>
public sealed class KeyLoggingTests
{
    /// <summary>Both real pipelines at Verbose: the service logger (live levels) and the commands' audit logger.</summary>
    public static TheoryData<string> Pipelines => ["service", "command"];

    private static (Serilog.ILogger Logger, ListLogSink Sink) RealLogger(string pipeline)
    {
        var sink = new ListLogSink();
        var configuration = pipeline == "service"
            ? Hosting.LoggingSetup.ServiceConfiguration(Hosting.LogLevelState.ForBootstrap(Serilog.Events.LogEventLevel.Verbose))
            : Hosting.LoggingSetup.CommandConfiguration(new Configuration.LoggingOptions { MinimumLevel = Serilog.Events.LogEventLevel.Verbose });
        var logger = configuration.WriteTo.Sink(sink).CreateLogger();
        Assert.True(logger.IsEnabled(Serilog.Events.LogEventLevel.Verbose));
        return (logger, sink);
    }

    private static string Everything(ListLogSink sink) => string.Join("\n", sink.Events.Select(e =>
        e.RenderMessage() + " " + string.Join(" ", e.Properties.Select(p => $"{p.Key}={p.Value}"))));

    [Theory]
    [MemberData(nameof(Pipelines))]
    public void DestructuredRequestsAndKeyRecords_NeverContainTheKey(string pipeline)
    {
        var secret = PoolKeyFiles.NewKey();
        var (logger, sink) = RealLogger(pipeline);

        logger.Information("{@Request}", new CreateVolumeRequest { Name = "pvc-a", SizeBytes = 1, AuthKey = new AuthKey(secret) });
        logger.Information("{@Request}", new AgentRequest(new HandshakeRequest { AuthKey = new AuthKey(secret) }));
        logger.Information("{@Key} {@Pool}", new AuthKey(secret), new PoolKey(secret, DateTimeOffset.UnixEpoch, secret, DateTimeOffset.UnixEpoch));
        logger.Information("{Key} {Request}", new AuthKey(secret), new CreateVolumeRequest { Name = "pvc-a", SizeBytes = 1, AuthKey = new AuthKey(secret) });

        var text = Everything(sink);
        Assert.Contains("pvc-a", text, StringComparison.Ordinal);
        Assert.Contains("[redacted]", text, StringComparison.Ordinal);
        Assert.DoesNotContain(secret[..8], text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(Pipelines))]
    public void DestructuringThroughMicrosoftLogging_NeverContainsTheKey(string pipeline)
    {
        var secret = PoolKeyFiles.NewKey();
        var (logger, sink) = RealLogger(pipeline);
        using var factory = new Serilog.Extensions.Logging.SerilogLoggerFactory(logger);

        factory.CreateLogger("test").LogWarning("Request {@Request}", new AttachVolumeRequest { Name = "pvc-a", AuthKey = new AuthKey(secret) });

        var text = Everything(sink);
        Assert.Contains("pvc-a", text, StringComparison.Ordinal);
        Assert.DoesNotContain(secret[..8], text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AgentSource_NeverDestructuresOrEncodesMessagesIntoTheLog()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "HyperVolume.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var offending = Directory.EnumerateFiles(Path.Combine(dir.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (File: f, Line: i + 1, Text: line)))
            .Where(l => !l.Text.TrimStart().StartsWith("//", StringComparison.Ordinal))
            .Where(l => l.Text.Contains("{@", StringComparison.Ordinal)
                || (l.Text.Contains("Encode(", StringComparison.Ordinal) && System.Text.RegularExpressions.Regex.IsMatch(l.Text, @"\bLog\w*\(|\.(Verbose|Debug|Information|Warning|Error|Fatal)\(")))
            .Select(l => $"{l.File}:{l.Line}")
            .ToList();

        Assert.Empty(offending);
    }
}
