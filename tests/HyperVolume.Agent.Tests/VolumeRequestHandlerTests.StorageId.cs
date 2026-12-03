using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Storage;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Tests;

/// <summary><c>expectedStorageId</c> on the mutating volume requests: a mismatch is refused before anything is touched.</summary>
public sealed partial class VolumeRequestHandlerTests
{
    private static readonly Guid RootStorageId = Guid.Parse("6f1d2c3b-4a59-4e68-9f7a-8b9c0d1e2f3a");
    private static readonly string OtherStorageId = "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d";

    private void GiveRootStorageId() => _rootState.Marker = new StorageMarker(RootStorageId, _time.GetUtcNow(), "hv01");

    private Task<AgentResponse> CreateExpecting(string? expected, string name = "pvc-new") =>
        WireDisclosure.Check(_handler.CreateAsync(new CreateVolumeRequest { Name = name, SizeBytes = GiB, ExpectedStorageId = expected }, As(_vm), CancellationToken.None), _root.Path);

    private Task<AgentResponse> AttachExpecting(string? expected, string name = "pvc-a") =>
        WireDisclosure.Check(_handler.AttachAsync(new AttachVolumeRequest { Name = name, ExpectedStorageId = expected }, As(_vm), CancellationToken.None), _root.Path);

    private Task<AgentResponse> DetachExpecting(string? expected, string name = "pvc-a") =>
        WireDisclosure.Check(_handler.DetachAsync(new DetachVolumeRequest { Name = name, ExpectedStorageId = expected }, As(_vm), CancellationToken.None), _root.Path);

    private Task<AgentResponse> ResizeExpecting(string? expected, string name = "pvc-a") =>
        WireDisclosure.Check(_handler.ResizeAsync(new ResizeVolumeRequest { Name = name, SizeBytes = 2 * GiB, ExpectedStorageId = expected }, As(_vm), CancellationToken.None), _root.Path);

    private Task<AgentResponse> DeleteExpecting(string? expected, string name = "pvc-a") =>
        WireDisclosure.Check(_handler.DeleteAsync(new DeleteVolumeRequest { Name = name, ExpectedStorageId = expected }, As(_vm), CancellationToken.None), _root.Path);

    [Fact]
    public async Task StorageIdMismatch_RefusesEveryMutatingRequest_BeforeAnythingIsTouched()
    {
        GiveRootStorageId();
        await Inventory();
        Assert.IsType<VolumeResponse>((await Create("pvc-a", GiB)).Value);
        Assert.IsType<VolumeResponse>((await Create("pvc-b", GiB)).Value);
        Assert.IsType<VolumeAttachedResponse>((await Attach("pvc-b")).Value);
        var created = _hyperV.Created.Count;
        var queries = _hyperV.VmQueries;
        var leaseOfB = await LeaseOf("pvc-b");

        Assert.Equal(ErrorCode.StorageIdMismatch, ErrorCodeOf(await CreateExpecting(OtherStorageId)));
        Assert.Equal(ErrorCode.StorageIdMismatch, ErrorCodeOf(await AttachExpecting(OtherStorageId)));
        Assert.Equal(ErrorCode.StorageIdMismatch, ErrorCodeOf(await DetachExpecting(OtherStorageId, "pvc-b")));
        Assert.Equal(ErrorCode.StorageIdMismatch, ErrorCodeOf(await ResizeExpecting(OtherStorageId)));
        Assert.Equal(ErrorCode.StorageIdMismatch, ErrorCodeOf(await DeleteExpecting(OtherStorageId)));

        Assert.Equal(created, _hyperV.Created.Count);
        Assert.Equal(queries, _hyperV.VmQueries); // refused before Hyper-V was even asked
        Assert.Single(_hyperV.Attached);
        Assert.Empty(_hyperV.Removed);
        Assert.Empty(_hyperV.Resized);
        Assert.False(File.Exists(DiskPath("pvc-new")));
        Assert.True(File.Exists(DiskPath("pvc-a")));
        Assert.IsType<NoLease>((await LeaseOf("pvc-a")).Value);
        Assert.Equal(Assert.IsType<LeaseFound>(leaseOfB.Value).Lease, Assert.IsType<LeaseFound>((await LeaseOf("pvc-b")).Value).Lease);
    }

