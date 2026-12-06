using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Shared;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;
using static HyperVolume.Agent.Tests.Shared.SharedFixture;

namespace HyperVolume.Agent.Tests.Shared;

/// <summary>Agent-side review round 3 of plan 07, a test per fix.</summary>
public sealed class SharedReviewRound3Tests : IDisposable
{
    private readonly SharedFixture _f = new();

    public void Dispose() => _f.Dispose();

    private async Task<Lease?> LeaseOf(string name, Guid vmId) =>
        (await _f.Holders.ReadAsync(_f.Key(name), vmId, default)).Value is LeaseFound found ? found.Lease : null;

    // ---- 1: a timed-out attach keeps the VM's holder lease until the abandoned call ends ----

    [Fact]
    public async Task ATimedOutAttach_KeepsTheHolderLease_ThroughAReconcilerCycleAndADetach_UntilTheCallEnds()
    {
        // Past the startup window (round 4 item 1c, tested on its own): only the timed-out attach decides here.
        var pending = new PendingSharedAttaches(_f.Time);
        _f.Time.Advance(PendingSharedAttaches.PendingFor);
        await _f.InventoryAsync();
        await _f.Create("pvc-a");

        var guardTime = new ManualTimeProvider(_f.Time.GetUtcNow()) { ControlsTimers = true };
        var timeout = TimeSpan.FromSeconds(30);
        var guard = new GuardedSharedDiskHost(_f.SharedDisks, _f.RootState, timeout, guardTime, new ListLogger<GuardedSharedDiskHost>(), pending);
        var service = _f.NewService(disks: guard, pending: pending);
        using var reconciler = _f.NewReconciler(disks: guard, pending: pending);

        _f.SharedDisks.AttachHang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attach = service.AttachAsync(new AttachSharedVolumeRequest { Name = "pvc-a" }, _f.As(), CancellationToken.None);
        for (var wait = 0; guardTime.PendingTimers < 2 && wait < 2000; wait++)
        {
            await Task.Delay(5);
        }

        guardTime.Advance(GuardedHyperVHost.JobWaitFor(timeout) + timeout + GuardedHyperVHost.GuardMargin);
        Assert.Equal(ErrorCode.NotReady, CodeOf(WireDisclosure.Check(await attach, _f.Root)));
        Assert.True(pending.IsPending(_f.Key("pvc-a"), _f.Vm.Id));
        Assert.Equal(1, guard.StuckCalls);
        Assert.NotNull(await LeaseOf("pvc-a", _f.Vm.Id));
        Assert.Empty(_f.HyperV.Get(_f.Vm.Id).Disks);

        // The VM is listed without the disk: normally a stale holder, but the attach may still complete.
        await reconciler.RunCycleAsync(default);
        Assert.NotNull(await LeaseOf("pvc-a", _f.Vm.Id));

        // A detach answers success (nothing attached yet) but keeps the lease (round 5: never notReady).
        Assert.False(Assert.IsType<VolumeDetachedResponse>(WireDisclosure.Check(await service.DetachAsync(new DetachSharedVolumeRequest { Name = "pvc-a" }, _f.As(), CancellationToken.None), _f.Root).Value).WasAttached);
        Assert.NotNull(await LeaseOf("pvc-a", _f.Vm.Id));

        // Hyper-V finishes the abandoned attach: the record clears, and the detach now removes the disk and the lease.
        _f.SharedDisks.AttachHang.SetResult();
        for (var wait = 0; (pending.IsPending(_f.Key("pvc-a"), _f.Vm.Id) || pending.RunningFor(_f.Key("pvc-a"), _f.Vm.Id) > 0) && wait < 2000; wait++)
        {
            await Task.Delay(5);
        }

        Assert.True(pending.MayRelease(_f.Key("pvc-a"), _f.Vm.Id));
        Assert.Single(_f.HyperV.Get(_f.Vm.Id).Disks);
        Assert.IsType<VolumeDetachedResponse>(WireDisclosure.Check(await service.DetachAsync(new DetachSharedVolumeRequest { Name = "pvc-a" }, _f.As(), CancellationToken.None), _f.Root).Value);
        Assert.Null(await LeaseOf("pvc-a", _f.Vm.Id));
    }

    [Fact]
    public void PendingAttaches_ARunningAttachBlocksItsOwnRelease_AndAnEntryExpires()
    {
        var pending = new PendingSharedAttaches(_f.Time);
        _f.Time.Advance(PendingSharedAttaches.PendingFor);
        var key = _f.Key("pvc-a");
        Assert.True(pending.MayRelease(key, _f.Vm.Id));

        // A call that already ended without a definite answer: pending for PendingFor, then expired.
        pending.Add(key, _f.Vm.Id, Task.FromResult<DiskAttachResult>(HyperVError.Timeout("job wait (test)")));
        Assert.False(pending.MayRelease(key, _f.Vm.Id));
        Assert.True(pending.MayRelease(_f.Key("pvc-b"), _f.Vm.Id));
        _f.Time.Advance(PendingSharedAttaches.PendingFor);
        Assert.True(pending.MayRelease(key, _f.Vm.Id));

        // An attach call still running blocks its own (volume, VM), until it ends; Clear never drops it meanwhile.
        var running = new TaskCompletionSource<DiskAttachResult>();
        pending.Add(key, _f.Vm.Id, running.Task);
        pending.Clear(key, _f.Vm.Id);
        Assert.False(pending.MayRelease(key, _f.Vm.Id));
        Assert.True(pending.IsPending(key, _f.Vm.Id));
        Assert.True(pending.MayRelease(_f.Key("pvc-b"), _f.Vm.Id));
        running.SetResult(new NoFreeScsiSlot(1, 64));
        Assert.True(pending.MayRelease(key, _f.Vm.Id));
    }

