using HyperVolume.Agent.Cluster;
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

public sealed class CheckpointTests : IDisposable
{
    private const string DefaultPool = PoolNames.DefaultFolder;

    private readonly TempDirectory _root = new();
    private readonly ManualTimeProvider _time = ManualTimeProvider.AtDefaultStart();
    private readonly FakeHyperVHost _hyperV = new();
    private readonly VolumeInventory _inventory = new();
    private readonly ListLogger<VolumeReconciler> _log = new();
    private readonly LeasesOptions _leaseOptions = new() { TtlSeconds = 120, RenewIntervalSeconds = 30 };
    private readonly ReconcilerOptions _options = new() { IntervalSeconds = 10 };
    private readonly VolumeLocks _volumeLocks = new();
    private readonly FakeRootState _rootState;
    private readonly LeaseStore _leases;
    private readonly FaultyLeaseStore _faulty;
    private readonly PoolFolders _poolFolders;
    private readonly VolumeRequestHandler _handler;
    private readonly PoolRequestHandler _poolHandler;
    private readonly VolumeReconciler _reconciler;

    public CheckpointTests()
    {
        File.WriteAllText(VhdRootMarker.PathFor(_root.Path), "");
        Directory.CreateDirectory(_root.Combine(DefaultPool));
        _rootState = new FakeRootState(_root.Path);
        _leases = new LeaseStore(_rootState, Opt.Of(_leaseOptions), new HostIdentity(), _time, new ListLogger<LeaseStore>());
        _faulty = new FaultyLeaseStore(_leases);
        _poolFolders = new PoolFolders(_rootState, new PlainPoolFolderCreator(), TestKeys.Store(), new ListLogger<PoolFolders>());
        var capacityOptions = new CapacityOptions();
        var capacity = new PoolCapacity(new FakeDiskSpace(), Opt.Of(capacityOptions), new VirtualDiskSizeCache(_hyperV));
        _handler = new VolumeRequestHandler(
            _rootState, _inventory, _poolFolders, _hyperV, _leases, _volumeLocks, new PoolLocks(),
            new PoolQuotaLock(new ListLogger<PoolQuotaLock>()),
            new LivePoolSettings(TestPools.Catalog(new PoolsOptions(), _options), TestCluster.Configured, new ListLogger<LivePoolSettings>()), new VmLocks(), capacity, Opt.Of(capacityOptions), TestCluster.Configured, _time,
            new ListLogger<VolumeRequestHandler>());
        _poolHandler = new PoolRequestHandler(
            new CallerPools(_inventory, _rootState, _poolFolders), capacity, _leases, new VirtualDiskSizeCache(_hyperV),
            new CheckpointInspector(_hyperV), _hyperV, _time, new ListLogger<PoolRequestHandler>());
        _reconciler = new VolumeReconciler(
            Opt.Of(_options), Opt.Of(_leaseOptions), _rootState, _hyperV, _faulty, _volumeLocks, _inventory,
            TestPools.Catalog(new PoolsOptions(), _options), _poolFolders, TestCluster.Configured, _time, _log);
    }

    public void Dispose()
    {
        _reconciler.Dispose();
        _root.Dispose();
    }

    private Task Cycle() => _reconciler.RunCycleAsync(CancellationToken.None);

    private VolumeKey NewVolume(string? name = null)
    {
        var key = new VolumeKey(DefaultPool, name ?? $"pvc-{Guid.NewGuid():N}"[..20]);
        File.WriteAllBytes(VolumeFiles.DiskPath(_root.Path, key), new byte[3]);
        return key;
    }

    private string DiskPath(VolumeKey key) => VolumeFiles.DiskPath(_root.Path, key);

