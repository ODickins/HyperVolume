using System.Text.Json;
using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Shared;
using HyperVolume.Agent.Support.View;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Agent.Tests.Shared;

/// <summary>
/// Plan 07's unchanged-behaviour guard over the existing agent: a VM with a shared volume's <c>disk.vhds</c> and its
/// member <c>.avhdx</c> attached (paths under <c>VhdRoot\_shared</c>) goes through the exclusive reconciler, an exclusive
/// attach (its checkpoint check binds every attached disk), <c>getVolume</c>, the handshake, <c>volume show</c> and the
/// support host view. Each runs once before the shared disks are attached and once after, on the same root: the
/// shared paths get no <c>GetVirtualDiskInfoAsync</c>/<c>GetVirtualDiskSizeAsync</c> call, no new Warning or Error is
/// logged, and the inventory, the handshake's managed disks and the verdicts are identical.
/// </summary>
public sealed class UnchangedBehaviourGuardTests : IDisposable
{
    private const long GiB = 1024L * 1024 * 1024;

    private readonly SharedFixture _f = new();
    private readonly RecordingHyperVHost _hyperV;
    private readonly VirtualMachine _other;

    public UnchangedBehaviourGuardTests()
    {
        _hyperV = new RecordingHyperVHost(_f.HyperV);
        _other = _f.AddVm("node-2");
    }

    public void Dispose() => _f.Dispose();

    private string Root => _f.Root;

    private string SharedDisk => _f.DiskPath("pvc-s");

    private string SharedMember => Path.Combine(_f.Folder("pvc-s"), "disk_6F1C9B9E-34B5-4B8E-9E0F-0C7E3A1B2C3D.avhdx");

    private sealed record Run(string Inventory, string Handshake, string GetVolume, string VolumeShow, string HostVolumes, string HostProblems, IReadOnlyList<string> Warnings);

    /// <summary>Puts the shared volume's files on disk and attaches the .vhds to node-1 and the member to node-2.</summary>
    private void AttachSharedDisks()
    {
        Directory.CreateDirectory(_f.Folder("pvc-s"));
        File.WriteAllText(SharedDisk, "vhds");
        File.WriteAllText(SharedMember, "member");
        var vm = _f.HyperV.Get(_f.Vm.Id);
        _f.HyperV.SetDisks(vm.Id, [.. vm.Disks, FakeHyperVHost.Disk(SharedDisk, 0, 5)]);
        _f.HyperV.SetDisks(_other.Id, FakeHyperVHost.Disk(SharedMember, 0, 6));
    }