    // ---- 2: a rollback keeps the creating record until the files are confirmed gone ----

    [Fact]
    public async Task Create_RollBack_KeepsTheCreatingRecord_WhileTheDiskCantBeConfirmedGone()
    {
        await _f.InventoryAsync();
        var rollingBack = false;
        var disk = _f.DiskPath("pvc-a");
        var service = _f.NewService(statFile: path => rollingBack && string.Equals(path, disk, StringComparison.OrdinalIgnoreCase)
            ? new VolumeFileStatFailed("still there (test)")
            : VolumeFiles.Stat(path));
        _f.SharedDisks.Validate = _ =>
        {
            rollingBack = true;
            return new SharedStorageUnsupported("no persistent reservations (test)");
        };

        var reply = WireDisclosure.Check(await service.CreateAsync(new CreateSharedVolumeRequest { Name = "pvc-a", SizeBytes = GiB, Slots = 8 }, _f.As(), CancellationToken.None), _f.Root);
        Assert.Equal(ErrorCode.NotReady, CodeOf(reply));
        Assert.Equal(SharedRecordState.Creating, _f.Record("pvc-a")!.State);

        // Confirmed gone on the retry: the record goes too, and the refusal is the real answer.
        rollingBack = false;
        _f.SharedDisks.Validate = _ => new SharedStorageUnsupported("no persistent reservations (test)");
        Assert.Equal(SharedRefusalReason.SharedVolumesUnavailable, RefusedOf(await _f.Create("pvc-a")).Reason);
        Assert.Null(_f.Record("pvc-a"));
        Assert.False(File.Exists(disk));
    }

    // ---- 3 + 5: the CIM mapping rules (pure; the CIM calls themselves need a host) ----

    [Theory]
    [InlineData("job error 32768", "The operation is not supported on this storage.", true)]
    [InlineData("job error 32768", "The file system does not support persistent reservations.", true)]
    [InlineData("job error 32768", "The device doesn't support SCSI-3 reservations.", true)]
    [InlineData("job error 32768", "Access is denied.", false)]
    [InlineData("job error 32775", "The process cannot access the file because it is being used by another process.", false)]
    [InlineData("returned 4", "The operation is not supported.", false)]
    public void Validation_OnlyAJobErrorThatSaysNotSupported_IsUnsupported(string code, string description, bool unsupported) =>
        Assert.Equal(unsupported, CimSharedDiskHost.SaysNotSupported(new WmiFailure(description, code)));

    [Fact]
    public void Attach_TheDefaultSasdMustHavePersistentReservationsSupported()
    {
        Assert.Null(CimSharedDiskHost.SasdProblem(["InstanceID", "HostResource", "PersistentReservationsSupported"]));
        Assert.Null(CimSharedDiskHost.SasdProblem(["persistentreservationssupported"]));
        Assert.Contains("PersistentReservationsSupported", CimSharedDiskHost.SasdProblem(["InstanceID", "HostResource"]), StringComparison.Ordinal);
    }

    // ---- 6: a _shared stat that can't tell renews what this host holds ----

    [Fact]
    public async Task Reconciler_ASharedStatThatCantTell_RenewsTheHeldLeases_AndReleasesNothing()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Attach("pvc-a");
        var failing = false;
        var log = new ListLogger<SharedVolumeReconciler>();
        using var reconciler = new SharedVolumeReconciler(
            Opt.Of(_f.ReconcilerOptions), Opt.Of(_f.LeaseOptions), _f.SharedOptions, _f.RootState, _f.ClusterConfig, _f.Listing, _f.SharedDisks, _f.Holders,
            _f.SharedLocks, TestPools.Catalog(_f.Pools, _f.ReconcilerOptions), _f.ClusterSettings, _f.ClusterVms, new SharedVolumeInventory(), _f.Time, log)
        {
            SharedFolderStat = path => failing ? new VolumeFileStatFailed("CSV paused (test)") : VolumeFiles.Stat(path),
        };

        await reconciler.RunCycleAsync(default);

        // The disk goes from the VM (a normal cycle would release the lease), and the stat can't tell.
        await _f.SharedDisks.RemoveSharedDiskAsync(_f.Vm.Id, Assert.Single(_f.HyperV.Get(_f.Vm.Id).Disks), [], default);
        failing = true;
        _f.Time.Advance(TimeSpan.FromSeconds(35));
        await reconciler.RunCycleAsync(default);

        Assert.Equal(_f.Time.GetUtcNow(), (await LeaseOf("pvc-a", _f.Vm.Id))!.RenewedUtc);
        Assert.Single(log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("can't be told", StringComparison.Ordinal));

        failing = false;
        await reconciler.RunCycleAsync(default);
        Assert.Null(await LeaseOf("pvc-a", _f.Vm.Id));
    }

    // ---- 8: a VM not on the allow-list keeps its holder lease ----

    [Fact]
    public async Task Reconciler_NeverReleasesTheHolderLeaseOfAVmNotOnTheAllowList()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Holders.TryAcquireAsync(_f.Key("pvc-a"), _f.Vm.Id, "node-1", default);
        _f.ReconcilerOptions.AllowedVmNamePatterns = ["other-*"];
        using var reconciler = _f.NewReconciler();

        await reconciler.RunCycleAsync(default);
        Assert.NotNull(await LeaseOf("pvc-a", _f.Vm.Id));

        _f.ReconcilerOptions.AllowedVmNamePatterns = ["*"];
        await reconciler.RunCycleAsync(default);
        Assert.Null(await LeaseOf("pvc-a", _f.Vm.Id));
    }
}
