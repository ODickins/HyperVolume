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

namespace HyperVolume.Agent.Tests;

public sealed class VolumeRequestHandlerTests : IDisposable
{
    private const long MiB = VolumeRequestHandler.BytesPerMiB;
    private const long GiB = 1024 * MiB;
    private const string DefaultPool = PoolNames.DefaultFolder;

    private readonly TempDirectory _root = new();
    private readonly ManualTimeProvider _time = ManualTimeProvider.AtDefaultStart();
    private readonly FakeHyperVHost _hyperV = new();
    private readonly VolumeInventory _inventory = new();
    private readonly LeasesOptions _leaseOptions = new() { TtlSeconds = 120, RenewIntervalSeconds = 30 };
    private readonly ReconcilerOptions _options = new() { IntervalSeconds = 10 };
    private readonly PoolsOptions _pools = new()
    {
        Overrides = [new PoolOverrideOptions { Name = "small", QuotaGB = 1, VmNamePatterns = ["small-*"] }],
    };

    private readonly VolumeLocks _volumeLocks = new();
    private readonly FakeRootState _rootState;
    private readonly LeaseStore _leases;
    private readonly PoolFolders _poolFolders;
    private readonly VolumeRequestHandler _handler;
    private readonly VirtualMachine _vm;

    public VolumeRequestHandlerTests()
    {
        File.WriteAllText(VhdRootMarker.PathFor(_root.Path), "");
        _rootState = new FakeRootState(_root.Path);
        _leases = new LeaseStore(_rootState, _leaseOptions, new HostIdentity(), _time, new ListLogger<LeaseStore>());
        _poolFolders = new PoolFolders(_rootState, new PlainPoolFolderCreator(), new ListLogger<PoolFolders>());
        _handler = new VolumeRequestHandler(_rootState, _inventory, _poolFolders, _hyperV, _leases, _volumeLocks, new PoolLocks(), new PoolQuotaLock(new ListLogger<PoolQuotaLock>()), new VmLocks(),
            new VirtualDiskSizeCache(_hyperV), _time, new ListLogger<VolumeRequestHandler>());
        _vm = _hyperV.AddVm("node-1", VmState.Running);
        _hyperV.OtherDevices[_vm.Id] = [(0, 0)]; // OS disk
    }

    public void Dispose() => _root.Dispose();

    private VolumeReconciler NewReconciler() => new(
        _options, _leaseOptions, _rootState, _hyperV, _leases, _volumeLocks, _inventory,
        TestPools.Catalog(_pools, _options), _poolFolders, _time, new ListLogger<VolumeReconciler>());

    /// <summary>One reconcile cycle, so the inventory knows every VM and its pool.</summary>
    private async Task Inventory()
    {
        using var reconciler = NewReconciler();
        await reconciler.RunCycleAsync(CancellationToken.None);
    }

    private static CallerContext As(VirtualMachine vm) => new(vm.Id);

    private string DiskPath(string name, string pool = DefaultPool) => VolumeFiles.DiskPath(_root.Path, new VolumeKey(pool, name));

    private Task<AgentResponse> Create(string name, long size, VirtualMachine? vm = null) =>
        _handler.CreateAsync(new CreateVolumeRequest { Name = name, SizeBytes = size }, As(vm ?? _vm), CancellationToken.None);

    private Task<AgentResponse> Attach(string name, VirtualMachine? vm = null) =>
        _handler.AttachAsync(new AttachVolumeRequest { Name = name }, As(vm ?? _vm), CancellationToken.None);

    private Task<AgentResponse> Detach(string name, VirtualMachine? vm = null) =>
        _handler.DetachAsync(new DetachVolumeRequest { Name = name }, As(vm ?? _vm), CancellationToken.None);

    private Task<AgentResponse> Resize(string name, long size, VirtualMachine? vm = null) =>
        _handler.ResizeAsync(new ResizeVolumeRequest { Name = name, SizeBytes = size }, As(vm ?? _vm), CancellationToken.None);

    private static ErrorCode ErrorCodeOf(AgentResponse response) => Assert.IsType<ErrorResponse>(response.Value).Code;

    private async Task<LeaseReadResult> LeaseOf(string name, string pool = DefaultPool) =>
        await _leases.ReadAsync(new VolumeKey(pool, name), CancellationToken.None);

