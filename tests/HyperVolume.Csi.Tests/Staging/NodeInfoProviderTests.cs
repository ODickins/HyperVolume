extern alias driver;

using driver::HyperVolume.Csi.Agent;
using driver::HyperVolume.Csi.Rules;
using driver::HyperVolume.Csi.Staging;
using Grpc.Core;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperVolume.Csi.Tests.Staging;

/// <summary>NodeGetInfo: waits for the readiness loop's handshake, then reports VM ID, storage topology and max volumes.</summary>
public sealed class NodeInfoProviderTests
{
    private static readonly Guid VmId = Guid.Parse("9fb76e3e-96b6-475b-b29f-fc92db5d87a1");
    private static readonly Guid StorageId = Guid.Parse("5d0c4a5e-0f4b-4c7a-9b1e-2f6a8e3d7c11");

    private readonly AgentHandshakeCache _cache = new();

    public static HandshakeResponse Handshake(bool inventoryReady = true, Guid? storageId = null, int? max = 60, int attached = 0) => new()
    {
        AgentVersion = "0.1.0", HostName = "hv", HostFqdn = "hv.test", CallerVmId = VmId, VhdRootAvailable = true,
        InventoryReady = inventoryReady, AttachedDisks = [], MaxManagedVolumes = max, ManagedAttachedCount = attached,
        StorageId = storageId ?? StorageId,
    };

    private NodeInfoProvider Provider(int headroom = 1, int waitMs = 60_000) =>
        new(_cache, headroom, NullLogger<NodeInfoProvider>.Instance, TimeSpan.FromMilliseconds(waitMs));

    private void Record(HandshakeResult result) => _cache.Record(result, DateTimeOffset.UtcNow);

    [LinuxFact]
    public async Task Ready_ReportsVmId_StorageId_AndMaxMinusHeadroom()
    {
        Record(Handshake(max: 60));

        var info = Assert.IsType<NodeInfo>((await Provider().GetAsync(CancellationToken.None)).Value);

        Assert.Equal(new NodeInfo(VmId.ToString("D"), StorageId.ToString("D"), 59), info);
    }

    [LinuxFact]
    public async Task NotReadyYet_WaitsForTheReadinessLoop()
    {
        Record(Handshake(inventoryReady: false));
        var pending = Provider().GetAsync(CancellationToken.None);
        await Task.Delay(50);
        Assert.False(pending.IsCompleted);

        Record(new AgentTransportFailure(AgentTransportFailureKind.Unreachable, "down"));
        await Task.Delay(50);
        Assert.False(pending.IsCompleted);

        Record(Handshake(max: 10));
        Assert.Equal(9, Assert.IsType<NodeInfo>((await pending.WaitAsync(TimeSpan.FromSeconds(5))).Value).MaxVolumesPerNode);
    }

    [LinuxFact]
    public async Task ReadyWithoutMaxManagedVolumes_KeepsWaiting()
    {
        Record(Handshake(max: null));

        var result = await Provider(waitMs: 100).GetAsync(CancellationToken.None);

        Assert.Equal(StatusCode.Unavailable, Assert.IsType<CsiStatus>(result.Value).Code);
    }

    public static TheoryData<string, StatusCode> NeverReady => new()
    {
        { "none", StatusCode.Unavailable },
        { "inventory", StatusCode.Unavailable },
        { "noStorageId", StatusCode.Unavailable },
        { "refused", StatusCode.FailedPrecondition },
        { "unauthorized", StatusCode.Unauthenticated },
        { "transport", StatusCode.Unavailable },
        { "keyUnavailable", StatusCode.Unavailable },
        { "timeout", StatusCode.DeadlineExceeded },
        { "hyperVError", StatusCode.Internal },
    };

    [LinuxTheory]
    [MemberData(nameof(NeverReady))]
    public async Task NeverReady_FailsAfterTheWait_WithTheLastAttemptsCode(string last, StatusCode code)
    {
        switch (last)
        {
            case "inventory":
                Record(Handshake(inventoryReady: false));
                break;
            case "noStorageId":
                Record(Handshake() with { StorageId = null });
                break;
            case "refused":
                Record(new HandshakeRefusedResponse { AgentVersion = "0.1.0", CallerVmId = VmId, Reason = PoolRefusalReason.NoPool, Message = "no" });
                break;
            case "unauthorized":
                Record(new AgentUnauthorized(UnauthorizedReason.InvalidKey, "bad key"));
                break;
            case "transport":
                Record(new AgentTransportFailure(AgentTransportFailureKind.Unreachable, "down"));
                break;
            case "keyUnavailable":
                Record(new AgentKeyUnavailable("no key file"));
                break;
            case "timeout":
                Record(new AgentTimeout(TimeSpan.FromSeconds(30), true));
                break;
            case "hyperVError":
                Record(new AgentError(ErrorCode.HyperVError, "wmi"));
                break;
        }

        var status = Assert.IsType<CsiStatus>((await Provider(waitMs: 100).GetAsync(CancellationToken.None)).Value);

        Assert.Equal(code, status.Code);
        Assert.Contains("isn't ready", status.Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task NoFreeSlots_NothingAttached_RefusesRegistration()
    {
        Record(Handshake(max: 1, attached: 0));

        var status = Assert.IsType<CsiStatus>((await Provider(headroom: 1).GetAsync(CancellationToken.None)).Value);

        Assert.Equal(StatusCode.Unavailable, status.Code);
        Assert.Contains("add a SCSI controller", status.Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task NoFreeSlots_WithDisksAttached_ReportsOne_SoTheyCanBeUnstaged()
    {
        Record(Handshake(max: 1, attached: 2));

        Assert.Equal(1, Assert.IsType<NodeInfo>((await Provider(headroom: 1).GetAsync(CancellationToken.None)).Value).MaxVolumesPerNode);
    }

    [LinuxFact]
    public async Task HeadroomZero_ReportsEverySlot()
    {
        Record(Handshake(max: 7));

        Assert.Equal(7, Assert.IsType<NodeInfo>((await Provider(headroom: 0).GetAsync(CancellationToken.None)).Value).MaxVolumesPerNode);
    }

    [LinuxFact]
    public async Task CallerCancellation_Throws()
    {
        using var cancel = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Provider().GetAsync(cancel.Token));
    }
}
