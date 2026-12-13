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
/// Plan 06 in the reconciler: Saved VMs pin their leases, transitional VMs keep theirs, and a host that can't list its
/// VMs (failed, timed out or hung listing; a restart while VMMS is stuck) only holds what it last held.
/// </summary>
public sealed class HoldAndPinReconcilerTests : IDisposable
{
    private static readonly HostIdentity ThisHost = new("hv01", "hv01.example.test");
    private static readonly HostIdentity OtherHost = new("hv02", "hv02.example.test");

    private readonly TempDirectory _root = new();
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero)) { ControlsTimers = true };
    private readonly FakeHyperVHost _hyperV = new();
    private readonly VolumeInventory _inventory = new();
    private readonly ListLogger<VolumeReconciler> _log = new();
    private readonly LeasesOptions _leaseOptions = new() { TtlSeconds = 120, RenewIntervalSeconds = 30 };
    private readonly ReconcilerOptions _options = new() { IntervalSeconds = 10 };
    private readonly FakeRootState _rootState;
    private readonly LeaseStore _leases;
    private readonly LeaseStore _otherHostLeases;
    private readonly PoolFolders _poolFolders;
    private readonly VolumeLocks _volumeLocks = new();
    private readonly List<VolumeReconciler> _reconcilers = [];

    public HoldAndPinReconcilerTests()
    {
        File.WriteAllText(VhdRootMarker.PathFor(_root.Path), "");
        _rootState = new FakeRootState(_root.Path);
        _leases = new LeaseStore(_rootState, Opt.Of(_leaseOptions), ThisHost, _time, new ListLogger<LeaseStore>());
        _otherHostLeases = new LeaseStore(_rootState, Opt.Of(_leaseOptions), OtherHost, _time, new ListLogger<LeaseStore>());
        _poolFolders = new PoolFolders(_rootState, new PlainPoolFolderCreator(), TestKeys.Store(), new ListLogger<PoolFolders>());
        Reconciler = NewReconciler(_hyperV);
    }

    public void Dispose()
    {
        foreach (var reconciler in _reconcilers)
        {
            reconciler.Dispose();
        }

        _root.Dispose();
    }

    private LeaseHoldState HoldState { get; } = new();

    private VolumeReconciler Reconciler { get; set; }

    private VolumeReconciler NewReconciler(IHyperVHost hyperV, LeaseHoldState? holds = null)
    {
        var reconciler = new VolumeReconciler(
            Opt.Of(_options), Opt.Of(_leaseOptions), _rootState, hyperV, _leases, _volumeLocks, _inventory,
            TestPools.Catalog(new PoolsOptions(), _options), _poolFolders, TestCluster.Configured, _time, _log, holds ?? HoldState, ThisHost)
        {
            VolumeLockWait = TimeSpan.Zero,
        };
        _reconcilers.Add(reconciler);
        return reconciler;
    }

    private Task Cycle() => Reconciler.RunCycleAsync(CancellationToken.None);

    private VolumeKey NewVolume(string? name = null)
    {
        var key = new VolumeKey(PoolNames.DefaultFolder, name ?? $"pvc-{Guid.NewGuid():N}"[..20]);
        Directory.CreateDirectory(_root.Combine(key.Pool));
        File.WriteAllBytes(VolumeFiles.DiskPath(_root.Path, key), new byte[3]);
        return key;
    }

    private AttachedVirtualDisk DiskFor(VolumeKey volume, int location = 1) => FakeHyperVHost.Disk(VolumeFiles.DiskPath(_root.Path, volume), 0, location);

    private async Task<Lease> LeaseOf(VolumeKey volume) => Assert.IsType<LeaseFound>((await _leases.ReadAsync(volume, CancellationToken.None)).Value).Lease;

    private async Task<LeaseReadResult> ReadLease(VolumeKey volume) => await _leases.ReadAsync(volume, CancellationToken.None);

    private IEnumerable<LogEntry> Logged(LogLevel level) => _log.Entries.Where(e => e.Level == level);

    private static bool Says(LogEntry entry, string text) => entry.Message.Contains(text, StringComparison.Ordinal);

    // ---- Saved VMs pin their leases ----

    [Fact]
    public async Task SavedVm_PinsItsLease_NoExpiry_AndLogsIt()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        await Cycle();
        Assert.False((await LeaseOf(volume)).IsPinned);

        _hyperV.SetState(vm.Id, VmState.Saved);
        await Cycle();

        var lease = await LeaseOf(volume);
        Assert.True(lease.IsPinned);
        Assert.Equal(PinReasons.VmSaved, lease.PinnedReason);
        Assert.Equal("hv01", lease.HostName);
        Assert.Contains(Logged(LogLevel.Information), e => Says(e, "is saved: pinned the lease"));
        Assert.Empty(_hyperV.Removed);

        // A day later (agent stopped, VMMS stuck, whatever): still held.
        _time.Advance(TimeSpan.FromDays(1));
        Assert.False((await LeaseOf(volume)).IsExpired(_time.GetUtcNow()));
    }

    [Fact]
    public async Task SavedVm_RefreshesItsPinnedLease_EveryRenewInterval()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        _hyperV.SetState(vm.Id, VmState.Saved);
        await Cycle();
        var first = await LeaseOf(volume);

        _time.Advance(TimeSpan.FromSeconds(10));
        await Cycle();
        Assert.Equal(first.RenewedUtc, (await LeaseOf(volume)).RenewedUtc);

        _time.Advance(TimeSpan.FromSeconds(25));
        await Cycle();
        var refreshed = await LeaseOf(volume);
        Assert.Equal(_time.GetUtcNow(), refreshed.RenewedUtc);
        Assert.True(refreshed.IsPinned);
        Assert.Equal(first.PinnedUtc, refreshed.PinnedUtc);
    }

    [Theory]
    [InlineData(VmState.Running)]
    [InlineData(VmState.Paused)]
    public async Task SavedThenResumed_LeaseBackToTheNormalTtl(VmState resumed)
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Saved, DiskFor(volume));
        _hyperV.SetState(vm.Id, VmState.Saved);
        await Cycle();
        Assert.True((await LeaseOf(volume)).IsPinned);

        _hyperV.SetState(vm.Id, resumed);
        await Cycle();

        var lease = await LeaseOf(volume);
        Assert.False(lease.IsPinned);
        Assert.Null(lease.PinnedReason);
        Assert.Equal(_time.GetUtcNow() + _leaseOptions.Ttl, lease.ExpiresUtc);
        Assert.Contains(Logged(LogLevel.Information), e => Says(e, "back to the normal TTL"));
    }

    [Fact]
    public async Task RunningVm_LeaseLapsedWhileTheAgentWasStopped_RenewedAndTheLapseLogged()
    {
        var volume = NewVolume();
        _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        await Cycle();
        var before = await LeaseOf(volume);

        // The agent is stopped for 150 s, longer than the 120 s TTL; a new agent starts and runs its first cycle.
        _time.Advance(TimeSpan.FromSeconds(150));
        Reconciler = NewReconciler(_hyperV);
        await Cycle();

        var lease = await LeaseOf(volume);
        Assert.Equal(before.Generation, lease.Generation);
        Assert.Equal(_time.GetUtcNow() + _leaseOptions.Ttl, lease.ExpiresUtc);
        var line = Assert.Single(Logged(LogLevel.Information), e => Says(e, "which had lapsed for"));
        Assert.True(Says(line, "lapsed for 30 s"), line.Message);
        Assert.True(Says(line, "by host hv01"), line.Message);
    }

    [Fact]
    public async Task RunningVm_OrdinaryRenewal_NotLoggedAtInformation()
    {
        var volume = NewVolume();
        _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        await Cycle();

        _time.Advance(TimeSpan.FromSeconds(35));
        await Cycle();

        Assert.Equal(_time.GetUtcNow(), (await LeaseOf(volume)).RenewedUtc);
        Assert.DoesNotContain(Logged(LogLevel.Information), e => Says(e, "lapsed"));
        Assert.Contains(Logged(LogLevel.Debug), e => Says(e, "Renewed the lease on volume"));
    }

    [Fact]
    public async Task SavedThenTurnedOff_DetachesAndReleases()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        _hyperV.SetState(vm.Id, VmState.Saved);
        await Cycle();

        _hyperV.SetState(vm.Id, VmState.Off);
        await Cycle();

        Assert.Single(_hyperV.Removed);
        Assert.IsType<NoLease>((await ReadLease(volume)).Value);
    }

    [Fact]
    public async Task SavedVm_WhoseLeaseHadLapsed_IsPinnedAnyway_WithAnError()
    {
        var volume = NewVolume();
        await _otherHostLeases.TryAcquireAsync(volume, Guid.NewGuid(), "node-elsewhere", CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(5));
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        _hyperV.SetState(vm.Id, VmState.Saved);

        await Cycle();

        var lease = await LeaseOf(volume);
        Assert.Equal(vm.Id, lease.OwnerVmId);
        Assert.True(lease.IsPinned);
        Assert.Contains(Logged(LogLevel.Error), e => Says(e, "was saved while its lease") && Says(e, "node-elsewhere"));
    }

    [Fact]
    public async Task SavedVmMovedHere_IsRepinnedWithThisHostName()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        _hyperV.SetState(vm.Id, VmState.Saved);
        await _otherHostLeases.PinAsync(volume, vm.Id, "node-1", PinReasons.VmSaved, CancellationToken.None);

        await Cycle();

        var lease = await LeaseOf(volume);
        Assert.Equal("hv01", lease.HostName);
        Assert.True(lease.IsPinned);
        Assert.DoesNotContain(Logged(LogLevel.Error), e => Says(e, "was saved while"));
        Assert.Single(Logged(LogLevel.Information), e => Says(e, "is saved and now on this host: took over the lease") && Says(e, "from host hv02") && Says(e, "kept it pinned"));
    }

    [Fact]
    public async Task SavedVm_NotOnTheAllowList_IsNeverPinned_AndTheWarningSaysSo()
    {
        _options.AllowedVmNamePatterns = ["k8s-*"];
        var volume = NewVolume();
        var vm = _hyperV.AddVm("other-vm", VmState.Running, DiskFor(volume));
        _hyperV.SetState(vm.Id, VmState.Saved);

        await Cycle();

        Assert.IsType<NoLease>((await ReadLease(volume)).Value);
        Assert.Contains(Logged(LogLevel.Warning), e => Says(e, "NOT pinned"));
    }

    // ---- Transitional VMs keep their own lease (B1) ----

    [Fact]
    public async Task SaveLongerThanTheTtl_KeepsTheLeaseLive_ThenSavedPinsIt()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        await Cycle();

        _hyperV.SetState(vm.Id, VmState.Transitioning); // Saving (32773)
        for (var i = 0; i < 30; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            await Cycle();
        }

        var during = await LeaseOf(volume);
        Assert.False(during.IsExpired(_time.GetUtcNow()));
        Assert.False(during.IsPinned);
        Assert.Equal(vm.Id, during.OwnerVmId);

        _hyperV.SetState(vm.Id, VmState.Saved);
        await Cycle();
        Assert.True((await LeaseOf(volume)).IsPinned);
    }

    [Fact]
    public async Task TransitionalVm_KeepsAPinnedLeasePinned()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        _hyperV.SetState(vm.Id, VmState.Saved);
        await Cycle();

        _hyperV.SetState(vm.Id, VmState.Transitioning); // resuming
        _time.Advance(TimeSpan.FromMinutes(1));
        await Cycle();

        var lease = await LeaseOf(volume);
        Assert.True(lease.IsPinned);
        Assert.Equal(_time.GetUtcNow(), lease.RenewedUtc);
    }

    [Fact]
    public async Task TransitionalVm_NeverAcquires_NorTakesAnotherHostsLease()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        _hyperV.SetState(vm.Id, VmState.Transitioning);
        await _otherHostLeases.TryAcquireAsync(volume, vm.Id, "node-1", CancellationToken.None); // a migration in progress
        var before = await LeaseOf(volume);
        _time.Advance(TimeSpan.FromSeconds(40));

        await Cycle();

        Assert.Equal(before, await LeaseOf(volume));
    }

    // ---- Pinned leases nothing frees automatically (S8) ----

    [Fact]
    public async Task PinnedLease_WhoseOwnerLeftThisHost_IsKept_WithAWarningNamingReleaseLease()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        _hyperV.SetState(vm.Id, VmState.Saved);
        await Cycle();

        _hyperV.RemoveVm(vm.Id);
        await Cycle();
        Assert.DoesNotContain(Logged(LogLevel.Warning), e => Says(e, "no other host has taken the lease over"));

        _time.Advance(VolumeReconciler.PinnedOwnerGoneGrace);
        await Cycle();
        _time.Advance(TimeSpan.FromDays(3));
        await Cycle();

        Assert.True((await LeaseOf(volume)).IsPinned);
        Assert.Single(Logged(LogLevel.Warning), e => Says(e, "no other host has taken the lease over") && Says(e, "volume release-lease"));
    }

    [Fact]
    public async Task PinnedLease_WhoseSavedVmQuickMigrated_IsNotWarnedAbout_OnceTheNewHostTakesItOver()
    {
        // Test cluster, 2026-12-13: the source warned 0.1 s before the destination re-pinned the lease.
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        _hyperV.SetState(vm.Id, VmState.Saved);
        await Cycle();

        _hyperV.RemoveVm(vm.Id);
        await Cycle();
        _time.Advance(TimeSpan.FromSeconds(30));
        await Cycle();
        await _otherHostLeases.PinAsync(volume, vm.Id, "node-1", PinReasons.VmSaved, CancellationToken.None); // the destination
        _time.Advance(TimeSpan.FromMinutes(10));
        await Cycle();

        Assert.DoesNotContain(Logged(LogLevel.Warning), e => Says(e, "no other host has taken the lease over"));
        Assert.Equal("hv02", (await LeaseOf(volume)).HostName);
    }

    [Fact]
    public async Task PinnedLease_OwnerBackOnThisHost_StartsTheGraceAgain_WhenItLeavesLater()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        _hyperV.SetState(vm.Id, VmState.Saved);
        await Cycle();

        _hyperV.RemoveVm(vm.Id);
        await Cycle();
        _time.Advance(TimeSpan.FromMinutes(1));
        _hyperV.RestoreVm(vm with { State = VmState.Saved });
        await Cycle();
        _hyperV.RemoveVm(vm.Id);
        _time.Advance(TimeSpan.FromMinutes(1.5));
        await Cycle();

        Assert.DoesNotContain(Logged(LogLevel.Warning), e => Says(e, "no other host has taken the lease over"));
    }

    [Fact]
    public async Task PinnedLease_OfAnotherHost_WhoseOwnerIsntHere_IsNotWarnedAbout()
    {
        var volume = NewVolume();
        await _otherHostLeases.PinAsync(volume, Guid.NewGuid(), "node-2", PinReasons.VmSaved, CancellationToken.None);

        await Cycle();

        Assert.DoesNotContain(Logged(LogLevel.Warning), e => Says(e, "no longer on this host"));
        Assert.True((await LeaseOf(volume)).IsPinned);
    }

    [Fact]
    public async Task PinnedLease_OwnerStillSavedButDiskNotListed_IsKept_WithAWarning()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        _hyperV.SetState(vm.Id, VmState.Saved);
        await Cycle();

        _hyperV.SetDisks(vm.Id);
        await Cycle();

        Assert.True((await LeaseOf(volume)).IsPinned);
        Assert.Contains(Logged(LogLevel.Warning), e => Says(e, "doesn't list the disk"));
    }

    [Fact]
    public async Task OrphanPinnedLease_IsNeverRemoved()
    {
        var volume = new VolumeKey(PoolNames.DefaultFolder, "pvc-orphan");
        Directory.CreateDirectory(_root.Combine(volume.Pool));
        await _otherHostLeases.PinAsync(volume, Guid.NewGuid(), "node-2", PinReasons.VmSaved, CancellationToken.None);
        _time.Advance(TimeSpan.FromDays(30));

        await Cycle();

        Assert.True((await LeaseOf(volume)).IsPinned);
    }

    [Fact]
    public async Task InconsistentPinFields_GetAWarning_NotCorruption()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        await Cycle();
        var path = VolumeFiles.LeasePath(_root.Path, volume);
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"agentVersion\"", "\"pinnedReason\": \"vmSaved\", \"agentVersion\"", StringComparison.Ordinal));

        await Cycle();

        Assert.Contains(Logged(LogLevel.Warning), e => Says(e, "the expiry decides"));
        Assert.Equal(vm.Id, (await LeaseOf(volume)).OwnerVmId);
    }

    // ---- Hold-only when Hyper-V can't be listed ----

    [Fact]
    public async Task ListingFails_RenewsExactlyTheLastGoodSet_AndChangesNothingElse()
    {
        var held = NewVolume("pvc-held");
        var saved = NewVolume("pvc-saved");
        var unleased = NewVolume("pvc-new");
        var orphan = new VolumeKey(PoolNames.DefaultFolder, "pvc-orphan");
        var running = _hyperV.AddVm("node-1", VmState.Running, DiskFor(held));
        var savedVm = _hyperV.AddVm("node-2", VmState.Running, DiskFor(saved));
        _hyperV.SetState(savedVm.Id, VmState.Saved);
        await _otherHostLeases.TryAcquireAsync(orphan, Guid.NewGuid(), "gone", CancellationToken.None); // no .vhdx: expires in 2 min
        await Cycle();
        var savedLease = await LeaseOf(saved);

        // Then Hyper-V stops answering, for 3 minutes of cycles; the orphan lease expires meanwhile.
        _hyperV.QueryError = "WMI: the RPC server is unavailable";
        var before = _hyperV.VmQueries;
        for (var i = 0; i < 18; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            await Cycle();
        }

        Assert.True((await LeaseOf(orphan)).IsExpired(_time.GetUtcNow()));
        var renewed = await LeaseOf(held);
        Assert.Equal(running.Id, renewed.OwnerVmId);
        Assert.True(_time.GetUtcNow() - renewed.RenewedUtc <= _leaseOptions.RenewInterval);
        Assert.False(renewed.IsExpired(_time.GetUtcNow()));
        var stillPinned = await LeaseOf(saved);
        Assert.True(stillPinned.IsPinned);
        Assert.Equal(savedLease.PinnedUtc, stillPinned.PinnedUtc);
        Assert.IsType<NoLease>((await ReadLease(unleased)).Value);       // no acquire
        Assert.IsType<LeaseFound>((await ReadLease(orphan)).Value);      // no orphan clean-up
        Assert.Empty(_hyperV.Removed);                                   // no detach
        Assert.Equal(before + 18, _hyperV.VmQueries);
        Assert.Equal(2, HoldState.Holds!.Leases.Count);
    }

    [Fact]
    public async Task ListingFails_StopsHoldingALeaseTakenOverElsewhere()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        await Cycle();
        _hyperV.QueryError = "down";

        // The VM migrated: the destination took the lease over (same VM, other host).
        await _otherHostLeases.TryAcquireAsync(volume, vm.Id, "node-1", CancellationToken.None);
        var theirs = await LeaseOf(volume);
        _time.Advance(TimeSpan.FromSeconds(40));
        await Cycle();
        _time.Advance(TimeSpan.FromSeconds(40));
        await Cycle();

        Assert.Equal(theirs, await LeaseOf(volume));
        Assert.Empty(HoldState.Holds!.Leases);
    }

    [Fact]
    public async Task Alarm_ErrorAfterTwoFailures_WarningEvery15Minutes_InformationOnRecovery_AndTheHandshakeSaysSo()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        await Cycle();
        _hyperV.QueryError = "VMMS not responding";

        await Cycle();
        Assert.DoesNotContain(Logged(LogLevel.Error), e => Says(e, "isn't answering"));
        Assert.Null(HoldState.HyperVUnavailableSince);
        var since = _time.GetUtcNow();

        _time.Advance(TimeSpan.FromSeconds(10));
        await Cycle();
        Assert.Single(Logged(LogLevel.Error), e => Says(e, "isn't answering") && Says(e, "VMMS not responding"));
        Assert.Equal(since, HoldState.HyperVUnavailableSince);
        Assert.Equal(since, _inventory.Current!.HyperVUnavailableSince);
        var handshake = Assert.IsType<HandshakeResponse>(new HandshakeHandler(_rootState, _inventory, _poolFolders, ThisHost, TestCluster.Configured, new FakeHostSync())
            .Handle(new HandshakeRequest(), TestCallers.Authorised(_inventory, vm.Id)).Value);
        Assert.Contains(handshake.Warnings, w => w.Code == HandshakeWarningCode.HyperVUnavailable);

        for (var i = 0; i < 6 * 15; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            await Cycle();
        }

        Assert.Single(Logged(LogLevel.Error), e => Says(e, "isn't answering"));
        Assert.Single(Logged(LogLevel.Warning), e => Says(e, "still isn't answering"));
        Assert.False((await LeaseOf(volume)).IsExpired(_time.GetUtcNow()));

        _hyperV.QueryError = null;
        await Cycle();
        Assert.Contains(Logged(LogLevel.Information), e => Says(e, "answers again"));
        Assert.Null(HoldState.HyperVUnavailableSince);
        Assert.Null(_inventory.Current!.HyperVUnavailableSince);
    }

    [Fact]
    public async Task RestartWhileHyperVIsDown_SeedsFromThisHostsLiveLeases_NeverRevivesExpiredOnes()
    {
        var live = NewVolume("pvc-live");
        var expired = NewVolume("pvc-expired");
        var elsewhere = NewVolume("pvc-elsewhere");
        await _leases.TryAcquireAsync(expired, Guid.NewGuid(), "node-old", CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(5));
        await _leases.TryAcquireAsync(live, Guid.NewGuid(), "node-1", CancellationToken.None);
        await _otherHostLeases.TryAcquireAsync(elsewhere, Guid.NewGuid(), "node-2", CancellationToken.None);
        var theirs = await LeaseOf(elsewhere);
        var old = await LeaseOf(expired);
        _hyperV.QueryError = "down";

        await Cycle();
        _time.Advance(TimeSpan.FromSeconds(40));
        await Cycle();

        Assert.True(HoldState.Holds!.Seeded);
        Assert.Equal(_time.GetUtcNow(), (await LeaseOf(live)).RenewedUtc);
        Assert.Equal(old, await LeaseOf(expired));
        Assert.Equal(theirs, await LeaseOf(elsewhere));
        Assert.Contains(Logged(LogLevel.Warning), e => Says(e, "taken from the lease files"));
    }

    [Fact]
    public async Task Recovery_RunsANormalCycleAgain()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        _hyperV.QueryError = "down";
        await Cycle();
        await Cycle();

        _hyperV.QueryError = null;
        await Cycle();

        Assert.Equal(vm.Id, (await LeaseOf(volume)).OwnerVmId);
        Assert.False(HoldState.Holds!.Seeded);
        Assert.NotNull(_inventory.Current);
    }

    // ---- Renewals don't skip changed or busy volumes (S1) ----

    [Fact]
    public async Task VolumeHeldByARequest_StillGetsItsOwnedLeaseRenewed()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        await Cycle();
        _time.Advance(TimeSpan.FromSeconds(40));

        using (await _volumeLocks.AcquireAsync(volume, CancellationToken.None))
        {
            await Cycle();
        }

        var lease = await LeaseOf(volume);
        Assert.Equal(vm.Id, lease.OwnerVmId);
        Assert.Equal(_time.GetUtcNow(), lease.RenewedUtc);
    }

    [Fact]
    public async Task VolumeChangedDuringTheCycle_StillGetsItsOwnedLeaseRenewed_ButNothingElse()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        var stale = NewVolume();
        var other = _hyperV.AddVm("node-2", VmState.Running);
        await Cycle();
        await _leases.TryAcquireAsync(stale, other.Id, "node-2", CancellationToken.None); // a request's lease, just taken
        _time.Advance(TimeSpan.FromSeconds(40));
        _hyperV.AfterNextVmQuery = () =>
        {
            _volumeLocks.MarkChanged(volume);
            _volumeLocks.MarkChanged(stale);
            return Task.CompletedTask;
        };

        await Cycle();

        Assert.Equal(_time.GetUtcNow(), (await LeaseOf(volume)).RenewedUtc);
        Assert.Equal(other.Id, (await LeaseOf(stale)).OwnerVmId); // not released this cycle (its view is stale)
        Assert.Equal(vm.Id, (await LeaseOf(volume)).OwnerVmId);
    }

    // ---- Automatic stop action (B4 (b)) ----

    [Fact]
    public async Task SaveStopAction_WarnsOncePerVm_AndTheHandshakeSaysSo()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        _hyperV.SetStopAction(vm.Id, VmAutomaticStopAction.Save);
        var shutsDown = _hyperV.AddVm("node-2", VmState.Running, DiskFor(NewVolume(), 2));
        _hyperV.SetStopAction(shutsDown.Id, VmAutomaticStopAction.ShutDown);

        await Cycle();
        await Cycle();

        Assert.Single(Logged(LogLevel.Warning), e => Says(e, "automatic stop action is Save") && Says(e, "-AutomaticStopAction ShutDown"));
        Assert.DoesNotContain(Logged(LogLevel.Warning), e => Says(e, "node-2") && Says(e, "automatic stop action"));
        var handler = new HandshakeHandler(_rootState, _inventory, _poolFolders, ThisHost, TestCluster.Configured, new FakeHostSync());
        var saving = Assert.IsType<HandshakeResponse>(handler.Handle(new HandshakeRequest(), TestCallers.Authorised(_inventory, vm.Id)).Value);
        Assert.Contains(saving.Warnings, w => w.Code == HandshakeWarningCode.VmAutomaticStopSaves && w.Message.Contains("node-1", StringComparison.Ordinal));
        var clean = Assert.IsType<HandshakeResponse>(handler.Handle(new HandshakeRequest(), TestCallers.Authorised(_inventory, shutsDown.Id)).Value);
        Assert.DoesNotContain(clean.Warnings, w => w.Code == HandshakeWarningCode.VmAutomaticStopSaves);
    }

    // ---- PRESHUTDOWN pinning (B4 (a)) ----

    [Fact]
    public async Task Preshutdown_PinsExactlyTheSaveActionVmsLeases_AndTheReconcilerNeverUnpinsThem()
    {
        var saves = NewVolume("pvc-saves");
        var shutsDown = NewVolume("pvc-shuts-down");
        var savingVm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(saves));
        _hyperV.SetStopAction(savingVm.Id, VmAutomaticStopAction.Save);
        var cleanVm = _hyperV.AddVm("node-2", VmState.Running, DiskFor(shutsDown, 2));
        _hyperV.SetStopAction(cleanVm.Id, VmAutomaticStopAction.ShutDown);
        await Cycle();
        var pinnerLog = new ListLogger<ShutdownLeasePinner>();
        var pinner = new ShutdownLeasePinner(HoldState, _leases, _volumeLocks, _time, pinnerLog);

        Assert.Equal(1, await pinner.PinForShutdownAsync());

        var pinned = await LeaseOf(saves);
        Assert.True(pinned.IsPinned);
        Assert.Equal(PinReasons.HostShutdownSave, pinned.PinnedReason);
        Assert.False((await LeaseOf(shutsDown)).IsPinned);

        // VMMS hasn't saved it yet (still Running): the next cycle must not unpin it.
        _time.Advance(TimeSpan.FromSeconds(40));
        await Cycle();
        Assert.True((await LeaseOf(saves)).IsPinned);

        // Then VMMS saves it: it stays pinned, now as vmSaved.
        _hyperV.SetState(savingVm.Id, VmState.Saved);
        await Cycle();
        Assert.Equal(PinReasons.VmSaved, (await LeaseOf(saves)).PinnedReason);
    }

    [Fact]
    public async Task AfterTheReboot_ANewAgentUnpinsAHostShutdownPin_WhenTheVmRuns()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        await _leases.PinAsync(volume, vm.Id, "node-1", PinReasons.HostShutdownSave, CancellationToken.None);

        await Cycle();

        Assert.False((await LeaseOf(volume)).IsPinned);
    }

    [Fact]
    public async Task Preshutdown_BeforeAnyGoodListing_PinsNothing_AndSaysSo()
    {
        var log = new ListLogger<ShutdownLeasePinner>();
        var pinner = new ShutdownLeasePinner(new LeaseHoldState(), _leases, _volumeLocks, _time, log);

        Assert.Equal(0, await pinner.PinForShutdownAsync());
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && Says(e, "no leases are pinned"));
    }
}
