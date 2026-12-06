using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Shared;
using HyperVolume.Protocol;
using static HyperVolume.Agent.Tests.Shared.SharedFixture;

namespace HyperVolume.Agent.Tests.Shared;

/// <summary>Agent-side review round 7 of plan 07, a test per fix.</summary>
public sealed class SharedReviewRound7Tests : IDisposable
{
    private readonly SharedFixture _f = new();

    public void Dispose() => _f.Dispose();

    private SharedVolumeKey Key => _f.Key("pvc-a");

    private async Task<Lease?> LeaseOf(Guid vmId) =>
        (await _f.Holders.ReadAsync(Key, vmId, default)).Value is LeaseFound found ? found.Lease : null;

    /// <summary>A pending record past its startup window.</summary>
    private PendingSharedAttaches PastTheWindow()
    {
        var pending = new PendingSharedAttaches(_f.Time);
        _f.Time.Advance(PendingSharedAttaches.PendingFor);
        return pending;
    }

    private Task<AgentResponse> Attach(SharedVolumeService service) =>
        _f.Check(service.AttachAsync(new AttachSharedVolumeRequest { Name = "pvc-a" }, _f.As(), CancellationToken.None));

    // ---- 1: no second Hyper-V attach while an earlier one may still complete ----

    [Fact]
    public async Task AnAttachRetry_WhileAnEarlierCallRunsOrIsPending_IsNotReady_WithoutCallingHyperV()
    {
        var pending = PastTheWindow();
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var service = _f.NewService(pending: pending);
        var running = new TaskCompletionSource<DiskAttachResult>();
        pending.Add(Key, _f.Vm.Id, running.Task);

        Assert.Equal(ErrorCode.NotReady, CodeOf(await Attach(service)));
        Assert.DoesNotContain($"attach {_f.Vm.Id}", _f.SharedDisks.Calls);

        // It ends without a definite answer: still pending for PendingFor.
        running.SetResult(HyperVError.Timeout("job wait (test)"));
        Assert.Equal(ErrorCode.NotReady, CodeOf(await Attach(service)));
        Assert.DoesNotContain($"attach {_f.Vm.Id}", _f.SharedDisks.Calls);

        _f.Time.Advance(PendingSharedAttaches.PendingFor);
        Assert.IsType<SharedVolumeAttachedResponse>((await Attach(service)).Value);
        Assert.Contains($"attach {_f.Vm.Id}", _f.SharedDisks.Calls);
    }

    [Fact]
    public async Task AnAttachRetry_ForAnotherVm_IsNotBlocked()
    {
        var pending = PastTheWindow();
        var other = _f.AddVm("node-2");
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var service = _f.NewService(pending: pending);
        pending.Add(Key, other.Id, new TaskCompletionSource<DiskAttachResult>().Task);

        Assert.IsType<SharedVolumeAttachedResponse>((await Attach(service)).Value);
    }

    // ---- 1: Add never shortens what an earlier call still holds ----

    [Fact]
    public void Add_AgainstAReArmedEntry_ALaterDefiniteEndKeepsTheEarlierProtection()
    {
        var pending = PastTheWindow();
        pending.Add(Key, _f.Vm.Id, Task.FromResult<DiskAttachResult>(HyperVError.Timeout("job wait (test)")));
        _f.Time.Advance(TimeSpan.FromMinutes(10));

        var later = new TaskCompletionSource<DiskAttachResult>();
        pending.Add(Key, _f.Vm.Id, later.Task);
        later.SetResult(FakeHyperVHost.Disk(_f.DiskPath("pvc-a")));

        // The earlier call's re-armed protection runs to its own end (5 more minutes).
        Assert.True(pending.IsPending(Key, _f.Vm.Id));
        _f.Time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        Assert.True(pending.IsPending(Key, _f.Vm.Id));
        _f.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(pending.IsPending(Key, _f.Vm.Id));
        Assert.True(pending.MayRelease(Key, _f.Vm.Id));
    }

    [Fact]
    public void Add_TwoIndefiniteEnds_TheLaterOneExtends_TheEarlierNeverShortens()
    {
        var pending = PastTheWindow();
        var first = new TaskCompletionSource<DiskAttachResult>();
        var second = new TaskCompletionSource<DiskAttachResult>();
        pending.Add(Key, _f.Vm.Id, first.Task);
        pending.Add(Key, _f.Vm.Id, second.Task);
        second.SetCanceled();

        _f.Time.Advance(TimeSpan.FromMinutes(10));
        first.SetException(new InvalidOperationException("test"));

        // second protects until +15 min, first until +25 min: the later-ending one decides.
        _f.Time.Advance(TimeSpan.FromMinutes(14));
        Assert.True(pending.IsPending(Key, _f.Vm.Id));
        Assert.Equal(0, pending.RunningFor(Key, _f.Vm.Id));
        _f.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.False(pending.IsPending(Key, _f.Vm.Id));
    }

    // ---- 10: the failed-attach roll-back is blocked by EndedSince and by the startup window ----