    private async Task GiveLease(string name, Guid owner, string pool = DefaultPool) =>
        Assert.IsType<LeaseAcquired>((await _leases.TryAcquireAsync(new VolumeKey(pool, name), owner, "other-vm", CancellationToken.None)).Value);

    // ---- Common checks ----

    [Theory]
    [InlineData("PVC-Upper")]
    [InlineData("_reserved")]
    [InlineData("con")]
    [InlineData("../escape")]
    public async Task InvalidName_IsRejected_AndNothingIsCreated(string name)
    {
        await Inventory();

        Assert.Equal(ErrorCode.InvalidArgument, ErrorCodeOf(await Create(name, GiB)));
        Assert.Equal(ErrorCode.InvalidArgument, ErrorCodeOf(await Attach(name)));
        Assert.Empty(_hyperV.Created);
    }

    [Fact]
    public async Task UnknownCaller_IsNotReady()
    {
        Assert.Equal(ErrorCode.NotReady, ErrorCodeOf(await Create("pvc-a", GiB)));
        Assert.Empty(_hyperV.Created);
    }

    [Fact]
    public async Task RefusedVm_GetsPoolRefused()
    {
        var refused = _hyperV.AddVm("bad-tag", VmState.Running, "hypervolume:pool=___");
        await Inventory();

        Assert.Equal(ErrorCode.PoolRefused, ErrorCodeOf(await Create("pvc-a", GiB, refused)));
        Assert.Equal(ErrorCode.PoolRefused, ErrorCodeOf(await Attach("pvc-a", refused)));
    }

    [Fact]
    public async Task RootUnavailable_CreatesNothing()
    {
        await Inventory();
        _rootState.Available = false;

        Assert.Equal(ErrorCode.VhdRootUnavailable, ErrorCodeOf(await Create("pvc-a", GiB)));
        Assert.Empty(_hyperV.Created);
    }

    // ---- createVolume ----

