using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// A lease store that can throw on a read of one volume, report reads of some volumes as contended (another host keeps
/// the file open), or never answer a pin (a hung CSV).
/// </summary>
public sealed class FaultyLeaseStore(ILeaseStore inner) : ILeaseStore
{
    public VolumeKey? ThrowOnRead { get; set; }

    /// <summary>Reads of these volumes are <see cref="LeaseContended"/>, as after every retry against another host's handle.</summary>
    public HashSet<VolumeKey> ContendedReads { get; } = [];

    public bool HangPins { get; set; }

    public Task<LeaseAcquireResult> TryAcquireAsync(VolumeKey volume, Guid vmId, string vmName, CancellationToken cancellationToken) => inner.TryAcquireAsync(volume, vmId, vmName, cancellationToken);

    public Task<LeaseRenewResult> RenewAsync(VolumeKey volume, Guid vmId, CancellationToken cancellationToken) => inner.RenewAsync(volume, vmId, cancellationToken);

    public Task<LeaseReleaseResult> ReleaseAsync(VolumeKey volume, Guid vmId, CancellationToken cancellationToken) => inner.ReleaseAsync(volume, vmId, cancellationToken);

    public Task<LeaseReadResult> ReadAsync(VolumeKey volume, CancellationToken cancellationToken) =>
        ThrowOnRead == volume ? throw new IOException("lease read failed (test)")
        : ContendedReads.Contains(volume) ? Task.FromResult<LeaseReadResult>(new LeaseContended("lease file stayed locked after 10 attempts: in use by another process (test)"))
        : inner.ReadAsync(volume, cancellationToken);

    public Task<LeaseAcquireResult> PinAsync(VolumeKey volume, Guid vmId, string vmName, string reason, CancellationToken cancellationToken) => inner.PinAsync(volume, vmId, vmName, reason, cancellationToken);

    public Task<LeaseRenewResult> RenewIfHostAsync(VolumeKey volume, Guid vmId, TimeSpan reviveWithin, CancellationToken cancellationToken) => inner.RenewIfHostAsync(volume, vmId, reviveWithin, cancellationToken);

    public Task<LeaseRenewResult> PinIfHostAsync(VolumeKey volume, Guid vmId, string reason, CancellationToken cancellationToken) =>
        HangPins ? new TaskCompletionSource<LeaseRenewResult>().Task : inner.PinIfHostAsync(volume, vmId, reason, cancellationToken);

    public Task<LeaseForceReleaseResult> ReleaseIfUnchangedAsync(VolumeKey volume, Lease expected, CancellationToken cancellationToken) => inner.ReleaseIfUnchangedAsync(volume, expected, cancellationToken);
}

/// <summary>
/// Plan 06 review fixes (items 1-13, owner decisions D1/D2): holds renewed while a listing hangs, barely-expired own
/// leases revived, PRESHUTDOWN pins only what the VM still holds here, scan-phase timeouts don't freeze the cycle, a
/// mid-cycle abort carries fresh holds, request waits capped. Manual clock, fakes that never answer; no real sleeps.
/// </summary>
public sealed class HoldReviewTests : IDisposable
{
    private static readonly HostIdentity ThisHost = new("hv01", "hv01.example.test");
    private static readonly HostIdentity OtherHost = new("hv02", "hv02.example.test");