    [Fact]
    public async Task StorageIdMismatch_DoesntCreateThePoolFolder()
    {
        GiveRootStorageId();
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();
        Directory.Delete(_root.Combine("small"), recursive: true);

        var response = await WireDisclosure.Check(_handler.CreateAsync(
            new CreateVolumeRequest { Name = "pvc-a", SizeBytes = 3 * MiB, ExpectedStorageId = OtherStorageId },
            As(small), CancellationToken.None), _root.Path);

        Assert.Equal(ErrorCode.StorageIdMismatch, ErrorCodeOf(response));
        Assert.False(Directory.Exists(_root.Combine("small")));
    }

    [Theory]
    [InlineData("6f1d2c3b-4a59-4e68-9f7a-8b9c0d1e2f3a")]
    [InlineData("6F1D2C3B-4A59-4E68-9F7A-8B9C0D1E2F3A")]
    [InlineData(null)]
    public async Task MatchingOrAbsentStorageId_Proceeds(string? expected)
    {
        GiveRootStorageId();
        await Inventory();

        Assert.True(Assert.IsType<VolumeResponse>((await CreateExpecting(expected, "pvc-a")).Value).Created);
        Assert.False(Assert.IsType<VolumeAttachedResponse>((await AttachExpecting(expected)).Value).AlreadyAttached);
        Assert.True(Assert.IsType<VolumeDetachedResponse>((await DetachExpecting(expected)).Value).WasAttached);
        Assert.True(Assert.IsType<VolumeResponse>((await ResizeExpecting(expected)).Value).Resized);
        Assert.True(Assert.IsType<VolumeDeletedResponse>((await DeleteExpecting(expected)).Value).Deleted);
    }

    [Fact]
    public async Task RootUnavailable_ComesBeforeStorageIdMismatch()
    {
        GiveRootStorageId();
        await Inventory();
        _rootState.Available = false;

        Assert.Equal(ErrorCode.VhdRootUnavailable, ErrorCodeOf(await CreateExpecting(OtherStorageId)));
        Assert.Equal(ErrorCode.VhdRootUnavailable, ErrorCodeOf(await AttachExpecting(OtherStorageId)));
        Assert.Equal(ErrorCode.VhdRootUnavailable, ErrorCodeOf(await DetachExpecting(OtherStorageId)));
        Assert.Equal(ErrorCode.VhdRootUnavailable, ErrorCodeOf(await ResizeExpecting(OtherStorageId)));
        Assert.Equal(ErrorCode.VhdRootUnavailable, ErrorCodeOf(await DeleteExpecting(OtherStorageId)));
    }

    [Fact]
    public async Task RootWithoutStorageId_NeverMatchesAnExpectedOne()
    {
        await Inventory();

        Assert.Equal(ErrorCode.StorageIdMismatch, ErrorCodeOf(await CreateExpecting(RootStorageId.ToString())));
        Assert.Empty(_hyperV.Created);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-uuid")]
    [InlineData("6f1d2c3b-4a59-4e68-9f7a-8b9c0d1e2f3a/pvc-a")]
    public async Task MalformedExpectedStorageId_IsInvalidArgument(string expected)
    {
        GiveRootStorageId();
        await Inventory();

        Assert.Equal(ErrorCode.InvalidArgument, ErrorCodeOf(await CreateExpecting(expected)));
        Assert.Equal(ErrorCode.InvalidArgument, ErrorCodeOf(await AttachExpecting(expected)));
        Assert.Equal(ErrorCode.InvalidArgument, ErrorCodeOf(await DetachExpecting(expected)));
        Assert.Equal(ErrorCode.InvalidArgument, ErrorCodeOf(await ResizeExpecting(expected)));
        Assert.Equal(ErrorCode.InvalidArgument, ErrorCodeOf(await DeleteExpecting(expected)));
        Assert.Empty(_hyperV.Created);
    }
}
