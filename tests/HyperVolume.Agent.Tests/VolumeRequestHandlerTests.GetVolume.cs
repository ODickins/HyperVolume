using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Tests;

/// <summary><c>getVolume</c>: the listing entry plus the caller's placement from a live Hyper-V listing.</summary>
public sealed partial class VolumeRequestHandlerTests
{
    private Task<AgentResponse> GetVolume(string name, VirtualMachine? vm = null, string? expectedStorageId = null, PoolRequestHandler? handler = null) =>
        WireDisclosure.Check((handler ?? _poolHandler).GetVolumeAsync(new GetVolumeRequest { Name = name, ExpectedStorageId = expectedStorageId }, As(vm ?? _vm), CancellationToken.None), _root.Path);

    private async Task<VolumeInfoResponse> Info(string name, VirtualMachine? vm = null) =>
        Assert.IsType<VolumeInfoResponse>((await GetVolume(name, vm)).Value);

    private PoolRequestHandler PoolHandlerWithStat(Func<string, VolumeFileStat> stat) =>
        new(new CallerPools(_inventory, _rootState, _poolFolders), NewCapacity(), _leases, new VirtualDiskSizeCache(_hyperV), new CheckpointInspector(_hyperV), _hyperV, _time,
            new ListLogger<PoolRequestHandler>())
        {
            StatFile = stat,
        };

    [Fact]
    public async Task GetVolume_NotAttached_HasTheListingFields_AndNoPlacement()
    {
        await Inventory();
        await Create("pvc-a", GiB);

        var info = await Info("pvc-a");

        Assert.Equal(DefaultPool, info.Pool);
        Assert.Equal("pvc-a", info.Name);
        Assert.Equal(GiB, info.VirtualSizeBytes);
        Assert.Null(info.LeaseOwnerVmId);
        Assert.Null(info.LeaseExpiresUtc);
        Assert.False(info.Attached);
        Assert.False(info.InCheckpointChain);
        Assert.Equal(0, info.CheckpointChildCount);
        Assert.False(info.AttachedToCaller);
        Assert.False(info.AttachedThroughChain);
        Assert.Null(info.ControllerNumber);
        Assert.Null(info.ControllerLocation);
        Assert.Null(info.ControllerVmbusId);
        Assert.Null(info.AttachedFile);
        Assert.Null(info.VirtualDiskId);
    }

    [Fact]
    public async Task GetVolume_AttachedToCaller_HasThePlacementTheAttachReported()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        var attached = Assert.IsType<VolumeAttachedResponse>((await Attach("pvc-a")).Value);

        var info = await Info("pvc-a");

