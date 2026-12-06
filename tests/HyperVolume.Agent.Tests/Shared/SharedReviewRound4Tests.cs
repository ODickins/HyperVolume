using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Shared;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static HyperVolume.Agent.Tests.Shared.SharedFixture;

namespace HyperVolume.Agent.Tests.Shared;

/// <summary>Agent-side review round 4 of plan 07, a test per fix.</summary>
public sealed class SharedReviewRound4Tests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly SharedFixture _f = new();

    public void Dispose() => _f.Dispose();

    private static TimeSpan AttachBudget => GuardedHyperVHost.JobWaitFor(Timeout) + Timeout + GuardedHyperVHost.GuardMargin;

    private async Task<Lease?> LeaseOf(string name, Guid vmId) =>
        (await _f.Holders.ReadAsync(_f.Key(name), vmId, default)).Value is LeaseFound found ? found.Lease : null;

    /// <summary>A pending record past its startup window, and a guard on a manual clock that fires timers.</summary>
    private (PendingSharedAttaches Pending, GuardedSharedDiskHost Guard, ManualTimeProvider GuardTime) NewGuard()
    {
        var pending = new PendingSharedAttaches(_f.Time);
        _f.Time.Advance(PendingSharedAttaches.PendingFor);
        var guardTime = new ManualTimeProvider(_f.Time.GetUtcNow()) { ControlsTimers = true };
        return (pending, new GuardedSharedDiskHost(_f.SharedDisks, _f.RootState, Timeout, guardTime, new ListLogger<GuardedSharedDiskHost>(), pending), guardTime);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var wait = 0; !condition() && wait < 2000; wait++)
        {
            await Task.Delay(5);
        }

        Assert.True(condition());
    }

    // ---- 1a: an attach call that ends cancelled (its job may go on) stays pending ----

    [Fact]
    public async Task AnAttachCallThatEndsCancelled_WhileItsJobContinues_StaysPendingForPendingFor()
    {
        var (pending, guard, guardTime) = NewGuard();
        _f.SharedDisks.AttachHang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _f.SharedDisks.AttachHangObservesToken = true;
        var key = _f.Key("pvc-a");

        var attach = guard.AttachSharedDiskAsync(_f.Vm.Id, _f.DiskPath("pvc-a"), CancellationToken.None);
        await WaitFor(() => guardTime.PendingTimers >= 2);
        guardTime.Advance(AttachBudget);

        // The deadline cancelled the inner call: a timeout, and the call has ended (cancelled), so nothing is running...
        Assert.True(Assert.IsType<HyperVError>((await attach).Value).TimedOut);
        await WaitFor(() => pending.RunningAttaches == 0);

        // ...but the job may still attach the disk: pending, re-armed from the call's end, until PendingFor has passed.
        Assert.False(pending.MayRelease(key, _f.Vm.Id));
        _f.Time.Advance(PendingSharedAttaches.PendingFor - TimeSpan.FromSeconds(1));
        Assert.True(pending.IsPending(key, _f.Vm.Id));
        _f.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(pending.MayRelease(key, _f.Vm.Id));
    }

    [Theory]
    [InlineData("attached", false)]
    [InlineData("noFreeSlot", false)]
    [InlineData("hyperVError", false)]
    [InlineData("timedOut", true)]
    [InlineData("cancelled", true)]
    [InlineData("faulted", true)]
    public void AnEntry_IsRemovedOnlyOnADefiniteAnswer(string end, bool stillPending)
    {
        var pending = new PendingSharedAttaches(_f.Time);
        _f.Time.Advance(PendingSharedAttaches.PendingFor);
        var key = _f.Key("pvc-a");
        var call = new TaskCompletionSource<DiskAttachResult>();
        pending.Add(key, _f.Vm.Id, call.Task);
        Assert.Equal(1, pending.RunningAttaches);

        _f.Time.Advance(TimeSpan.FromMinutes(10));
        switch (end)
        {
            case "attached": call.SetResult(FakeHyperVHost.Disk(_f.DiskPath("pvc-a"))); break;
            case "noFreeSlot": call.SetResult(new NoFreeScsiSlot(1, 64)); break;
            case "hyperVError": call.SetResult(new HyperVError("refused (test)")); break;
            case "timedOut": call.SetResult(HyperVError.Timeout("job wait (test)")); break;
            case "cancelled": call.SetCanceled(); break;
            default: call.SetException(new InvalidOperationException("test")); break;
        }

        Assert.Equal(0, pending.RunningAttaches);

        // A re-armed entry counts from the call's end, not from when it was added.
        _f.Time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(stillPending, pending.IsPending(key, _f.Vm.Id));
    }

    // ---- 1b: a caller-cancelled attach is recorded ----

    [Fact]
    public async Task ACallerCancelledAttach_IsRecordedAsPending_UntilTheCallEnds()
    {
        var (pending, guard, _) = NewGuard();
        _f.SharedDisks.AttachHang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = _f.Key("pvc-a");
        using var cancel = new CancellationTokenSource();

        var attach = guard.AttachSharedDiskAsync(_f.Vm.Id, _f.DiskPath("pvc-a"), cancel.Token);
        await WaitFor(() => _f.SharedDisks.Calls.Contains($"attach {_f.Vm.Id}"));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attach);

        Assert.True(pending.IsPending(key, _f.Vm.Id));
        Assert.Equal(1, pending.RunningAttaches);
        Assert.False(pending.MayRelease(_f.Key("pvc-b"), _f.Vm.Id));

        // Hyper-V completes it: a definite answer, so the entry goes.
        _f.SharedDisks.AttachHang.SetResult();
        await WaitFor(() => pending.RunningAttaches == 0);
        Assert.True(pending.MayRelease(key, _f.Vm.Id));
        Assert.Single(_f.HyperV.Get(_f.Vm.Id).Disks);
    }

    // ---- 2: a breaker refusal records nothing; only stuck attach calls block releases ----

    [Fact]
    public async Task ABreakerRefusal_RecordsNothing()
    {
        var (pending, guard, guardTime) = NewGuard();
        _f.SharedDisks.AttachHang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var other = _f.AddVm("node-2");
        var third = _f.AddVm("node-3");

        // One abandoned attach, then a probe that hangs too: a third call is refused at once without reaching Hyper-V.
        var first = guard.AttachSharedDiskAsync(_f.Vm.Id, _f.DiskPath("pvc-a"), CancellationToken.None);
        await WaitFor(() => guardTime.PendingTimers >= 2);
        guardTime.Advance(AttachBudget);
        Assert.True(Assert.IsType<HyperVError>((await first).Value).TimedOut);
        var probe = guard.AttachSharedDiskAsync(other.Id, _f.DiskPath("pvc-b"), CancellationToken.None);
        await WaitFor(() => _f.SharedDisks.Calls.Contains($"attach {other.Id}"));

        var refused = await guard.AttachSharedDiskAsync(third.Id, _f.DiskPath("pvc-c"), CancellationToken.None);
        Assert.True(Assert.IsType<HyperVError>(refused.Value).TimedOut);
        Assert.DoesNotContain($"attach {third.Id}", _f.SharedDisks.Calls);
        Assert.False(pending.IsPending(_f.Key("pvc-c"), third.Id));

        _f.SharedDisks.AttachHang.SetResult();
        await probe;
        await WaitFor(() => pending.RunningAttaches == 0);
    }

    [Fact]
    public async Task AStuckNonAttachCall_DoesNotBlockReleases()
    {
        var (pending, guard, guardTime) = NewGuard();
        _f.SharedDisks.InfoHang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var info = guard.GetVhdSetInfoAsync(_f.DiskPath("pvc-a"), CancellationToken.None);
        await WaitFor(() => guardTime.PendingTimers >= 2);
        guardTime.Advance(AttachBudget);
        Assert.True(Assert.IsType<HyperVError>((await info).Value).TimedOut);

        Assert.Equal(1, guard.StuckCalls);
        Assert.True(pending.MayRelease(_f.Key("pvc-a"), _f.Vm.Id));
        _f.SharedDisks.InfoHang.SetResult();
    }

    // ---- 1c: after an agent start, no lease this host wrote is released in the first window ----

    [Fact]
    public async Task AfterAStart_TheReconcilerKeepsThisHostsHolderLeases_ForPendingFor()
    {
        var pending = new PendingSharedAttaches(_f.Time);
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Holders.TryAcquireAsync(_f.Key("pvc-a"), _f.Vm.Id, "node-1", default);
        var log = new ListLogger<SharedVolumeReconciler>();
        using var reconciler = _f.NewReconciler(log, pending: pending);

        // The VM is listed without the disk (an attach from before the restart may still complete): kept.
        await reconciler.RunCycleAsync(default);
        Assert.NotNull(await LeaseOf("pvc-a", _f.Vm.Id));
        Assert.True(pending.IsPending(_f.Key("pvc-a"), _f.Vm.Id));
        Assert.Single(log.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("after the agent start", StringComparison.Ordinal));

        _f.Time.Advance(PendingSharedAttaches.PendingFor - TimeSpan.FromSeconds(1));
        await reconciler.RunCycleAsync(default);
        Assert.NotNull(await LeaseOf("pvc-a", _f.Vm.Id));

        _f.Time.Advance(TimeSpan.FromSeconds(1));
        await reconciler.RunCycleAsync(default);
        Assert.Null(await LeaseOf("pvc-a", _f.Vm.Id));
    }

    [Fact]
    public void TheStartupSeed_IsANoOpOnceItsWindowHasPassed()
    {
        var pending = new PendingSharedAttaches(_f.Time);
        _f.Time.Advance(PendingSharedAttaches.PendingFor);
        Assert.False(pending.InStartupWindow);
        pending.SeedAfterStart([(_f.Key("pvc-a"), _f.Vm.Id)]);
        Assert.True(pending.MayRelease(_f.Key("pvc-a"), _f.Vm.Id));
    }

    // ---- 5: a failed _shared stat after a restart seeds the hold set from the lease files ----

    [Fact]
    public async Task Reconciler_AFailedSharedStatAfterAStart_RenewsThisHostsLeasesFromTheFiles()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Attach("pvc-a");
        using var reconciler = new SharedVolumeReconciler(
            Opt.Of(_f.ReconcilerOptions), Opt.Of(_f.LeaseOptions), _f.SharedOptions, _f.RootState, _f.ClusterConfig, _f.Listing, _f.SharedDisks, _f.Holders,
            _f.SharedLocks, TestPools.Catalog(_f.Pools, _f.ReconcilerOptions), _f.ClusterSettings, _f.ClusterVms, new SharedVolumeInventory(), _f.Time, new ListLogger<SharedVolumeReconciler>())
        {
            SharedFolderStat = _ => new VolumeFileStatFailed("CSV paused (test)"),
        };

        _f.Time.Advance(TimeSpan.FromSeconds(35));
        await reconciler.RunCycleAsync(default);

        Assert.Equal(_f.Time.GetUtcNow(), (await LeaseOf("pvc-a", _f.Vm.Id))!.RenewedUtc);
    }

    // ---- 3: every create-path record write keeps earlier members ----

    [Fact]
    public async Task Create_ARetryKeepsTheMembersAnEarlierAttemptRecorded()
    {
        const string Earlier = "disk_11111111-2222-3333-4444-555555555555.avhdx";
        await _f.InventoryAsync();
        _f.SharedDisks.Validate = _ => new HyperVError("validation call failed (test)");
        Assert.Equal(ErrorCode.HyperVError, CodeOf(await _f.Create("pvc-a")));
        var creating = _f.Record("pvc-a")!;
        var member = Assert.Single(creating.Members);
        File.WriteAllBytes(SharedVolumeFiles.RecordPath(_f.Root, _f.Key("pvc-a")), SharedFileStore.Serialize(creating with { Members = [Earlier, member] }));

        _f.SharedDisks.Validate = _ => new SharedStorageSupported();
        Assert.True(Assert.IsType<SharedVolumeResponse>((await _f.Create("pvc-a")).Value).Created);
        var ready = _f.Record("pvc-a")!;
        Assert.True(ready.IsReady);
        Assert.Equal([member, Earlier], ready.Members);
    }

    // ---- 6: inside the skew margin the caller's own expired claim isn't reported as ours ----

    [Fact]
    public void WireClaim_TheCallersOwnExpiredClaim_IsNotOurs_InsideTheMargin()
    {
        var vm = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var record = new SharedVolumeRecord
        {
            Pool = "_default", Name = "pvc-a", Kind = SharedRecordKind.Ocfs2, SizeBytes = 1L << 30, Members = [], Slots = 8, CreatedUtc = now,
            AgentVersion = "test", State = SharedRecordState.Ready,
        };
        var claimed = SharedFormatClaims.DecideAtAttach(record, vm, now).Record;
        Assert.True(SharedFormatClaims.WireClaim(claimed, vm, now.AddMinutes(19))!.Ours);

        var insideMargin = now + SharedFormatClaims.ClaimLifetime + TimeSpan.FromMinutes(1);
        var again = SharedFormatClaims.DecideAtAttach(claimed, vm, insideMargin);
        Assert.False(again.Changed);
        var wire = SharedFormatClaims.WireClaim(again.Record, vm, insideMargin)!;
        Assert.False(wire.Ours);
        Assert.Null(wire.Uuid);
        Assert.IsType<FormatRefused>(SharedFormatClaims.Apply(again.Record, vm, wire.Generation, SharedFormatAction.Renew, null, false, insideMargin).Value);
    }

    // ---- 7: node hostnames and names are [A-Za-z0-9._-] ----

    [Theory]
    [InlineData("k8s-0.example", "node_0", true)]
    [InlineData("k8s 0", "node0", false)]
    [InlineData("k8s-0", "node/0", false)]
    [InlineData("k8s-0", "nöde0", false)]
    [InlineData("k8s\t0", "node0", false)]
    [InlineData("k8s-0", "node:0", false)]
    public void ClusterRecord_NodeHostnameAndName_AreLimitedToSafeCharacters(string hostname, string nodeName, bool valid)
    {
        var record = new SharedClusterRecord
        {
            ClusterName = "hvocfs2", Port = 7777, DeadThreshold = 61, IdleTimeoutMs = 60000, KeepaliveDelayMs = 2000, ReconnectDelayMs = 2000,
            FenceMethod = SharedFenceMethod.Reset, Generation = 1, NextNodeNumber = 1, Nodes = [new SharedClusterNode(hostname, nodeName, Guid.NewGuid(), "10.0.0.10", 0)],
        };
        var problem = SharedClusterRecordRules.Shape(record);
        Assert.Equal(valid, problem is null);
        if (!valid)
        {
            Assert.Contains("[A-Za-z0-9._-]", problem, StringComparison.Ordinal);
        }
    }

    // ---- 8: one PendingSharedAttaches for the service, the reconciler and the guard ----

    [Fact]
    public void DI_TheServiceTheReconcilerAndTheGuard_ShareOnePendingAttachesSingleton()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        AgentHost.AddAgentServices(services, new SettingsLoaded("agent.json", FileExists: true, AgentSettings.Defaults()));
        using var provider = services.BuildServiceProvider();

        var pending = provider.GetRequiredService<PendingSharedAttaches>();
        Assert.Same(pending, provider.GetRequiredService<SharedVolumeService>().PendingAttaches);
        Assert.Same(pending, Assert.IsType<GuardedSharedDiskHost>(provider.GetRequiredService<ISharedDiskHost>()).PendingAttaches);

        // The hosted service is activated from its descriptor the same way (resolving every IHostedService here would need
        // the host's lifetime services).
        Assert.Contains(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(SharedVolumeReconciler));
        using var reconciler = ActivatorUtilities.CreateInstance<SharedVolumeReconciler>(provider);
        Assert.Same(pending, reconciler.PendingAttaches);
    }
}