    /// <summary>A checkpoint file <c>&lt;name&gt;_&lt;GUID&gt;.avhdx</c> beside the volume, whose parent is <paramref name="parent"/>.</summary>
    private string Checkpoint(VolumeKey key, string? parent = null)
    {
        var path = _root.Combine(key.Pool, $"{key.Name}_{Guid.NewGuid().ToString().ToUpperInvariant()}.avhdx");
        File.WriteAllBytes(path, new byte[1]);
        _hyperV.Parents[path] = parent ?? DiskPath(key);
        return path;
    }

    private CallerContext As(VirtualMachine vm) => TestCallers.Authorised(_inventory, vm.Id);

    private static ErrorResponse ErrorOf(AgentResponse response) => Assert.IsType<ErrorResponse>(response.Value);

    private IEnumerable<LogEntry> Logged(LogLevel level) => _log.Entries.Where(e => e.Level == level);

    private Task<AgentResponse> Attach(VolumeKey key, VirtualMachine vm) =>
        WireDisclosure.Check(_handler.AttachAsync(new AttachVolumeRequest { Name = key.Name }, As(vm), CancellationToken.None), _root.Path);

    private Task<AgentResponse> Detach(VolumeKey key, VirtualMachine vm) =>
        WireDisclosure.Check(_handler.DetachAsync(new DetachVolumeRequest { Name = key.Name }, As(vm), CancellationToken.None), _root.Path);

    private Task<AgentResponse> Resize(VolumeKey key, VirtualMachine vm) =>
        WireDisclosure.Check(_handler.ResizeAsync(new ResizeVolumeRequest { Name = key.Name, SizeBytes = 2 * FakeHyperVHost.DefaultVirtualSize }, As(vm), CancellationToken.None), _root.Path);

    private Task<AgentResponse> Delete(VolumeKey key, VirtualMachine vm) =>
        WireDisclosure.Check(_handler.DeleteAsync(new DeleteVolumeRequest { Name = key.Name }, As(vm), CancellationToken.None), _root.Path);

    // ---- File names ----

    [Theory]
    [InlineData("pvc-a_6F1C2D3E-1111-4222-8333-944455556666.avhdx", "pvc-a")]
    [InlineData("pvc-a_6f1c2d3e-1111-4222-8333-944455556666.AVHD", "pvc-a")]
    [InlineData("pvc_x_6F1C2D3E-1111-4222-8333-944455556666.avhdx", null)] // pvc_x isn't a valid volume name
    [InlineData("pvc-a_not-a-guid.avhdx", null)]
    [InlineData("pvc-a.avhdx", null)]
    [InlineData("pvc-a_6F1C2D3E-1111-4222-8333-944455556666.vhdx", null)]
    public void TryParseChild_RecognisesHyperVCheckpointNames(string fileName, string? expected)
    {
        var parsed = CheckpointFiles.TryParseChild(fileName, out var name);

        Assert.Equal(expected is not null, parsed);
        if (expected is not null)
        {
            Assert.Equal(expected, name);
        }
    }

    // ---- Chain resolution ----

    [Fact]
    public async Task Resolve_WalksMultiLevelChainToTheRoot()
    {
        var volume = NewVolume();
        var first = Checkpoint(volume);
        var second = Checkpoint(volume, parent: first);
        var resolver = new DiskChainResolver(_hyperV);

        var chain = Assert.IsType<DiskChain>((await resolver.ResolveAsync(second, CancellationToken.None)).Value);

        Assert.Equal([second, first, DiskPath(volume)], chain.Paths);
        Assert.True(chain.IsChained);
    }

    [Fact]
    public async Task Resolve_StopsAtTheDepthLimit()
    {
        var volume = NewVolume();
        var parent = DiskPath(volume);
        for (var i = 0; i < DiskChainResolver.MaxDepth + 2; i++)
        {
            parent = Checkpoint(volume, parent);
        }

        var broken = Assert.IsType<DiskChainBroken>((await new DiskChainResolver(_hyperV).ResolveAsync(parent, CancellationToken.None)).Value);

        Assert.Contains("deeper", broken.Reason, StringComparison.Ordinal);
        Assert.Equal(DiskChainResolver.MaxDepth + 2, broken.Paths.Count);
    }