        Assert.True(info.AttachedToCaller);
        Assert.False(info.AttachedThroughChain);
        Assert.Equal(attached.ControllerNumber, info.ControllerNumber);
        Assert.Equal(attached.ControllerLocation, info.ControllerLocation);
        Assert.Equal(attached.ControllerVmbusId, info.ControllerVmbusId);
        Assert.Equal("pvc-a.vhdx", info.AttachedFile);
        Assert.Equal(attached.VirtualDiskId, info.VirtualDiskId);
        Assert.Equal(FakeHyperVHost.DiskIdFor(DiskPath("pvc-a")), info.VirtualDiskId);
        Assert.True(info.Attached);
        Assert.Equal(_vm.Id, info.LeaseOwnerVmId);
        Assert.Equal("node-1", info.LeaseOwnerVmName);
        Assert.Equal(_time.GetUtcNow() + _leaseOptions.Ttl, info.LeaseExpiresUtc);
    }

    [Fact]
    public async Task GetVolume_PlacementComesFromALiveListing_NotTheInventory()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await Attach("pvc-a");
        await Inventory(); // the snapshot now says attached
        _hyperV.SetDisks(_vm.Id); // removed outside the agent
        var queries = _hyperV.VmQueries;

        var info = await Info("pvc-a");

        Assert.False(info.AttachedToCaller);
        Assert.Null(info.AttachedFile);
        Assert.True(info.Attached); // the lease is still live until the reconciler releases it
        Assert.Equal(queries + 1, _hyperV.VmQueries);
    }

    [Fact]
    public async Task GetVolume_ThroughACheckpointChain_ReportsTheAttachedAvhdx()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await Attach("pvc-a");
        var avhdx = _root.Combine(DefaultPool, $"pvc-a_{Guid.NewGuid().ToString().ToUpperInvariant()}.avhdx");
        File.WriteAllBytes(avhdx, new byte[1]);
        _hyperV.Parents[avhdx] = DiskPath("pvc-a");
        _hyperV.SetDisks(_vm.Id, FakeHyperVHost.Disk(avhdx, controller: 0, location: 1));

        var info = await Info("pvc-a");

        Assert.True(info.AttachedToCaller);
        Assert.True(info.AttachedThroughChain);
        Assert.True(info.InCheckpointChain);
        Assert.Equal(1, info.CheckpointChildCount);
        Assert.Equal(Path.GetFileName(avhdx), info.AttachedFile);
        Assert.Equal(1, info.ControllerLocation);
        Assert.Equal(FakeHyperVHost.ControllerVmbusIdFor(0), info.ControllerVmbusId);
    }

    [Fact]
    public async Task GetVolume_AttachedToAnotherVm_IsNotAttachedToTheCaller()
    {
        var other = _hyperV.AddVm("node-2", VmState.Running);
        await Inventory();
        await Create("pvc-a", GiB);
        Assert.IsType<VolumeAttachedResponse>((await Attach("pvc-a", other)).Value);

        var info = await Info("pvc-a");

        Assert.False(info.AttachedToCaller);
        Assert.Null(info.ControllerVmbusId);
        Assert.True(info.Attached);
        Assert.Equal(other.Id, info.LeaseOwnerVmId);
    }

    [Fact]
    public async Task GetVolume_Missing_IsNotFound_AndAnotherPoolsVolumeToo()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();
        Assert.IsType<VolumeResponse>((await Create("pvc-s", 3 * MiB, small)).Value);

        Assert.Equal(ErrorCode.NotFound, ErrorCodeOf(await GetVolume("pvc-missing")));
        Assert.Equal(ErrorCode.NotFound, ErrorCodeOf(await GetVolume("pvc-s")));
        Assert.IsType<VolumeInfoResponse>((await GetVolume("pvc-s", small)).Value);
    }

    [Fact]
    public async Task GetVolume_StatCantTell_IsNotReady()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        var handler = PoolHandlerWithStat(_ => new VolumeFileStatFailed("I/O error (test)"));

        Assert.Equal(ErrorCode.NotReady, ErrorCodeOf(await GetVolume("pvc-a", handler: handler)));
        Assert.Equal(ErrorCode.NotReady, ErrorCodeOf(await GetVolume("pvc-missing", handler: handler)));
    }

    [Fact]
    public async Task GetVolume_FileNotFoundWhileHyperVListsItOnTheCaller_IsNotReady_NeverNotFound()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await Attach("pvc-a");
        var handler = PoolHandlerWithStat(_ => new VolumeFileNotFound());

        Assert.Equal(ErrorCode.NotReady, ErrorCodeOf(await GetVolume("pvc-a", handler: handler)));
    }

    [Fact]
    public async Task GetVolume_HyperVListingFails_IsNotReady()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        _hyperV.QueryError = "WMI down (test)";

        // Retryable (plan 06 B): a failing or stuck VMMS clears; the leases are held meanwhile.
        Assert.Equal(ErrorCode.NotReady, ErrorCodeOf(await GetVolume("pvc-a")));
    }

    [Fact]
    public async Task GetVolume_Prelude_NameStorageIdRootAndPool()
    {
        Assert.Equal(ErrorCode.NotReady, ErrorCodeOf(await GetVolume("pvc-a"))); // not in the inventory yet
        _rootState.Marker = new StorageMarker(RootStorageId, _time.GetUtcNow(), "hv01");
        await Inventory();
        await Create("pvc-a", GiB);

        Assert.Equal(ErrorCode.InvalidArgument, ErrorCodeOf(await GetVolume("PVC-A")));
        Assert.Equal(ErrorCode.InvalidArgument, ErrorCodeOf(await GetVolume("pvc-a", expectedStorageId: "nope")));
        Assert.Equal(ErrorCode.StorageIdMismatch, ErrorCodeOf(await GetVolume("pvc-a", expectedStorageId: OtherStorageId)));
        Assert.Equal(ErrorCode.StorageIdMismatch, ErrorCodeOf(await GetVolume("pvc-missing", expectedStorageId: OtherStorageId)));
        Assert.IsType<VolumeInfoResponse>((await GetVolume("pvc-a", expectedStorageId: RootStorageId.ToString())).Value);

        _rootState.Available = false;
        Assert.Equal(ErrorCode.VhdRootUnavailable, ErrorCodeOf(await GetVolume("pvc-a", expectedStorageId: OtherStorageId)));
    }

    [Fact]
    public async Task GetVolume_IsReadOnly_AndDoesntWaitForTheVolumeLock()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        var created = _hyperV.Created.Count;
        var stamp = _volumeLocks.CurrentStamp;

        using (await _volumeLocks.AcquireAsync(new VolumeKey(DefaultPool, "pvc-a"), CancellationToken.None))
        {
            Assert.IsType<VolumeInfoResponse>((await GetVolume("pvc-a").WaitAsync(TimeSpan.FromSeconds(10))).Value);
        }

        Assert.Equal(created, _hyperV.Created.Count);
        Assert.False(_volumeLocks.ChangedSince(new VolumeKey(DefaultPool, "pvc-a"), stamp)); // no change mark
        Assert.Empty(_hyperV.Attached);
        Assert.False(File.Exists(VolumeFiles.LeasePath(_root.Path, new VolumeKey(DefaultPool, "pvc-a"))));
    }
}
