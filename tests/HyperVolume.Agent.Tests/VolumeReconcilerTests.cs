using HyperVolume.Agent.Cluster;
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

public sealed class VolumeReconcilerTests : IDisposable
{
    private const string DefaultPool = PoolNames.DefaultFolder;

    private readonly TempDirectory _root = new();
    private readonly ManualTimeProvider _time = ManualTimeProvider.AtDefaultStart();
    private readonly FakeHyperVHost _hyperV = new();
    private readonly VolumeInventory _inventory = new();
    private readonly ListLogger<VolumeReconciler> _log = new();
    private readonly LeasesOptions _leaseOptions = new() { TtlSeconds = 120, RenewIntervalSeconds = 30 };
    private readonly ReconcilerOptions _options = new() { IntervalSeconds = 10 };
    private readonly PoolsOptions _pools = new();
    private readonly PlainPoolFolderCreator _folderCreator = new();
    private readonly FakeRootState _rootState;
    private readonly LeaseStore _leases;
    private readonly FaultyLeaseStore _faulty;
    private readonly PoolFolders _poolFolders;
    private VolumeReconciler? _reconciler;

    public VolumeReconcilerTests()
    {
        File.WriteAllText(VhdRootMarker.PathFor(_root.Path), "");
        _rootState = new FakeRootState(_root.Path);
        _leases = new LeaseStore(_rootState, Opt.Of(_leaseOptions), new HostIdentity(), _time, new ListLogger<LeaseStore>());
        _faulty = new FaultyLeaseStore(_leases);
        _poolFolders = new PoolFolders(_rootState, _folderCreator, TestKeys.Store(), new ListLogger<PoolFolders>());
    }

    public void Dispose()
    {
        _reconciler?.Dispose();
        _root.Dispose();
    }

    private VolumeReconciler Reconciler => _reconciler ??= new VolumeReconciler(
        Opt.Of(_options), Opt.Of(_leaseOptions), _rootState, _hyperV, _faulty, new VolumeLocks(), _inventory,
        TestPools.Catalog(_pools, _options), _poolFolders, TestCluster.Configured, _time, _log);

    private HandshakeHandler Handshake => new(_rootState, _inventory, _poolFolders, new HostIdentity(), TestCluster.Configured, new FakeHostSync());

    private Task Cycle() => Reconciler.RunCycleAsync(CancellationToken.None);

    private VolumeKey NewVolume(string pool = DefaultPool, string? name = null, int sizeBytes = 3)
    {
        var key = new VolumeKey(pool, name ?? $"pvc-{Guid.NewGuid()}");
        Directory.CreateDirectory(_root.Combine(pool));
        File.WriteAllBytes(VolumeFiles.DiskPath(_root.Path, key), new byte[sizeBytes]);
        return key;
    }

    private static VolumeKey Key(string name, string pool = DefaultPool) => new(pool, name);

    private AttachedVirtualDisk DiskFor(VolumeKey volume, int location = 1) => FakeHyperVHost.Disk(VolumeFiles.DiskPath(_root.Path, volume), 0, location);

    private async Task<LeaseReadResult> ReadLease(VolumeKey volume) => await _leases.ReadAsync(volume, CancellationToken.None);

    private async Task<Lease> LeaseOf(VolumeKey volume) => Assert.IsType<LeaseFound>((await ReadLease(volume)).Value).Lease;

    private async Task<Lease> GiveLease(VolumeKey volume, Guid vmId, string name = "other-vm")
    {
        Directory.CreateDirectory(_root.Combine(volume.Pool));
        return Assert.IsType<LeaseAcquired>((await _leases.TryAcquireAsync(volume, vmId, name, CancellationToken.None)).Value).Lease;
    }

    private IEnumerable<LogEntry> Logged(LogLevel level) => _log.Entries.Where(e => e.Level == level);

    private static string Tag(string pool) => $"Kubernetes node\nhypervolume:pool={pool}";

    // ---- Lease rules (unchanged behaviour, now per pool folder) ----