    [Fact]
    public async Task Resolve_DetectsCycles()
    {
        var volume = NewVolume();
        var a = Checkpoint(volume);
        var b = Checkpoint(volume, parent: a);
        _hyperV.Parents[a] = b;

        var broken = Assert.IsType<DiskChainBroken>((await new DiskChainResolver(_hyperV).ResolveAsync(b, CancellationToken.None)).Value);

        Assert.Contains("loops", broken.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Resolve_CachesByLastWriteTime()
    {
        var volume = NewVolume();
        var child = Checkpoint(volume);
        var resolver = new DiskChainResolver(_hyperV);

        await resolver.ResolveAsync(child, CancellationToken.None);
        var afterFirst = _hyperV.InfoQueries;
        await resolver.ResolveAsync(child, CancellationToken.None);
        Assert.Equal(afterFirst, _hyperV.InfoQueries);

        File.SetLastWriteTimeUtc(child, File.GetLastWriteTimeUtc(child).AddSeconds(5));
        await resolver.ResolveAsync(child, CancellationToken.None);
        Assert.Equal(afterFirst + 1, _hyperV.InfoQueries);
    }

    [Fact]
    public async Task Bind_ChainToManagedVolume_IsManagedAndChained()
    {
        var volume = NewVolume();
        var child = Checkpoint(volume);

        var bound = Assert.IsType<ManagedDisk>((await new CheckpointInspector(_hyperV).BindAsync(_root.Path, FakeHyperVHost.Disk(child), CancellationToken.None)).Value);

        Assert.Equal(volume, bound.Key);
        Assert.True(bound.InCheckpointChain);
        Assert.Equal([child, DiskPath(volume)], bound.Chain);
    }

    [Fact]
    public async Task Bind_ChainWhoseRootIsOutsideThePools_IsNotManaged()
    {
        using var elsewhere = new TempDirectory();
        var foreignRoot = elsewhere.Combine("os.vhdx");
        File.WriteAllBytes(foreignRoot, new byte[1]);
        var child = elsewhere.Combine($"os_{Guid.NewGuid()}.avhdx");
        File.WriteAllBytes(child, new byte[1]);
        _hyperV.Parents[child] = foreignRoot;

        var bound = (await new CheckpointInspector(_hyperV).BindAsync(_root.Path, FakeHyperVHost.Disk(child), CancellationToken.None)).Value;

        Assert.IsType<UnmanagedDisk>(bound);
    }

    [Fact]
    public async Task Bind_UnreadableChain_FallsBackToTheFileName()
    {
        var volume = NewVolume();
        var child = Checkpoint(volume);
        _hyperV.SizeErrors.Add(child);

        var bound = Assert.IsType<ManagedDisk>((await new CheckpointInspector(_hyperV).BindAsync(_root.Path, FakeHyperVHost.Disk(child), CancellationToken.None)).Value);

        Assert.Equal(volume, bound.Key);
        Assert.True(bound.InCheckpointChain);
    }

    // ---- Requests ----

    [Fact]
    public async Task AllOperations_RefusedWhileAttachedThroughAChain()
    {
        var volume = NewVolume();
        var child = Checkpoint(volume);
        var holder = _hyperV.AddVm("node-1", VmState.Running, FakeHyperVHost.Disk(child, 0, 2));
        var other = _hyperV.AddVm("node-2", VmState.Running);
        await Cycle();

        var attach = ErrorOf(await Attach(volume, other));
        Assert.Equal(ErrorCode.InCheckpointChain, attach.Code);
        Assert.Contains("node-1", attach.Message, StringComparison.Ordinal);
        Assert.Contains(Path.GetFileName(child), attach.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Path.GetDirectoryName(child)!, attach.Message, StringComparison.OrdinalIgnoreCase); // file names only
        Assert.Equal(ErrorCode.InCheckpointChain, ErrorOf(await Attach(volume, holder)).Code);
        Assert.Equal(ErrorCode.InCheckpointChain, ErrorOf(await Detach(volume, holder)).Code);
        Assert.Equal(ErrorCode.InCheckpointChain, ErrorOf(await Resize(volume, holder)).Code);
        Assert.Equal(ErrorCode.InCheckpointChain, ErrorOf(await Delete(volume, other)).Code);

        Assert.Empty(_hyperV.Removed);
        Assert.Empty(_hyperV.RemoveRefusals);
        Assert.Empty(_hyperV.Attached);
        Assert.Empty(_hyperV.Resized);
        Assert.True(File.Exists(DiskPath(volume)));
        Assert.True(File.Exists(child));
        Assert.Equal(holder.Id, Assert.IsType<LeaseFound>((await _leases.ReadAsync(volume, CancellationToken.None)).Value).Lease.OwnerVmId);
    }

    [Fact]
    public async Task Attach_RefusedWhileTheVmHasCheckpoints()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running);
        _hyperV.Checkpoints[vm.Id] = new VmCheckpoints(2, CheckpointType.Production);
        await Cycle();

        var error = ErrorOf(await Attach(volume, vm));

        Assert.Equal(ErrorCode.VmHasCheckpoints, error.Code);
        Assert.Contains("2 checkpoint", error.Message, StringComparison.Ordinal);
        Assert.Empty(_hyperV.Attached);
        Assert.IsType<NoLease>((await _leases.ReadAsync(volume, CancellationToken.None)).Value);
    }

