extern alias driver;

using driver::HyperVolume.Csi.Agent;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Tests;

/// <summary>The typed client against the fake agent: every call, and every way a result can come back.</summary>
public sealed class AgentClientTests : IAsyncLifetime
{
    private const long GiB = 1024L * 1024 * 1024;
    private AgentHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = AgentHarness.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private string StorageId => _h.Model.StorageId!.Value.ToString();

    internal static T Ok<T>(AgentResult<T> result) where T : class =>
        result.Value as T ?? throw new Xunit.Sdk.XunitException($"Expected {typeof(T).Name}, got {result.Value}.");

    internal static AgentError Error<T>(AgentResult<T> result) where T : class =>
        result.Value as AgentError ?? throw new Xunit.Sdk.XunitException($"Expected an agent error, got {result.Value}.");

    [LinuxFact]
    public async Task Ping_AnswersPong()
    {
        var pong = Ok(await _h.Client.PingAsync());

        Assert.Equal(FakeAgentModel.AgentVersion, pong.AgentVersion);
        Assert.True(pong.AuthRequired);
        Assert.Null(_h.Received(PingRequest.TypeName).Single().PresentedKey);
    }

    [LinuxFact]
    public async Task Handshake_ReportsTheCallerVm_ChosenByItsSocket()
    {
        _h.Model.AttachDirectly(_h.Model.AddVolume(AgentHarness.PoolName, "pvc-1", GiB), AgentHarness.VmA);

        var a = (await _h.Client.HandshakeAsync()).Value as HandshakeResponse;
        var (_, poolB, clientB) = _h.ClientFor(new UnixSocketAgentTransport(_h.SocketB));
        await using var _ = poolB;
        var b = (await clientB.HandshakeAsync()).Value as HandshakeResponse;

        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.Equal(AgentHarness.VmA, a.CallerVmId);
        Assert.Equal(AgentHarness.VmB, b.CallerVmId);
        Assert.Equal(_h.Model.StorageId, a.StorageId);
        Assert.True(a.InventoryReady);
        Assert.Equal(60, a.MaxManagedVolumes);
        Assert.Equal(1, a.ManagedAttachedCount);
        var disk = Assert.Single(a.AttachedDisks);
        Assert.Equal(("pvc-1", 0, 1), (disk.Name, disk.ControllerNumber, disk.ControllerLocation));
        Assert.Empty(b.AttachedDisks);
        Assert.All(_h.Received(HandshakeRequest.TypeName), r => Assert.Equal(AgentHarness.Key, r.PresentedKey));
    }

    [LinuxFact]
    public async Task Handshake_FromARefusedVm_IsHandshakeRefused()
    {
        var (_, pool, client) = _h.ClientFor(new UnixSocketAgentTransport(_h.SocketRefused));
        await using var _ = pool;

        var refused = Assert.IsType<HandshakeRefusedResponse>((await client.HandshakeAsync()).Value);

        Assert.Equal(PoolRefusalReason.NoPool, refused.Reason);
        Assert.Equal(AgentHarness.RefusedVm, refused.CallerVmId);
    }

    [LinuxFact]
    public async Task Handshake_BeforeTheInventoryHasTheVm_IsNotReady()
    {
        _h.Model.Vms[AgentHarness.VmA].InventoryReady = false;

        var error = Assert.IsType<AgentError>((await _h.Client.HandshakeAsync()).Value);

        Assert.Equal(ErrorCode.NotReady, error.Code);
        Assert.True(error.IsRetryable);
    }

    [LinuxFact]
    public async Task Create_IsIdempotentBySize()
    {
        var created = Ok(await _h.Client.CreateVolumeAsync("pvc-1", GiB, StorageId));
        var again = Ok(await _h.Client.CreateVolumeAsync("pvc-1", GiB, StorageId));
        var other = Error(await _h.Client.CreateVolumeAsync("pvc-1", 2 * GiB, StorageId));

        Assert.True(created.Created);
        Assert.Equal(GiB, created.SizeBytes);
        Assert.Equal(AgentHarness.PoolName, created.Pool);
        Assert.False(again.Created);
        Assert.Equal(ErrorCode.AlreadyExists, other.Code);
        Assert.False(other.IsRetryable);
    }

