using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Shared;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;
using static HyperVolume.Agent.Tests.Shared.SharedFixture;

namespace HyperVolume.Agent.Tests.Shared;

/// <summary>The shared reconciler (plan 07 D5).</summary>
public sealed class SharedVolumeReconcilerTests : IDisposable
{
    private readonly SharedFixture _f = new();
    private readonly ListLogger<SharedVolumeReconciler> _log = new();

    private SharedVolumeReconciler? _reconciler;

    public void Dispose()
    {
        _reconciler?.Dispose();
        _f.Dispose();
    }

    /// <summary>One cycle of this test's reconciler (one instance, so its suppressors and hold set carry over).</summary>
    private async Task CycleAsync() => await (_reconciler ??= _f.NewReconciler(_log)).RunCycleAsync(CancellationToken.None);

    private async Task<Lease?> LeaseOf(string name, Guid vm) =>
        (await _f.Holders.ReadAsync(_f.Key(name), vm, default)).Value is LeaseFound found ? found.Lease : null;

    private IEnumerable<string> Errors => _log.Entries.Where(e => e.Level >= LogLevel.Error).Select(e => e.Message);

    [Fact]
    public async Task WithoutShared_ItIsIdle_NoHyperVCall_AndTheListingHostIsNeverCreated()
    {
        // An install that doesn't use the feature: no _shared folder, the opt-in off.
        _f.SharedOptions.Set(new Configuration.SharedVolumesOptions { Enabled = false });
        await _f.InventoryAsync();
        var queries = _f.HyperV.VmQueries;
        var stats = 0;
        var listing = new SharedHyperVListing(() => throw new InvalidOperationException("must not be created"));
        using var reconciler = new SharedVolumeReconciler(
            Opt.Of(_f.ReconcilerOptions), Opt.Of(_f.LeaseOptions), _f.SharedOptions, _f.RootState, _f.ClusterConfig, listing, _f.SharedDisks, _f.Holders,
            _f.SharedLocks, TestPools.Catalog(_f.Pools, _f.ReconcilerOptions), _f.ClusterSettings, _f.ClusterVms, new SharedVolumeInventory(), _f.Time, _log)
        {
            SharedFolderStat = path =>
            {
                stats++;
                return Volumes.VolumeFiles.Stat(path);
            },
        };

        await reconciler.RunCycleAsync(default);
        await reconciler.RunCycleAsync(default);

        Assert.Equal(2, stats);
        Assert.False(listing.Created);
        Assert.Equal(queries, _f.HyperV.VmQueries);
        Assert.Empty(_f.SharedDisks.Calls);
        Assert.Equal(0, _f.ClusterSettings.Calls);
        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task WithoutClusterSettings_OrRoot_ItDoesNotEvenStat()
    {
        var stats = 0;
        using var reconciler = new SharedVolumeReconciler(
            Opt.Of(_f.ReconcilerOptions), Opt.Of(_f.LeaseOptions), _f.SharedOptions, _f.RootState, _f.ClusterConfig, _f.Listing, _f.SharedDisks, _f.Holders,
            _f.SharedLocks, TestPools.Catalog(_f.Pools, _f.ReconcilerOptions), _f.ClusterSettings, _f.ClusterVms, new SharedVolumeInventory(), _f.Time, _log)
        {
            SharedFolderStat = _ => ++stats > 0 ? new Volumes.VolumeFileFound() : new Volumes.VolumeFileNotFound(),
        };

        _f.ClusterConfig.Current = _f.ClusterConfig.Current with { Source = ClusterConfigSource.None };
        await reconciler.RunCycleAsync(default);
        _f.ClusterConfig.Current = FakeClusterConfig.Shared;
        _f.RootState.Available = false;
        await reconciler.RunCycleAsync(default);

        Assert.Equal(0, stats);
        Assert.False(_f.Listing.Created);
    }

    [Fact]
    public async Task Running_RenewsTheHolderLease_WhenDue()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Attach("pvc-a");
        var taken = (await LeaseOf("pvc-a", _f.Vm.Id))!;

        _f.Time.Advance(TimeSpan.FromSeconds(10));
        await CycleAsync();
        Assert.Equal(taken.RenewedUtc, (await LeaseOf("pvc-a", _f.Vm.Id))!.RenewedUtc);

        _f.Time.Advance(TimeSpan.FromSeconds(25));
        await CycleAsync();
        Assert.Equal(_f.Time.GetUtcNow(), (await LeaseOf("pvc-a", _f.Vm.Id))!.RenewedUtc);
        Assert.Empty(Errors);
    }

    [Fact]
    public async Task Running_WithoutALease_GetsOne()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Attach("pvc-a");
        await _f.Holders.ReleaseAsync(_f.Key("pvc-a"), _f.Vm.Id, default);