    private async Task<Run> RunEverythingAsync(string attachName)
    {
        var warnings = new List<string>();
        var leases = new LeaseStore(_f.RootState, Opt.Of(_f.LeaseOptions), new HostIdentity(), _f.Time, new ListLogger<LeaseStore>());
        var catalog = TestPools.Catalog(_f.Pools, _f.ReconcilerOptions);

        // 1. The exclusive reconciler.
        var reconcilerLog = new ListLogger<VolumeReconciler>();
        using (var reconciler = new VolumeReconciler(Opt.Of(_f.ReconcilerOptions), Opt.Of(_f.LeaseOptions), _f.RootState, _hyperV, leases, _f.VolumeLocks,
                   _f.Inventory, catalog, _f.PoolFolders, _f.ClusterConfig, _f.Time, reconcilerLog))
        {
            await reconciler.RunCycleAsync(default);
        }

        warnings.AddRange(reconcilerLog.Entries.Where(e => e.Level >= LogLevel.Warning).Select(e => e.Message));
        var snapshot = _f.Inventory.Current!;
        var inventory = JsonSerializer.Serialize(new
        {
            Volumes = snapshot.Volumes.Select(v => new { v.Pool, v.Name, v.VirtualSizeBytes, v.Attachments, v.Lease, v.Children }),
            snapshot.Pools,
            Vms = snapshot.Vms.Values.OrderBy(v => v.VmName).Select(v => new { v.VmName, v.State, Pool = (v.Assignment.Value as PoolAssigned)?.Pool.Name }),
        });

        // 2. An exclusive attach: its checkpoint check binds every attached disk of every VM.
        var handlerLog = new ListLogger<VolumeRequestHandler>();
        var handler = new VolumeRequestHandler(_f.RootState, _f.Inventory, _f.PoolFolders, _hyperV, leases, _f.VolumeLocks, new PoolLocks(),
            new PoolQuotaLock(new ListLogger<PoolQuotaLock>()), new LivePoolSettings(catalog, _f.ClusterConfig, new ListLogger<LivePoolSettings>()), _f.VmLocks,
            new PoolCapacity(_f.DiskSpace, Opt.Of(new CapacityOptions()), new VirtualDiskSizeCache(_hyperV)), Opt.Of(new CapacityOptions()), _f.ClusterConfig, _f.Time, handlerLog);
        Assert.IsType<VolumeAttachedResponse>(WireDisclosure.Check(await handler.AttachAsync(new AttachVolumeRequest { Name = attachName }, _f.As(), default), Root).Value);
        Assert.IsType<VolumeDetachedResponse>((await handler.DetachAsync(new DetachVolumeRequest { Name = attachName }, _f.As(), default)).Value);
        warnings.AddRange(handlerLog.Entries.Where(e => e.Level >= LogLevel.Warning).Select(e => e.Message));

        // 3. getVolume of the exclusive volume node-1 has.
        var poolLog = new ListLogger<PoolRequestHandler>();
        var pools = new PoolRequestHandler(new CallerPools(_f.Inventory, _f.RootState, _f.PoolFolders), new PoolCapacity(_f.DiskSpace, Opt.Of(new CapacityOptions()), new VirtualDiskSizeCache(_hyperV)),
            leases, new VirtualDiskSizeCache(_hyperV), new CheckpointInspector(_hyperV), _hyperV, _f.Time, poolLog);
        var getVolume = JsonSerializer.Serialize(WireDisclosure.Check(await pools.GetVolumeAsync(new GetVolumeRequest { Name = "pvc-x" }, _f.As(), default), Root));
        warnings.AddRange(poolLog.Entries.Where(e => e.Level >= LogLevel.Warning).Select(e => e.Message));

        // 4. The handshake: managed disks only.
        var handshake = Assert.IsType<HandshakeResponse>(new HandshakeHandler(_f.RootState, _f.Inventory, _f.PoolFolders, new HostIdentity(), _f.ClusterConfig, new FakeHostSync())
            .Handle(new HandshakeRequest(), _f.As()).Value);
        var handshakeView = JsonSerializer.Serialize(new { handshake.AttachedDisks, handshake.ManagedAttachedCount, handshake.Warnings, handshake.Pool });

        // 5. volume show.
        var settingsPath = Path.Combine(Root, "..", Path.GetFileName(Root) + "-agent.json");
        File.WriteAllText(settingsPath, $$"""{ "Agent": { "VhdRoot": {{JsonSerializer.Serialize(Root)}} } }""");
        var output = new StringWriter();
        var error = new StringWriter();
        Assert.Equal(VolumeCommand.ExitSuccess, await VolumeCommand.RunAsync(["show", "--name", "pvc-x"], new VolumeCommandContext(settingsPath, "hv01", _f.Time, () => true, _hyperV, output, error)));
        File.Delete(settingsPath);

        // 6. The support host view.
        var listing = ((VirtualMachineList)(await _hyperV.GetVirtualMachinesAsync(default)).Value!).Machines;
        var view = await HostView.BuildAsync(new HostViewInput(Root, "hv01", _f.Time.GetUtcNow(), new Agent.Support.VmScope(listing, listing, 0, _f.Time.GetUtcNow(), null),
            new Agent.Support.ReadOnlyHyperVHost(_hyperV), VolumeFiles.Stat, _f.LeaseOptions, _f.ReconcilerOptions, PoolCatalog.For(_f.Pools, _f.ReconcilerOptions), [], "Running"), null, default);

        return new Run(inventory, handshakeView, getVolume, output + error.ToString(),
            JsonSerializer.Serialize(view.Volumes.Volumes), string.Join("\n", view.Problems), warnings);
    }