    [LinuxFact]
    public async Task Create_OverQuota_IsQuotaExceeded()
    {
        _h.Model.Pools[AgentHarness.PoolName].QuotaBytes = GiB;

        Assert.Equal(ErrorCode.QuotaExceeded, Error(await _h.Client.CreateVolumeAsync("pvc-1", 2 * GiB, null)).Code);
    }

    [LinuxFact]
    public async Task Attach_ReturnsPlacement_ThenAlreadyAttached()
    {
        _h.Model.AddVolume(AgentHarness.PoolName, "pvc-1", GiB);

        var attached = Ok(await _h.Client.AttachVolumeAsync("pvc-1", StorageId));
        var again = Ok(await _h.Client.AttachVolumeAsync("pvc-1", StorageId));

        Assert.False(attached.AlreadyAttached);
        Assert.Equal(_h.Model.Vms[AgentHarness.VmA].ControllerVmbusId(0), attached.ControllerVmbusId);
        Assert.Equal((0, 1), (attached.ControllerNumber, attached.ControllerLocation));
        Assert.Equal(GiB, attached.VirtualSizeBytes);
        Assert.True(again.AlreadyAttached);
        Assert.Equal(attached.ControllerLocation, again.ControllerLocation);
    }

    [LinuxFact]
    public async Task Attach_HeldByAnotherVm_IsVolumeInUse()
    {
        _h.Model.AttachDirectly(_h.Model.AddVolume(AgentHarness.PoolName, "pvc-1", GiB), AgentHarness.VmB);
        _h.Model.AddVolume(AgentHarness.PoolName, "pvc-2", GiB).Lease =
            new FakeLease(Guid.NewGuid(), _h.Clock.GetUtcNow().AddMinutes(1), OwnerHostName: "other-host");

        Assert.Equal(ErrorCode.VolumeInUse, Error(await _h.Client.AttachVolumeAsync("pvc-1", null)).Code);
        Assert.Equal(ErrorCode.VolumeInUse, Error(await _h.Client.AttachVolumeAsync("pvc-2", null)).Code);
    }

