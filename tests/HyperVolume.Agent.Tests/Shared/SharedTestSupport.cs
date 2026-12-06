using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Shared;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Tests.Shared;

/// <summary>
/// In-memory VHD Set calls over the existing <see cref="FakeHyperVHost"/> (used unchanged): attach and removal go through
/// its own slot logic, so a shared and an exclusive attach to one VM share the same occupancy. Create writes the
/// <c>.vhds</c> and its member <c>disk_&lt;GUID&gt;.avhdx</c> as files.
/// </summary>
public sealed class FakeSharedDiskHost(FakeHyperVHost hyperV) : ISharedDiskHost
{
    public List<string> Calls { get; } = [];

    public Dictionary<string, long> Sizes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<Guid, VmCriticalErrorAction> CriticalErrorActions { get; } = [];

    public string? CreateError { get; set; }

    public HyperVError? AttachError { get; set; }

    /// <summary>When set, attaches hang until it completes (an abandoned call), then attach.</summary>
    public TaskCompletionSource? AttachHang { get; set; }

    /// <summary>Runs at the start of every attach call (tests interleave other events with it).</summary>
    public Action? DuringAttach { get; set; }

    /// <summary>With <see cref="AttachHang"/>: the hung call ends cancelled when its token fires.</summary>
    public bool AttachHangObservesToken { get; set; }

    /// <summary>When set, <see cref="GetVhdSetInfoAsync"/> hangs until it completes.</summary>
    public TaskCompletionSource? InfoHang { get; set; }

    public string? InfoError { get; set; }

    public string? MembersError { get; set; }

    /// <summary>What persistent-reservation validation answers (default supported).</summary>
    public Func<string, SharedStorageResult> Validate { get; set; } = _ => new SharedStorageSupported();

    /// <summary>Extra member paths <see cref="GetVhdSetMembersAsync"/> reports (a checkpoint added outside the agent).</summary>
    public List<string> ExtraMembers { get; } = [];