    [Fact]
    public async Task SharedDisksUnderShared_ChangeNothingTheExistingAgentDoes()
    {
        await _f.InventoryAsync();
        var exclusive = new VolumeRequestHandler(_f.RootState, _f.Inventory, _f.PoolFolders, _f.HyperV,
            new LeaseStore(_f.RootState, Opt.Of(_f.LeaseOptions), new HostIdentity(), _f.Time, new ListLogger<LeaseStore>()), _f.VolumeLocks, new PoolLocks(),
            new PoolQuotaLock(new ListLogger<PoolQuotaLock>()), new LivePoolSettings(TestPools.Catalog(_f.Pools, _f.ReconcilerOptions), _f.ClusterConfig, new ListLogger<LivePoolSettings>()),
            _f.VmLocks, new PoolCapacity(_f.DiskSpace, Opt.Of(new CapacityOptions()), new VirtualDiskSizeCache(_f.HyperV)), Opt.Of(new CapacityOptions()), _f.ClusterConfig, _f.Time,
            new ListLogger<VolumeRequestHandler>());
        foreach (var name in new[] { "pvc-x", "pvc-y", "pvc-z" })
        {
            Assert.IsType<VolumeResponse>((await exclusive.CreateAsync(new CreateVolumeRequest { Name = name, SizeBytes = GiB }, _f.As(), default)).Value);
        }

        await exclusive.AttachAsync(new AttachVolumeRequest { Name = "pvc-x" }, _f.As(), default);

        var before = await RunEverythingAsync("pvc-y");
        _hyperV.Paths.Clear();

        AttachSharedDisks();
        var after = await RunEverythingAsync("pvc-z");

        Assert.DoesNotContain(_hyperV.Paths, p => SharedVolumeFiles.IsUnderShared(Root, p));
        Assert.Equal(before.Inventory, after.Inventory);
        Assert.Equal(before.Handshake, after.Handshake);
        Assert.Equal(before.GetVolume, after.GetVolume);
        Assert.Equal(before.VolumeShow, after.VolumeShow);
        Assert.Equal(before.HostVolumes, after.HostVolumes);
        Assert.Equal(before.HostProblems, after.HostProblems);
        Assert.Equal(before.Warnings, after.Warnings);
    }

    [Fact]
    public async Task CheckpointInspector_ShortCircuitsSharedPaths_WithNoHyperVCall_AndEveryOtherPathAsBefore()
    {
        var inspector = new CheckpointInspector(_hyperV);
        Assert.IsType<UnmanagedDisk>((await inspector.BindAsync(Root, FakeHyperVHost.Disk(SharedDisk), default)).Value);
        Assert.IsType<UnmanagedDisk>((await inspector.BindAsync(Root, FakeHyperVHost.Disk(SharedMember), default)).Value);
        Assert.Empty(_hyperV.Paths);

        // Not under _shared: as before (an unknown disk under the root is walked; a managed one is direct).
        Assert.IsType<UnmanagedDisk>((await inspector.BindAsync(Root, FakeHyperVHost.Disk(Path.Combine(Root, "other", "disk.vhds")), default)).Value);
        Assert.Single(_hyperV.Paths);
        Assert.IsType<ManagedDisk>((await inspector.BindAsync(Root, FakeHyperVHost.Disk(VolumeFiles.DiskPath(Root, new VolumeKey("_default", "pvc-a"))), default)).Value);
    }

    /// <summary>The existing fake (unchanged) behind a recorder of every disk path Hyper-V is asked to read.</summary>
    private sealed class RecordingHyperVHost(FakeHyperVHost inner) : IHyperVHost
    {
        public List<string> Paths { get; } = [];

        public Task<VirtualMachineQueryResult> GetVirtualMachinesAsync(CancellationToken cancellationToken) => inner.GetVirtualMachinesAsync(cancellationToken);

        public Task<DiskRemovalResult> RemoveDiskAsync(Guid vmId, AttachedVirtualDisk disk, CancellationToken cancellationToken) => inner.RemoveDiskAsync(vmId, disk, cancellationToken);

        public Task<VirtualDiskSizeResult> GetVirtualDiskSizeAsync(string path, CancellationToken cancellationToken)
        {
            Paths.Add(path);
            return inner.GetVirtualDiskSizeAsync(path, cancellationToken);
        }

        public Task<VirtualDiskInfoResult> GetVirtualDiskInfoAsync(string path, CancellationToken cancellationToken)
        {
            Paths.Add(path);
            return inner.GetVirtualDiskInfoAsync(path, cancellationToken);
        }

        public Task<DiskCreateResult> CreateVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken) => inner.CreateVirtualDiskAsync(path, sizeBytes, cancellationToken);

        public Task<DiskAttachResult> AttachDiskAsync(Guid vmId, string path, CancellationToken cancellationToken) => inner.AttachDiskAsync(vmId, path, cancellationToken);

        public Task<DiskResizeResult> ResizeVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken) => inner.ResizeVirtualDiskAsync(path, sizeBytes, cancellationToken);
    }
}