    [Fact]
    public async Task OrphanChild_FlagsTheVolume_RefusesDelete_AndLeavesFilesAlone()
    {
        var volume = NewVolume();
        var child = Checkpoint(volume);
        var vm = _hyperV.AddVm("node-1", VmState.Running);
        bool IsOrphanError(LogEntry e) => e.Message.Contains(volume.ToString(), StringComparison.Ordinal) && e.Message.Contains("Manual intervention", StringComparison.Ordinal);
        await Cycle();

        var snapshot = Assert.Single(_inventory.Current!.Volumes, v => v.Key == volume);
        Assert.True(snapshot.InCheckpointChain);
        Assert.Equal([child], snapshot.Children);
        Assert.DoesNotContain(Logged(LogLevel.Error), IsOrphanError); // a checkpoint being taken looks the same at first
        Assert.Single(Logged(LogLevel.Debug), e => e.Message.Contains("a checkpoint may still be being taken", StringComparison.Ordinal));

        _time.Advance(VolumeReconciler.OrphanCheckpointGrace - TimeSpan.FromSeconds(1));
        await Cycle();
        Assert.DoesNotContain(Logged(LogLevel.Error), IsOrphanError);

        _time.Advance(TimeSpan.FromSeconds(1));
        await Cycle();
        Assert.Single(Logged(LogLevel.Error), IsOrphanError);

        Assert.Equal(ErrorCode.InCheckpointChain, ErrorOf(await Delete(volume, vm)).Code);
        Assert.Equal(ErrorCode.InCheckpointChain, ErrorOf(await Attach(volume, vm)).Code);
        Assert.True(File.Exists(DiskPath(volume)));
        Assert.True(File.Exists(child));
    }