    private readonly TempDirectory _root = new();
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero)) { ControlsTimers = true };
    private readonly FakeHyperVHost _fake = new();
    private readonly HangingHyperVHost _hanging;
    private readonly VolumeInventory _inventory = new();
    private readonly LeasesOptions _leaseOptions = new() { TtlSeconds = 120, RenewIntervalSeconds = 30 };
    private readonly ReconcilerOptions _options = new() { IntervalSeconds = 10 };
    private readonly FakeRootState _rootState;
    private readonly LeaseStore _leases;
    private readonly FaultyLeaseStore _faulty;
    private readonly LeaseStore _otherHostLeases;
    private readonly PoolFolders _poolFolders;
    private readonly VolumeLocks _volumeLocks = new();
    private readonly LeaseHoldState _holdState = new();
    private readonly ListLogger<VolumeReconciler> _log = new();
    private readonly List<IDisposable> _disposables = [];

    public HoldReviewTests()
    {
        File.WriteAllText(VhdRootMarker.PathFor(_root.Path), "");
        _rootState = new FakeRootState(_root.Path);
        _hanging = new HangingHyperVHost(_fake);
        _leases = new LeaseStore(_rootState, Opt.Of(_leaseOptions), ThisHost, _time, new ListLogger<LeaseStore>());
        _faulty = new FaultyLeaseStore(_leases);
        _otherHostLeases = new LeaseStore(_rootState, Opt.Of(_leaseOptions), OtherHost, _time, new ListLogger<LeaseStore>());
        _poolFolders = new PoolFolders(_rootState, new PlainPoolFolderCreator(), TestKeys.Store(), new ListLogger<PoolFolders>());
    }

    public void Dispose()
    {
        _hanging.ReleaseHung();
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        _root.Dispose();
    }

    private GuardedHyperVHost Guard(TimeSpan timeout) => new(_hanging, timeout, _time, new ListLogger<GuardedHyperVHost>());

    private VolumeReconciler Reconciler(IHyperVHost hyperV, ILeaseStore? leases = null)
    {
        var reconciler = new VolumeReconciler(
            Opt.Of(_options), Opt.Of(_leaseOptions), _rootState, hyperV, leases ?? _leases, _volumeLocks, _inventory,
            TestPools.Catalog(new PoolsOptions(), _options), _poolFolders, TestCluster.Configured, _time, _log, _holdState, ThisHost)
        {
            VolumeLockWait = TimeSpan.Zero,
        };
        _disposables.Add(reconciler);
        return reconciler;
    }

    private VolumeKey NewVolume(string name)
    {
        var key = new VolumeKey(PoolNames.DefaultFolder, name);
        Directory.CreateDirectory(_root.Combine(key.Pool));
        File.WriteAllBytes(VolumeFiles.DiskPath(_root.Path, key), new byte[3]);
        return key;
    }

    private AttachedVirtualDisk DiskFor(VolumeKey volume, int location = 1) => FakeHyperVHost.Disk(VolumeFiles.DiskPath(_root.Path, volume), 0, location);

    private async Task<Lease> LeaseOf(VolumeKey volume) => Assert.IsType<LeaseFound>((await _leases.ReadAsync(volume, CancellationToken.None)).Value).Lease;

    private IEnumerable<LogEntry> Logged(LogLevel level) => _log.Entries.Where(e => e.Level == level);

    /// <summary>Advances the clock in steps until the task completes (each step fires the due timers), asserting at each.</summary>
    private async Task RunWhileAdvancing(Task task, TimeSpan step, TimeSpan max, Func<Task>? atEachStep = null)
    {
        var advanced = TimeSpan.Zero;
        while (!task.IsCompleted && advanced < max)
        {
            Assert.True(SpinWait.SpinUntil(() => task.IsCompleted || _time.PendingTimers > 0, TimeSpan.FromSeconds(10)));
            _time.Advance(step);
            advanced += step;
            if (atEachStep is not null)
            {
                await atEachStep();
            }
        }

        await task;
    }

    // ---- Item 1: holds renewed while a listing hangs; barely-expired own leases revived; the timing warning ----

    [Theory]
    [InlineData(30, 10, 30)]   // TTL 30 / renew 10, a 30 s timeout
    [InlineData(120, 30, 120)] // TTL 120, a 120 s timeout
    public async Task HungListing_LongerThanTheTtl_NeverLetsAHeldLeaseLapse(int ttl, int renew, int timeoutSeconds)
    {
        _leaseOptions.TtlSeconds = ttl;
        _leaseOptions.RenewIntervalSeconds = renew;
        var guard = Guard(TimeSpan.FromSeconds(timeoutSeconds));
        var reconciler = Reconciler(guard);
        var volume = NewVolume("pvc-a");
        var vm = _fake.AddVm("node-1", VmState.Running, DiskFor(volume));
        await reconciler.RunCycleAsync(CancellationToken.None);
        _hanging.HangListings = true;

        // Three hung cycles back to back (the guard abandons each listing after timeout + 5 s).
        for (var cycle = 0; cycle < 3; cycle++)
        {
            await RunWhileAdvancing(reconciler.RunCycleAsync(CancellationToken.None), TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(20), async () =>
            {
                // The reconciler wakes every half renew interval (on the manual clock) and renews on its own thread: give
                // it (bounded) real time to catch up with each step. Read-only reads (Inspect): the store's own retry
                // delays run on the manual clock, which only this thread advances.
                Lease? seen = null;
                SpinWait.SpinUntil(
                    () => LeaseStore.Inspect(VolumeFiles.LeasePath(_root.Path, volume), volume, _leaseOptions.Ttl).Value is LeaseFound { Lease: var l }
                        && (seen = l).ExpiresUtc - _time.GetUtcNow() >= TimeSpan.FromSeconds(2),
                    TimeSpan.FromSeconds(10));
                Assert.NotNull(seen);
                Assert.Equal(vm.Id, seen.OwnerVmId);
                Assert.False(seen.ExpiresUtc - _time.GetUtcNow() < TimeSpan.FromSeconds(2), $"about to lapse at {_time.GetUtcNow():o} (expires {seen.ExpiresUtc:o})");
                await Task.CompletedTask;
            });
            _time.Advance(TimeSpan.FromSeconds(_options.IntervalSeconds));
        }

        Assert.Contains(Logged(LogLevel.Warning), e => e.Message.Contains("is not more than", StringComparison.Ordinal) || e.Message.Contains("not more than Agent:HyperVTimeoutSeconds", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TimingWarning_OnlyWhenTheTtlSlackDoesntCoverAHungCall_AndOncePerSetting()
    {
        var reconciler = Reconciler(Guard(TimeSpan.FromSeconds(30)));
        await reconciler.RunCycleAsync(CancellationToken.None);
        await reconciler.RunCycleAsync(CancellationToken.None);
        Assert.DoesNotContain(Logged(LogLevel.Warning), e => e.Message.Contains("HyperVTimeoutSeconds", StringComparison.Ordinal)); // 120 − 30 = 90 > 45

        _leaseOptions.TtlSeconds = 60;
        _leaseOptions.RenewIntervalSeconds = 20; // 40 ≤ 45: a cluster.json apply
        await reconciler.RunCycleAsync(CancellationToken.None);
        await reconciler.RunCycleAsync(CancellationToken.None);
        Assert.Single(Logged(LogLevel.Warning), e => e.Message.Contains("HyperVTimeoutSeconds", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HoldOnly_RevivesThisHostsBarelyExpiredLease_ButNotOneExpiredLongerThanATtl()
    {
        var reconciler = Reconciler(_fake);
        var fresh = NewVolume("pvc-fresh");
        var old = NewVolume("pvc-old");
        var vm = _fake.AddVm("node-1", VmState.Running, DiskFor(fresh), DiskFor(old, 2));
        await reconciler.RunCycleAsync(CancellationToken.None);
        _fake.QueryError = "down";

        // pvc-old's lease went stale earlier (as if renewed long ago); pvc-fresh's expired a moment ago.
        _time.Advance(_leaseOptions.Ttl + TimeSpan.FromSeconds(5));
        var path = VolumeFiles.LeasePath(_root.Path, old);
        var stale = (await LeaseOf(old)) with { ExpiresUtc = _time.GetUtcNow() - (2 * _leaseOptions.Ttl) };
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(stale, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));

        await reconciler.RunCycleAsync(CancellationToken.None);

        var revived = await LeaseOf(fresh);
        Assert.Equal(vm.Id, revived.OwnerVmId);
        Assert.False(revived.IsExpired(_time.GetUtcNow()));
        Assert.True((await LeaseOf(old)).IsExpired(_time.GetUtcNow()));
        Assert.Contains(Logged(LogLevel.Warning), e => e.Message.Contains("longer than a TTL ago", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RenewIfHost_ExpiryIsExplicit()
    {
        var volume = NewVolume("pvc-a");
        var vm = Guid.NewGuid();
        await _leases.TryAcquireAsync(volume, vm, "node-1", CancellationToken.None);
        _time.Advance(_leaseOptions.Ttl + TimeSpan.FromSeconds(1));

        Assert.IsType<LeaseLapsed>((await _leases.RenewIfHostAsync(volume, vm, TimeSpan.Zero, CancellationToken.None)).Value);
        Assert.IsType<LeaseRenewed>((await _leases.RenewIfHostAsync(volume, vm, _leaseOptions.Ttl, CancellationToken.None)).Value);
    }

    // ---- Item 2 / 12: PRESHUTDOWN pins only what the VM still holds here; seeded holds pinned too ----

    [Fact]
    public async Task Preshutdown_DiskDetachedAfterTheLastCycle_CreatesNoPin()
    {
        var reconciler = Reconciler(_fake);
        var volume = NewVolume("pvc-a");
        var vm = _fake.AddVm("node-1", VmState.Running, DiskFor(volume));
        _fake.SetStopAction(vm.Id, VmAutomaticStopAction.Save);
        await reconciler.RunCycleAsync(CancellationToken.None);

        // kubectl drain: NodeUnstage detached the disk and released the lease; the reboot comes before the next cycle.
        await _leases.ReleaseAsync(volume, vm.Id, CancellationToken.None);
        var pinner = new ShutdownLeasePinner(_holdState, _leases, _volumeLocks, _time, new ListLogger<ShutdownLeasePinner>());

        Assert.Equal(0, await pinner.PinForShutdownAsync());
        Assert.IsType<NoLease>((await _leases.ReadAsync(volume, CancellationToken.None)).Value);
    }

    [Fact]
    public async Task Preshutdown_VmMigratedAway_DoesntPin_NorRewriteTheHostName()
    {
        var reconciler = Reconciler(_fake);
        var volume = NewVolume("pvc-a");
        var vm = _fake.AddVm("node-1", VmState.Running, DiskFor(volume));
        _fake.SetStopAction(vm.Id, VmAutomaticStopAction.Save);
        await reconciler.RunCycleAsync(CancellationToken.None);
        await _otherHostLeases.TryAcquireAsync(volume, vm.Id, "node-1", CancellationToken.None); // the destination took it
        var theirs = await LeaseOf(volume);

        await new ShutdownLeasePinner(_holdState, _leases, _volumeLocks, _time, new ListLogger<ShutdownLeasePinner>()).PinForShutdownAsync();

        Assert.Equal(theirs, await LeaseOf(volume));
    }

    [Fact]
    public async Task Preshutdown_WithSeededHolds_PinsThemAll()
    {
        var volume = NewVolume("pvc-a");
        await _leases.TryAcquireAsync(volume, Guid.NewGuid(), "node-1", CancellationToken.None);
        _fake.QueryError = "down";
        await Reconciler(_fake).RunCycleAsync(CancellationToken.None);
        Assert.True(_holdState.Holds!.Seeded);

        Assert.Equal(1, await new ShutdownLeasePinner(_holdState, _leases, _volumeLocks, _time, new ListLogger<ShutdownLeasePinner>()).PinForShutdownAsync());
        Assert.Equal(PinReasons.HostShutdownSave, (await LeaseOf(volume)).PinnedReason);
    }

    [Fact]
    public async Task Preshutdown_HungLeaseFiles_AreBoundedByTheBudget()
    {
        var reconciler = Reconciler(_fake);
        var volume = NewVolume("pvc-a");
        var vm = _fake.AddVm("node-1", VmState.Running, DiskFor(volume));
        _fake.SetStopAction(vm.Id, VmAutomaticStopAction.Save);
        await reconciler.RunCycleAsync(CancellationToken.None);
        _faulty.HangPins = true;
        var log = new ListLogger<ShutdownLeasePinner>();

        var pinning = new ShutdownLeasePinner(_holdState, _faulty, _volumeLocks, _time, log).PinForShutdownAsync();
        Assert.True(SpinWait.SpinUntil(() => _time.PendingTimers > 0, TimeSpan.FromSeconds(10)));
        _time.Advance(ShutdownLeasePinner.Budget);

        Assert.Equal(0, await pinning);
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("longer than", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ShutdownPin_WhileTheVmRuns_SaysPinnedForAHostShutdown_NeverSaved()
    {
        var volume = NewVolume("pvc-a");
        var vm = _fake.AddVm("node-1", VmState.Running, DiskFor(volume));
        await _leases.TryAcquireAsync(volume, vm.Id, "node-1", CancellationToken.None);
        await _leases.PinIfHostAsync(volume, vm.Id, PinReasons.HostShutdownSave, CancellationToken.None);
        var lease = await LeaseOf(volume);

        var verdict = VolumeVerdicts.Decide(new VolumeVerdictFindings(new VolumeFileFound(), new LeaseFound(lease),
            [new LocalAttachment(_fake.Get(vm.Id), DiskFor(volume), null)], 0, "hv01", _time.GetUtcNow()));
        var elsewhere = VolumeVerdicts.Decide(new VolumeVerdictFindings(new VolumeFileFound(), new LeaseFound(lease), [], 0, "hv02", _time.GetUtcNow()));

        Assert.StartsWith("pinned for a host shutdown: held for node-1 (Running", verdict.Text, StringComparison.Ordinal);
        Assert.StartsWith("pinned for a host shutdown: held for node-1 on hv01", elsewhere.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("saved", verdict.Text, StringComparison.Ordinal);
        Assert.Contains("pinned for that host's shutdown", VolumeRequestHandler.Holder(lease), StringComparison.Ordinal);
    }

    // ---- Item 3: a slow VHDX in the scan phase doesn't freeze reconciling ----

    [Fact]
    public async Task SizeReadTimeout_MakesThatSizeUnknown_AndTheCycleStillPinsANewlySavedVm()
    {
        var guard = Guard(TimeSpan.FromSeconds(30));
        var reconciler = Reconciler(guard);
        var slow = NewVolume("pvc-slow");
        var saved = NewVolume("pvc-saved");
        var vm = _fake.AddVm("node-1", VmState.Running, DiskFor(saved));
        _fake.SetState(vm.Id, VmState.Saved);
        _hanging.HangReads.Add(VolumeFiles.DiskPath(_root.Path, slow));

        await RunWhileAdvancing(reconciler.RunCycleAsync(CancellationToken.None), TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(2));

        Assert.True((await LeaseOf(saved)).IsPinned);
        Assert.Null(_inventory.Current!.Volumes.Single(v => v.Name == "pvc-slow").VirtualSizeBytes);
        Assert.Null(_holdState.HyperVUnavailableSince);
        Assert.DoesNotContain(Logged(LogLevel.Warning), e => e.Message.Contains("only holding", StringComparison.Ordinal));
        Assert.Contains(Logged(LogLevel.Warning), e => e.Message.Contains("Cannot read the virtual size of volume _default/pvc-slow", StringComparison.Ordinal));
    }

    // ---- Item 5: a mid-cycle abort carries fresh own-host holds and feeds the alarm ----

    [Fact]
    public async Task MidCycleTimeout_CarriesThisCyclesOwnLeases_AndFeedsTheAlarm_NamingTheCall()
    {
        _leaseOptions.TtlSeconds = 300; // the hung removal takes the job wait + the timeout (D2): outlast it
        var guard = Guard(TimeSpan.FromSeconds(30));
        var reconciler = Reconciler(guard);
        var runner = _fake.AddVm("node-2", VmState.Running);
        await reconciler.RunCycleAsync(CancellationToken.None); // no volumes yet: no holds

        var off = NewVolume("pvc-1-off");
        var running = NewVolume("pvc-2-run");
        _fake.AddVm("node-1", VmState.Off, DiskFor(off));
        _fake.SetDisks(runner.Id, DiskFor(running, 2));
        await _leases.TryAcquireAsync(running, runner.Id, "node-2", CancellationToken.None); // an attach request's lease
        _hanging.HangRemove = true;

        await RunWhileAdvancing(reconciler.RunCycleAsync(CancellationToken.None), TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5));

        Assert.Contains(_holdState.Holds!.Leases, h => h.Key == running && h.VmId == runner.Id);
        Assert.True(Logged(LogLevel.Warning).Any(e => e.Message.Contains("only holding", StringComparison.Ordinal) && e.Message.Contains("removing a disk", StringComparison.Ordinal)),
            string.Join(" | ", _log.Entries.Select(e => $"{e.Level}: {e.Message}")));
    }

    // ---- Item 6: a volume that can't be read keeps its previous hold ----

    [Fact]
    public async Task VolumeThatThrows_KeepsThePreviousHold()
    {
        var reconciler = Reconciler(_fake, _faulty);
        var volume = NewVolume("pvc-a");
        var vm = _fake.AddVm("node-1", VmState.Running, DiskFor(volume));
        await reconciler.RunCycleAsync(CancellationToken.None);
        Assert.Contains(_holdState.Holds!.Leases, h => h.Key == volume);

        _faulty.ThrowOnRead = volume;
        await reconciler.RunCycleAsync(CancellationToken.None);

        Assert.Contains(_holdState.Holds!.Leases, h => h.Key == volume && h.VmId == vm.Id);
    }

    // ---- Item 8: a lease migrated here is taken over at once ----

    [Fact]
    public async Task OwnedLeaseWithAnotherHostsName_IsRenewedAtOnce_NotWhenDue()
    {
        var volume = NewVolume("pvc-a");
        var vm = _fake.AddVm("node-1", VmState.Running, DiskFor(volume));
        await _otherHostLeases.TryAcquireAsync(volume, vm.Id, "node-1", CancellationToken.None);

        await Reconciler(_fake).RunCycleAsync(CancellationToken.None);

        var lease = await LeaseOf(volume);
        Assert.Equal("hv01", lease.HostName);
        Assert.Equal(1, lease.Generation);
    }

    // ---- Item 9: a request never waits much longer than the timeout + 5 s ----

    [Fact]
    public async Task ListingCaller_WaitsAtMostTheTimeoutPlusMargin_EvenWhenItMustWaitForAnOlderListingFirst()
    {
        var guard = Guard(TimeSpan.FromSeconds(30));
        _hanging.HangListings = true;
        var older = guard.GetVirtualMachinesAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(20));

        var asked = _time.GetTimestamp();
        var caller = guard.GetVirtualMachinesAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(9));
        _hanging.ReleaseHung(); // the older one answers at last; the caller starts a new one, which hangs too
        await older;
        Assert.True(SpinWait.SpinUntil(() => _hanging.HungCalls == 1 && _hanging.ListingCalls == 2, TimeSpan.FromSeconds(10)));

        _time.Advance(TimeSpan.FromSeconds(26));
        var result = await caller;

        Assert.True(Assert.IsType<HyperVError>(result.Value).TimedOut);
        Assert.Equal(guard.CallBudget, _time.GetElapsedTime(asked));
    }

    // ---- Item 4: release-lease refuses when the cluster can't be asked or a status file can't be read ----

    [Fact]
    public async Task ReleaseLease_UnreadableHostStatus_OrClusterNotAnswering_IsRefusedWithoutForce()
    {
        var volume = NewVolume("pvc-a");
        await _otherHostLeases.PinAsync(volume, Guid.NewGuid(), "node-2", PinReasons.VmSaved, CancellationToken.None);
        Directory.CreateDirectory(VolumeFiles.HostsFolderPath(_root.Path));
        File.WriteAllText(Cluster.HostStatusService.FileFor(_root.Path, "hv02"), "{ not json");
        var settings = _root.Combine("agent.json");
        File.WriteAllText(settings, $$"""{ "Agent": { "VhdRoot": {{System.Text.Json.JsonSerializer.Serialize(_root.Path)}} } }""");

        async Task<(int Code, string Error)> Release(IClusterVmLookup cluster, params string[] extra)
        {
            var error = new StringWriter();
            var code = await VolumeCommand.RunAsync(["release-lease", "--name", "pvc-a", "--confirm", .. extra],
                new VolumeCommandContext(settings, "hv01", _time, () => true, _fake, new StringWriter(), error, null, "admin", cluster));
            return (code, error.ToString());
        }

        var unreadable = await Release(new FixedCluster(new NotAClusterNode()));
        Assert.Equal(VolumeCommand.ExitFailure, unreadable.Code);
        Assert.Contains("status file can't be read", unreadable.Error, StringComparison.Ordinal);

        File.Delete(Cluster.HostStatusService.FileFor(_root.Path, "hv02"));
        var noCluster = await Release(new FixedCluster(new ClusterLookupFailed("the cluster didn't answer within 35 s")));
        Assert.Equal(VolumeCommand.ExitFailure, noCluster.Code);
        Assert.Contains("couldn't be asked", noCluster.Error, StringComparison.Ordinal);
        Assert.True(File.Exists(VolumeFiles.LeasePath(_root.Path, volume)));

        Assert.Equal(VolumeCommand.ExitSuccess, (await Release(new FixedCluster(new ClusterLookupFailed("x")), "--force")).Code);
        Assert.False(File.Exists(VolumeFiles.LeasePath(_root.Path, volume)));
    }

    // ---- Re-review nits ----

    [Fact]
    public async Task SlowButSuccessfulFirstListing_SeedsQuietly_NoHoldingWarning()
    {
        var volume = NewVolume("pvc-a");
        await _leases.TryAcquireAsync(volume, Guid.NewGuid(), "node-1", CancellationToken.None);
        var reconciler = Reconciler(Guard(TimeSpan.FromSeconds(30)));
        _hanging.HangListings = true;

        var cycle = reconciler.RunCycleAsync(CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => _time.PendingTimers >= 3, TimeSpan.FromSeconds(10)));
        _time.Advance(TimeSpan.FromSeconds(20)); // the ticker runs (and seeds) while the listing is slow
        Assert.True(SpinWait.SpinUntil(() => _holdState.Holds is not null, TimeSpan.FromSeconds(10)));
        _hanging.HangListings = false;
        _hanging.ReleaseHung();
        await cycle;

        Assert.DoesNotContain(Logged(LogLevel.Warning), e => e.Message.Contains("taken from the lease files", StringComparison.Ordinal));
        Assert.DoesNotContain(Logged(LogLevel.Warning), e => e.Message.Contains("only holding", StringComparison.Ordinal));
        Assert.False(_holdState.Holds!.Seeded);
    }

    private VolumeRequestHandler Handler(IHyperVHost hyperV) => new(
        _rootState, _inventory, _poolFolders, hyperV, _leases, _volumeLocks, new PoolLocks(), new PoolQuotaLock(new ListLogger<PoolQuotaLock>()),
        new LivePoolSettings(TestPools.Catalog(new PoolsOptions(), _options), TestCluster.Configured, new ListLogger<LivePoolSettings>()), new VmLocks(),
        new PoolCapacity(new FakeDiskSpace(), Opt.Of(new CapacityOptions()), new VirtualDiskSizeCache(hyperV)), Opt.Of(new CapacityOptions()),
        TestCluster.Configured, _time, new ListLogger<VolumeRequestHandler>(), _holdState);

    [Fact]
    public async Task LeaseARequestTakesDuringALongCycle_IsRenewedByTheTicker()
    {
        var guard = Guard(TimeSpan.FromSeconds(30));
        var reconciler = Reconciler(guard);
        var off = NewVolume("pvc-1-off");
        var requested = NewVolume("pvc-2-new");
        var vm = _fake.AddVm("node-2", VmState.Running);
        _fake.AddVm("node-1", VmState.Off, DiskFor(off));
        await reconciler.RunCycleAsync(CancellationToken.None); // removes pvc-1-off's disk... re-add it hung below
        _fake.AddVm("node-3", VmState.Off, DiskFor(off, 3));
        _hanging.HangRemove = true;

        // The cycle hangs on a disk removal (job wait + timeout); meanwhile an attach request takes a new lease.
        var cycle = reconciler.RunCycleAsync(CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => _hanging.HungCalls == 1, TimeSpan.FromSeconds(10)));
        var attached = await Handler(guard).AttachAsync(new AttachVolumeRequest { Name = requested.Name }, TestCallers.Authorised(_inventory, vm.Id), CancellationToken.None);
        Assert.IsType<VolumeAttachedResponse>(attached.Value);

        await RunWhileAdvancing(cycle, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5), () =>
        {
            Lease? seen = null;
            SpinWait.SpinUntil(
                () => LeaseStore.Inspect(VolumeFiles.LeasePath(_root.Path, requested), requested, _leaseOptions.Ttl).Value is LeaseFound { Lease: var l }
                    && (seen = l).ExpiresUtc - _time.GetUtcNow() >= TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(10));
            Assert.NotNull(seen);
            Assert.False(seen.ExpiresUtc - _time.GetUtcNow() < TimeSpan.FromSeconds(2), $"about to lapse at {_time.GetUtcNow():o}");
            return Task.CompletedTask;
        });

        Assert.Equal(vm.Id, (await LeaseOf(requested)).OwnerVmId);
    }

    [Fact]
    public async Task TickerKeepsRenewingTheOthers_WhenOneLeaseThrows()
    {
        var guard = Guard(TimeSpan.FromSeconds(30));
        var reconciler = Reconciler(guard, _faulty);
        var bad = NewVolume("pvc-1-bad");
        var good = NewVolume("pvc-2-good");
        var vm = _fake.AddVm("node-1", VmState.Running, DiskFor(bad), DiskFor(good, 2));
        await reconciler.RunCycleAsync(CancellationToken.None);
        var before = await LeaseOf(good);
        _faulty.ThrowOnRead = bad;
        _hanging.HangListings = true;

        var cycle = reconciler.RunCycleAsync(CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => _time.PendingTimers >= 3, TimeSpan.FromSeconds(10)));
        _time.Advance(_leaseOptions.RenewInterval);
        Assert.True(SpinWait.SpinUntil(
            () => LeaseStore.Inspect(VolumeFiles.LeasePath(_root.Path, good), good, _leaseOptions.Ttl).Value is LeaseFound { Lease: var l } && l.RenewedUtc > before.RenewedUtc,
            TimeSpan.FromSeconds(10)));
        _time.Advance(_leaseOptions.RenewInterval);
        _time.Advance(TimeSpan.FromSeconds(30));
        await cycle;

        Assert.Single(Logged(LogLevel.Warning), e => e.Message.Contains("Renewing the held lease on volume _default/pvc-1-bad", StringComparison.Ordinal));
        Assert.Single(Logged(LogLevel.Warning), e => e.Message.Contains("Holding the lease on volume _default/pvc-1-bad failed", StringComparison.Ordinal));
        Assert.Contains(_holdState.Holds!.Leases, h => h.Key == bad);
        Assert.Equal(vm.Id, (await LeaseOf(good)).OwnerVmId);
    }

    [Fact]
    public async Task PinnedLeaseOfAHostGoneForAnHour_WarnsOnce_UntilTheHostIsBack()
    {
        var reconciler = Reconciler(_fake);
        var volume = NewVolume("pvc-a");
        await _otherHostLeases.PinAsync(volume, Guid.NewGuid(), "node-9", PinReasons.VmSaved, CancellationToken.None);

        await reconciler.RunCycleAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(59));
        await reconciler.RunCycleAsync(CancellationToken.None);
        Assert.DoesNotContain(Logged(LogLevel.Warning), e => e.Message.Contains("no live status", StringComparison.Ordinal));

        _time.Advance(TimeSpan.FromMinutes(2));
        await reconciler.RunCycleAsync(CancellationToken.None);
        await reconciler.RunCycleAsync(CancellationToken.None);
        var warning = Assert.Single(Logged(LogLevel.Warning), e => e.Message.Contains("no live status", StringComparison.Ordinal));
        Assert.Contains("hv02", warning.Message, StringComparison.Ordinal);
        Assert.Contains("node-9", warning.Message, StringComparison.Ordinal);
        Assert.Contains("volume release-lease --name pvc-a --confirm", warning.Message, StringComparison.Ordinal);

        // The host comes back: nothing to say; it goes again (stale heartbeat for over an hour): said again.
        Directory.CreateDirectory(VolumeFiles.HostsFolderPath(_root.Path));
        var status = new Cluster.HostStatus("hv02", "0.1.0", "x", null, _time.GetUtcNow(), null);
        File.WriteAllText(Cluster.HostStatusService.FileFor(_root.Path, "hv02"), System.Text.Json.JsonSerializer.Serialize(status, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        await reconciler.RunCycleAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(76));
        await reconciler.RunCycleAsync(CancellationToken.None);
        Assert.Equal(2, Logged(LogLevel.Warning).Count(e => e.Message.Contains("no live status", StringComparison.Ordinal)));
    }

    private sealed class FixedCluster(ClusterVmLookupResult result) : IClusterVmLookup
    {
        public ClusterVmLookupResult Find(Guid vmId) => result;
    }
}
