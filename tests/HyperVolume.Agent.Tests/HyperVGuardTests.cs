using HyperVolume.Agent.Checkpoints;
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
/// A Hyper-V host whose calls can hang: the VM listing and attach return a task that never completes until released
/// (a stuck VMMS: MI ignoring its timeout). Everything else is the in-memory fake.
/// </summary>
public sealed class HangingHyperVHost(FakeHyperVHost inner) : IHyperVHost
{
    private readonly List<TaskCompletionSource> _hung = [];

    public bool HangListings { get; set; }

    public bool HangAttach { get; set; }

    public bool HangRemove { get; set; }

    /// <summary>Paths whose size/info reads hang (one slow VHDX).</summary>
    public HashSet<string> HangReads { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Calls that reached this host (the guard let them through).</summary>
    public int ListingCalls { get; private set; }

    public int HungCalls
    {
        get
        {
            lock (_hung)
            {
                return _hung.Count(h => !h.Task.IsCompleted);
            }
        }
    }

    /// <summary>Lets every hung call finish (with the inner host's answer at that moment).</summary>
    public void ReleaseHung()
    {
        lock (_hung)
        {
            foreach (var hung in _hung)
            {
                hung.TrySetResult();
            }
        }
    }

    private async Task<T> Hang<T>(Func<Task<T>> then)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_hung)
        {
            _hung.Add(gate);
        }

        await gate.Task.ConfigureAwait(false); // ignores cancellation: stuck in native code
        return await then().ConfigureAwait(false);
    }

    public Task<VirtualMachineQueryResult> GetVirtualMachinesAsync(CancellationToken cancellationToken)
    {
        ListingCalls++;
        return HangListings ? Hang(() => inner.GetVirtualMachinesAsync(CancellationToken.None)) : inner.GetVirtualMachinesAsync(cancellationToken);
    }

    public Task<DiskAttachResult> AttachDiskAsync(Guid vmId, string path, CancellationToken cancellationToken) =>
        HangAttach ? Hang(() => inner.AttachDiskAsync(vmId, path, CancellationToken.None)) : inner.AttachDiskAsync(vmId, path, cancellationToken);

    public Task<DiskRemovalResult> RemoveDiskAsync(Guid vmId, AttachedVirtualDisk disk, CancellationToken cancellationToken) =>
        HangRemove ? Hang(() => inner.RemoveDiskAsync(vmId, disk, CancellationToken.None)) : inner.RemoveDiskAsync(vmId, disk, cancellationToken);

    public Task<VirtualDiskSizeResult> GetVirtualDiskSizeAsync(string path, CancellationToken cancellationToken) =>
        HangReads.Contains(path) ? Hang(() => inner.GetVirtualDiskSizeAsync(path, CancellationToken.None)) : inner.GetVirtualDiskSizeAsync(path, cancellationToken);

    public Task<VirtualDiskInfoResult> GetVirtualDiskInfoAsync(string path, CancellationToken cancellationToken) =>
        HangReads.Contains(path) ? Hang(() => inner.GetVirtualDiskInfoAsync(path, CancellationToken.None)) : inner.GetVirtualDiskInfoAsync(path, cancellationToken);

    public Task<DiskCreateResult> CreateVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken) => inner.CreateVirtualDiskAsync(path, sizeBytes, cancellationToken);

    public Task<DiskResizeResult> ResizeVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken) => inner.ResizeVirtualDiskAsync(path, sizeBytes, cancellationToken);
}