    [Fact]
    public async Task ACheckpointBeingTaken_OnTheVmsHost_IsNoOrphanAlarm()
    {
        // Test cluster, 2026-12-15: during Checkpoint-VM on slow storage the .avhdx existed one cycle before the VM's
        // listing showed the chain, and that cycle logged the orphan Error on the VM's own host.
        var volume = NewVolume();
        var vm = _hyperV.AddVm("k3s-w1", VmState.Running, FakeHyperVHost.Disk(DiskPath(volume)));
        await Cycle();

        var child = Checkpoint(volume);                       // the file is there, the listing still shows the .vhdx
        _time.Advance(TimeSpan.FromSeconds(10));
        await Cycle();
        _hyperV.SetDisks(vm.Id, FakeHyperVHost.Disk(child)); // now Hyper-V lists the chain
        _time.Advance(TimeSpan.FromSeconds(10));
        await Cycle();
        _time.Advance(VolumeReconciler.OrphanCheckpointGrace);
        await Cycle();

        Assert.DoesNotContain(_log.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal(vm.Id, Assert.IsType<LeaseFound>((await _leases.ReadAsync(volume, CancellationToken.None)).Value).Lease.OwnerVmId);
    }

    [Fact]
    public async Task OrphanChild_WhileTheLeaseCantBeRead_IsNeverAnError()
    {
        var volume = NewVolume();
        Checkpoint(volume);
        await _leases.TryAcquireAsync(volume, Guid.NewGuid(), "k3s-w1", CancellationToken.None);
        _faulty.ContendedReads.Add(volume);

        for (var cycle = 0; cycle < 4; cycle++)
        {
            await Cycle();
            _time.Advance(VolumeReconciler.OrphanCheckpointGrace);
        }

        Assert.DoesNotContain(_log.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains(Logged(LogLevel.Debug), e => e.Message.Contains("its lease can't be read this cycle", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACheckpointOfAVmOnAnotherHost_IsDebugHere_ButStaysChained()
    {
        // Test cluster, 2026-12-15: the host whose VMs don't have the volume can never read the chain (the other host's VM
        // holds the file open) and warned twice about every checkpoint taken over there.
        var theirs = NewVolume("pvc-theirs");
        var theirChild = Checkpoint(theirs);
        _hyperV.SizeErrors.Add(theirChild);
        var remoteVm = Guid.NewGuid();
        var otherHost = new LeaseStore(_rootState, Opt.Of(_leaseOptions), new HostIdentity("hv02", "hv02.example.test"), _time, new ListLogger<LeaseStore>());
        await otherHost.TryAcquireAsync(theirs, remoteVm, "k3s-w1", CancellationToken.None);
        var nobodys = NewVolume("pvc-nobodys");
        var nobodysChild = Checkpoint(nobodys);
        _hyperV.SizeErrors.Add(nobodysChild);
        var vm = _hyperV.AddVm("node-1", VmState.Running);

        await Cycle();

        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning && e.Message.Contains(theirs.ToString(), StringComparison.Ordinal));
        Assert.Contains(Logged(LogLevel.Debug), e => e.Message.Contains("Cannot read the checkpoint chain", StringComparison.Ordinal) && e.Message.Contains("host hv02", StringComparison.Ordinal));
        Assert.Contains(Logged(LogLevel.Debug), e => e.Message.Contains($"Volume {theirs} is in a Hyper-V checkpoint chain", StringComparison.Ordinal));
        Assert.True(Assert.Single(_inventory.Current!.Volumes, v => v.Key == theirs).InCheckpointChain);
        Assert.Equal(ErrorCode.InCheckpointChain, ErrorOf(await Attach(theirs, vm)).Code);

        // A volume nobody holds is still warned about.
        Assert.Contains(Logged(LogLevel.Warning), e => e.Message.Contains("Cannot read the checkpoint chain", StringComparison.Ordinal) && e.Message.Contains(nobodys.ToString(), StringComparison.Ordinal));
        Assert.Contains(Logged(LogLevel.Warning), e => e.Message.Contains($"Volume {nobodys} is in a Hyper-V checkpoint chain", StringComparison.Ordinal));

        // The merge over there: out of the chain again, quietly.
        File.Delete(theirChild);
        await Cycle();
        Assert.DoesNotContain(Logged(LogLevel.Information), e => e.Message.Contains($"Volume {theirs} is no longer in a checkpoint chain", StringComparison.Ordinal));
        Assert.Contains(Logged(LogLevel.Debug), e => e.Message.Contains($"Volume {theirs} is no longer in a checkpoint chain", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ListVolumes_ReportsCheckpointChildren()
    {
        var chained = NewVolume("pvc-a");
        var plain = NewVolume("pvc-b");
        Checkpoint(chained);
        Checkpoint(chained);
        var vm = _hyperV.AddVm("node-1", VmState.Running);
        await Cycle();

        var list = Assert.IsType<VolumeListResponse>((await WireDisclosure.Check(_poolHandler.ListVolumesAsync(new ListVolumesRequest(), As(vm), CancellationToken.None), _root.Path)).Value);

        var a = Assert.Single(list.Volumes, v => v.Name == chained.Name);
        var b = Assert.Single(list.Volumes, v => v.Name == plain.Name);
        Assert.True(a.InCheckpointChain);
        Assert.Equal(2, a.CheckpointChildCount);
        Assert.False(b.InCheckpointChain);
        Assert.Equal(0, b.CheckpointChildCount);
        Assert.Equal(2, list.Volumes.Count); // the .avhdx files aren't volumes
    }

    // ---- Reconciler ----

    [Fact]
    public async Task RunningVmThroughChain_HoldsAndRenewsTheLease()
    {
        var volume = NewVolume();
        var child = Checkpoint(volume);
        var vm = _hyperV.AddVm("node-1", VmState.Running, FakeHyperVHost.Disk(child));
        await Cycle();

        var first = Assert.IsType<LeaseFound>((await _leases.ReadAsync(volume, CancellationToken.None)).Value).Lease;
        Assert.Equal(vm.Id, first.OwnerVmId);
        Assert.Contains(Logged(LogLevel.Warning), e => e.Message.Contains("checkpoint chain", StringComparison.Ordinal) && e.Message.Contains(volume.ToString(), StringComparison.Ordinal));

        _time.Advance(TimeSpan.FromSeconds(_leaseOptions.RenewIntervalSeconds + 1));
        await Cycle();

        var renewed = Assert.IsType<LeaseFound>((await _leases.ReadAsync(volume, CancellationToken.None)).Value).Lease;
        Assert.True(renewed.RenewedUtc > first.RenewedUtc);
        Assert.IsType<LeaseHeldByOther>((await _leases.TryAcquireAsync(volume, Guid.NewGuid(), "intruder", CancellationToken.None)).Value);
        Assert.Single(Logged(LogLevel.Warning), e => e.Message.Contains("is in a Hyper-V checkpoint chain", StringComparison.Ordinal));

        var attached = Assert.Single(_inventory.Current!.AttachedTo(vm.Id));
        Assert.True(attached.Attachment.InCheckpointChain);
        Assert.Equal(child, attached.Attachment.Path, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OffVmThroughChain_IsNotDetached_KeepsTheLease_AndErrorsAtMostEveryTenMinutes()
    {
        var volume = NewVolume();
        var child = Checkpoint(volume);
        var vm = _hyperV.AddVm("node-1", VmState.Off, FakeHyperVHost.Disk(child));

        await Cycle();
        await Cycle();

        Assert.Empty(_hyperV.Removed);
        Assert.Empty(_hyperV.RemoveRefusals);
        Assert.Single(_hyperV.Get(vm.Id).Disks);
        Assert.Equal(vm.Id, Assert.IsType<LeaseFound>((await _leases.ReadAsync(volume, CancellationToken.None)).Value).Lease.OwnerVmId);
        bool IsChainError(LogEntry e) => e.Message.Contains("which is off, through a checkpoint chain", StringComparison.Ordinal);
        var error = Assert.Single(Logged(LogLevel.Error), IsChainError);
        Assert.Contains("node-1", error.Message, StringComparison.Ordinal);
        Assert.Contains(child, error.Message, StringComparison.OrdinalIgnoreCase);

        _time.Advance(TimeSpan.FromMinutes(5));
        await Cycle();
        Assert.Single(Logged(LogLevel.Error), IsChainError);

        _time.Advance(VolumeReconciler.ChainErrorInterval);
        await Cycle();
        Assert.Equal(2, Logged(LogLevel.Error).Count(IsChainError));
        Assert.True(File.Exists(child));
    }

    [Fact]
    public async Task ChainClears_NormalHandlingResumes()
    {
        var volume = NewVolume();
        var child = Checkpoint(volume);
        var vm = _hyperV.AddVm("node-1", VmState.Off, FakeHyperVHost.Disk(child));
        await Cycle();
        Assert.Empty(_hyperV.Removed);

        // Someone merged the checkpoint: the VM has the .vhdx again and the .avhdx is gone.
        File.Delete(child);
        _hyperV.Parents.Remove(child);
        _hyperV.SetDisks(vm.Id, FakeHyperVHost.Disk(DiskPath(volume)));
        await Cycle();

        Assert.Contains(Logged(LogLevel.Information), e => e.Message.Contains("no longer in a checkpoint chain", StringComparison.Ordinal));
        Assert.Single(_hyperV.Removed); // the off VM's disk is freed as usual
        Assert.False(_inventory.Current!.Volumes.Single(v => v.Key == volume).InCheckpointChain);
        Assert.IsType<NoLease>((await _leases.ReadAsync(volume, CancellationToken.None)).Value);
    }

    [Fact]
    public async Task VmWithManagedDisks_AndCheckpointsEnabled_IsWarnedOnce()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, FakeHyperVHost.Disk(DiskPath(volume)));
        _hyperV.AddVm("no-disks", VmState.Running);
        _hyperV.Checkpoints[vm.Id] = new VmCheckpoints(0, CheckpointType.Standard);

        await Cycle();
        await Cycle();

        var warning = Assert.Single(Logged(LogLevel.Warning), e => e.Message.Contains("checkpoint type is", StringComparison.Ordinal));
        Assert.Contains("node-1", warning.Message, StringComparison.Ordinal);
        Assert.Contains("Set-VM", warning.Message, StringComparison.Ordinal);
    }

    // ---- Handshake ----

    [Fact]
    public async Task Handshake_ReportsChainAndCheckpointWarnings()
    {
        var volume = NewVolume();
        var child = Checkpoint(volume);
        var vm = _hyperV.AddVm("node-1", VmState.Running, FakeHyperVHost.Disk(child, 0, 2));
        _hyperV.Checkpoints[vm.Id] = new VmCheckpoints(1, CheckpointType.Production);
        await Cycle();

        var handshake = Assert.IsType<HandshakeResponse>(WireDisclosure.Check(new HandshakeHandler(_rootState, _inventory, _poolFolders, new HostIdentity(), TestCluster.Configured, new FakeHostSync())
            .Handle(new HandshakeRequest(), As(vm)), _root.Path).Value);

        var disk = Assert.Single(handshake.AttachedDisks);
        Assert.True(disk.InCheckpointChain);
        Assert.Equal(Path.GetFileName(child), disk.AttachedFile, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(volume.Name, disk.Name);
        Assert.Equal([HandshakeWarningCode.CheckpointsEnabled, HandshakeWarningCode.HasCheckpoints], handshake.Warnings.Select(w => w.Code));
    }

    [Fact]
    public async Task Handshake_NoWarnings_WhenCheckpointsDisabled()
    {
        var volume = NewVolume();
        var vm = _hyperV.AddVm("node-1", VmState.Running, FakeHyperVHost.Disk(DiskPath(volume)));
        await Cycle();

        var handshake = Assert.IsType<HandshakeResponse>(WireDisclosure.Check(new HandshakeHandler(_rootState, _inventory, _poolFolders, new HostIdentity(), TestCluster.Configured, new FakeHostSync())
            .Handle(new HandshakeRequest(), As(vm)), _root.Path).Value);

        Assert.Empty(handshake.Warnings);
        var disk = Assert.Single(handshake.AttachedDisks);
        Assert.False(disk.InCheckpointChain);
        Assert.Equal(volume.Name + ".vhdx", disk.AttachedFile, StringComparer.OrdinalIgnoreCase);
    }
}