        await CycleAsync();
        Assert.NotNull(await LeaseOf("pvc-a", _f.Vm.Id));
    }

    [Fact]
    public async Task Paused_KeepsTheLease_Saved_PinsIt_AndBothRaiseASuppressedError()
    {
        var node2 = _f.AddVm("node-2");
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Attach("pvc-a");
        await _f.Attach("pvc-a", node2);
        _f.HyperV.SetState(_f.Vm.Id, VmState.Paused);
        _f.HyperV.SetState(node2.Id, VmState.Saved);

        await CycleAsync();
        await CycleAsync();

        Assert.False((await LeaseOf("pvc-a", _f.Vm.Id))!.IsPinned);
        Assert.True((await LeaseOf("pvc-a", node2.Id))!.IsPinned);
        Assert.Single(Errors, e => e.Contains("is Paused", StringComparison.Ordinal) && e.Contains("turn it off instead", StringComparison.Ordinal));
        Assert.Single(Errors, e => e.Contains("is Saved", StringComparison.Ordinal));
        Assert.Equal(2, _f.HyperV.Get(node2.Id).Disks.Count + _f.HyperV.Get(_f.Vm.Id).Disks.Count);
    }

    [Fact]
    public async Task Off_DetachesTheDisk_AndReleasesTheLease()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Attach("pvc-a");
        _f.HyperV.SetState(_f.Vm.Id, VmState.Off);

        await CycleAsync();

        Assert.Empty(_f.HyperV.Get(_f.Vm.Id).Disks);
        Assert.Null(await LeaseOf("pvc-a", _f.Vm.Id));
    }

    [Fact]
    public async Task Transitioning_OnlyHolds()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Attach("pvc-a");
        _f.HyperV.SetState(_f.Vm.Id, VmState.Transitioning);
        _f.Time.Advance(TimeSpan.FromSeconds(40));

        await CycleAsync();

        Assert.Single(_f.HyperV.Get(_f.Vm.Id).Disks);
        Assert.Equal(_f.Time.GetUtcNow(), (await LeaseOf("pvc-a", _f.Vm.Id))!.RenewedUtc);
    }

    [Fact]
    public async Task CrossPool_IsAnError_AndNothingChanges()
    {
        var small = _f.AddVm("small-1");
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.SharedDisks.AttachSharedDiskAsync(small.Id, _f.DiskPath("pvc-a"), default);
        _f.HyperV.SetState(small.Id, VmState.Off);

        await CycleAsync();

        Assert.Single(_f.HyperV.Get(small.Id).Disks);
        Assert.Contains(Errors, e => e.Contains("another pool", StringComparison.Ordinal));
        Assert.Null(await LeaseOf("pvc-a", small.Id));
    }

    [Fact]
    public async Task HolderSettings_RaiseSuppressedErrors()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Attach("pvc-a");
        _f.SharedDisks.CriticalErrorActions[_f.Vm.Id] = VmCriticalErrorAction.Pause;
        _f.HyperV.SetStopAction(_f.Vm.Id, VmAutomaticStopAction.Save);
        _f.HyperV.Checkpoints[_f.Vm.Id] = new VmCheckpoints(2, CheckpointType.Standard);
        _f.ClusterSettings.Results[_f.Vm.Id] = new ClusterVmSettingsFound(new ClusterVmSettings(ClusterVmSettingsRules.OfflineActionShutDown, ClusterVmSettingsRules.MoveTypeQuick, 3000, 2000));
        _f.SharedDisks.ExtraMembers.Add(Path.Combine(_f.Folder("pvc-a"), "disk_6F1C9B9E-34B5-4B8E-9E0F-0C7E3A1B2C3D.avhdx"));
        var lookupsBefore = _f.ClusterSettings.Calls;

        await CycleAsync();
        await CycleAsync();

        Assert.Single(Errors, e => e.Contains("critical error action is Pause", StringComparison.Ordinal));
        Assert.Single(Errors, e => e.Contains("automatic stop action is Save", StringComparison.Ordinal));
        Assert.Single(Errors, e => e.Contains("has 2 checkpoint(s)", StringComparison.Ordinal));
        Assert.Single(Errors, e => e.Contains("DefaultMoveType", StringComparison.Ordinal));
        Assert.Single(Errors, e => e.Contains("members volume.json doesn't record", StringComparison.Ordinal));
        Assert.Equal(lookupsBefore + 1, _f.ClusterSettings.Calls); // cached for 5 min
    }

    [Fact]
    public async Task ALeaseOfAVmHere_WithoutTheDisk_IsReleased_UnlessPinned()
    {
        var node2 = _f.AddVm("node-2");
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Holders.TryAcquireAsync(_f.Key("pvc-a"), _f.Vm.Id, "node-1", default);
        await _f.Holders.PinAsync(_f.Key("pvc-a"), node2.Id, "node-2", PinReasons.VmSaved, default);

        await CycleAsync();

        Assert.Null(await LeaseOf("pvc-a", _f.Vm.Id));
        Assert.True((await LeaseOf("pvc-a", node2.Id))!.IsPinned);
    }

    [Fact]
    public async Task AnotherHostsLease_IsNeverReleasedHere()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var path = Path.Combine(_f.Folder("pvc-a"), SharedVolumeFiles.HolderLeaseFileName(_f.Vm.Id));
        await _f.Holders.TryAcquireAsync(_f.Key("pvc-a"), _f.Vm.Id, "node-1", default);
        File.WriteAllText(path, File.ReadAllText(path).Replace(new Hosting.HostIdentity().HostName, "HV-OTHER", StringComparison.Ordinal));

        await CycleAsync();

        Assert.Equal("HV-OTHER", (await LeaseOf("pvc-a", _f.Vm.Id))!.HostName);
    }

    [Fact]
    public async Task AnExpiredLease_OfAVmNotHere_IsRemovedOnlyWhenTheClusterConfirmsItIsGone()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var gone = Guid.NewGuid();
        await _f.Holders.TryAcquireAsync(_f.Key("pvc-a"), gone, "deleted-vm", default);

        // Live: kept (it may have migrated to a host that renews it).
        await CycleAsync();
        Assert.NotNull(await LeaseOf("pvc-a", gone));
        Assert.Empty(_f.ClusterVms.Asked);

        // Expired, standalone host: kept with a Warning ("can't see" never becomes "free").
        _f.Time.Advance(TimeSpan.FromMinutes(5));
        await CycleAsync();
        Assert.NotNull(await LeaseOf("pvc-a", gone));
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("shared release-lease", StringComparison.Ordinal));

        // The cluster still knows the VM: kept.
        _f.ClusterVms.Result = new ClusterVmFound("Virtual Machine deleted-vm", "Offline");
        await CycleAsync();
        Assert.NotNull(await LeaseOf("pvc-a", gone));

        _f.ClusterVms.Result = new ClusterLookupFailed("RPC (test)");
        await CycleAsync();
        Assert.NotNull(await LeaseOf("pvc-a", gone));

        _f.ClusterVms.Result = new ClusterVmNotFound();
        await CycleAsync();
        Assert.Null(await LeaseOf("pvc-a", gone));
    }

    [Fact]
    public async Task ListingFailure_OnlyRenewsThisHostsHolderLeases_AndAMigratedVmKeepsItsLease()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Attach("pvc-a");
        await CycleAsync();

        // The VM migrated to a host whose agent can't list its VMs for longer than the TTL: this host never releases the
        // lease (it isn't hold-only here, but the VM isn't listed here and its lease is unexpired, then renewed elsewhere).
        _f.HyperV.QueryError = "VMMS not answering (test)";
        for (var i = 0; i < 10; i++)
        {
            _f.Time.Advance(TimeSpan.FromSeconds(30));
            await CycleAsync();
        }

        var lease = (await LeaseOf("pvc-a", _f.Vm.Id))!;
        Assert.False(lease.IsExpired(_f.Time.GetUtcNow()));
        Assert.Single(_f.HyperV.Get(_f.Vm.Id).Disks);
        Assert.DoesNotContain(_f.SharedDisks.Calls, c => c.StartsWith("remove", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AMigratedVm_InHoldOnlyLongerThanTheTtl_KeepsItsLease_OnTheSourceHost()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Attach("pvc-a");
        await CycleAsync();

        // The VM left this host; the destination (hold-only) keeps renewing it, so its hostName becomes the destination's.
        _f.HyperV.RemoveVm(_f.Vm.Id);
        var path = Path.Combine(_f.Folder("pvc-a"), SharedVolumeFiles.HolderLeaseFileName(_f.Vm.Id));
        for (var i = 0; i < 10; i++)
        {
            _f.Time.Advance(TimeSpan.FromSeconds(30));
            var renewed = (await LeaseOf("pvc-a", _f.Vm.Id))! with { HostName = "HV-DEST", RenewedUtc = _f.Time.GetUtcNow(), ExpiresUtc = _f.Time.GetUtcNow().AddSeconds(120) };
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(renewed, LeaseJsonContext.Default.Lease));
            await CycleAsync();
        }

        Assert.Equal("HV-DEST", (await LeaseOf("pvc-a", _f.Vm.Id))!.HostName);
        Assert.Empty(_f.ClusterVms.Asked);
    }

    [Fact]
    public async Task ARequestThatChangedTheVolume_MakesTheCycleOnlyRenew()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Attach("pvc-a");
        _f.HyperV.SetState(_f.Vm.Id, VmState.Off);
        _f.HyperV.AfterNextVmQuery = () =>
        {
            _f.SharedLocks.MarkChanged(_f.Key("pvc-a"));
            return Task.CompletedTask;
        };

        await CycleAsync();

        Assert.Single(_f.HyperV.Get(_f.Vm.Id).Disks);
    }

    [Fact]
    public async Task TheHoldTicker_RenewsHeldLeases_WhileACycleIsStuck()
    {
        var time = new ManualTimeProvider(_f.Time.GetUtcNow()) { ControlsTimers = true };
        using var f = new SharedFixture();
        await f.InventoryAsync();
        await f.Create("pvc-a");
        await f.Attach("pvc-a");
        using (var first = f.NewReconciler())
        {
            await first.RunCycleAsync(default);
        }

        var stuck = new TaskCompletionSource<VirtualMachineQueryResult>();
        var listing = new SharedHyperVListing(() => new StuckListing(f.HyperV, stuck.Task));
        var holders = new HolderLeaseStore(f.RootState, Opt.Of(f.LeaseOptions), new Hosting.HostIdentity(), time, new ListLogger<HolderLeaseStore>());
        using var reconciler = new SharedVolumeReconciler(
            Opt.Of(f.ReconcilerOptions), Opt.Of(f.LeaseOptions), f.SharedOptions, f.RootState, f.ClusterConfig, listing, f.SharedDisks, holders,
            f.SharedLocks, TestPools.Catalog(f.Pools, f.ReconcilerOptions), f.ClusterSettings, f.ClusterVms, new SharedVolumeInventory(), time, _log);

        // A first good cycle on this reconciler to fill its hold set, then one whose listing hangs.
        stuck.SetResult(await f.HyperV.GetVirtualMachinesAsync(default));
        await reconciler.RunCycleAsync(default);

        var hang = new TaskCompletionSource<VirtualMachineQueryResult>();
        var stuckListing = (StuckListing)listing.Host;
        stuckListing.Next = hang.Task;
        var listed = stuckListing.Calls;
        var cycle = reconciler.RunCycleAsync(default);

        // The ticker starts before the listing; once the listing hangs, the ticker's timer is the only one pending.
        while (stuckListing.Calls == listed || time.PendingTimers != 1)
        {
            await Task.Delay(5);
        }

        time.Advance(TimeSpan.FromSeconds(f.LeaseOptions.RenewIntervalSeconds));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((await holders.ReadAsync(f.Key("pvc-a"), f.Vm.Id, default)).Value is LeaseFound { Lease.RenewedUtc: var renewed } && renewed != time.GetUtcNow() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(time.GetUtcNow(), ((LeaseFound)(await holders.ReadAsync(f.Key("pvc-a"), f.Vm.Id, default)).Value!).Lease.RenewedUtc);
        hang.SetResult(await f.HyperV.GetVirtualMachinesAsync(default));
        await cycle;
    }

    /// <summary>A listing that answers <see cref="Next"/> (then the fake's own answer).</summary>
    private sealed class StuckListing(FakeHyperVHost inner, Task<VirtualMachineQueryResult> first) : IHyperVHost
    {
        public Task<VirtualMachineQueryResult> Next { get; set; } = first;

        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<VirtualMachineQueryResult> GetVirtualMachinesAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Next;
        }

        public Task<DiskRemovalResult> RemoveDiskAsync(Guid vmId, AttachedVirtualDisk disk, CancellationToken cancellationToken) => inner.RemoveDiskAsync(vmId, disk, cancellationToken);

        public Task<VirtualDiskSizeResult> GetVirtualDiskSizeAsync(string path, CancellationToken cancellationToken) => inner.GetVirtualDiskSizeAsync(path, cancellationToken);

        public Task<VirtualDiskInfoResult> GetVirtualDiskInfoAsync(string path, CancellationToken cancellationToken) => inner.GetVirtualDiskInfoAsync(path, cancellationToken);

        public Task<DiskCreateResult> CreateVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken) => inner.CreateVirtualDiskAsync(path, sizeBytes, cancellationToken);

        public Task<DiskAttachResult> AttachDiskAsync(Guid vmId, string path, CancellationToken cancellationToken) => inner.AttachDiskAsync(vmId, path, cancellationToken);

        public Task<DiskResizeResult> ResizeVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken) => inner.ResizeVirtualDiskAsync(path, sizeBytes, cancellationToken);
    }
}