/// <summary>
/// Plan 06 B / amendments S2, B3, S3: every Hyper-V call bounded by the guard, the breaker, single-flight listings with
/// freshness, and what the reconciler and the requests do with a stuck VMMS. All timing on a manual clock: a hung call
/// is a task that never completes, never a real sleep.
/// </summary>
public sealed class HyperVGuardTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly HostIdentity ThisHost = new("hv01", "hv01.example.test");

    private readonly TempDirectory _root = new();
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero)) { ControlsTimers = true };
    private readonly FakeHyperVHost _fake = new();
    private readonly HangingHyperVHost _hanging;
    private readonly GuardedHyperVHost _guard;
    private readonly ListLogger<GuardedHyperVHost> _guardLog = new();
    private readonly VolumeInventory _inventory = new();
    private readonly LeasesOptions _leaseOptions = new() { TtlSeconds = 120, RenewIntervalSeconds = 30 };
    private readonly ReconcilerOptions _options = new() { IntervalSeconds = 10 };
    private readonly FakeRootState _rootState;
    private readonly LeaseStore _leases;
    private readonly PoolFolders _poolFolders;
    private readonly VolumeLocks _volumeLocks = new();
    private readonly LeaseHoldState _holdState = new();
    private readonly ListLogger<VolumeReconciler> _reconcilerLog = new();
    private readonly VolumeReconciler _reconciler;

    public HyperVGuardTests()
    {
        File.WriteAllText(VhdRootMarker.PathFor(_root.Path), "");
        _rootState = new FakeRootState(_root.Path);
        _hanging = new HangingHyperVHost(_fake);
        _guard = new GuardedHyperVHost(_hanging, Timeout, _time, _guardLog);
        _leases = new LeaseStore(_rootState, Opt.Of(_leaseOptions), ThisHost, _time, new ListLogger<LeaseStore>());
        _poolFolders = new PoolFolders(_rootState, new PlainPoolFolderCreator(), TestKeys.Store(), new ListLogger<PoolFolders>());
        _reconciler = new VolumeReconciler(
            Opt.Of(_options), Opt.Of(_leaseOptions), _rootState, _guard, _leases, _volumeLocks, _inventory,
            TestPools.Catalog(new PoolsOptions(), _options), _poolFolders, TestCluster.Configured, _time, _reconcilerLog, _holdState, ThisHost)
        {
            VolumeLockWait = TimeSpan.Zero,
        };
    }

    public void Dispose()
    {
        _hanging.ReleaseHung();
        _reconciler.Dispose();
        _root.Dispose();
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

    /// <summary>Spins (bounded) until at least <paramref name="count"/> timers are waiting on the manual clock.</summary>
    private void WaitForTimers(int count) =>
        Assert.True(SpinWait.SpinUntil(() => _time.PendingTimers >= count, TimeSpan.FromSeconds(10)), $"expected {count} pending timer(s), have {_time.PendingTimers}");

    private static HyperVError TimedOut(VirtualMachineQueryResult result) => Assert.IsType<HyperVError>(result.Value) is { TimedOut: true } error ? error : throw new Xunit.Sdk.XunitException("not a timeout");

    // ---- The guard ----

    [Fact]
    public async Task HungListing_IsAbandonedAfterTheTimeoutPlusMargin_AsATimeout_NeverAnException()
    {
        _hanging.HangListings = true;

        var listing = _guard.GetVirtualMachinesAsync(CancellationToken.None);
        WaitForTimers(2);
        _time.Advance(Timeout);
        Assert.False(listing.IsCompleted);
        _time.Advance(GuardedHyperVHost.GuardMargin);

        TimedOut(await listing);
        Assert.True(SpinWait.SpinUntil(() => _guard.StuckCalls == 1 && _guard.TimedOutCalls == 1, TimeSpan.FromSeconds(10)));
        Assert.Equal("listing the VMs", _guard.LastTimedOut);
        Assert.Contains(_guardLog.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("abandoned", StringComparison.Ordinal));

        _hanging.ReleaseHung();
        Assert.True(SpinWait.SpinUntil(() => _guard.StuckCalls == 0, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Breaker_WhileACallIsStuck_OnlyOneProbeAtATime_AndAnAnswerClosesIt()
    {
        _hanging.HangListings = true;
        var first = _guard.GetVirtualMachinesAsync(CancellationToken.None);
        WaitForTimers(2);
        _time.Advance(Timeout + GuardedHyperVHost.GuardMargin);
        TimedOut(await first);

        // The probe goes through (and hangs); a concurrent call fails at once without reaching Hyper-V.
        var probe = _guard.GetVirtualMachinesAsync(CancellationToken.None);
        Assert.Equal(2, _hanging.ListingCalls);
        var sizes = await _guard.GetVirtualDiskSizeAsync("x.vhdx", CancellationToken.None);
        Assert.True(Assert.IsType<HyperVError>(sizes.Value).TimedOut);

        // Hyper-V answers again: the probe completes and the breaker closes.
        _hanging.HangListings = false;
        _hanging.ReleaseHung();
        Assert.IsType<VirtualMachineList>((await probe).Value);
        Assert.IsType<VirtualDiskSize>((await _guard.GetVirtualDiskSizeAsync("x.vhdx", CancellationToken.None)).Value);
    }

    [Fact]
    public async Task Breaker_AtMaxStuckCalls_OneProbeEveryFiveMinutes_WithAnErrorToRestartTheAgent()
    {
        _hanging.HangListings = true;
        for (var i = 0; i < GuardedHyperVHost.MaxStuckCalls; i++)
        {
            var call = _guard.GetVirtualMachinesAsync(CancellationToken.None);
            WaitForTimers(2);
            _time.Advance(Timeout + GuardedHyperVHost.GuardMargin);
            TimedOut(await call);
            Assert.True(SpinWait.SpinUntil(() => _guard.StuckCalls == i + 1, TimeSpan.FromSeconds(10)));
        }

        // D1: at the cap one probe still goes through (bounded growth: the agent recovers when VMMS does)...
        var probe = _guard.GetVirtualMachinesAsync(CancellationToken.None);
        Assert.Equal(GuardedHyperVHost.MaxStuckCalls + 1, _hanging.ListingCalls);
        Assert.Contains(_guardLog.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("are still stuck; restart the agent to free them", StringComparison.Ordinal));
        WaitForTimers(2);
        _time.Advance(Timeout + GuardedHyperVHost.GuardMargin);
        TimedOut(await probe);

        // ...then none until 5 minutes later.
        Assert.True(Assert.IsType<HyperVError>((await _guard.GetVirtualDiskSizeAsync("x.vhdx", CancellationToken.None)).Value).TimedOut);
        Assert.Equal(GuardedHyperVHost.MaxStuckCalls + 1, _hanging.ListingCalls);
        _time.Advance(GuardedHyperVHost.CapProbeInterval);
        _hanging.HangListings = false;
        Assert.IsType<VirtualMachineList>((await _guard.GetVirtualMachinesAsync(CancellationToken.None)).Value);
        Assert.Equal(GuardedHyperVHost.MaxStuckCalls + 2, _hanging.ListingCalls);
    }

    [Fact]
    public async Task SingleFlight_ACallerThatAskedBeforeTheListingStarted_NeverJoinsAnOlderOne()
    {
        // B3: a listing in flight started before this caller asked (e.g. before its volume lock): wait, then a new one.
        _hanging.HangListings = true;
        var older = _guard.GetVirtualMachinesAsync(CancellationToken.None);
        var newer = _guard.GetVirtualMachinesAsync(CancellationToken.None);
        Assert.Equal(1, _hanging.ListingCalls);

        _hanging.HangListings = false;
        _hanging.ReleaseHung();
        Assert.IsType<VirtualMachineList>((await older).Value);
        Assert.IsType<VirtualMachineList>((await newer).Value);
        Assert.Equal(2, _hanging.ListingCalls);
    }

    [Fact]
    public async Task SingleFlight_CallersWaitingForTheSameOlderListing_ShareOneNewListing()
    {
        _hanging.HangListings = true;
        var older = _guard.GetVirtualMachinesAsync(CancellationToken.None);
        var a = _guard.GetVirtualMachinesAsync(CancellationToken.None);
        var b = _guard.GetVirtualMachinesAsync(CancellationToken.None);

        // The older one ends; a and b both asked before it started, so one of them starts a new listing (which hangs
        // for now) and the other joins it: two listings in all, not three.
        _hanging.ReleaseHung();
        await older;
        Assert.True(SpinWait.SpinUntil(() => _hanging.HungCalls == 1, TimeSpan.FromSeconds(10)));
        Assert.False(a.IsCompleted);
        Assert.False(b.IsCompleted);

        _hanging.HangListings = false;
        _hanging.ReleaseHung();
        await Task.WhenAll(a, b);
        Assert.Equal(2, _hanging.ListingCalls);
    }

    [Fact]
    public async Task SingleFlight_AnOlderListingRunningLongerThanTheTimeout_IsATimeoutAtOnce()
    {
        _hanging.HangListings = true;
        var older = _guard.GetVirtualMachinesAsync(CancellationToken.None);
        WaitForTimers(2);
        var waiting = _guard.GetVirtualMachinesAsync(CancellationToken.None);
        WaitForTimers(3);

        _time.Advance(Timeout);

        TimedOut(await waiting);
        Assert.Equal(1, _hanging.ListingCalls);
        TimedOut(await _guard.GetVirtualMachinesAsync(CancellationToken.None));
        Assert.Equal(1, _hanging.ListingCalls);
        _time.Advance(GuardedHyperVHost.GuardMargin);
        TimedOut(await older);
    }

    [Logs.WindowsOnlyFact] // MI's options need its Windows native layer
    public void CimOptions_CarryTheTimeoutAndTheToken()
    {
        using var source = new CancellationTokenSource();
        using var options = CimCalls.CreateOptions(TimeSpan.FromSeconds(42), source.Token);

        Assert.Equal(TimeSpan.FromSeconds(42), options.Timeout);
        Assert.Equal(source.Token, options.CancellationToken);
    }

    // ---- The reconciler with a stuck VMMS ----

    [Fact]
    public async Task HungListing_CycleBecomesHoldOnly_OnSchedule_WithoutAPileOfStuckCalls()
    {
        var volume = NewVolume("pvc-a");
        var vm = _fake.AddVm("node-1", VmState.Running, DiskFor(volume));
        await _reconciler.RunCycleAsync(CancellationToken.None);
        _hanging.HangListings = true;

        for (var cycle = 1; cycle <= 5; cycle++)
        {
            var running = _reconciler.RunCycleAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => running.IsCompleted || _time.PendingTimers >= 2, TimeSpan.FromSeconds(10)));
            if (!running.IsCompleted)
            {
                _time.Advance(Timeout + GuardedHyperVHost.GuardMargin); // a probe hung: abandoned, then hold-only
            }

            await running;
            _time.Advance(TimeSpan.FromSeconds(10));
            var lease = await LeaseOf(volume);
            Assert.Equal(vm.Id, lease.OwnerVmId);
            Assert.False(lease.IsExpired(_time.GetUtcNow()));
        }

        // One good listing, then MaxStuckCalls stuck ones and the first probe at the cap (D1); the rest refused at once.
        Assert.Equal(1 + GuardedHyperVHost.MaxStuckCalls + 1, _hanging.ListingCalls);
        Assert.Contains(_reconcilerLog.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("isn't answering", StringComparison.Ordinal));

        // VMMS restarted: the stuck calls end, the next listing works, normal cycles resume.
        _hanging.HangListings = false;
        _hanging.ReleaseHung();
        Assert.True(SpinWait.SpinUntil(() => _guard.StuckCalls == 0, TimeSpan.FromSeconds(10)));
        await _reconciler.RunCycleAsync(CancellationToken.None);
        Assert.Null(_holdState.HyperVUnavailableSince);
        Assert.Contains(_reconcilerLog.Entries, e => e.Message.Contains("answers again", StringComparison.Ordinal));
    }

    // ---- Requests with a stuck VMMS ----

    private VolumeRequestHandler Handler() => new(
        _rootState, _inventory, _poolFolders, _guard, _leases, _volumeLocks, new PoolLocks(), new PoolQuotaLock(new ListLogger<PoolQuotaLock>()),
        new LivePoolSettings(TestPools.Catalog(new PoolsOptions(), _options), TestCluster.Configured, new ListLogger<LivePoolSettings>()), new VmLocks(),
        new PoolCapacity(new FakeDiskSpace(), Opt.Of(new CapacityOptions()), new VirtualDiskSizeCache(_guard)), Opt.Of(new CapacityOptions()),
        TestCluster.Configured, _time, new ListLogger<VolumeRequestHandler>());

    [Fact]
    public async Task Request_DuringAHungListing_AnswersNotReady_WithinTheTimeout_AndReleasesItsVolumeLock()
    {
        var volume = NewVolume("pvc-a");
        var vm = _fake.AddVm("node-1", VmState.Running);
        await _reconciler.RunCycleAsync(CancellationToken.None);
        _hanging.HangListings = true;

        // The reconciler's listing hangs first; the request then waits for it (never joins it), at most the timeout.
        var cycle = _reconciler.RunCycleAsync(CancellationToken.None);
        WaitForTimers(2);
        var attach = Handler().AttachAsync(new AttachVolumeRequest { Name = volume.Name }, TestCallers.Authorised(_inventory, vm.Id), CancellationToken.None);
        WaitForTimers(3);
        _time.Advance(Timeout);

        var response = await WireDisclosure.Check(attach, _root.Path);
        Assert.Equal(ErrorCode.NotReady, Assert.IsType<ErrorResponse>(response.Value).Code);
        using (var free = await _volumeLocks.TryAcquireAsync(volume, TimeSpan.Zero, CancellationToken.None))
        {
            Assert.NotNull(free);
        }

        _time.Advance(GuardedHyperVHost.GuardMargin);
        await cycle;
        Assert.Equal(2, _hanging.ListingCalls); // the request never started a listing of its own
    }

    [Fact]
    public async Task Attach_OfAVolumePinnedByASavedVmElsewhere_IsVolumeInUse_SayingHeldWhileSaved()
    {
        var volume = NewVolume("pvc-a");
        var vm = _fake.AddVm("node-1", VmState.Running);
        await _reconciler.RunCycleAsync(CancellationToken.None);
        var other = new LeaseStore(_rootState, Opt.Of(_leaseOptions), new HostIdentity("hv02", "hv02.example.test"), _time, new ListLogger<LeaseStore>());
        await other.PinAsync(volume, Guid.NewGuid(), "node-2", PinReasons.VmSaved, CancellationToken.None);

        var response = await WireDisclosure.Check(
            Handler().AttachAsync(new AttachVolumeRequest { Name = volume.Name }, TestCallers.Authorised(_inventory, vm.Id), CancellationToken.None), _root.Path);

        var error = Assert.IsType<ErrorResponse>(response.Value);
        Assert.Equal(ErrorCode.VolumeInUse, error.Code);
        Assert.Contains("leased to VM node-2 on host hv02 while that VM is saved", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("9999", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Attach_ThatTimesOut_KeepsTheLeaseItTook_AndAnswersNotReady()
    {
        var volume = NewVolume("pvc-a");
        var vm = _fake.AddVm("node-1", VmState.Running);
        await _reconciler.RunCycleAsync(CancellationToken.None);
        _hanging.HangAttach = true;

        var attach = Handler().AttachAsync(new AttachVolumeRequest { Name = volume.Name }, TestCallers.Authorised(_inventory, vm.Id), CancellationToken.None);
        WaitForTimers(2);

        // D2: a call that waits for a job may take its job wait (max(2 min, timeout)) on top of the timeout.
        _time.Advance(Timeout + GuardedHyperVHost.GuardMargin);
        Assert.False(attach.IsCompleted);
        _time.Advance(_guard.JobWait);

        var response = await WireDisclosure.Check(attach, _root.Path);
        Assert.Equal(ErrorCode.NotReady, Assert.IsType<ErrorResponse>(response.Value).Code);
        Assert.Equal(vm.Id, (await LeaseOf(volume)).OwnerVmId); // Hyper-V may still complete it

        // Hyper-V never did attach it: the next good cycle releases the lease (a VM here without the disk).
        _hanging.HangAttach = false;
        _hanging.ReleaseHung();
        Assert.True(SpinWait.SpinUntil(() => _guard.StuckCalls == 0, TimeSpan.FromSeconds(10)));
        _fake.SetDisks(vm.Id);
        await _reconciler.RunCycleAsync(CancellationToken.None);
        Assert.IsType<NoLease>((await _leases.ReadAsync(volume, CancellationToken.None)).Value);
    }
}
