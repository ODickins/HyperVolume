using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Shared;
using HyperVolume.Protocol;
using static HyperVolume.Agent.Tests.Shared.SharedFixture;

namespace HyperVolume.Agent.Tests.Shared;

/// <summary>Agent-side review round 6 of plan 07, a test per fix.</summary>
public sealed class SharedReviewRound6Tests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly SharedFixture _f = new();

    public void Dispose() => _f.Dispose();

    private static TimeSpan AttachBudget => GuardedHyperVHost.JobWaitFor(Timeout) + Timeout + GuardedHyperVHost.GuardMargin;

    private async Task<Lease?> LeaseOf(string name, Guid vmId) =>
        (await _f.Holders.ReadAsync(_f.Key(name), vmId, default)).Value is LeaseFound found ? found.Lease : null;

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var wait = 0; !condition() && wait < 2000; wait++)
        {
            await Task.Delay(5);
        }

        Assert.True(condition());
    }

    private Task<AgentResponse> Detach(SharedVolumeService service) =>
        _f.Check(service.DetachAsync(new DetachSharedVolumeRequest { Name = "pvc-a" }, _f.As(), CancellationToken.None));

    /// <summary>
    /// A shared attach through a guard that times out and stays running (lease taken, entry recorded), with a pending record
    /// past its startup window that does <b>not</b> mark the change stamp, so only the end counter can protect the lease.
    /// </summary>
    private async Task<(PendingSharedAttaches Pending, SharedVolumeService Service, GuardedSharedDiskHost Guard)> TimedOutAttachAsync()
    {
        var pending = new PendingSharedAttaches(_f.Time);
        _f.Time.Advance(PendingSharedAttaches.PendingFor);
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var guardTime = new ManualTimeProvider(_f.Time.GetUtcNow()) { ControlsTimers = true };
        var guard = new GuardedSharedDiskHost(_f.SharedDisks, _f.RootState, Timeout, guardTime, new ListLogger<GuardedSharedDiskHost>(), pending);
        var service = _f.NewService(disks: guard, pending: pending);

        _f.SharedDisks.AttachHang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attach = service.AttachAsync(new AttachSharedVolumeRequest { Name = "pvc-a" }, _f.As(), CancellationToken.None);
        await WaitFor(() => guardTime.PendingTimers >= 2);
        guardTime.Advance(AttachBudget);
        Assert.Equal(ErrorCode.NotReady, CodeOf(await _f.Check(attach)));
        Assert.Equal(1, pending.RunningFor(_f.Key("pvc-a"), _f.Vm.Id));
        Assert.NotNull(await LeaseOf("pvc-a", _f.Vm.Id));
        return (pending, service, guard);
    }

    /// <summary>The next VM listing returns its snapshot, then the hung attach completes (disk attached) before the caller decides.</summary>
    private void CompleteTheAttachAfterTheNextListing(PendingSharedAttaches pending) =>
        _f.HyperV.AfterNextVmQuery = async () =>
        {
            _f.SharedDisks.AttachHang!.SetResult();
            await WaitFor(() => pending.RunningFor(_f.Key("pvc-a"), _f.Vm.Id) == 0);
        };

    // ---- 1: a late successful attach never loses its lease to a stale listing ----

    [Fact]
    public async Task Reconciler_AnAttachThatCompletesAfterTheListing_KeepsItsLease()
    {
        var (pending, _, guard) = await TimedOutAttachAsync();
        using var reconciler = _f.NewReconciler(disks: guard, pending: pending);
        CompleteTheAttachAfterTheNextListing(pending);

        // The listing shows no disk; by the release decision the call ended (attached, entry gone, nothing running).
        await reconciler.RunCycleAsync(default);
        Assert.True(pending.MayRelease(_f.Key("pvc-a"), _f.Vm.Id));
        Assert.Single(_f.HyperV.Get(_f.Vm.Id).Disks);
        Assert.NotNull(await LeaseOf("pvc-a", _f.Vm.Id));

        // The next cycle sees the disk: the lease stays, now as an ordinary holder.
        await reconciler.RunCycleAsync(default);
        Assert.NotNull(await LeaseOf("pvc-a", _f.Vm.Id));
    }

    [Fact]
    public async Task Detach_AnAttachThatCompletesAfterTheListing_KeepsItsLease_AndIsNotReady()
    {
        var (pending, service, _) = await TimedOutAttachAsync();
        CompleteTheAttachAfterTheNextListing(pending);

        Assert.Equal(ErrorCode.NotReady, CodeOf(await Detach(service)));
        Assert.Single(_f.HyperV.Get(_f.Vm.Id).Disks);
        Assert.NotNull(await LeaseOf("pvc-a", _f.Vm.Id));

        // The retry sees the disk, removes it and releases the lease.
        Assert.True(Assert.IsType<VolumeDetachedResponse>((await Detach(service)).Value).WasAttached);
        Assert.Empty(_f.HyperV.Get(_f.Vm.Id).Disks);
        Assert.Null(await LeaseOf("pvc-a", _f.Vm.Id));
    }

    [Fact]
    public void AnEnd_IsCounted_AndMarksTheVolumesChangeStamp()
    {
        var pending = new PendingSharedAttaches(_f.Time, _f.SharedLocks);
        var key = _f.Key("pvc-a");
        var call = new TaskCompletionSource<DiskAttachResult>();
        pending.Add(key, _f.Vm.Id, call.Task);
        var ends = pending.EndSnapshot;
        var stamp = _f.SharedLocks.CurrentStamp;

        call.SetResult(FakeHyperVHost.Disk(_f.DiskPath("pvc-a")));

        Assert.True(pending.EndedSince(key, _f.Vm.Id, ends));
        Assert.False(pending.EndedSince(_f.Key("pvc-b"), _f.Vm.Id, ends));
        Assert.False(pending.EndedSince(key, _f.Vm.Id, pending.EndSnapshot));
        Assert.True(_f.SharedLocks.ChangedSince(key, stamp));
    }

    // ---- 2: a kept lease is never stranded by a live migration ----

    [Fact]
    public async Task AKeptLease_AfterALiveMigration_IsReleasedByTheRetryOnTheNewHost()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Attach("pvc-a");

        // Old host, just restarted: the disk goes, the lease stays, notReady.
        var oldHost = _f.NewService(pending: new PendingSharedAttaches(_f.Time));
        Assert.Equal(ErrorCode.NotReady, CodeOf(await Detach(oldHost)));
        Assert.Empty(_f.HyperV.Get(_f.Vm.Id).Disks);

        // The VM migrates; the lease names the old host. The CSI retries on the new host (past its own window).
        var path = Path.Combine(_f.Folder("pvc-a"), SharedVolumeFiles.HolderLeaseFileName(_f.Vm.Id));
        File.WriteAllText(path, File.ReadAllText(path).Replace(new Hosting.HostIdentity().HostName, "HV-OLD", StringComparison.Ordinal));
        var newPending = new PendingSharedAttaches(_f.Time);
        _f.Time.Advance(PendingSharedAttaches.PendingFor);
        var newHost = _f.NewService(pending: newPending);

        Assert.False(Assert.IsType<VolumeDetachedResponse>((await Detach(newHost)).Value).WasAttached);
        Assert.Null(await LeaseOf("pvc-a", _f.Vm.Id));
    }

    [Fact]
    public async Task Reconciler_ReleasesAnotherHostsLeftBehindLease_OfAVmListedHereWithoutTheDisk_OnlyAfterPendingForPlusTtl()
    {
        var pending = new PendingSharedAttaches(_f.Time);
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Holders.TryAcquireAsync(_f.Key("pvc-a"), _f.Vm.Id, "node-1", default);
        var path = Path.Combine(_f.Folder("pvc-a"), SharedVolumeFiles.HolderLeaseFileName(_f.Vm.Id));
        File.WriteAllText(path, File.ReadAllText(path).Replace(new Hosting.HostIdentity().HostName, "HV-OLD", StringComparison.Ordinal));
        using var reconciler = _f.NewReconciler(pending: pending);
        var ttl = TimeSpan.FromSeconds(_f.LeaseOptions.TtlSeconds);

        _f.Time.Advance(PendingSharedAttaches.PendingFor + ttl);
        await reconciler.RunCycleAsync(default);
        Assert.Equal("HV-OLD", (await LeaseOf("pvc-a", _f.Vm.Id))!.HostName);

        _f.Time.Advance(TimeSpan.FromSeconds(1));
        await reconciler.RunCycleAsync(default);
        Assert.Null(await LeaseOf("pvc-a", _f.Vm.Id));
    }

    [Fact]
    public async Task Reconciler_TheMigrationRule_NeverReleasesForAVmNotHere_OrWhileReleasesAreBlocked()
    {
        var gone = Guid.NewGuid();
        var pending = new PendingSharedAttaches(_f.Time);
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Holders.TryAcquireAsync(_f.Key("pvc-a"), gone, "elsewhere", default);
        await _f.Holders.TryAcquireAsync(_f.Key("pvc-a"), _f.Vm.Id, "node-1", default);
        foreach (var vm in new[] { gone, _f.Vm.Id })
        {
            var path = Path.Combine(_f.Folder("pvc-a"), SharedVolumeFiles.HolderLeaseFileName(vm));
            File.WriteAllText(path, File.ReadAllText(path).Replace(new Hosting.HostIdentity().HostName, "HV-OLD", StringComparison.Ordinal));
        }

        _f.Time.Advance(PendingSharedAttaches.PendingFor + TimeSpan.FromHours(1));
        var blocked = new PendingSharedAttaches(_f.Time);
        using (var reconciler = _f.NewReconciler(pending: blocked))
        {
            // This host just started: nothing is released.
            await reconciler.RunCycleAsync(default);
            Assert.NotNull(await LeaseOf("pvc-a", _f.Vm.Id));
        }

        using (var reconciler = _f.NewReconciler(pending: pending))
        {
            await reconciler.RunCycleAsync(default);
            Assert.Null(await LeaseOf("pvc-a", _f.Vm.Id));
            Assert.NotNull(await LeaseOf("pvc-a", gone));
        }
    }

    // ---- 4: only a final job state is an answer; an attach call that fails without one is a timeout ----

    [Theory]
    [InlineData((ushort)0)]
    [InlineData((ushort)11)]
    [InlineData((ushort)42)]
    public void JobWait_AStateThatIsntFinal_KeepsPolling_ThenTimesOut(ushort state)
    {
        var marked = false;
        var now = DateTime.UtcNow;
        var states = new Queue<ushort>([state, state, 7]);
        Assert.Null(CimSharedDiskHost.WaitForJob(() => new JobPoll(states.Dequeue(), null, null), () => marked = true, TimeSpan.FromMinutes(2), CancellationToken.None, () => DateTime.UtcNow, TimeSpan.Zero));
        Assert.False(marked);

        Assert.ThrowsAny<OperationCanceledException>(() => CimSharedDiskHost.WaitForJob(() => new JobPoll(state, null, null), () => marked = true, TimeSpan.FromMinutes(2), CancellationToken.None, () => now += TimeSpan.FromMinutes(1), TimeSpan.Zero));
        Assert.True(marked);
    }

    [Theory]
    [InlineData((ushort)8)]
    [InlineData((ushort)9)]
    [InlineData((ushort)10)]
    public void JobWait_OnlyTerminatedKilledOrException_AreFailures(ushort state)
    {
        var marked = false;
        var failed = CimSharedDiskHost.WaitForJob(() => new JobPoll(state, "32768", "failed (test)"), () => marked = true, TimeSpan.FromMinutes(2), CancellationToken.None, () => DateTime.UtcNow, TimeSpan.Zero);
        Assert.Equal("job error 32768", failed!.Code);
        Assert.False(marked);
    }

    [Fact]
    public void AnAmbiguousCall_ThatFailsWithoutAnAnswer_IsATimeout()
    {
        var marked = false;
        var thrown = Assert.ThrowsAny<OperationCanceledException>(() => CimSharedDiskHost.Ambiguous<int>(() => throw new InvalidOperationException("RPC failed (test)"), () => marked = true));
        Assert.True(marked);
        Assert.IsType<InvalidOperationException>(thrown.InnerException);

        marked = false;
        Assert.Equal(3, CimSharedDiskHost.Ambiguous(() => 3, () => marked = true));
        Assert.False(marked);
    }

    // ---- 5: an attach's roll-back keeps the lease while releases are blocked ----

    [Fact]
    public async Task Attach_NoFreeSlot_KeepsTheLeaseItTook_WhileReleasesAreBlocked()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        _f.HyperV.LocationsPerController = 1;
        var service = _f.NewService(pending: new PendingSharedAttaches(_f.Time));

        Assert.Equal(ErrorCode.NoFreeSlot, CodeOf(await _f.Check(service.AttachAsync(new AttachSharedVolumeRequest { Name = "pvc-a" }, _f.As(), CancellationToken.None))));
        Assert.NotNull(await LeaseOf("pvc-a", _f.Vm.Id));

        // Without the block, the roll-back releases it as before.
        await _f.Holders.ReleaseAsync(_f.Key("pvc-a"), _f.Vm.Id, default);
        Assert.Equal(ErrorCode.NoFreeSlot, CodeOf(await _f.Attach("pvc-a")));
        Assert.Null(await LeaseOf("pvc-a", _f.Vm.Id));
    }

    // ---- 6: Clear never drops a re-armed entry ----

    [Fact]
    public void Clear_NeverDropsAnEntryReArmedAfterAnIndefiniteEnd()
    {
        var pending = new PendingSharedAttaches(_f.Time);
        _f.Time.Advance(PendingSharedAttaches.PendingFor);
        var key = _f.Key("pvc-a");
        pending.Add(key, _f.Vm.Id, Task.FromResult<DiskAttachResult>(HyperVError.Timeout("job wait (test)")));

        pending.Clear(key, _f.Vm.Id);

        Assert.True(pending.IsPending(key, _f.Vm.Id));
        Assert.False(pending.MayRelease(key, _f.Vm.Id));
    }
}