    [Theory]
    [InlineData(1, 3 * MiB)]
    [InlineData(5 * MiB + 1, 6 * MiB)]
    [InlineData(GiB, GiB)]
    public void Size_IsRoundedUpToWholeMiB_AtLeastHyperVMinimum(long requested, long expected) =>
        Assert.Equal(expected, VolumeRequestHandler.NormaliseSize(requested));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(VolumeRequestHandler.MaxSizeBytes + 1)]
    public async Task SizeOutOfRange_IsRejected(long size)
    {
        await Inventory();

        Assert.Equal(ErrorCode.InvalidArgument, ErrorCodeOf(await Create("pvc-a", size)));
        Assert.Empty(_hyperV.Created);
    }

    [Fact]
    public async Task Create_MakesVhdxInCallersPool_AndIsIdempotent()
    {
        await Inventory();

        var first = Assert.IsType<VolumeResponse>((await Create("pvc-a", GiB)).Value);
        var again = Assert.IsType<VolumeResponse>((await Create("pvc-a", GiB)).Value);

        Assert.True(first.Created);
        Assert.False(again.Created);
        Assert.Equal(DefaultPool, first.Pool);
        Assert.Equal(DiskPath("pvc-a"), first.Path);
        Assert.Equal(GiB, first.SizeBytes);
        Assert.Single(_hyperV.Created);
        Assert.True(File.Exists(DiskPath("pvc-a")));
    }

    [Fact]
    public async Task Create_ExistingWithDifferentSize_IsAlreadyExists()
    {
        await Inventory();
        await Create("pvc-a", GiB);

        Assert.Equal(ErrorCode.AlreadyExists, ErrorCodeOf(await Create("pvc-a", 2 * GiB)));
        Assert.Single(_hyperV.Created);
    }

    [Fact]
    public async Task Create_TaggedVm_UsesItsOwnPoolFolder()
    {
        var tagged = _hyperV.AddVm("node-x", VmState.Running, "hypervolume:pool=team-a");
        await Inventory();

        var created = Assert.IsType<VolumeResponse>((await Create("pvc-a", GiB, tagged)).Value);

        Assert.Equal("team-a", created.Pool);
        Assert.Equal(DiskPath("pvc-a", "team-a"), created.Path);
    }

    [Fact]
    public async Task Create_QuotaUsesLiveUsage_SoBackToBackCreatesCantOvershoot()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();

        Assert.IsType<VolumeResponse>((await Create("pvc-a", 600 * MiB, small)).Value);
        Assert.Equal(ErrorCode.QuotaExceeded, ErrorCodeOf(await Create("pvc-b", 600 * MiB, small)));
        Assert.IsType<VolumeResponse>((await Create("pvc-c", 400 * MiB, small)).Value);
        Assert.Equal(2, _hyperV.Created.Count);
    }

    [Fact]
    public async Task Create_HyperVFailure_IsReported()
    {
        await Inventory();
        _hyperV.CreateError = "disk full (test)";

        Assert.Equal(ErrorCode.HyperVError, ErrorCodeOf(await Create("pvc-a", GiB)));
    }

    // ---- Cross-host quota lock ----

    /// <summary>A second agent on another host: same CSV folder, Hyper-V and inventory, but its own in-process locks.</summary>
    private VolumeRequestHandler OtherHost(TimeSpan quotaLockTimeout) => new(
        _rootState, _inventory, _poolFolders, _hyperV, _leases, new VolumeLocks(), new PoolLocks(),
        new PoolQuotaLock(new ListLogger<PoolQuotaLock>()) { Timeout = quotaLockTimeout }, new VmLocks(),
        new VirtualDiskSizeCache(_hyperV), _time, new ListLogger<VolumeRequestHandler>());

    [Fact]
    public async Task TwoHosts_CreatingInTheSameQuotaPool_AreSerialised_AndCantOverAllocate()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();
        var otherHost = OtherHost(TimeSpan.FromMilliseconds(200));
        AgentResponse? whileHeld = null;

        // Host A is mid-create (holding the pool's quota lock); host B tries to create in the same pool.
        _hyperV.DuringNextCreate = async () =>
            whileHeld = await otherHost.CreateAsync(new CreateVolumeRequest { Name = "pvc-b", SizeBytes = 600 * MiB }, As(small), CancellationToken.None);
        Assert.IsType<VolumeResponse>((await Create("pvc-a", 600 * MiB, small)).Value);

        Assert.Equal(ErrorCode.NotReady, ErrorCodeOf(whileHeld!.Value));
        Assert.False(File.Exists(Path.Combine(_root.Combine("small"), PoolQuotaLock.FileName)), "the lock file goes with the handle");

        // B's retry counts A's disk.
        var retry = await otherHost.CreateAsync(new CreateVolumeRequest { Name = "pvc-b", SizeBytes = 600 * MiB }, As(small), CancellationToken.None);
        Assert.Equal(ErrorCode.QuotaExceeded, ErrorCodeOf(retry));
        Assert.Single(_hyperV.Created);
    }

    [Fact]
    public async Task PoolWithoutQuota_TakesNoQuotaLock()
    {
        await Inventory();
        var otherHost = OtherHost(TimeSpan.FromMilliseconds(200));
        AgentResponse? concurrent = null;

        _hyperV.DuringNextCreate = async () =>
            concurrent = await otherHost.CreateAsync(new CreateVolumeRequest { Name = "pvc-b", SizeBytes = GiB }, As(_vm), CancellationToken.None);
        await Create("pvc-a", GiB);

        Assert.IsType<VolumeResponse>(concurrent!.Value.Value);
        Assert.Equal(2, _hyperV.Created.Count);
    }

    [Fact]
    public async Task QuotaLock_HeldElsewhere_MakesResizeNotReady()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();
        await Create("pvc-a", 100 * MiB, small);
        var quickHost = OtherHost(TimeSpan.FromMilliseconds(100));

        using (File.Open(Path.Combine(_root.Combine("small"), PoolQuotaLock.FileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var busy = await quickHost.ResizeAsync(new ResizeVolumeRequest { Name = "pvc-a", SizeBytes = 200 * MiB }, As(small), CancellationToken.None);
            Assert.Equal(ErrorCode.NotReady, ErrorCodeOf(busy));
        }

        Assert.Empty(_hyperV.Resized);
        Assert.IsType<VolumeResponse>((await quickHost.ResizeAsync(new ResizeVolumeRequest { Name = "pvc-a", SizeBytes = 200 * MiB }, As(small), CancellationToken.None)).Value);
    }

    // ---- attachVolume ----

    [Fact]
    public async Task Attach_TakesLease_UsesLowestFreeSlot_AndIsIdempotent()
    {
        await Inventory();
        await Create("pvc-a", GiB);

        var first = Assert.IsType<VolumeAttachedResponse>((await Attach("pvc-a")).Value);
        var again = Assert.IsType<VolumeAttachedResponse>((await Attach("pvc-a")).Value);

        Assert.False(first.AlreadyAttached);
        Assert.True(again.AlreadyAttached);
        Assert.Equal((0, 1), (first.ControllerNumber, first.ControllerLocation)); // 0:0 is the OS disk
        Assert.Equal(first with { AlreadyAttached = true }, again); // same placement, same everything
        Assert.Equal(FakeHyperVHost.ControllerVmbusIdFor(0), first.ControllerVmbusId);
        Assert.Equal(GiB, first.VirtualSizeBytes);
        Assert.Single(_hyperV.Attached);
        Assert.Equal(_vm.Id, Assert.IsType<LeaseFound>((await LeaseOf("pvc-a")).Value).Lease.OwnerVmId);
    }

    [Fact]
    public async Task Attach_ReportsWhatHyperVListsAfterwards_NotWhatTheAttachCallReturned()
    {
        await Inventory();
        await Create("pvc-a", 2 * GiB);
        _hyperV.MisreportAttach = d => d with { ControllerNumber = 3, ControllerLocation = 63, ControllerVmbusId = Guid.NewGuid() };
        var queriesBefore = _hyperV.VmQueries;

        var attached = Assert.IsType<VolumeAttachedResponse>((await Attach("pvc-a")).Value);

        var listed = Assert.Single(_hyperV.Get(_vm.Id).Disks);
        Assert.Equal((listed.ControllerNumber, listed.ControllerLocation, listed.ControllerVmbusId),
            (attached.ControllerNumber, attached.ControllerLocation, (Guid?)attached.ControllerVmbusId));
        Assert.Equal((0, 1), (attached.ControllerNumber, attached.ControllerLocation));
        Assert.Equal(2 * GiB, attached.VirtualSizeBytes);
        Assert.Equal(("_default", "pvc-a", DiskPath("pvc-a")), (attached.Pool, attached.Name, attached.Path));
        Assert.Equal(queriesBefore + 2, _hyperV.VmQueries); // before the attach, and the read-back after it
    }

    [Fact]
    public async Task Attach_ControllerUnresolvable_IsAnError_DiskStaysAttached_AndLeaseIsHeld()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        _hyperV.UnresolvableControllers.Add(0);

        Assert.Equal(ErrorCode.ControllerUnresolved, ErrorCodeOf(await Attach("pvc-a")));

        Assert.Contains(_hyperV.Get(_vm.Id).Disks, d => VolumeFiles.PathsEqual(d.Path, DiskPath("pvc-a")));
        Assert.Empty(_hyperV.Removed);
        Assert.Equal(_vm.Id, Assert.IsType<LeaseFound>((await LeaseOf("pvc-a")).Value).Lease.OwnerVmId);

        // A retry finds it already attached; still an error while the ID can't be read, and still nothing undone.
        Assert.Equal(ErrorCode.ControllerUnresolved, ErrorCodeOf(await Attach("pvc-a")));
        Assert.Single(_hyperV.Attached);
        Assert.IsType<LeaseFound>((await LeaseOf("pvc-a")).Value);
    }

    [Fact]
    public async Task Attach_VirtualSizeUnreadableAfterAttach_IsHyperVError_DiskStaysAttached()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        _hyperV.SizeErrors.Add(DiskPath("pvc-a"));

        Assert.Equal(ErrorCode.HyperVError, ErrorCodeOf(await Attach("pvc-a")));

        Assert.Single(_hyperV.Get(_vm.Id).Disks);
        Assert.IsType<LeaseFound>((await LeaseOf("pvc-a")).Value);
    }

    [Fact]
    public async Task Attach_Missing_IsNotFound()
    {
        await Inventory();

        Assert.Equal(ErrorCode.NotFound, ErrorCodeOf(await Attach("pvc-missing")));
    }

    [Fact]
    public async Task Attach_AnotherPoolsVolume_IsNotFound()
    {
        var tagged = _hyperV.AddVm("node-x", VmState.Running, "hypervolume:pool=team-a");
        await Inventory();
        await Create("pvc-a", GiB); // in _default

        Assert.Equal(ErrorCode.NotFound, ErrorCodeOf(await Attach("pvc-a", tagged)));
        Assert.Empty(_hyperV.Attached);
    }

    [Fact]
    public async Task Attach_LeasedToAnotherVm_IsInUse_AndNothingIsAttached()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await GiveLease("pvc-a", Guid.NewGuid());

        Assert.Equal(ErrorCode.VolumeInUse, ErrorCodeOf(await Attach("pvc-a")));
        Assert.Empty(_hyperV.Attached);
    }

    [Fact]
    public async Task Attach_AttachedToAnotherRunningVm_IsInUse()
    {
        var other = _hyperV.AddVm("node-2", VmState.Running);
        await Inventory();
        await Create("pvc-a", GiB);
        await Attach("pvc-a", other);

        Assert.Equal(ErrorCode.VolumeInUse, ErrorCodeOf(await Attach("pvc-a")));
        Assert.Single(_hyperV.Attached);
    }

    [Fact]
    public async Task Attach_NoFreeSlot_ReleasesTheLeaseItTook()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        _hyperV.LocationsPerController = 1; // only 0:0, taken by the OS disk

        Assert.Equal(ErrorCode.NoFreeSlot, ErrorCodeOf(await Attach("pvc-a")));
        Assert.IsType<NoLease>((await LeaseOf("pvc-a")).Value);
    }

    [Fact]
    public async Task Attach_HyperVFailure_ReleasesTheLeaseItTook()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        _hyperV.AttachError = "boom (test)";

        Assert.Equal(ErrorCode.HyperVError, ErrorCodeOf(await Attach("pvc-a")));
        Assert.IsType<NoLease>((await LeaseOf("pvc-a")).Value);
    }

    [Fact]
    public async Task Reconciler_DoesNotReleaseLeaseOfAnAttachThatFinishedAfterItsVmListing()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        using var reconciler = NewReconciler();

        // The attach completes right after the reconciler lists VMs, so its listing doesn't show the disk.
        _hyperV.AfterNextVmQuery = async () => Assert.IsType<VolumeAttachedResponse>((await Attach("pvc-a")).Value);
        await reconciler.RunCycleAsync(CancellationToken.None);

        Assert.Equal(_vm.Id, Assert.IsType<LeaseFound>((await LeaseOf("pvc-a")).Value).Lease.OwnerVmId);

        // Next cycle sees the attachment and keeps the lease.
        await reconciler.RunCycleAsync(CancellationToken.None);
        Assert.Equal(_vm.Id, Assert.IsType<LeaseFound>((await LeaseOf("pvc-a")).Value).Lease.OwnerVmId);
    }

    // ---- detachVolume ----

    [Fact]
    public async Task Detach_RemovesDisk_ReleasesLease_KeepsVhdx_AndIsIdempotent()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await Attach("pvc-a");

        var first = Assert.IsType<VolumeDetachedResponse>((await Detach("pvc-a")).Value);
        var again = Assert.IsType<VolumeDetachedResponse>((await Detach("pvc-a")).Value);

        Assert.True(first.WasAttached);
        Assert.False(again.WasAttached);
        Assert.Single(_hyperV.Removed);
        Assert.IsType<NoLease>((await LeaseOf("pvc-a")).Value);
        Assert.True(File.Exists(DiskPath("pvc-a")));
    }

    [Fact]
    public async Task Detach_NeverTouchesAnotherVmsAttachmentOrLease()
    {
        var other = _hyperV.AddVm("node-2", VmState.Running);
        await Inventory();
        await Create("pvc-a", GiB);
        await Attach("pvc-a", other);

        var response = Assert.IsType<VolumeDetachedResponse>((await Detach("pvc-a")).Value);

        Assert.False(response.WasAttached);
        Assert.Empty(_hyperV.Removed);
        Assert.Equal(other.Id, Assert.IsType<LeaseFound>((await LeaseOf("pvc-a")).Value).Lease.OwnerVmId);
    }

    // ---- deleteVolume ----

    private Task<AgentResponse> Delete(string name, VirtualMachine? vm = null) =>
        _handler.DeleteAsync(new DeleteVolumeRequest { Name = name }, As(vm ?? _vm), CancellationToken.None);

    [Fact]
    public async Task Delete_DetachedVolume_RemovesVhdx_AndIsIdempotent()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await Attach("pvc-a");
        await Detach("pvc-a");

        var first = Assert.IsType<VolumeDeletedResponse>((await Delete("pvc-a")).Value);
        var again = Assert.IsType<VolumeDeletedResponse>((await Delete("pvc-a")).Value);

        Assert.True(first.Deleted);
        Assert.False(again.Deleted);
        Assert.False(File.Exists(DiskPath("pvc-a")));
    }

    [Fact]
    public async Task Delete_WhileAttachedToCaller_IsInUse_EvenWithItsOwnLease()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await Attach("pvc-a");

        Assert.Equal(ErrorCode.VolumeInUse, ErrorCodeOf(await Delete("pvc-a")));
        Assert.True(File.Exists(DiskPath("pvc-a")));
    }

    [Fact]
    public async Task Delete_LiveLeaseOfAnotherHostsVm_IsInUse()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await GiveLease("pvc-a", Guid.NewGuid());

        Assert.Equal(ErrorCode.VolumeInUse, ErrorCodeOf(await Delete("pvc-a")));
        Assert.True(File.Exists(DiskPath("pvc-a")));
    }

    [Fact]
    public async Task Delete_AttachedToAnOffVmWithoutLease_IsInUse()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        _hyperV.AddVm("node-off", VmState.Off, FakeHyperVHost.Disk(DiskPath("pvc-a")));

        Assert.Equal(ErrorCode.VolumeInUse, ErrorCodeOf(await Delete("pvc-a")));
        Assert.True(File.Exists(DiskPath("pvc-a")));
    }

    [Fact]
    public async Task Delete_ExpiredLease_CountsAsGone_AndIsRemovedToo()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await GiveLease("pvc-a", Guid.NewGuid());
        _time.Advance(_leaseOptions.Ttl * 2);

        Assert.True(Assert.IsType<VolumeDeletedResponse>((await Delete("pvc-a")).Value).Deleted);
        Assert.False(File.Exists(DiskPath("pvc-a")));
        Assert.IsType<NoLease>((await LeaseOf("pvc-a")).Value);
    }

    [Fact]
    public async Task Delete_OnlyEverInCallersPool()
    {
        var tagged = _hyperV.AddVm("node-x", VmState.Running, "hypervolume:pool=team-a");
        await Inventory();
        await Create("pvc-a", GiB); // in _default

        Assert.False(Assert.IsType<VolumeDeletedResponse>((await Delete("pvc-a", tagged)).Value).Deleted);
        Assert.True(File.Exists(DiskPath("pvc-a")));
    }

    // ---- resizeVolume ----

    [Fact]
    public async Task Resize_Grows_SameSizeIsNoOp_ShrinkIsRejected()
    {
        await Inventory();
        await Create("pvc-a", GiB);

        var grown = Assert.IsType<VolumeResponse>((await Resize("pvc-a", 2 * GiB)).Value);
        var same = Assert.IsType<VolumeResponse>((await Resize("pvc-a", 2 * GiB)).Value);

        Assert.True(grown.Resized);
        Assert.Equal(2 * GiB, grown.SizeBytes);
        Assert.False(same.Resized);
        Assert.Equal(ErrorCode.InvalidArgument, ErrorCodeOf(await Resize("pvc-a", GiB)));
        Assert.Single(_hyperV.Resized);
    }

    [Fact]
    public async Task Resize_WhileAttachedToCaller_IsAllowed()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await Attach("pvc-a");

        Assert.IsType<VolumeResponse>((await Resize("pvc-a", 2 * GiB)).Value);
    }

    [Fact]
    public async Task Resize_HeldByAnotherVm_IsInUse()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await GiveLease("pvc-a", Guid.NewGuid());

        Assert.Equal(ErrorCode.VolumeInUse, ErrorCodeOf(await Resize("pvc-a", 2 * GiB)));
        Assert.Empty(_hyperV.Resized);
    }

    [Fact]
    public async Task Resize_QuotaCountsOnlyTheGrowth()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();
        await Create("pvc-a", 600 * MiB, small);

        Assert.IsType<VolumeResponse>((await Resize("pvc-a", GiB, small)).Value);
        Assert.Equal(ErrorCode.QuotaExceeded, ErrorCodeOf(await Resize("pvc-a", GiB + MiB, small)));
    }

    [Fact]
    public async Task Resize_Missing_IsNotFound()
    {
        await Inventory();

        Assert.Equal(ErrorCode.NotFound, ErrorCodeOf(await Resize("pvc-missing", GiB)));
    }
}