    [LinuxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Attach_AttachedToTheCaller_WithAForeignOrCorruptLease_IsLeaseConflict(bool corrupt)
    {
        var volume = _h.Model.AddVolume(AgentHarness.PoolName, "pvc-1", GiB);
        _h.Model.AttachDirectly(volume, AgentHarness.VmA);
        volume.Lease = new FakeLease(corrupt ? Guid.Empty : AgentHarness.VmB, _h.Clock.GetUtcNow().AddMinutes(1), Corrupt: corrupt);

        var error = Error(await _h.Client.AttachVolumeAsync("pvc-1", null));

        Assert.Equal(ErrorCode.LeaseConflict, error.Code);
        Assert.False(error.IsRetryable);
    }

    [LinuxFact]
    public async Task Attach_AttachedToTheCaller_IsDecidedBeforeTheFileStat()
    {
        var volume = _h.Model.AddVolume(AgentHarness.PoolName, "pvc-1", GiB);
        _h.Model.AttachDirectly(volume, AgentHarness.VmA);
        volume.StatCantTell = true;

        Assert.True(Ok(await _h.Client.AttachVolumeAsync("pvc-1", null)).AlreadyAttached);
    }

    [LinuxFact]
    public async Task StatCantTell_IsNotReady_ForAttachDeleteAndGet()
    {
        _h.Model.AddVolume(AgentHarness.PoolName, "pvc-1", GiB).StatCantTell = true;

        Assert.Equal(ErrorCode.NotReady, Error(await _h.Client.AttachVolumeAsync("pvc-1", null)).Code);
        Assert.Equal(ErrorCode.NotReady, Error(await _h.Client.DeleteVolumeAsync("pvc-1", null)).Code);
        Assert.Equal(ErrorCode.NotReady, Error(await _h.Client.GetVolumeAsync("pvc-1", null)).Code);
    }

    [LinuxFact]
    public async Task Attach_CheckpointGates_AreRetryable()
    {
        _h.Model.AddVolume(AgentHarness.PoolName, "pvc-1", GiB).InCheckpointChain = true;
        _h.Model.AddVolume(AgentHarness.PoolName, "pvc-2", GiB);

        var chained = Error(await _h.Client.AttachVolumeAsync("pvc-1", null));
        _h.Model.Vms[AgentHarness.VmA].HasCheckpoints = true;
        var checkpoints = Error(await _h.Client.AttachVolumeAsync("pvc-2", null));

        Assert.Equal(ErrorCode.InCheckpointChain, chained.Code);
        Assert.Equal(ErrorCode.VmHasCheckpoints, checkpoints.Code);
        Assert.True(chained.IsRetryable && checkpoints.IsRetryable);
    }

    [LinuxFact]
    public async Task Detach_ReportsWhetherItWasAttached()
    {
        _h.Model.AttachDirectly(_h.Model.AddVolume(AgentHarness.PoolName, "pvc-1", GiB), AgentHarness.VmA);

        Assert.True(Ok(await _h.Client.DetachVolumeAsync("pvc-1", StorageId)).WasAttached);
        Assert.False(Ok(await _h.Client.DetachVolumeAsync("pvc-1", StorageId)).WasAttached);
        Assert.Null(_h.Model.Volume(AgentHarness.PoolName, "pvc-1")!.Lease);
    }

    [LinuxFact]
    public async Task Resize_GrowsOnly()
    {
        _h.Model.AddVolume(AgentHarness.PoolName, "pvc-1", GiB);

        var grown = Ok(await _h.Client.ResizeVolumeAsync("pvc-1", 2 * GiB, StorageId));
        var same = Ok(await _h.Client.ResizeVolumeAsync("pvc-1", 2 * GiB, StorageId));
        var shrink = Error(await _h.Client.ResizeVolumeAsync("pvc-1", GiB, StorageId));

        Assert.True(grown.Resized);
        Assert.Equal(2 * GiB, grown.SizeBytes);
        Assert.False(same.Resized);
        Assert.Equal(ErrorCode.InvalidArgument, shrink.Code);
        Assert.Equal(ErrorCode.NotFound, Error(await _h.Client.ResizeVolumeAsync("pvc-x", GiB, null)).Code);
    }

    [LinuxFact]
    public async Task Delete_RefusedWhileAttached_ThenDeleted_ThenIdempotent()
    {
        _h.Model.AttachDirectly(_h.Model.AddVolume(AgentHarness.PoolName, "pvc-1", GiB), AgentHarness.VmA);

        var inUse = Error(await _h.Client.DeleteVolumeAsync("pvc-1", StorageId));
        Ok(await _h.Client.DetachVolumeAsync("pvc-1", StorageId));
        var deleted = Ok(await _h.Client.DeleteVolumeAsync("pvc-1", StorageId));
        var again = Ok(await _h.Client.DeleteVolumeAsync("pvc-1", StorageId));

        Assert.Equal(ErrorCode.VolumeInUse, inUse.Code);
        Assert.True(deleted.Deleted);
        Assert.False(again.Deleted);
    }

    [LinuxFact]
    public async Task GetVolume_HasTheCallersPlacementOnly()
    {
        var volume = _h.Model.AddVolume(AgentHarness.PoolName, "pvc-1", GiB);
        _h.Model.AttachDirectly(volume, AgentHarness.VmA);
        var (_, poolB, clientB) = _h.ClientFor(new UnixSocketAgentTransport(_h.SocketB));
        await using var _ = poolB;

        var mine = Ok(await _h.Client.GetVolumeAsync("pvc-1", StorageId));
        var theirs = Ok(await clientB.GetVolumeAsync("pvc-1", StorageId));

        Assert.True(mine.AttachedToCaller);
        Assert.Equal(_h.Model.Vms[AgentHarness.VmA].ControllerVmbusId(0), mine.ControllerVmbusId);
        Assert.Equal(1, mine.ControllerLocation);
        Assert.Equal(AgentHarness.VmA, mine.LeaseOwnerVmId);
        Assert.True(theirs.Attached);
        Assert.False(theirs.AttachedToCaller);
        Assert.Null(theirs.ControllerVmbusId);
        Assert.Equal(ErrorCode.NotFound, Error(await _h.Client.GetVolumeAsync("pvc-x", null)).Code);
    }

    [LinuxFact]
    public async Task Capacity_ReportsAllocatableBytes()
    {
        _h.Model.Pools[AgentHarness.PoolName].QuotaBytes = 10 * GiB;
        _h.Model.AddVolume(AgentHarness.PoolName, "pvc-1", 4 * GiB);

        var capacity = Ok(await _h.Client.CapacityAsync());

        Assert.Equal(AgentHarness.PoolName, capacity.Pool);
        Assert.Equal(6 * GiB, capacity.AllocatableBytes);
        Assert.Equal(4 * GiB, capacity.UsedVirtualBytes);
    }

    public static TheoryData<string> VolumeCalls => ["create", "attach", "detach", "resize", "delete", "get"];

    private Task<AgentError?> CallWith(string call, string? expectedStorageId) => call switch
    {
        "create" => ErrorOf(_h.Client.CreateVolumeAsync("pvc-1", GiB, expectedStorageId)),
        "attach" => ErrorOf(_h.Client.AttachVolumeAsync("pvc-1", expectedStorageId)),
        "detach" => ErrorOf(_h.Client.DetachVolumeAsync("pvc-1", expectedStorageId)),
        "resize" => ErrorOf(_h.Client.ResizeVolumeAsync("pvc-1", 2 * GiB, expectedStorageId)),
        "delete" => ErrorOf(_h.Client.DeleteVolumeAsync("pvc-1", expectedStorageId)),
        "get" => ErrorOf(_h.Client.GetVolumeAsync("pvc-1", expectedStorageId)),
        _ => throw new ArgumentOutOfRangeException(nameof(call)),
    };

    private static async Task<AgentError?> ErrorOf<T>(Task<AgentResult<T>> call) where T : class => (await call).Value as AgentError;

    [LinuxTheory]
    [MemberData(nameof(VolumeCalls))]
    public async Task ExpectedStorageId_Mismatch_IsStorageIdMismatch_AndTouchesNothing(string call)
    {
        _h.Model.AddVolume(AgentHarness.PoolName, "pvc-1", GiB);

        var mismatch = await CallWith(call, Guid.NewGuid().ToString());
        var malformed = await CallWith(call, "not-a-uuid");

        Assert.Equal(ErrorCode.StorageIdMismatch, mismatch?.Code);
        Assert.False(mismatch!.IsRetryable);
        Assert.Equal(ErrorCode.InvalidArgument, malformed?.Code);
        var volume = _h.Model.Volume(AgentHarness.PoolName, "pvc-1");
        Assert.NotNull(volume);
        Assert.Equal((GiB, (Guid?)null), (volume.SizeBytes, volume.AttachedTo));
    }

    [LinuxFact]
    public async Task InjectedRetryableError_IsAnAgentError()
    {
        _h.Server.Faults.FailNextWith(GetVolumeRequest.TypeName, ErrorCode.VhdRootUnavailable);

        var error = Error(await _h.Client.GetVolumeAsync("pvc-1", null));

        Assert.Equal(ErrorCode.VhdRootUnavailable, error.Code);
        Assert.True(error.IsRetryable);
    }

    [LinuxFact]
    public async Task WrongKey_IsUnauthorized_AfterOneRetry()
    {
        _h.Model.Pools[AgentHarness.PoolName].Key = "rotated-key";

        var result = await _h.Client.CapacityAsync();

        var unauthorized = Assert.IsType<AgentUnauthorized>(result.Value);
        Assert.Equal(UnauthorizedReason.InvalidKey, unauthorized.Reason);
        Assert.Equal(2, _h.Received(CapacityRequest.TypeName).Count);
    }

    [LinuxFact]
    public async Task UnreadableKeyFile_IsKeyUnavailable_AndNothingIsSent()
    {
        File.Delete(_h.KeyFile);

        var result = await _h.Client.GetVolumeAsync("pvc-1", null);

        var unavailable = Assert.IsType<AgentKeyUnavailable>(result.Value);
        Assert.Contains("does not exist", unavailable.Message, StringComparison.Ordinal);
        Assert.Equal(0, _h.Transport.Attempts);
    }

    [LinuxFact]
    public async Task AgentUnreachable_IsATransportFailure()
    {
        _h.Server.StopListening(AgentHarness.VmA);

        var failure = Assert.IsType<AgentTransportFailure>((await _h.Client.CapacityAsync()).Value);

        Assert.Equal(AgentTransportFailureKind.Unreachable, failure.Kind);
    }
}