    public Task<VhdSetCreateResult> CreateVhdSetAsync(string path, long sizeBytes, CancellationToken cancellationToken)
    {
        Calls.Add($"create {Path.GetFileName(path)}");
        if (CreateError is { } error)
        {
            return Task.FromResult<VhdSetCreateResult>(new HyperVError(error, "job error 32768"));
        }

        File.WriteAllText(path, "vhds");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, $"disk_{Guid.NewGuid().ToString().ToUpperInvariant()}.avhdx"), "member");
        Sizes[path] = sizeBytes;
        return Task.FromResult<VhdSetCreateResult>(new VhdSetCreated(path, sizeBytes));
    }

    public Task<VhdSetMembersResult> GetVhdSetMembersAsync(string path, CancellationToken cancellationToken)
    {
        Calls.Add($"members {Path.GetFileName(path)}");
        if (MembersError is { } error)
        {
            return Task.FromResult<VhdSetMembersResult>(new HyperVError(error));
        }

        var folder = Path.GetDirectoryName(path)!;
        var members = Directory.EnumerateFiles(folder, "disk_*.avhdx").Concat(ExtraMembers).Prepend(path).ToList();
        return Task.FromResult<VhdSetMembersResult>(new VhdSetMembers(members));
    }

    public Task<SharedStorageResult> ValidateSharedStorageAsync(string path, CancellationToken cancellationToken)
    {
        Calls.Add($"validate {Path.GetFileName(path)}");
        return Task.FromResult(Validate(path));
    }

    public async Task<DiskAttachResult> AttachSharedDiskAsync(Guid vmId, string path, CancellationToken cancellationToken)
    {
        Calls.Add($"attach {vmId}");
        DuringAttach?.Invoke();
        if (AttachHang is { } hang)
        {
            // Stuck in Hyper-V (ignores its token, as a hung native call does, unless AttachHangObservesToken: the call then
            // ends cancelled while the job goes on); attaches when released.
            await (AttachHangObservesToken ? hang.Task.WaitAsync(cancellationToken) : hang.Task).ConfigureAwait(false);
            return await hyperV.AttachDiskAsync(vmId, path, CancellationToken.None);
        }

        if (AttachThenFail)
        {
            // Hyper-V attached the disk but the call still reported a failure.
            await hyperV.AttachDiskAsync(vmId, path, cancellationToken);
            return new HyperVError("job reported failure after adding the disk (test)", "job error 32768");
        }

        return AttachError is { } error ? error : await hyperV.AttachDiskAsync(vmId, path, cancellationToken);
    }

    /// <summary>The next attaches succeed in Hyper-V but answer a (non-timeout) failure.</summary>
    public bool AttachThenFail { get; set; }

    /// <summary>Runs inside every resize (to observe what is held while the Hyper-V job runs).</summary>
    public Func<Task>? DuringResize { get; set; }

    public async Task<DiskRemovalResult> RemoveSharedDiskAsync(Guid vmId, AttachedVirtualDisk disk, IReadOnlyCollection<string> recordedMembers, CancellationToken cancellationToken)
    {
        Calls.Add($"remove {vmId}");
        if (Path.GetExtension(disk.Path).Equals(".avhdx", StringComparison.OrdinalIgnoreCase))
        {
            // A VHD Set member (the exclusive fake, like CimHyperVHost, refuses every .avhdx): taken off the VM here.
            var vm = hyperV.Get(vmId);
            hyperV.SetDisks(vmId, [.. vm.Disks.Where(d => d != disk)]);
            return new DiskRemoved();
        }

        return await hyperV.RemoveDiskAsync(vmId, disk, cancellationToken);
    }

    public async Task<DiskResizeResult> ResizeVhdSetAsync(string path, long sizeBytes, CancellationToken cancellationToken)
    {
        Calls.Add($"resize {sizeBytes}");
        if (DuringResize is { } hook)
        {
            await hook();
        }

        Sizes[path] = sizeBytes;
        return new VirtualDiskResized(path, sizeBytes);
    }

    public Task<VirtualDiskInfoResult> GetVhdSetInfoAsync(string path, CancellationToken cancellationToken)
    {
        Calls.Add("info");
        if (InfoHang is { } hang)
        {
            return hang.Task.ContinueWith<VirtualDiskInfoResult>(_ => new HyperVError("released (test)"), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        if (InfoError is { } error)
        {
            return Task.FromResult<VirtualDiskInfoResult>(new HyperVError(error));
        }

        return Task.FromResult<VirtualDiskInfoResult>(Sizes.TryGetValue(path, out var size)
            ? new VirtualDiskInfo(path, VirtualDiskType.Dynamic, null, size, "{SET-" + Path.GetFileName(Path.GetDirectoryName(path)) + "}")
            : new HyperVError($"{path} not found (test)"));
    }

    public Task<CriticalErrorActionResult> GetCriticalErrorActionAsync(Guid vmId, CancellationToken cancellationToken)
    {
        Calls.Add($"critical {vmId}");
        return Task.FromResult<CriticalErrorActionResult>(new CriticalErrorActionRead(CriticalErrorActions.GetValueOrDefault(vmId, VmCriticalErrorAction.None)));
    }
}

/// <summary>Cluster settings under test control: not clustered unless set.</summary>
public sealed class FakeClusterVmSettings : IClusterVmSettingsLookup
{
    public Dictionary<Guid, ClusterVmSettingsResult> Results { get; } = [];

    public int Calls { get; private set; }

    /// <summary>Runs inside every lookup (to observe what the caller holds while a slow lookup runs).</summary>
    public Func<Task>? DuringGet { get; set; }

    public async Task<ClusterVmSettingsResult> GetAsync(Guid vmId, CancellationToken cancellationToken)
    {
        Calls++;
        if (DuringGet is { } hook)
        {
            await hook();
        }

        return Results.TryGetValue(vmId, out var result) ? result : new ClusterVmSettingsResult(new VmNotClustered());
    }
}

/// <summary>The failover cluster's VM resources under test control.</summary>
public sealed class FakeClusterVms : IClusterVmLookup
{
    public ClusterVmLookupResult Result { get; set; } = new NotAClusterNode();

    public List<Guid> Asked { get; } = [];

    public ClusterVmLookupResult Find(Guid vmId)
    {
        Asked.Add(vmId);
        return Result;
    }
}

/// <summary>
/// A whole agent's shared side over a temp root: the existing fakes for Hyper-V and the root, a real
/// <see cref="HolderLeaseStore"/>, a real inventory (one exclusive reconcile cycle assigns pools) and the shared service.
/// Every reply a helper returns went through <see cref="WireDisclosure.Check(AgentResponse, string)"/>.
/// </summary>
public sealed class SharedFixture : IDisposable
{
    public const long GiB = 1024L * 1024 * 1024;
    public const string Pool = PoolNames.DefaultFolder;

    private readonly TempDirectory _root = new();

    public SharedFixture()
    {
        File.WriteAllText(VhdRootMarker.PathFor(_root.Path), "");
        RootState = new FakeRootState(_root.Path);
        Holders = new HolderLeaseStore(RootState, Opt.Of(LeaseOptions), new HostIdentity(), Time, new ListLogger<HolderLeaseStore>());
        PoolFolders = new PoolFolders(RootState, new PlainPoolFolderCreator(), TestKeys.Store(), new ListLogger<PoolFolders>());
        SharedDisks = new FakeSharedDiskHost(HyperV);
        Listing = new SharedHyperVListing(() => HyperV);
        Service = NewService();
        Vm = HyperV.AddVm("node-1", VmState.Running);
        HyperV.OtherDevices[Vm.Id] = [(0, 0)];
    }

    public string Root => _root.Path;

    public ManualTimeProvider Time { get; } = ManualTimeProvider.AtDefaultStart();

    public FakeHyperVHost HyperV { get; } = new();

    public FakeSharedDiskHost SharedDisks { get; }

    public SharedHyperVListing Listing { get; }

    public FakeRootState RootState { get; }

    public LeasesOptions LeaseOptions { get; } = new() { TtlSeconds = 120, RenewIntervalSeconds = 30 };

    public ReconcilerOptions ReconcilerOptions { get; } = new() { IntervalSeconds = 10 };

    public PoolsOptions Pools { get; } = new() { Overrides = [new PoolOverrideOptions { Name = "small", QuotaGB = 3, MaxVolumes = 2, VmNamePatterns = ["small-*"] }] };

    public TestOptionsMonitor<SharedVolumesOptions> SharedOptions { get; } = Opt.Of(new SharedVolumesOptions { Enabled = true });

    public FakeClusterConfig ClusterConfig { get; } = TestCluster.Configured;

    public FakeClusterVmSettings ClusterSettings { get; } = new();

    public FakeClusterVms ClusterVms { get; } = new();

    public FakeDiskSpace DiskSpace { get; } = new();

    public VolumeInventory Inventory { get; } = new();

    public VolumeLocks VolumeLocks { get; } = new();

    public SharedVolumeLocks SharedLocks { get; } = new();

    public VmLocks VmLocks { get; } = new();

    public HolderLeaseStore Holders { get; }

    public PoolFolders PoolFolders { get; }

    public SharedVolumeService Service { get; }

    public ListLogger<SharedVolumeService> ServiceLog { get; } = new();

    public VirtualMachine Vm { get; private set; }

    public SharedVolumeService NewService(SharedVolumeLocks? locks = null, ISharedDiskHost? disks = null, PendingSharedAttaches? pending = null, Func<string, VolumeFileStat>? statFile = null) => new(
        RootState, Inventory, PoolFolders, new PlainPoolFolderCreator(), Listing, disks ?? SharedDisks, Holders, locks ?? SharedLocks, new PoolLocks(),
        new PoolQuotaLock(new ListLogger<PoolQuotaLock>()),
        new LivePoolSettings(TestPools.Catalog(Pools, ReconcilerOptions), ClusterConfig, new ListLogger<LivePoolSettings>()), VmLocks,
        new PoolCapacity(DiskSpace, Opt.Of(new CapacityOptions()), new VirtualDiskSizeCache(HyperV)), Opt.Of(new CapacityOptions()), SharedOptions,
        ClusterConfig, ClusterSettings, Time, ServiceLog, pendingAttaches: pending)
    {
        StatFile = statFile ?? VolumeFiles.Stat,
        VolumeLockTimeout = TimeSpan.FromMilliseconds(300),
    };

    public SharedVolumeReconciler NewReconciler(ListLogger<SharedVolumeReconciler>? log = null, SharedHyperVListing? listing = null, ISharedDiskHost? disks = null, PendingSharedAttaches? pending = null) => new(
        Opt.Of(ReconcilerOptions), Opt.Of(LeaseOptions), SharedOptions, RootState, ClusterConfig, listing ?? Listing, disks ?? SharedDisks, Holders, SharedLocks,
        TestPools.Catalog(Pools, ReconcilerOptions), ClusterSettings, ClusterVms, new SharedVolumeInventory(), Time, log ?? new ListLogger<SharedVolumeReconciler>(), pendingAttaches: pending)
    {
        VolumeLockWait = TimeSpan.FromMilliseconds(100),
    };

    /// <summary>One exclusive reconcile cycle, so the inventory knows every VM and its pool.</summary>
    public async Task InventoryAsync()
    {
        using var reconciler = new VolumeReconciler(
            Opt.Of(ReconcilerOptions), Opt.Of(LeaseOptions), RootState, HyperV, new Leases.LeaseStore(RootState, Opt.Of(LeaseOptions), new HostIdentity(), Time, new ListLogger<Leases.LeaseStore>()),
            VolumeLocks, Inventory, TestPools.Catalog(Pools, ReconcilerOptions), PoolFolders, ClusterConfig, Time, new ListLogger<VolumeReconciler>());
        await reconciler.RunCycleAsync(CancellationToken.None);
    }

    public Handlers.CallerContext As(VirtualMachine? vm = null) => TestCallers.Authorised(Inventory, (vm ?? Vm).Id);

    public VirtualMachine Refresh(VirtualMachine vm) => HyperV.Get(vm.Id);

    public SharedVolumeKey Key(string name, string pool = Pool) => new(pool, name);

    public string Folder(string name, string pool = Pool) => SharedVolumeFiles.VolumeFolder(Root, Key(name, pool));

    public string DiskPath(string name, string pool = Pool) => SharedVolumeFiles.DiskPath(Root, Key(name, pool));

    public SharedVolumeRecord? Record(string name, string pool = Pool) =>
        SharedFileStore.ReadRecord(SharedVolumeFiles.RecordPath(Root, Key(name, pool)), Key(name, pool)).Value is SharedRecordFound found ? found.Record : null;

    public async Task<AgentResponse> Check(Task<AgentResponse> reply) => WireDisclosure.Check(await reply, Root);

    public Task<AgentResponse> Create(string name, long size = GiB, VirtualMachine? vm = null, int slots = 8) =>
        Check(Service.CreateAsync(new CreateSharedVolumeRequest { Name = name, SizeBytes = size, Slots = slots }, As(vm), CancellationToken.None));

    public Task<AgentResponse> CreateHeartbeat(VirtualMachine? vm = null) =>
        Check(Service.CreateAsync(new CreateSharedVolumeRequest { Kind = SharedVolumeKind.O2hb, SizeBytes = GiB, Slots = 1 }, As(vm), CancellationToken.None));

    public Task<AgentResponse> Attach(string name, VirtualMachine? vm = null) =>
        Check(Service.AttachAsync(new AttachSharedVolumeRequest { Name = name }, As(vm), CancellationToken.None));

    public Task<AgentResponse> AttachHeartbeat(VirtualMachine? vm = null) =>
        Check(Service.AttachAsync(new AttachSharedVolumeRequest { Kind = SharedVolumeKind.O2hb }, As(vm), CancellationToken.None));

    public Task<AgentResponse> Detach(string name, VirtualMachine? vm = null) =>
        Check(Service.DetachAsync(new DetachSharedVolumeRequest { Name = name }, As(vm), CancellationToken.None));

    public Task<AgentResponse> Resize(string name, long size, VirtualMachine? vm = null) =>
        Check(Service.ResizeAsync(new ResizeSharedVolumeRequest { Name = name, SizeBytes = size }, As(vm), CancellationToken.None));

    public Task<AgentResponse> Delete(string name, VirtualMachine? vm = null) =>
        Check(Service.DeleteAsync(new DeleteSharedVolumeRequest { Name = name }, As(vm), CancellationToken.None));

    public Task<AgentResponse> Format(string name, long generation, SharedFormatAction action, string? uuid = null, VirtualMachine? vm = null, bool afterFailedMkfs = false) =>
        Check(Service.FormatAsync(new FormatSharedVolumeRequest { Name = name, Generation = generation, Action = action, Uuid = uuid, AfterFailedMkfs = afterFailedMkfs }, As(vm), CancellationToken.None));

    public Task<AgentResponse> Get(string name, VirtualMachine? vm = null) =>
        Check(Service.GetAsync(new GetSharedVolumeRequest { Name = name }, As(vm), CancellationToken.None));

    public Task<AgentResponse> GetSize(string name, VirtualMachine? vm = null) =>
        Check(Service.GetSizeAsync(new GetSharedVolumeSizeRequest { Name = name }, As(vm), CancellationToken.None));

    public Task<AgentResponse> NodeStatus(VirtualMachine? vm = null) =>
        Check(Service.GetNodeStatusAsync(new GetSharedNodeStatusRequest(), As(vm), CancellationToken.None));

    public Task<AgentResponse> GetRecord(VirtualMachine? vm = null) =>
        Check(Service.GetClusterRecordAsync(new GetSharedClusterRecordRequest(), As(vm), CancellationToken.None));

    public Task<AgentResponse> PutRecord(SharedClusterRecord record, long expectedGeneration, VirtualMachine? vm = null) =>
        Check(Service.PutClusterRecordAsync(new PutSharedClusterRecordRequest { Record = record, ExpectedGeneration = expectedGeneration }, As(vm), CancellationToken.None));

    /// <summary>A VM in the default pool, added to Hyper-V (run <see cref="InventoryAsync"/> afterwards).</summary>
    public VirtualMachine AddVm(string name, VmState state = VmState.Running, params AttachedVirtualDisk[] disks)
    {
        var vm = HyperV.AddVm(name, state, disks);
        HyperV.OtherDevices[vm.Id] = [(0, 0)];
        return vm;
    }

    public static SharedRefusedResponse RefusedOf(AgentResponse response) => Assert.IsType<SharedRefusedResponse>(response.Value);

    public static ErrorCode CodeOf(AgentResponse response) => Assert.IsType<ErrorResponse>(response.Value).Code;

    public void Dispose() => _root.Dispose();
}