    [Fact]
    public async Task RunningVmWithDiskAndNoLease_AcquiresLease()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));

        await Cycle();

        var lease = await LeaseOf(volume);
        Assert.Equal(vm.Id, lease.OwnerVmId);
        Assert.Equal("node-1", lease.OwnerVmName);
        Assert.Equal(volume.Name, lease.VolumeId);
        Assert.Equal(DefaultPool, lease.Pool);
        Assert.Contains(Logged(LogLevel.Information), e => e.Message.Contains("Acquired", StringComparison.Ordinal) && e.Message.Contains(volume.ToString(), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(VmState.Paused)]
    [InlineData(VmState.Saved)]
    public async Task PausedOrSavedVm_CountsAsNotOff(VmState state)
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", state, DiskFor(volume));

        await Cycle();

        Assert.Equal(vm.Id, (await LeaseOf(volume)).OwnerVmId);
        Assert.Empty(_hyperV.Removed);
    }

    [Fact]
    public async Task Lease_IsRenewedOnlyWhenDue()
    {
        var volume = NewVolume();
        _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        await Cycle();
        var first = await LeaseOf(volume);

        _time.Advance(TimeSpan.FromSeconds(20));
        await Cycle();
        Assert.Equal(first.RenewedUtc, (await LeaseOf(volume)).RenewedUtc);

        _time.Advance(TimeSpan.FromSeconds(10));
        await Cycle();
        var renewed = await LeaseOf(volume);
        Assert.Equal(_time.GetUtcNow(), renewed.RenewedUtc);
        Assert.Equal(_time.GetUtcNow() + _leaseOptions.Ttl, renewed.ExpiresUtc);
        Assert.Equal(first.Generation, renewed.Generation);
    }

    [Fact]
    public async Task RunningVm_TakesOverExpiredLeaseOfAnotherVm()
    {
        var volume = NewVolume();
        await GiveLease(volume, Guid.NewGuid());
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        _time.Advance(_leaseOptions.Ttl);

        await Cycle();

        var lease = await LeaseOf(volume);
        Assert.Equal(vm.Id, lease.OwnerVmId);
        Assert.Equal(2, lease.Generation);
    }

    [Fact]
    public async Task OffVmWithDisk_RemovesDiskAndReleasesOwnLease()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Off, DiskFor(volume));
        await GiveLease(volume, vm.Id, "node-1");

        await Cycle();

        var removed = Assert.Single(_hyperV.Removed);
        Assert.Equal(vm.Id, removed.VmId);
        Assert.IsType<NoLease>((await ReadLease(volume)).Value);
        Assert.True(File.Exists(VolumeFiles.DiskPath(_root.Path, volume)), "the VHDX must never be deleted");
        Assert.Contains(Logged(LogLevel.Information), e => e.Message.Contains("Removed volume", StringComparison.Ordinal));
        Assert.Contains(Logged(LogLevel.Information), e => e.Message.Contains("Released the lease", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OffVmWhoseDiskIsLeasedToAnotherVm_RemovesDiskAndLeavesOtherLease()
    {
        var volume = NewVolume();
        var survivor = Guid.NewGuid();
        var otherLease = await GiveLease(volume, survivor, "node-2");
        var deadVm = _hyperV.AddVm("node-1", VmState.Off, DiskFor(volume));

        await Cycle();

        Assert.Equal(deadVm.Id, Assert.Single(_hyperV.Removed).VmId);
        var lease = await LeaseOf(volume);
        Assert.Equal(survivor, lease.OwnerVmId);
        Assert.Equal(otherLease.ExpiresUtc, lease.ExpiresUtc);
    }

    [Fact]
    public async Task OffVm_WhenRemovalFails_KeepsLease_WarnsFirst_AndErrorsOnceItHasFailedForTwoMinutes()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Off, DiskFor(volume));
        await GiveLease(volume, vm.Id, "node-1");
        _hyperV.RemoveError = "WMI said no";
        bool CouldNotRemove(LogEntry e) => e.Message.Contains("Could not remove volume", StringComparison.Ordinal) && e.Message.Contains("WMI said no", StringComparison.Ordinal);

        await Cycle();

        Assert.Equal(vm.Id, (await LeaseOf(volume)).OwnerVmId);
        Assert.Single(Logged(LogLevel.Warning), CouldNotRemove);
        Assert.DoesNotContain(Logged(LogLevel.Error), CouldNotRemove);

        _time.Advance(TimeSpan.FromSeconds(60));
        await Cycle();
        Assert.Single(Logged(LogLevel.Warning), CouldNotRemove);
        Assert.DoesNotContain(Logged(LogLevel.Error), CouldNotRemove);

        _time.Advance(VolumeReconciler.OffVmRemovalErrorGrace - TimeSpan.FromSeconds(60));
        await Cycle();
        await Cycle();
        var error = Assert.Single(Logged(LogLevel.Error), CouldNotRemove);
        Assert.Contains("Failing for 2 min. The lease is left as it is.", error.Message, StringComparison.Ordinal);
        Assert.Equal(vm.Id, (await LeaseOf(volume)).OwnerVmId);
    }

    [Fact]
    public async Task OffVm_WhenRemovalFails_ButTheVmHasStartedMeanwhile_LogsInformation_AndLeavesTheDisk()
    {
        // Test cluster, 2026-12-15: during a failover the cluster registered the VM here as off for a moment before
        // starting it; the removal failed (RemoveResourceSettings returned 32775) and was logged as an Error.
        var volume = NewVolume();
        var vm = _hyperV.AddVm("k3s-w1", VmState.Off, DiskFor(volume));
        var lease = await GiveLease(volume, vm.Id, "k3s-w1");
        _hyperV.RemoveError = "Removing disk: RemoveResourceSettings returned 32775";
        _hyperV.OnRemoveError = id => _hyperV.SetState(id, VmState.Running);

        await Cycle();

        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning);
        var info = Assert.Single(Logged(LogLevel.Information), e => e.Message.Contains("was off but is now", StringComparison.Ordinal));
        Assert.Contains($"VM k3s-w1 ({vm.Id}) was off but is now Running (started again, e.g. by the failover cluster); left volume {volume} attached", info.Message, StringComparison.Ordinal);
        Assert.Equal(lease.Generation, (await LeaseOf(volume)).Generation);
        Assert.Single(_hyperV.Get(vm.Id).Disks);

        // The next cycle sees it running and holds the lease as usual.
        _hyperV.RemoveError = null;
        _time.Advance(TimeSpan.FromSeconds(_leaseOptions.RenewIntervalSeconds));
        await Cycle();
        Assert.Equal(_time.GetUtcNow(), (await LeaseOf(volume)).RenewedUtc);
        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task OffVm_WhenRemovalFails_AndTheVmHasLeftThisHost_LogsInformation()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("k3s-w1", VmState.Off, DiskFor(volume));
        await GiveLease(volume, vm.Id, "k3s-w1");
        _hyperV.RemoveError = "Removing disk: RemoveResourceSettings returned 32775";
        _hyperV.OnRemoveError = _hyperV.RemoveVm;

        await Cycle();

        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Single(Logged(LogLevel.Information), e => e.Message.Contains("was off but is no longer on this host", StringComparison.Ordinal));
        Assert.Equal(vm.Id, (await LeaseOf(volume)).OwnerVmId);
    }

    // ---- Contended leases (test cluster, 2026-12-15: a busy, slow CSV) ----

    private static bool ProblemReading(LogEntry e, VolumeKey volume) =>
        e.Message.Contains("Problem reading the lease on volume", StringComparison.Ordinal) && e.Message.Contains(volume.ToString(), StringComparison.Ordinal);

    [Fact]
    public async Task ContendedLease_IsDebug_UntilItIsContendedThreeCyclesInARow()
    {
        var volume = NewVolume();
        _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        await Cycle();
        _faulty.ContendedReads.Add(volume);

        for (var cycle = 1; cycle < VolumeReconciler.ContendedWarnAfterCycles; cycle++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            await Cycle();
        }

        Assert.DoesNotContain(Logged(LogLevel.Warning), e => ProblemReading(e, volume));
        Assert.Equal(2, Logged(LogLevel.Debug).Count(e => ProblemReading(e, volume)));

        _time.Advance(TimeSpan.FromSeconds(10));
        await Cycle();
        var warning = Assert.Single(Logged(LogLevel.Warning), e => ProblemReading(e, volume));
        Assert.Contains("contended (lease file stayed locked after 10 attempts", warning.Message, StringComparison.Ordinal);

        _time.Advance(TimeSpan.FromSeconds(10));
        await Cycle();
        Assert.Single(Logged(LogLevel.Warning), e => ProblemReading(e, volume)); // once while it lasts
    }

    [Fact]
    public async Task ContendedLease_CountStartsAgainAfterACycleThatReadIt()
    {
        var volume = NewVolume();
        _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));
        await Cycle();

        for (var round = 0; round < 3; round++)
        {
            _faulty.ContendedReads.Add(volume);
            await Cycle();
            await Cycle();
            _faulty.ContendedReads.Remove(volume);
            await Cycle();
        }

        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Equal(6, Logged(LogLevel.Debug).Count(e => ProblemReading(e, volume)));
    }

    // ---- Live migration / failover: the lease moves to this host ----

    [Fact]
    public async Task RunningVm_WhoseLeaseNamesAnotherHost_TakesItOver_WithAnInformationLine()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("k3s-w1", VmState.Running, DiskFor(volume));
        var otherHost = new LeaseStore(_rootState, Opt.Of(_leaseOptions), new HostIdentity("hv02", "hv02.example.test"), _time, new ListLogger<LeaseStore>());
        Assert.IsType<LeaseAcquired>((await otherHost.TryAcquireAsync(volume, vm.Id, "k3s-w1", CancellationToken.None)).Value);
        _time.Advance(TimeSpan.FromSeconds(5));

        await Cycle();

        var lease = await LeaseOf(volume);
        Assert.Equal(new HostIdentity().HostName, lease.HostName);
        var info = Assert.Single(Logged(LogLevel.Information), e => e.Message.Contains("is now on this host", StringComparison.Ordinal));
        Assert.Equal($"VM k3s-w1 ({vm.Id}) is now on this host: the lease on volume {volume} moved from host hv02 (live migration or failover)", info.Message);

        _time.Advance(TimeSpan.FromSeconds(_leaseOptions.RenewIntervalSeconds));
        await Cycle();
        Assert.Single(Logged(LogLevel.Information), e => e.Message.Contains("is now on this host", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunningVm_WhoseLapsedLeaseNamesAnotherHost_LogsOnlyTheLapsedLine()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("k3s-w1", VmState.Running, DiskFor(volume));
        var otherHost = new LeaseStore(_rootState, Opt.Of(_leaseOptions), new HostIdentity("hv02", "hv02.example.test"), _time, new ListLogger<LeaseStore>());
        Assert.IsType<LeaseAcquired>((await otherHost.TryAcquireAsync(volume, vm.Id, "k3s-w1", CancellationToken.None)).Value);
        _time.Advance(_leaseOptions.Ttl + TimeSpan.FromSeconds(30));

        await Cycle();

        Assert.Contains(Logged(LogLevel.Information), e => e.Message.Contains("which had lapsed for", StringComparison.Ordinal) && e.Message.Contains("by host hv02", StringComparison.Ordinal));
        Assert.DoesNotContain(Logged(LogLevel.Information), e => e.Message.Contains("is now on this host", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunningVmWhoseDiskIsLeasedToAnotherVm_LogsErrorAndChangesNothing()
    {
        var volume = NewVolume();
        var other = await GiveLease(volume, Guid.NewGuid(), "node-2");
        _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume));

        await Cycle();
        await Cycle();

        var lease = await LeaseOf(volume);
        Assert.Equal(other.OwnerVmId, lease.OwnerVmId);
        Assert.Equal(other.RenewedUtc, lease.RenewedUtc);
        Assert.Empty(_hyperV.Removed);
        Assert.Single(Logged(LogLevel.Error), e => e.Message.Contains("split-brain", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(VmState.Transitioning)]
    [InlineData(VmState.Unknown)]
    public async Task TransitioningOrUnknownVm_IsSkipped(VmState state)
    {
        var volume = NewVolume();
        _hyperV.AddVm("node-1", state, DiskFor(volume));

        await Cycle();

        // Never acquires for a transitional VM (B1): it only keeps a lease this host already holds for it.
        Assert.IsType<NoLease>((await ReadLease(volume)).Value);
        Assert.Empty(_hyperV.Removed);
        Assert.Contains(Logged(LogLevel.Debug), e => e.Message.Contains("holds no lease", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RootUnavailable_ChangesNothing_CreatesNothing_AndLogsOnce()
    {
        var running = NewVolume();
        var offDisk = NewVolume();
        var orphan = Key("orphan-1");
        _hyperV.AddVm("node-1", VmState.Running, DiskFor(running));
        var off = _hyperV.AddVm("node-2", VmState.Off, DiskFor(offDisk, 2));
        _hyperV.AddVm("node-3", VmState.Running, Tag("brand-new"));
        await GiveLease(offDisk, off.Id, "node-2");
        await GiveLease(orphan, Guid.NewGuid());
        _time.Advance(_leaseOptions.Ttl * 2);
        _rootState.Available = false;

        await Cycle();
        await Cycle();

        Assert.False(Directory.Exists(_root.Combine("brand-new")), "no pool folder may be created while the root is unavailable");
        Assert.Empty(_folderCreator.Created);
        _rootState.Available = true;
        Assert.IsType<NoLease>((await ReadLease(running)).Value);
        Assert.Equal(off.Id, (await LeaseOf(offDisk)).OwnerVmId);
        Assert.IsType<LeaseFound>((await ReadLease(orphan)).Value);
        Assert.Empty(_hyperV.Removed);
        Assert.Null(_inventory.Current);
        Assert.Single(Logged(LogLevel.Warning), e => e.Message.Contains("paused", StringComparison.Ordinal));

        await Cycle();
        Assert.Contains(Logged(LogLevel.Information), e => e.Message.Contains("resumed", StringComparison.Ordinal));
        Assert.True(Directory.Exists(_root.Combine("brand-new")));
    }

    [Fact]
    public async Task NonAllowedVm_IsLeftAlone_WithWarning()
    {
        _options.AllowedVmNamePatterns = ["k8s-*"];
        var running = NewVolume();
        var offDisk = NewVolume();
        _hyperV.AddVm("sql-01", VmState.Running, DiskFor(running));
        var off = _hyperV.AddVm("sql-02", VmState.Off, DiskFor(offDisk, 2));
        var allowed = NewVolume();
        var k8s = _hyperV.AddVm("K8S-node-1", VmState.Running, DiskFor(allowed, 3));

        await Cycle();

        Assert.IsType<NoLease>((await ReadLease(running)).Value);
        Assert.Empty(_hyperV.Removed);
        Assert.Single(_hyperV.Get(off.Id).Disks);
        Assert.Equal(k8s.Id, (await LeaseOf(allowed)).OwnerVmId);
        Assert.Equal(2, Logged(LogLevel.Warning).Count(e => e.Message.Contains("AllowedVmNamePatterns", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AttachedPath_MatchesCaseInsensitivelyAndWithLongPathPrefix()
    {
        var volume = NewVolume();
        var path = @"\\?\" + VolumeFiles.DiskPath(_root.Path, volume).ToUpperInvariant();
        var vm = _hyperV.AddVm("node-1", VmState.Running, FakeHyperVHost.Disk(path));

        await Cycle();

        Assert.Equal(vm.Id, (await LeaseOf(volume)).OwnerVmId);
    }

    [Fact]
    public async Task OrphanLease_RemovedOnlyOnceExpired()
    {
        var orphan = Key("orphan-1");
        await GiveLease(orphan, Guid.NewGuid());

        await Cycle();
        Assert.IsType<LeaseFound>((await ReadLease(orphan)).Value);

        _time.Advance(_leaseOptions.Ttl);
        await Cycle();

        Assert.IsType<NoLease>((await ReadLease(orphan)).Value);
        Assert.Contains(Logged(LogLevel.Warning), e => e.Message.Contains("orphan", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OrphanLease_InNonDefaultPool_IsRemovedOnceExpired()
    {
        var orphan = Key("data-1", "team-a");
        NewVolume(DefaultPool, "data-1"); // same name, other pool: must not count as the orphan's disk
        await GiveLease(orphan, Guid.NewGuid());
        _time.Advance(_leaseOptions.Ttl);

        await Cycle();

        Assert.IsType<NoLease>((await ReadLease(orphan)).Value);
    }

    [Fact]
    public async Task UnattachedVolumeWithoutLease_NeedsNoAction()
    {
        var volume = NewVolume();

        await Cycle();

        Assert.IsType<NoLease>((await ReadLease(volume)).Value);
        var snapshot = Assert.Single(_inventory.Current!.Volumes);
        Assert.Equal(LeaseStatus.None, snapshot.Lease.Status);
        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Information && e.Message.Contains(volume.Name, StringComparison.Ordinal));
    }

    [Fact]
    public async Task StaleLeaseOfLocalVmWithoutDisk_IsReleased()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running);
        await GiveLease(volume, vm.Id, "node-1");

        await Cycle();

        Assert.IsType<NoLease>((await ReadLease(volume)).Value);
    }

    [Fact]
    public async Task LeaseOfVmOnAnotherHost_IsIgnored()
    {
        var volume = NewVolume();
        var remote = await GiveLease(volume, Guid.NewGuid(), "remote-node");
        _hyperV.AddVm("node-1", VmState.Running);

        await Cycle();

        Assert.Equal(remote.OwnerVmId, (await LeaseOf(volume)).OwnerVmId);
    }

    [Fact]
    public async Task OneFailingVolume_DoesNotStopTheOthers()
    {
        var locked = NewVolume();
        var healthy = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, DiskFor(locked, 1), DiskFor(healthy, 2));
        await GiveLease(locked, vm.Id, "node-1");
        _time.Advance(TimeSpan.FromSeconds(60));

        using (new FileStream(VolumeFiles.LeasePath(_root.Path, locked), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Cycle();
        }

        Assert.Equal(vm.Id, (await LeaseOf(healthy)).OwnerVmId);
        Assert.Equal(2, _inventory.Current!.Volumes.Count);
    }

    [Fact]
    public async Task HyperVQueryFailure_ChangesNothing()
    {
        var orphan = Key("orphan-1");
        await GiveLease(orphan, Guid.NewGuid());
        _time.Advance(_leaseOptions.Ttl);
        _hyperV.QueryError = "access denied";

        await Cycle();

        // Hold-only: the orphan (not held by this host) is untouched; one Warning, the alarm (Error) from the second failure.
        Assert.IsType<LeaseFound>((await ReadLease(orphan)).Value);
        Assert.Contains(Logged(LogLevel.Warning), e => e.Message.Contains("access denied", StringComparison.Ordinal));
        Assert.DoesNotContain(Logged(LogLevel.Error), e => e.Message.Contains("access denied", StringComparison.Ordinal));
        await Cycle();
        Assert.Contains(Logged(LogLevel.Error), e => e.Message.Contains("access denied", StringComparison.Ordinal));
        Assert.IsType<LeaseFound>((await ReadLease(orphan)).Value);
        Assert.Null(_inventory.Current);
    }

    // ---- Pools and name-based files ----

    [Fact]
    public async Task ConfigHostsAndKeysFolders_AreNeverPoolsOrVolumes_AndNeverWarnedAbout()
    {
        Assert.Contains(VolumeFiles.KeysFolder, VolumeFiles.ReservedFolders);
        Assert.Contains(VolumeFiles.SupportFolder, VolumeFiles.ReservedFolders);
        foreach (var folder in VolumeFiles.ReservedFolders)
        {
            Directory.CreateDirectory(_root.Combine(folder));
            File.WriteAllText(_root.Combine(folder, "pvc-a.vhdx"), "");
            File.WriteAllText(_root.Combine(folder, "pvc-a.lease"), "{}");
        }

        File.WriteAllText(_root.Combine(VolumeFiles.ConfigFolder, "cluster.json"), "{}");
        File.WriteAllText(_root.Combine(VolumeFiles.KeysFolder, "_default.json"), "{}");
        File.WriteAllText(_root.Combine(VolumeFiles.KeysFolder, "_default.lock"), "");
        Directory.CreateDirectory(_root.Combine(VolumeFiles.SupportFolder, "HV01_20261204T104102345Z"));
        Directory.CreateDirectory(_root.Combine(VolumeFiles.SupportFolder, ".HV02_20261204T104102345Z.partial"));
        await Cycle();

        Assert.Empty(_inventory.Current!.Volumes);
        Assert.DoesNotContain(_inventory.Current.Pools.Keys, k => VolumeFiles.IsReservedFolder(k));
        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning && (e.Message.Contains("_config", StringComparison.Ordinal) || e.Message.Contains("_hosts", StringComparison.Ordinal) || e.Message.Contains("_keys", StringComparison.Ordinal) || e.Message.Contains("_support", StringComparison.Ordinal)));
        Assert.True(File.Exists(_root.Combine(VolumeFiles.ConfigFolder, "pvc-a.lease")));
    }

    [Fact]
    public async Task SameNameInTwoPools_IsTwoVolumes_TrackedSeparately()
    {
        var inDefault = NewVolume(DefaultPool, "data-1");
        var inTeam = NewVolume("team-a", "data-1");
        var plain = _hyperV.AddVm("node-1", VmState.Running, DiskFor(inDefault));
        var tagged = _hyperV.AddVm("node-2", VmState.Running, Tag("team-a"), DiskFor(inTeam));

        await Cycle();

        Assert.Equal(plain.Id, (await LeaseOf(inDefault)).OwnerVmId);
        Assert.Equal(tagged.Id, (await LeaseOf(inTeam)).OwnerVmId);
        var volumes = _inventory.Current!.Volumes;
        Assert.Equal(2, volumes.Count);
        Assert.Equal(plain.Id, Assert.Single(volumes.Single(v => v.Pool == DefaultPool).Attachments).VmId);
        Assert.Equal(tagged.Id, Assert.Single(volumes.Single(v => v.Pool == "team-a").Attachments).VmId);
        Assert.All(volumes, v => Assert.Equal("data-1", v.Name));
    }

    [Fact]
    public async Task FilesDirectlyInRoot_AreIgnoredWithOneWarningEach()
    {
        File.WriteAllText(Path.Combine(_root.Path, "pvc-in-root.vhdx"), "");
        File.WriteAllText(Path.Combine(_root.Path, "3f2a9c1e-0b4d-4c5e-8f6a-7b8c9d0e1f2a.lease"), "");
        File.WriteAllText(Path.Combine(_root.Path, "readme.txt"), "");
        var vm = _hyperV.AddVm("node-1", VmState.Running, FakeHyperVHost.Disk(Path.Combine(_root.Path, "pvc-in-root.vhdx")));

        await Cycle();
        await Cycle();

        Assert.Empty(_inventory.Current!.Volumes);
        Assert.Single(Logged(LogLevel.Warning), e => e.Message.Contains("pvc-in-root.vhdx", StringComparison.Ordinal));
        Assert.Single(Logged(LogLevel.Warning), e => e.Message.Contains("3f2a9c1e-0b4d-4c5e-8f6a-7b8c9d0e1f2a.lease", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Entries, e => e.Message.Contains("readme.txt", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(_root.Path, "pvc-in-root.lease")));
        Assert.Single(_hyperV.Get(vm.Id).Disks);
        Assert.Empty(_hyperV.Removed);
    }

    [Fact]
    public async Task LegacyPoolKeyFile_IsIgnored_ByScanUsageAndOrphanHandling()
    {
        // A '_pool.json' left in a pool folder by an older build (keys live in _keys now) is never a volume or orphan,
        // never warned about by the scan, and never deleted. End to end: '_pool.json' would be ignored as an 'Other' file even without the IsReservedFile filter, so this
        // guards the whole scan; the filter list itself is pinned by PoolKeyFileTests.ReservedFiles_AreExplicit.
        var managed = NewVolume();
        var keyFile = Path.Combine(_root.Combine(DefaultPool), "_pool.json");
        File.WriteAllText(keyFile, """{ "authKey": "0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a", "authKeyCreatedUtc": "2026-12-02T12:00:00Z" }""");
        _hyperV.AddVm("node-1", VmState.Running);

        await Cycle();
        _time.Advance(TimeSpan.FromHours(1)); // long past any lease TTL: an orphan would be deleted now
        await Cycle();

        var snapshot = _inventory.Current!;
        Assert.Equal(managed, Assert.Single(snapshot.Volumes).Key);
        Assert.Equal(1, snapshot.Pools[DefaultPool].VolumeCount);
        Assert.True(File.Exists(keyFile));
        Assert.DoesNotContain(_log.Entries, e => e.Message.Contains("_pool.json", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InvalidNamesAndUnrecognisedFolders_AreIgnored()
    {
        var managed = NewVolume();
        var defaultFolder = _root.Combine(DefaultPool);
        foreach (var name in new[] { "PVC-Upper.vhdx", "_reserved.vhdx", "a..b.vhdx", "con.vhdx", "bad-.lease", "notes.txt" })
        {
            File.WriteAllText(Path.Combine(defaultFolder, name), "");
        }

        foreach (var folder in new[] { "Prod", "_future", "has space", "-bad" })
        {
            Directory.CreateDirectory(_root.Combine(folder));
            File.WriteAllText(_root.Combine(folder, "data-1.vhdx"), "");
        }

        Directory.CreateDirectory(Path.Combine(defaultFolder, "nested"));
        File.WriteAllText(Path.Combine(defaultFolder, "nested", "data-2.vhdx"), "");
        _hyperV.AddVm("node-1", VmState.Running,
            FakeHyperVHost.Disk(_root.Combine("_future", "data-1.vhdx")),
            FakeHyperVHost.Disk(Path.Combine(defaultFolder, "nested", "data-2.vhdx"), 0, 2));

        await Cycle();
        await Cycle();

        var snapshot = Assert.Single(_inventory.Current!.Volumes);
        Assert.Equal(managed, snapshot.Key);
        Assert.Equal(5, Logged(LogLevel.Warning).Count(e => e.Message.Contains("not a valid volume name", StringComparison.Ordinal)));
        Assert.Equal(4, Logged(LogLevel.Warning).Count(e => e.Message.Contains("not a pool folder", StringComparison.Ordinal)));
        Assert.Equal(["bad-.lease"], Directory.GetFiles(defaultFolder, "*.lease").Select(Path.GetFileName));
        Assert.Empty(_hyperV.Removed);
    }

    [Fact]
    public async Task CrossPoolDisk_OnRunningVm_IsAnErrorAndChangesNothing()
    {
        var volume = NewVolume(DefaultPool, "data-1");
        _hyperV.AddVm("node-1", VmState.Running, Tag("team-a"), DiskFor(volume));

        await Cycle();
        await Cycle();

        Assert.IsType<NoLease>((await ReadLease(volume)).Value);
        Assert.Empty(_hyperV.Removed);
        Assert.Single(Logged(LogLevel.Error), e => e.Message.Contains("trust boundaries", StringComparison.Ordinal) && e.Message.Contains("pool team-a", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CrossPoolDisk_OnOffVm_IsRemoved()
    {
        var volume = NewVolume("team-a", "data-1");
        var vm = _hyperV.AddVm("node-1", VmState.Off, DiskFor(volume));

        await Cycle();

        Assert.Equal(vm.Id, Assert.Single(_hyperV.Removed).VmId);
        Assert.True(File.Exists(VolumeFiles.DiskPath(_root.Path, volume)));
    }

    [Fact]
    public async Task RefusedVm_WithDiskWhileRunning_ChangesNothing_AndLogsTheRefusal()
    {
        var volume = NewVolume(DefaultPool, "data-1");
        _hyperV.AddVm("node-1", VmState.Running, "hypervolume:pool=a hypervolume:pool=b", DiskFor(volume));

        await Cycle();

        Assert.IsType<NoLease>((await ReadLease(volume)).Value);
        Assert.Contains(Logged(LogLevel.Error), e => e.Message.Contains("different values", StringComparison.Ordinal));
        Assert.Contains(Logged(LogLevel.Error), e => e.Message.Contains("no pool (ConflictingTags)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PoolFolder_IsCreatedOnFirstUse_OnlyOnce()
    {
        _hyperV.AddVm("node-1", VmState.Running, Tag("Team-A"));
        _hyperV.AddVm("node-2", VmState.Running, Tag("team-a"));

        await Cycle();
        await Cycle();

        Assert.True(Directory.Exists(_root.Combine("team-a")));
        Assert.True(Directory.Exists(_root.Combine(DefaultPool)) is false);
        Assert.Single(_folderCreator.Created);
        Assert.True(_inventory.Current!.Pools.ContainsKey("team-a"));
    }

    [Fact]
    public async Task PoolUsage_SumsVirtualAndFileSizes_AndFeedsTheQuota()
    {
        _pools.Overrides = [new PoolOverrideOptions { Name = "team-a", QuotaGB = 25, VmNamePatterns = ["team-a-*"] }];
        var first = NewVolume("team-a", "data-1", sizeBytes: 100);
        var second = NewVolume("team-a", "data-2", sizeBytes: 50);
        NewVolume(DefaultPool, "data-3", sizeBytes: 7);
        _hyperV.VirtualSizes[VolumeFiles.DiskPath(_root.Path, first)] = 10L * PoolQuota.BytesPerGB;
        _hyperV.VirtualSizes[VolumeFiles.DiskPath(_root.Path, second)] = 5L * PoolQuota.BytesPerGB;

        await Cycle();

        var usage = _inventory.Current!.Pools["team-a"];
        Assert.Equal(2, usage.VolumeCount);
        Assert.Equal(15L * PoolQuota.BytesPerGB, usage.VirtualBytes);
        Assert.Equal(150, usage.FileBytes);
        Assert.Equal(7, _inventory.Current.Pools[DefaultPool].FileBytes);

        var quota = new PoolQuota(_inventory);
        var pool = new PoolInfo("team-a", false, 25);
        Assert.Equal(0, Assert.IsType<AllocationAllowed>(quota.CanAllocate(pool, 10L * PoolQuota.BytesPerGB).Value).RemainingBytes);
        Assert.IsType<QuotaExceeded>(quota.CanAllocate(pool, 10L * PoolQuota.BytesPerGB + 1).Value);
    }

    [Fact]
    public async Task VirtualSize_IsCachedUntilTheFileChanges_AndFailuresAreReported()
    {
        var volume = NewVolume();
        var path = VolumeFiles.DiskPath(_root.Path, volume);

        await Cycle();
        await Cycle();
        Assert.Equal(1, _hyperV.SizeQueries);

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        _hyperV.SizeErrors.Add(path);
        await Cycle();

        Assert.Equal(3, _hyperV.SizeQueries); // the failed read and its one retry
        Assert.Equal(1, _inventory.Current!.Pools[DefaultPool].UnknownVirtualSizes);
        Assert.Null(Assert.Single(_inventory.Current.Volumes).VirtualSizeBytes);
        Assert.IsType<QuotaUsageUnknown>(new PoolQuota(_inventory).CanAllocate(PoolInfo.Default(100), 1).Value);
        Assert.Contains(Logged(LogLevel.Warning), e => e.Message.Contains("virtual size", StringComparison.Ordinal));

        _hyperV.SizeErrors.Remove(path);
        await Cycle();
        Assert.Equal(0, _inventory.Current!.Pools[DefaultPool].UnknownVirtualSizes);
        Assert.Contains(Logged(LogLevel.Information), e => e.Message.Contains("can be read again", StringComparison.Ordinal));
    }

    [Fact]
    public void LongVhdRoot_LogsPathLengthWarning()
    {
        var longRoot = @"C:\ClusterStorage\Volume1\" + new string('x', 60);
        using var reconciler = new VolumeReconciler(
            Opt.Of(_options), Opt.Of(_leaseOptions), new FakeRootState(longRoot), _hyperV, _leases, new VolumeLocks(), _inventory,
            TestPools.Catalog(_pools, _options), _poolFolders, TestCluster.Configured, _time, _log);

        reconciler.WarnIfPathsMayBeTooLong();

        Assert.Contains(Logged(LogLevel.Warning), e => e.Message.Contains("Worst-case volume file path", StringComparison.Ordinal));
    }

    [Fact]
    public void DefaultVhdRoot_LogsNoPathLengthWarning()
    {
        // The MSI default (37 chars) leaves room for implicit 63-char pools and 128-char names.
        using var reconciler = new VolumeReconciler(
            Opt.Of(_options), Opt.Of(_leaseOptions), new FakeRootState(@"C:\ClusterStorage\Volume1\HyperVolume"), _hyperV, _leases, new VolumeLocks(), _inventory,
            TestPools.Catalog(_pools, _options), _poolFolders, TestCluster.Configured, _time, _log);

        reconciler.WarnIfPathsMayBeTooLong();

        Assert.DoesNotContain(_log.Entries, e => e.Message.Contains("Worst-case", StringComparison.Ordinal));
    }

    // ---- Handshake ----

    [Fact]
    public async Task Handshake_ShowsOnlyTheCallersDisks_WithPoolAndName()
    {
        var mine = NewVolume(DefaultPool, "pvc-mine");
        var theirs = NewVolume();
        var me = _hyperV.AddVm("node-1", VmState.Running, DiskFor(mine, 4));
        _hyperV.AddVm("node-2", VmState.Running, DiskFor(theirs, 1));

        var before = Assert.IsType<HandshakeResponse>(WireDisclosure.Check(Handshake.Handle(new HandshakeRequest(), TestCallers.Authorised(_inventory, me.Id)), _root.Path).Value);
        await Cycle();
        var after = Assert.IsType<HandshakeResponse>(WireDisclosure.Check(Handshake.Handle(new HandshakeRequest(), TestCallers.Authorised(_inventory, me.Id)), _root.Path).Value);

        Assert.False(before.InventoryReady);
        Assert.Null(before.Pool);
        Assert.Empty(before.AttachedDisks);
        Assert.True(after.InventoryReady);
        var disk = Assert.Single(after.AttachedDisks);
        Assert.Equal(DefaultPool, disk.Pool);
        Assert.Equal("pvc-mine", disk.Name);
        Assert.Equal(0, disk.ControllerNumber);
        Assert.Equal(4, disk.ControllerLocation);
        Assert.Equal(FakeHyperVHost.ControllerVmbusIdFor(0), disk.ControllerVmbusId);
        Assert.Equal("pvc-mine.vhdx", disk.AttachedFile, StringComparer.OrdinalIgnoreCase);

        var snapshot = _inventory.Current!.Volumes.Single(v => v.Key == mine);
        var attachment = Assert.Single(snapshot.Attachments);
        Assert.Equal(me.Id, attachment.VmId);
        Assert.Equal(FakeHyperVHost.ControllerVmbusIdFor(0), attachment.ControllerVmbusId);
        Assert.Equal(LeaseStatus.Held, snapshot.Lease.Status);
    }

    [Fact]
    public async Task Handshake_ReportsScsiSlots_AndMaxManagedVolumes()
    {
        _hyperV.ControllersPerVm = 2;
        var volume = NewVolume(DefaultPool, "pvc-a");
        var me = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume, 4));
        _hyperV.OtherDevices[me.Id] = [(0, 0), (0, 1)]; // OS disk and a DVD drive
        await Cycle();

        var response = Assert.IsType<HandshakeResponse>(WireDisclosure.Check(Handshake.Handle(new HandshakeRequest(), TestCallers.Authorised(_inventory, me.Id)), _root.Path).Value);

        Assert.Equal(2, response.ScsiControllerCount);
        Assert.Equal(128 - 3, response.ScsiFreeSlots);
        Assert.Equal(1, response.ManagedAttachedCount);
        Assert.Equal(1 + 125, response.MaxManagedVolumes);
    }

    [Fact]
    public void Handshake_NotReady_HasNoSlotFigures()
    {
        var me = _hyperV.AddVm("node-1", VmState.Running);

        var response = Assert.IsType<HandshakeResponse>(WireDisclosure.Check(Handshake.Handle(new HandshakeRequest(), TestCallers.Authorised(_inventory, me.Id)), _root.Path).Value);

        Assert.Null(response.ScsiControllerCount);
        Assert.Null(response.MaxManagedVolumes);
    }

    [Fact]
    public async Task Reconciler_IgnoresTheQuotaLockFile()
    {
        _hyperV.AddVm("node-1", VmState.Running);
        await Cycle(); // creates _default
        var lockFile = Path.Combine(_root.Combine(DefaultPool), PoolQuotaLock.FileName);
        File.WriteAllText(lockFile, "");
        var logsBefore = _log.Entries.Count;

        await Cycle();
        await Cycle();

        Assert.True(File.Exists(lockFile));
        Assert.Empty(_inventory.Current!.Volumes);
        Assert.DoesNotContain(_log.Entries.Skip(logsBefore), e => e.Message.Contains(PoolQuotaLock.FileName, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Inventory_DiskOnControllerWithoutVmbusId_StillAppears_WithNullId()
    {
        var volume = NewVolume(DefaultPool, "pvc-a");
        var me = _hyperV.AddVm("node-1", VmState.Running, DiskFor(volume, 2) with { ControllerVmbusId = null });
        await Cycle();

        var attachment = Assert.Single(_inventory.Current!.Volumes.Single(v => v.Key == volume).Attachments);
        Assert.Null(attachment.ControllerVmbusId);
        Assert.Equal((0, 2), (attachment.ControllerNumber, attachment.ControllerLocation));

        var disk = Assert.Single(Assert.IsType<HandshakeResponse>(WireDisclosure.Check(Handshake.Handle(new HandshakeRequest(), TestCallers.Authorised(_inventory, me.Id)), _root.Path).Value).AttachedDisks);
        Assert.Null(disk.ControllerVmbusId);
        Assert.Equal(2, disk.ControllerLocation);
    }

    [Fact]
    public async Task Handshake_PoolFieldsArePopulated()
    {
        _pools.Overrides = [new PoolOverrideOptions { Name = "Prod-K3s", QuotaGB = 2000, VmNamePatterns = ["prod-k3s-*"] }];
        var volume = NewVolume("prod-k3s", "pvc-a");
        _hyperV.VirtualSizes[VolumeFiles.DiskPath(_root.Path, volume)] = 3L * PoolQuota.BytesPerGB / 2;
        var vm = _hyperV.AddVm("prod-k3s-node-1", VmState.Running, DiskFor(volume));
        var plain = _hyperV.AddVm("other", VmState.Running);
        await Cycle();

        var response = Assert.IsType<HandshakeResponse>(WireDisclosure.Check(Handshake.Handle(new HandshakeRequest(), TestCallers.Authorised(_inventory, vm.Id)), _root.Path).Value);
        var pool = response.Pool!;
        Assert.Equal("prod-k3s", pool.Name);
        Assert.Equal(2000, pool.QuotaGB);
        Assert.Equal(1.5, pool.UsedVirtualGB);
        Assert.Equal("prod-k3s", Assert.Single(response.AttachedDisks).Pool);

        var defaultResponse = Assert.IsType<HandshakeResponse>(WireDisclosure.Check(Handshake.Handle(new HandshakeRequest(), TestCallers.Authorised(_inventory, plain.Id)), _root.Path).Value);
        Assert.Equal(DefaultPool, defaultResponse.Pool!.Name);
        Assert.Null(defaultResponse.Pool.QuotaGB);
    }

    [Fact]
    public async Task Handshake_CreatesPoolFolderOnFirstUse_OnlyWhenRootAvailable()
    {
        var vm = _hyperV.AddVm("node-1", VmState.Running, Tag("team-b"));
        await Cycle();
        Assert.True(Directory.Exists(_root.Combine("team-b")), "the reconciler creates folders for assigned pools");
        Directory.Delete(_root.Combine("team-b"), recursive: true); // empty (its key is in _keys): now see that the handshake recreates it

        _rootState.Available = false;
        WireDisclosure.Check(Handshake.Handle(new HandshakeRequest(), TestCallers.Authorised(_inventory, vm.Id)), _root.Path);
        Assert.False(Directory.Exists(_root.Combine("team-b")));

        _rootState.Available = true;
        File.Delete(VhdRootMarker.PathFor(_root.Path));
        WireDisclosure.Check(Handshake.Handle(new HandshakeRequest(), TestCallers.Authorised(_inventory, vm.Id)), _root.Path);
        Assert.False(Directory.Exists(_root.Combine("team-b")), "a missing marker means the root may not be the real CSV");

        File.WriteAllText(VhdRootMarker.PathFor(_root.Path), "");
        WireDisclosure.Check(Handshake.Handle(new HandshakeRequest(), TestCallers.Authorised(_inventory, vm.Id)), _root.Path);
        Assert.True(Directory.Exists(_root.Combine("team-b")));
    }

    [Theory]
    [InlineData("hypervolume:pool=a hypervolume:pool=b", PoolRefusalReason.ConflictingTags)]
    [InlineData("hypervolume:pool=bad_name", PoolRefusalReason.InvalidPoolName)]
    public async Task Handshake_RefusedVm_GetsRefusal(string notes, PoolRefusalReason reason)
    {
        var vm = _hyperV.AddVm("node-1", VmState.Running, notes);
        await Cycle();

        var refused = Assert.IsType<HandshakeRefusedResponse>(WireDisclosure.Check(Handshake.Handle(new HandshakeRequest(), TestCallers.Authorised(_inventory, vm.Id)), _root.Path).Value);

        Assert.Equal(reason, refused.Reason);
        Assert.Equal(vm.Id, refused.CallerVmId);
        Assert.False(string.IsNullOrWhiteSpace(refused.Message));
    }

    [Fact]
    public async Task Handshake_UnknownCaller_IsNotReady()
    {
        _hyperV.AddVm("node-1", VmState.Running);
        await Cycle();

        var response = Assert.IsType<HandshakeResponse>(WireDisclosure.Check(Handshake.Handle(new HandshakeRequest(), TestCallers.Authorised(_inventory, Guid.NewGuid())), _root.Path).Value);

        Assert.False(response.InventoryReady);
        Assert.Null(response.Pool);
    }
}
