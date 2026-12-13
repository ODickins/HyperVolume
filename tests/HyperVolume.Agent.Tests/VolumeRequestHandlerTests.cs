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

namespace HyperVolume.Agent.Tests;

public sealed partial class VolumeRequestHandlerTests : IDisposable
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
    private readonly PoolRequestHandler _poolHandler;
    private readonly FakeDiskSpace _disk = new();
    private readonly CapacityOptions _capacity = new();
    private readonly FakeClusterConfig _clusterConfig = TestCluster.Configured;
    private readonly VirtualMachine _vm;

    public VolumeRequestHandlerTests()
    {
        File.WriteAllText(VhdRootMarker.PathFor(_root.Path), "");
        _rootState = new FakeRootState(_root.Path);
        _leases = new LeaseStore(_rootState, Opt.Of(_leaseOptions), new HostIdentity(), _time, new ListLogger<LeaseStore>());
        _poolFolders = new PoolFolders(_rootState, new PlainPoolFolderCreator(), TestKeys.Store(), new ListLogger<PoolFolders>());
        _handler = NewHandler(_volumeLocks, new PoolQuotaLock(new ListLogger<PoolQuotaLock>()));
        _poolHandler = new PoolRequestHandler(new CallerPools(_inventory, _rootState, _poolFolders), NewCapacity(), _leases, new VirtualDiskSizeCache(_hyperV), new CheckpointInspector(_hyperV), _hyperV, _time, new ListLogger<PoolRequestHandler>());
        _vm = _hyperV.AddVm("node-1", VmState.Running);
        _hyperV.OtherDevices[_vm.Id] = [(0, 0)]; // OS disk
    }

    public void Dispose() => _root.Dispose();

    private PoolCapacity NewCapacity() => new(_disk, Opt.Of(_capacity), new VirtualDiskSizeCache(_hyperV));

    /// <summary>An agent: its own in-process locks; shares the CSV folder, Hyper-V, inventory and disk space.</summary>
    private VolumeRequestHandler NewHandler(VolumeLocks volumeLocks, PoolQuotaLock quotaLock, Func<string, VolumeFileStat>? stat = null,
        ListLogger<VolumeRequestHandler>? log = null) => new(
        _rootState, _inventory, _poolFolders, _hyperV, _leases, volumeLocks, new PoolLocks(), quotaLock,
        new LivePoolSettings(TestPools.Catalog(_pools, _options), _clusterConfig, new ListLogger<LivePoolSettings>()), new VmLocks(),
        NewCapacity(), Opt.Of(_capacity), _clusterConfig, _time, log ?? new ListLogger<VolumeRequestHandler>())
    {
        StatFile = stat ?? VolumeFiles.Stat,
    };

    /// <summary>A handler (same locks) whose file stat can't tell whether any volume exists: a CSV metadata hiccup.</summary>
    private VolumeRequestHandler StatFailingHandler(ListLogger<VolumeRequestHandler>? log = null) =>
        NewHandler(_volumeLocks, new PoolQuotaLock(new ListLogger<PoolQuotaLock>()), _ => new VolumeFileStatFailed("I/O error (test)"), log);

    private VolumeReconciler NewReconciler() => new(
        Opt.Of(_options), Opt.Of(_leaseOptions), _rootState, _hyperV, _leases, _volumeLocks, _inventory,
        TestPools.Catalog(_pools, _options), _poolFolders, _clusterConfig, _time, new ListLogger<VolumeReconciler>());

    /// <summary>One reconcile cycle, so the inventory knows every VM and its pool.</summary>
    private async Task Inventory()
    {
        using var reconciler = NewReconciler();
        await reconciler.RunCycleAsync(CancellationToken.None);
    }

    private CallerContext As(VirtualMachine vm) => TestCallers.Authorised(_inventory, vm.Id);

    private string DiskPath(string name, string pool = DefaultPool) => VolumeFiles.DiskPath(_root.Path, new VolumeKey(pool, name));

    private Task<AgentResponse> Create(string name, long size, VirtualMachine? vm = null) =>
        WireDisclosure.Check(_handler.CreateAsync(new CreateVolumeRequest { Name = name, SizeBytes = size }, As(vm ?? _vm), CancellationToken.None), _root.Path);

    private Task<AgentResponse> Attach(string name, VirtualMachine? vm = null) =>
        WireDisclosure.Check(_handler.AttachAsync(new AttachVolumeRequest { Name = name }, As(vm ?? _vm), CancellationToken.None), _root.Path);

    private Task<AgentResponse> Detach(string name, VirtualMachine? vm = null) =>
        WireDisclosure.Check(_handler.DetachAsync(new DetachVolumeRequest { Name = name }, As(vm ?? _vm), CancellationToken.None), _root.Path);

    private Task<AgentResponse> Resize(string name, long size, VirtualMachine? vm = null) =>
        WireDisclosure.Check(_handler.ResizeAsync(new ResizeVolumeRequest { Name = name, SizeBytes = size }, As(vm ?? _vm), CancellationToken.None), _root.Path);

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

    [Fact]
    public async Task NoClusterConfig_RefusesEveryMutatingRequest_WithRetryableCode()
    {
        await Inventory();
        _clusterConfig.Current = ClusterConfigStatus.None;

        Assert.Equal(ErrorCode.ClusterConfigUnavailable, ErrorCodeOf(await Create("pvc-a", GiB)));
        Assert.Equal(ErrorCode.ClusterConfigUnavailable, ErrorCodeOf(await Attach("pvc-a")));
        Assert.Equal(ErrorCode.ClusterConfigUnavailable, ErrorCodeOf(await Detach("pvc-a")));
        Assert.Equal(ErrorCode.ClusterConfigUnavailable, ErrorCodeOf(await Resize("pvc-a", 2 * GiB)));
        Assert.Equal(ErrorCode.ClusterConfigUnavailable, ErrorCodeOf(await Delete("pvc-a")));
        Assert.Empty(_hyperV.Created);
    }

    [Fact]
    public async Task NoClusterConfig_ReconcilerTakesNoAction()
    {
        _clusterConfig.Current = ClusterConfigStatus.None;
        var off = _hyperV.AddVm("node-off", VmState.Off, FakeHyperVHost.Disk(_root.Combine(PoolNames.DefaultFolder, "pvc-x.vhdx")));
        Directory.CreateDirectory(_root.Combine(PoolNames.DefaultFolder));
        File.WriteAllText(_root.Combine(PoolNames.DefaultFolder, "pvc-x.vhdx"), "");

        using var reconciler = NewReconciler();
        await reconciler.RunCycleAsync(CancellationToken.None);

        Assert.Empty(_hyperV.Removed);
        Assert.Null(_inventory.Current);

        _clusterConfig.Current = FakeClusterConfig.Shared;
        await reconciler.RunCycleAsync(CancellationToken.None);

        Assert.Contains(_hyperV.Removed, r => r.VmId == off.Id);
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
        Assert.True(File.Exists(DiskPath("pvc-a", "team-a")));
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
    private VolumeRequestHandler OtherHost(TimeSpan quotaLockTimeout) =>
        NewHandler(new VolumeLocks(), new PoolQuotaLock(new ListLogger<PoolQuotaLock>()) { Timeout = quotaLockTimeout });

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
    public async Task PoolWithoutQuota_AlsoTakesThePoolLock_BecauseCsvSpaceIsChecked()
    {
        await Inventory();
        var otherHost = OtherHost(TimeSpan.FromMilliseconds(200));
        AgentResponse? concurrent = null;

        _hyperV.DuringNextCreate = async () =>
            concurrent = await otherHost.CreateAsync(new CreateVolumeRequest { Name = "pvc-b", SizeBytes = GiB }, As(_vm), CancellationToken.None);
        await Create("pvc-a", GiB);

        Assert.Equal(ErrorCode.NotReady, ErrorCodeOf(concurrent!.Value));
        Assert.Single(_hyperV.Created);
    }

    [Fact]
    public async Task TwoHosts_SimultaneousCreates_ThatEachFitAloneButNotTogether_ExactlyOneSucceeds()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running); // quota 1 GiB
        await Inventory();
        // The loser must wait out the winner's create (not time out as NotReady): generous for a busy CI runner.
        var hostA = OtherHost(TimeSpan.FromSeconds(30));
        var hostB = OtherHost(TimeSpan.FromSeconds(30));
        _hyperV.DuringNextCreate = () => Task.Delay(200); // widen the window: the first create is slow

        var results = await Task.WhenAll(
            Task.Run(() => hostA.CreateAsync(new CreateVolumeRequest { Name = "pvc-a", SizeBytes = 600 * MiB }, As(small), CancellationToken.None)),
            Task.Run(() => hostB.CreateAsync(new CreateVolumeRequest { Name = "pvc-b", SizeBytes = 600 * MiB }, As(small), CancellationToken.None)));

        Assert.Single(results, r => r.Value is VolumeResponse { Created: true });
        Assert.Single(results, r => r.Value is ErrorResponse { Code: ErrorCode.QuotaExceeded });
        Assert.Single(_hyperV.Created);
    }

    // ---- Quota and CSV space ----

    [Fact]
    public async Task Create_WithinQuota_Succeeds()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();

        Assert.IsType<VolumeResponse>((await Create("pvc-a", GiB, small)).Value); // exactly the 1 GiB quota
    }

    [Fact]
    public async Task Create_OverQuota_IsQuotaExceeded_WithRequestedRemainingAndQuota()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();
        await Create("pvc-a", 600 * MiB, small);

        var error = Assert.IsType<ErrorResponse>((await Create("pvc-b", 600 * MiB, small)).Value);

        Assert.Equal(ErrorCode.QuotaExceeded, error.Code);
        Assert.Contains($"requested {600 * MiB} bytes, {424 * MiB} remaining of {GiB}", error.Message, StringComparison.Ordinal);
        Assert.Single(_hyperV.Created);
    }

    [Theory]
    [InlineData(100)] // below the 10% reserve of 1 TiB (102.4 GiB)
    [InlineData(0)]
    public async Task Create_NoSpaceBeyondTheReserve_IsInsufficientSpace(long freeGiB)
    {
        await Inventory();
        _disk.FreeBytes = freeGiB * GiB;

        Assert.Equal(ErrorCode.InsufficientSpace, ErrorCodeOf(await Create("pvc-a", GiB)));
        Assert.Empty(_hyperV.Created);
    }

    [Fact]
    public async Task Create_JustAboveTheReserve_Succeeds_BecauseVhdxIsDynamic()
    {
        await Inventory();
        _disk.FreeBytes = (_disk.TotalBytes / 10) + MiB;

        Assert.IsType<VolumeResponse>((await Create("pvc-a", 100 * GiB)).Value);
    }

    [Fact]
    public async Task Create_SpaceUnreadable_IsNotReady()
    {
        await Inventory();
        _disk.Error = "volume offline (test)";

        Assert.Equal(ErrorCode.NotReady, ErrorCodeOf(await Create("pvc-a", GiB)));
        Assert.Empty(_hyperV.Created);
    }

    [Fact]
    public async Task Create_IdempotentRepeat_SkipsQuotaAndSpaceChecks()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();
        await Create("pvc-a", GiB, small); // fills the quota
        _disk.FreeBytes = 0;

        var again = Assert.IsType<VolumeResponse>((await Create("pvc-a", GiB, small)).Value);

        Assert.False(again.Created);
    }

    [Fact]
    public async Task Resize_OnlyTheIncreaseCountsAgainstQuota()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();
        await Create("pvc-a", 600 * MiB, small);

        // 600 -> 1000 MiB is +400 MiB: fits the 1 GiB quota even though 600 + 1000 wouldn't.
        Assert.IsType<VolumeResponse>((await Resize("pvc-a", 1000 * MiB, small)).Value);
        Assert.Equal(ErrorCode.QuotaExceeded, ErrorCodeOf(await Resize("pvc-a", 1100 * MiB, small)));
        Assert.Single(_hyperV.Resized);
    }

    [Fact]
    public async Task Resize_NoSpaceBeyondTheReserve_IsInsufficientSpace()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        _disk.FreeBytes = 0;

        Assert.Equal(ErrorCode.InsufficientSpace, ErrorCodeOf(await Resize("pvc-a", 2 * GiB)));
        Assert.Empty(_hyperV.Resized);
    }

    // ---- capacity ----

    private async Task<CapacityResponse> Capacity(VirtualMachine? vm = null) =>
        Assert.IsType<CapacityResponse>((await WireDisclosure.Check(_poolHandler.CapacityAsync(new CapacityRequest(), As(vm ?? _vm), CancellationToken.None), _root.Path)).Value);

    [Fact]
    public async Task Capacity_WithoutQuota_IsFreeMinusReserve()
    {
        await Inventory();
        await Create("pvc-a", 2 * GiB);

        var capacity = await Capacity();

        var reserve = _disk.TotalBytes / 10;
        Assert.Equal(DefaultPool, capacity.Pool);
        Assert.Null(capacity.QuotaBytes);
        Assert.Equal(2 * GiB, capacity.UsedVirtualBytes);
        Assert.Equal(_disk.FreeBytes - reserve, capacity.AllocatableBytes);
    }

    [Fact]
    public async Task Capacity_WithQuota_IsTheSmallerOfQuotaRemainingAndSpace()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();
        await Create("pvc-a", 600 * MiB, small);

        var capacity = await Capacity(small);

        Assert.Equal(("small", GiB, 600 * MiB), (capacity.Pool, capacity.QuotaBytes!.Value, capacity.UsedVirtualBytes));
        Assert.Equal(424 * MiB, capacity.AllocatableBytes);

        _disk.FreeBytes = (_disk.TotalBytes / 10) + (100 * MiB); // now space is the limit
        Assert.Equal(100 * MiB, (await Capacity(small)).AllocatableBytes);
    }

    [Fact]
    public async Task Capacity_AppliesTheConfiguredReserve_AndClampsToZero()
    {
        await Inventory();
        _capacity.ReservePercent = 50;

        Assert.Equal(0, (await Capacity()).AllocatableBytes); // 500 GiB free < 512 GiB reserve

        _capacity.ReservePercent = 0;
        Assert.Equal(_disk.FreeBytes, (await Capacity()).AllocatableBytes);
    }

    [Fact]
    public async Task Capacity_Refusals()
    {
        Assert.Equal(ErrorCode.NotReady, ErrorCodeOf(await WireDisclosure.Check(_poolHandler.CapacityAsync(new CapacityRequest(), As(_vm), CancellationToken.None), _root.Path)));

        var refused = _hyperV.AddVm("bad-tag", VmState.Running, "hypervolume:pool=___");
        await Inventory();
        Assert.Equal(ErrorCode.PoolRefused, ErrorCodeOf(await WireDisclosure.Check(_poolHandler.CapacityAsync(new CapacityRequest(), As(refused), CancellationToken.None), _root.Path)));

        _rootState.Available = false;
        Assert.Equal(ErrorCode.VhdRootUnavailable, ErrorCodeOf(await WireDisclosure.Check(_poolHandler.CapacityAsync(new CapacityRequest(), As(_vm), CancellationToken.None), _root.Path)));
        Assert.Equal(ErrorCode.VhdRootUnavailable, ErrorCodeOf(await WireDisclosure.Check(_poolHandler.ListVolumesAsync(new ListVolumesRequest(), As(_vm), CancellationToken.None), _root.Path)));
    }

    // ---- listVolumes ----

    private async Task<AgentResponse> List(int? max = null, string? token = null, VirtualMachine? vm = null) =>
        await WireDisclosure.Check(_poolHandler.ListVolumesAsync(new ListVolumesRequest { MaxEntries = max, StartingToken = token }, As(vm ?? _vm), CancellationToken.None), _root.Path);

    private async Task<VolumeListResponse> ListPage(int? max = null, string? token = null, VirtualMachine? vm = null) =>
        Assert.IsType<VolumeListResponse>((await List(max, token, vm)).Value);

    [Fact]
    public async Task List_IsSortedByName_AndPages()
    {
        await Inventory();
        foreach (var name in new[] { "pvc-c", "pvc-a", "pvc-e", "pvc-b", "pvc-d" })
        {
            await Create(name, GiB);
        }

        var first = await ListPage(2);
        var second = await ListPage(2, first.NextToken);
        var third = await ListPage(2, second.NextToken);

        Assert.Equal(["pvc-a", "pvc-b"], first.Volumes.Select(v => v.Name));
        Assert.Equal(["pvc-c", "pvc-d"], second.Volumes.Select(v => v.Name));
        Assert.Equal(["pvc-e"], third.Volumes.Select(v => v.Name));
        Assert.NotNull(first.NextToken);
        Assert.Null(third.NextToken);
        Assert.Equal(5, (await ListPage()).Volumes.Count);

        var a = first.Volumes[0];
        Assert.Equal((GiB, false), (a.VirtualSizeBytes!.Value, a.Attached));
        Assert.Null(a.LeaseOwnerVmId);
    }

    [Fact]
    public async Task List_ExactlyAFullPage_HasNoNextToken()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await Create("pvc-b", GiB);

        Assert.Null((await ListPage(2)).NextToken);
    }

    [Theory]
    [InlineData("not base64!")]
    [InlineData("cHZjLWE")] // base64url of "pvc-a": not our format
    [InlineData("YWZ0ZXI6X3g")] // "after:_x": not a valid volume name
    public async Task List_InvalidToken_IsInvalidToken(string token)
    {
        await Inventory();

        Assert.Equal(ErrorCode.InvalidToken, ErrorCodeOf(await List(token: token)));
    }

    [Fact]
    public async Task List_TokenRoundTrips_AndAVanishedNameStillWorks()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await Create("pvc-c", GiB);

        var page = await ListPage(token: PoolRequestHandler.EncodeToken("pvc-b")); // never existed

        Assert.Equal(["pvc-c"], page.Volumes.Select(v => v.Name));
        Assert.Equal("pvc-b", Assert.IsType<ListPosition>(PoolRequestHandler.DecodeToken(PoolRequestHandler.EncodeToken("pvc-b")).Value).AfterName);
    }

    [Fact]
    public async Task List_MaxEntries_IsCappedAt1000_AndNullOrZeroMeanTheCap()
    {
        await Inventory();
        var folder = _root.Combine(DefaultPool);
        for (var i = 0; i < 1001; i++)
        {
            File.WriteAllText(Path.Combine(folder, $"pvc-{i:0000}.vhdx"), "");
        }

        foreach (int? max in new int?[] { null, 0, 5000 })
        {
            var page = await ListPage(max);
            Assert.Equal(PoolRequestHandler.MaxEntriesCap, page.Volumes.Count);
            Assert.NotNull(page.NextToken);
        }

        Assert.Equal(ErrorCode.InvalidArgument, ErrorCodeOf(await List(-1)));
    }

    [Fact]
    public async Task List_AttachmentComesFromLeases_IncludingOtherHosts_AndExpiredLeasesAreNotAttached()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await Create("pvc-b", GiB);
        var elsewhere = Guid.NewGuid(); // a VM on another host: this host's Hyper-V knows nothing about it
        await GiveLease("pvc-a", elsewhere);

        var live = (await ListPage()).Volumes.Single(v => v.Name == "pvc-a");
        Assert.True(live.Attached);
        Assert.Equal((elsewhere, "other-vm"), (live.LeaseOwnerVmId!.Value, live.LeaseOwnerVmName));
        Assert.NotNull(live.LeaseOwnerHostName);
        Assert.Equal(_time.GetUtcNow() + _leaseOptions.Ttl, live.LeaseExpiresUtc);
        Assert.False((await ListPage()).Volumes.Single(v => v.Name == "pvc-b").Attached);

        _time.Advance(_leaseOptions.Ttl + TimeSpan.FromSeconds(1));
        var expired = (await ListPage()).Volumes.Single(v => v.Name == "pvc-a");
        Assert.False(expired.Attached);
        Assert.Equal(elsewhere, expired.LeaseOwnerVmId); // the lease file is still there, just not live
    }

    [Fact]
    public async Task List_SkipsOrphanLeases_ReservedFiles_AndInvalidNames()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        var folder = _root.Combine(DefaultPool);
        File.WriteAllText(Path.Combine(folder, "pvc-orphan.lease"), "{}");
        File.WriteAllText(Path.Combine(folder, PoolQuotaLock.FileName), "");
        File.WriteAllText(Path.Combine(folder, "_reserved.vhdx"), "");
        File.WriteAllText(Path.Combine(folder, "con.vhdx"), "");
        File.WriteAllText(Path.Combine(folder, "UPPER.vhdx"), "");

        Assert.Equal(["pvc-a"], (await ListPage()).Volumes.Select(v => v.Name));
    }

    [Fact]
    public async Task PoolScoping_ListAndCapacity_OnlyEverSeeTheCallersPool()
    {
        var tagged = _hyperV.AddVm("node-x", VmState.Running, "hypervolume:pool=team-a");
        await Inventory();
        await Create("pvc-mine", GiB);
        await Create("pvc-theirs", 2 * GiB, tagged);

        Assert.Equal(["pvc-mine"], (await ListPage()).Volumes.Select(v => v.Name));
        Assert.Equal(["pvc-theirs"], (await ListPage(vm: tagged)).Volumes.Select(v => v.Name));
        Assert.Equal((DefaultPool, GiB), ((await Capacity()).Pool, (await Capacity()).UsedVirtualBytes));
        Assert.Equal(("team-a", 2 * GiB), ((await Capacity(tagged)).Pool, (await Capacity(tagged)).UsedVirtualBytes));

        // A token naming another pool's volume only moves the cursor; it never reveals anything from that pool.
        Assert.DoesNotContain((await ListPage(token: PoolRequestHandler.EncodeToken("pvc-mine"), vm: tagged)).Volumes, v => v.Name == "pvc-mine");
        Assert.Equal(ErrorCode.NotFound, ErrorCodeOf(await Resize("pvc-mine", 2 * GiB, tagged)));
        Assert.Equal(ErrorCode.NotFound, ErrorCodeOf(await Attach("pvc-mine", tagged)));
        var deleted = await WireDisclosure.Check(_handler.DeleteAsync(new DeleteVolumeRequest { Name = "pvc-mine" }, As(tagged), CancellationToken.None), _root.Path);
        Assert.False(Assert.IsType<VolumeDeletedResponse>(deleted.Value).Deleted);
        Assert.True(File.Exists(DiskPath("pvc-mine")));
    }

    // ---- SCSI slots ----

    [Fact]
    public async Task Attach_TwoConcurrentAttachesToOneVm_GetDifferentSlots()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await Create("pvc-b", GiB);
        _hyperV.AttachDelay = TimeSpan.FromMilliseconds(100);

        var results = await Task.WhenAll(Task.Run(() => Attach("pvc-a")), Task.Run(() => Attach("pvc-b")));

        var slots = results.Select(r => Assert.IsType<VolumeAttachedResponse>(r.Value)).Select(r => (r.ControllerNumber, r.ControllerLocation)).ToList();
        Assert.Equal(2, slots.Distinct().Count());
        Assert.Equal(new[] { (0, 1), (0, 2) }, slots.Order().ToArray());
    }

    [Fact]
    public async Task Attach_AllSlotsFull_IsNoFreeSlot_AndReleasesTheLease()
    {
        _hyperV.LocationsPerController = 1; // only 0:0, taken by the OS disk
        await Inventory();
        await Create("pvc-a", GiB);

        var error = Assert.IsType<ErrorResponse>((await Attach("pvc-a")).Value);

        Assert.Equal(ErrorCode.NoFreeSlot, error.Code);
        Assert.Contains("1 controller(s), 1 device(s) attached", error.Message, StringComparison.Ordinal);
        Assert.IsType<NoLease>((await LeaseOf("pvc-a")).Value);
    }

    [Fact]
    public async Task Attach_NoFreeSlot_IsLoggedAsAWarning_AtMostOnceAMinutePerVm()
    {
        var log = new ListLogger<VolumeRequestHandler>();
        var handler = NewHandler(_volumeLocks, new PoolQuotaLock(new ListLogger<PoolQuotaLock>()), log: log);
        _hyperV.LocationsPerController = 1;
        await Inventory();
        await Create("pvc-a", GiB);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(ErrorCode.NoFreeSlot, ErrorCodeOf(await handler.AttachAsync(new AttachVolumeRequest { Name = "pvc-a" }, As(_vm), CancellationToken.None)));
        }

        Assert.Single(log.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains("no free SCSI location", StringComparison.Ordinal));
        _time.Advance(TimeSpan.FromMinutes(1));
        await handler.AttachAsync(new AttachVolumeRequest { Name = "pvc-a" }, As(_vm), CancellationToken.None);
        var second = log.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains("no free SCSI location", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, second.Count);
        Assert.Contains("2 similar warning(s) were not logged", second[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListingFailures_AreAWarning_AtMostOnceAMinutePerVm()
    {
        var log = new ListLogger<VolumeRequestHandler>();
        var handler = NewHandler(_volumeLocks, new PoolQuotaLock(new ListLogger<PoolQuotaLock>()), log: log);
        await Inventory();
        await Create("pvc-a", GiB);
        _hyperV.QueryError = "WMI down (test)";

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(ErrorCode.NotReady, ErrorCodeOf(await handler.AttachAsync(new AttachVolumeRequest { Name = "pvc-a" }, As(_vm), CancellationToken.None)));
        }

        Assert.DoesNotContain(log.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
        Assert.Single(log.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains("Could not list VMs", StringComparison.Ordinal));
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
        Assert.Equal(("_default", "pvc-a"), (attached.Pool, attached.Name));
        Assert.Equal(FakeHyperVHost.DiskIdFor(DiskPath("pvc-a")), attached.VirtualDiskId);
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

    // ---- V3-001: three-way stat, and "attached to the caller" decided first ----

    [Fact]
    public async Task Attach_StatFails_IsNotReady_AndNothingIsAttached()
    {
        await Inventory();
        await Create("pvc-a", GiB);

        var attach = await StatFailingHandler().AttachAsync(new AttachVolumeRequest { Name = "pvc-a" }, As(_vm), CancellationToken.None);

        Assert.Equal(ErrorCode.NotReady, ErrorCodeOf(attach));
        Assert.Empty(_hyperV.Attached);
        Assert.IsType<NoLease>((await LeaseOf("pvc-a")).Value);
    }

    [Fact]
    public async Task Attach_AttachedToCaller_FileProbeFailing_IsAlreadyAttached()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        var first = Assert.IsType<VolumeAttachedResponse>((await Attach("pvc-a")).Value);

        var again = await StatFailingHandler().AttachAsync(new AttachVolumeRequest { Name = "pvc-a" }, As(_vm), CancellationToken.None);

        Assert.Equal(first with { AlreadyAttached = true }, Assert.IsType<VolumeAttachedResponse>(again.Value));
        Assert.Single(_hyperV.Attached);
    }

    [Fact]
    public async Task Attach_AttachedToCaller_CorruptLease_IsLeaseConflict_NotVolumeInUse()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await Attach("pvc-a");
        File.WriteAllText(VolumeFiles.LeasePath(_root.Path, new VolumeKey(DefaultPool, "pvc-a")), "{not json");

        Assert.Equal(ErrorCode.LeaseConflict, ErrorCodeOf(await Attach("pvc-a")));

        Assert.Single(_hyperV.Get(_vm.Id).Disks); // still attached, nothing undone
        Assert.Empty(_hyperV.Removed);
        Assert.IsType<LeaseCorrupt>((await LeaseOf("pvc-a")).Value); // not taken over while unexpired
    }

    [Fact]
    public async Task Attach_AttachedToCaller_AnotherVmsLiveLease_IsLeaseConflict_NotVolumeInUse()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await Attach("pvc-a");
        var other = Guid.NewGuid();
        await _leases.ReleaseAsync(new VolumeKey(DefaultPool, "pvc-a"), _vm.Id, CancellationToken.None);
        await GiveLease("pvc-a", other);

        Assert.Equal(ErrorCode.LeaseConflict, ErrorCodeOf(await Attach("pvc-a")));

        Assert.Single(_hyperV.Get(_vm.Id).Disks);
        Assert.Empty(_hyperV.Removed);
        Assert.Equal(other, Assert.IsType<LeaseFound>((await LeaseOf("pvc-a")).Value).Lease.OwnerVmId); // never taken
    }

    [Fact]
    public async Task Attach_AttachedToCaller_WithoutALease_IsAlreadyAttached_AndTakesTheLease()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await Attach("pvc-a");
        await _leases.ReleaseAsync(new VolumeKey(DefaultPool, "pvc-a"), _vm.Id, CancellationToken.None);

        Assert.True(Assert.IsType<VolumeAttachedResponse>((await Attach("pvc-a")).Value).AlreadyAttached);
        Assert.Equal(_vm.Id, Assert.IsType<LeaseFound>((await LeaseOf("pvc-a")).Value).Lease.OwnerVmId);
    }

    [Fact]
    public async Task Delete_StatFails_IsNotReady_TheFileIsUntouched_AndTheWarningIsThrottled()
    {
        // V3-001: File.Exists was false on any error, so a CSV hiccup answered deleted:false; the CSI takes that as
        // success, Kubernetes deletes the PV and the VHDX is orphaned.
        await Inventory();
        await Create("pvc-a", GiB);
        var log = new ListLogger<VolumeRequestHandler>();
        var handler = StatFailingHandler(log);

        var first = await WireDisclosure.Check(handler.DeleteAsync(new DeleteVolumeRequest { Name = "pvc-a" }, As(_vm), CancellationToken.None), _root.Path);
        var again = await WireDisclosure.Check(handler.DeleteAsync(new DeleteVolumeRequest { Name = "pvc-a" }, As(_vm), CancellationToken.None), _root.Path);

        Assert.Equal(ErrorCode.NotReady, ErrorCodeOf(first));
        Assert.Equal(ErrorCode.NotReady, ErrorCodeOf(again));
        Assert.True(File.Exists(DiskPath("pvc-a")));
        Assert.Single(log.Entries, e => e.Message.Contains("Can't tell whether volume", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Resize_And_Create_StatFails_AreNotReady()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        var handler = StatFailingHandler();

        Assert.Equal(ErrorCode.NotReady, ErrorCodeOf(await WireDisclosure.Check(handler.ResizeAsync(new ResizeVolumeRequest { Name = "pvc-a", SizeBytes = 2 * GiB }, As(_vm), CancellationToken.None), _root.Path)));
        Assert.Equal(ErrorCode.NotReady, ErrorCodeOf(await WireDisclosure.Check(handler.CreateAsync(new CreateVolumeRequest { Name = "pvc-b", SizeBytes = GiB }, As(_vm), CancellationToken.None), _root.Path)));
        Assert.Empty(_hyperV.Resized);
        Assert.Single(_hyperV.Created);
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
        WireDisclosure.Check(_handler.DeleteAsync(new DeleteVolumeRequest { Name = name }, As(vm ?? _vm), CancellationToken.None), _root.Path);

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