    [Fact]
    public async Task FailedAttachRollBack_KeepsTheLease_WhenARecordedCallEndedSinceTheListing()
    {
        var pending = PastTheWindow();
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var service = _f.NewService(pending: pending);
        var recorded = new TaskCompletionSource<DiskAttachResult>();
        _f.SharedDisks.AttachError = new HyperVError("refused (test)");
        _f.SharedDisks.DuringAttach = () =>
        {
            // A recorded call for the same pair that ends (definitely) after the roll-back's listing was taken.
            _f.SharedDisks.DuringAttach = null;
            pending.Add(Key, _f.Vm.Id, recorded.Task);
            _f.HyperV.AfterNextVmQuery = () =>
            {
                recorded.SetResult(new HyperVError("refused too (test)"));
                return Task.CompletedTask;
            };
        };

        Assert.Equal(ErrorCode.HyperVError, CodeOf(await Attach(service)));
        Assert.False(pending.IsPending(Key, _f.Vm.Id));
        Assert.NotNull(await LeaseOf(_f.Vm.Id));

        // Without such an end, the roll-back releases the lease it took.
        await _f.Holders.ReleaseAsync(Key, _f.Vm.Id, default);
        Assert.Equal(ErrorCode.HyperVError, CodeOf(await Attach(service)));
        Assert.Null(await LeaseOf(_f.Vm.Id));
    }

    [Fact]
    public async Task FailedAttachRollBack_KeepsTheLease_InTheStartupWindow()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var service = _f.NewService(pending: new PendingSharedAttaches(_f.Time));
        _f.SharedDisks.AttachError = new HyperVError("refused (test)");

        Assert.Equal(ErrorCode.HyperVError, CodeOf(await Attach(service)));
        Assert.NotNull(await LeaseOf(_f.Vm.Id));
    }

    // ---- 2: an idempotent detach in the startup window ----

    [Fact]
    public async Task Detach_InTheStartupWindow_WithNoLeaseAndNothingAttached_IsSuccess()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var service = _f.NewService(pending: new PendingSharedAttaches(_f.Time));

        var reply = await _f.Check(service.DetachAsync(new DetachSharedVolumeRequest { Name = "pvc-a" }, _f.As(), CancellationToken.None));
        Assert.False(Assert.IsType<VolumeDetachedResponse>(reply.Value).WasAttached);
    }

    // ---- 4: the migration rule's compare-and-delete needs the same renewal ----

    [Fact]
    public async Task ReleaseIfUnchanged_WithSameRenewal_NeverRemovesALeaseRenewedMeanwhile()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Holders.TryAcquireAsync(Key, _f.Vm.Id, "node-1", default);
        var seen = (await LeaseOf(_f.Vm.Id))!;
        _f.Time.Advance(TimeSpan.FromSeconds(30));
        await _f.Holders.RenewIfHostAsync(Key, _f.Vm.Id, TimeSpan.Zero, default);

        Assert.IsType<LeaseChanged>((await _f.Holders.ReleaseIfUnchangedAsync(Key, seen, sameRenewal: true, default)).Value);
        Assert.NotNull(await LeaseOf(_f.Vm.Id));
        Assert.IsType<LeaseReleased>((await _f.Holders.ReleaseIfUnchangedAsync(Key, seen, default)).Value);
    }

    // ---- 5: an attach call that fails without an answer is recorded and is a timeout ----

    [Fact]
    public async Task Guard_AnAttachCallThatThrows_IsRecordedAndIsATimeout()
    {
        var pending = PastTheWindow();
        var guard = new GuardedSharedDiskHost(_f.SharedDisks, _f.RootState, TimeSpan.FromSeconds(30), TimeProvider.System, new ListLogger<GuardedSharedDiskHost>(), pending);
        _f.SharedDisks.DuringAttach = () => throw new InvalidOperationException("RPC failed (test)");

        var result = await guard.AttachSharedDiskAsync(_f.Vm.Id, _f.DiskPath("pvc-a"), CancellationToken.None);

        Assert.True(Assert.IsType<HyperVError>(result.Value).TimedOut);
        Assert.True(pending.IsPending(Key, _f.Vm.Id));
        Assert.Equal(0, pending.RunningFor(Key, _f.Vm.Id));
    }

    // ---- 9: old ends are pruned ----

    [Fact]
    public void Ends_OlderThanPendingFor_ArePruned()
    {
        var pending = PastTheWindow();
        var snapshot = pending.EndSnapshot;
        pending.Add(Key, _f.Vm.Id, Task.FromResult<DiskAttachResult>(new NoFreeScsiSlot(1, 64)));
        Assert.True(pending.EndedSince(Key, _f.Vm.Id, snapshot));

        // A later end of another pair prunes this one's (older than PendingFor, nothing running).
        _f.Time.Advance(PendingSharedAttaches.PendingFor + TimeSpan.FromSeconds(1));
        pending.Add(_f.Key("pvc-b"), _f.Vm.Id, Task.FromResult<DiskAttachResult>(new NoFreeScsiSlot(1, 64)));
        Assert.False(pending.EndedSince(Key, _f.Vm.Id, snapshot));
        Assert.True(pending.EndedSince(_f.Key("pvc-b"), _f.Vm.Id, snapshot));
    }
}
