extern alias driver;

using driver::HyperVolume.Csi.Provisioning;
using driver::HyperVolume.Csi.Rules;
using Grpc.Core;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Protocol;
using static HyperVolume.Csi.Tests.Provisioning.ProvisioningHarness;

namespace HyperVolume.Csi.Tests.Provisioning;

/// <summary>DeleteVolume (design §5, §11) through <see cref="VolumeProvisioner"/> against the fake agent.</summary>
public sealed class DeleteVolumeTests : IAsyncLifetime
{
    private ProvisioningHarness _h = null!;

    public async Task InitializeAsync() => _h = await StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private Task<CsiStatus> Delete(string volumeId) => _h.Provisioner.DeleteAsync(volumeId, CancellationToken.None);

    [LinuxFact]
    public async Task Deletes_TheVolume()
    {
        _h.AddVolume("pvc-a");

        Assert.Equal(CsiStatus.Ok, await Delete(_h.VolumeId("pvc-a")));

        Assert.Null(_h.Volume("pvc-a"));
    }

    [LinuxFact]
    public async Task AlreadyGone_IsOk()
    {
        Assert.Equal(CsiStatus.Ok, await Delete(_h.VolumeId("pvc-a")));
        Assert.Equal(1, _h.Requests(DeleteVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task CreatedThenDeletedTwice_IsOk()
    {
        var volume = Provisioned(await _h.Create(Request()));

        Assert.Equal(CsiStatus.Ok, await Delete(volume.VolumeId));
        Assert.Equal(CsiStatus.Ok, await Delete(volume.VolumeId));
        Assert.Empty(_h.Model.Volumes);
    }

    [LinuxFact]
    public async Task NeedsNoHandshake()
    {
        await using var h = await StartAsync(ready: false);
        h.AddVolume("pvc-a");
        var handshakes = h.Requests(HandshakeRequest.TypeName);

        Assert.Equal(CsiStatus.Ok, await h.Provisioner.DeleteAsync(h.VolumeId("pvc-a"), CancellationToken.None));

        // Only the pool's own connection handshake; the provisioner never asks for one or reads the (empty) cache.
        Assert.True(h.Requests(HandshakeRequest.TypeName) - handshakes <= 1);
        Assert.Null(h.Volume("pvc-a"));
    }

    [LinuxTheory]
    [InlineData("not-a-volume-id")]
    [InlineData("5D0C4A5E-0F4B-4C7A-9B1E-2F6A8E3D7C11/pvc-a")]
    [InlineData("5d0c4a5e-0f4b-4c7a-9b1e-2f6a8e3d7c11/Bad_Name")]
    public async Task MalformedId_IsOk_WithoutTheAgent(string volumeId)
    {
        Assert.Equal(CsiStatus.Ok, await Delete(volumeId));
        Assert.Equal(0, _h.Requests(DeleteVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task EmptyId_IsInvalidArgument()
    {
        Assert.Equal(StatusCode.InvalidArgument, (await Delete("")).Code);
    }

    [LinuxFact]
    public async Task AnotherStorage_IsFailedPrecondition_NeverOk()
    {
        _h.AddVolume("pvc-a");

        var status = await Delete("9a8b7c6d-0000-4000-8000-000000000001/pvc-a");

        Assert.Equal(StatusCode.FailedPrecondition, status.Code);
        Assert.StartsWith("agent: storageIdMismatch", status.Message, StringComparison.Ordinal);
        Assert.NotNull(_h.Volume("pvc-a"));
    }

    [LinuxFact]
    public async Task Attached_IsFailedPrecondition()
    {
        var volume = _h.AddVolume("pvc-a");
        _h.Model.AttachDirectly(volume, AgentHarness.VmB);

        var status = await Delete(_h.VolumeId("pvc-a"));

        Assert.Equal(StatusCode.FailedPrecondition, status.Code);
        Assert.StartsWith("agent: volumeInUse", status.Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task CantTellIfTheFileExists_IsUnavailable_NeverOk()
    {
        _h.AddVolume("pvc-a").StatCantTell = true;

        var status = await Delete(_h.VolumeId("pvc-a"));

        Assert.Equal(StatusCode.Unavailable, status.Code);
        Assert.StartsWith("agent: notReady", status.Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task InCheckpointChain_IsFailedPrecondition()
    {
        _h.AddVolume("pvc-a").InCheckpointChain = true;

        Assert.Equal(StatusCode.FailedPrecondition, (await Delete(_h.VolumeId("pvc-a"))).Code);
    }

    public static TheoryData<ErrorCode, StatusCode> AgentErrors => new()
    {
        // §11 DeleteVolume column, every agent code (injected after the key check)
        { ErrorCode.NotReady, StatusCode.Unavailable },
        { ErrorCode.VhdRootUnavailable, StatusCode.Unavailable },
        { ErrorCode.ClusterConfigUnavailable, StatusCode.Unavailable },
        { ErrorCode.PoolKeyUnavailable, StatusCode.Unavailable },
        { ErrorCode.QuotaExceeded, StatusCode.Internal },
        { ErrorCode.InsufficientSpace, StatusCode.Internal },
        { ErrorCode.AlreadyExists, StatusCode.Internal },
        { ErrorCode.InvalidArgument, StatusCode.InvalidArgument },
        { ErrorCode.NotFound, StatusCode.OK },
        { ErrorCode.VolumeInUse, StatusCode.FailedPrecondition },
        { ErrorCode.LeaseConflict, StatusCode.Internal },
        { ErrorCode.NoFreeSlot, StatusCode.Internal },
        { ErrorCode.StorageIdMismatch, StatusCode.FailedPrecondition },
        { ErrorCode.InCheckpointChain, StatusCode.FailedPrecondition },
        { ErrorCode.VmHasCheckpoints, StatusCode.FailedPrecondition },
        { ErrorCode.PoolRefused, StatusCode.FailedPrecondition },
        { ErrorCode.ControllerUnresolved, StatusCode.Internal },
        { ErrorCode.HyperVError, StatusCode.Internal },
    };

    [LinuxTheory]
    [MemberData(nameof(AgentErrors))]
    public async Task AgentErrors_MapByTheTable(ErrorCode code, StatusCode expected)
    {
        _h.AddVolume("pvc-a");
        _h.Agent.Server.Faults.FailNextWith(DeleteVolumeRequest.TypeName, code);

        var status = await Delete(_h.VolumeId("pvc-a"));

        Assert.Equal(expected, status.Code);
        if (expected != StatusCode.OK)
        {
            Assert.StartsWith($"agent: {ErrorMapping.WireName(code)}", status.Message, StringComparison.Ordinal);
        }
    }

    [LinuxFact]
    public async Task MissingKey_IsUnauthenticated()
    {
        _h.Agent.Server.Faults.Add(DeleteVolumeRequest.TypeName, new FakeFault.Unauthorized(UnauthorizedReason.MissingKey));

        Assert.Equal(StatusCode.Unauthenticated, (await Delete(_h.VolumeId("pvc-a"))).Code);
    }

    [LinuxFact]
    public async Task UnreachableAgent_IsUnavailable()
    {
        _h.Agent.Transport.Fail = true;
        _h.Agent.Server.DropAllConnections();

        Assert.Equal(StatusCode.Unavailable, (await Delete(_h.VolumeId("pvc-a"))).Code);
    }

    [LinuxFact]
    public async Task Timeout_IsDeadlineExceeded()
    {
        _h.Agent.Server.Faults.NeverReplyNext(DeleteVolumeRequest.TypeName);

        var delete = Delete(_h.VolumeId("pvc-a"));
        await AgentHarness.Eventually(() => _h.Agent.Server.HeldReplies == 1, "the delete to be held");
        await _h.Agent.Advance(_h.Agent.Options.VolumeOperationTimeout);

        Assert.Equal(StatusCode.DeadlineExceeded, (await AgentHarness.Within(delete)).Code);
    }

    /// <summary>
    /// <c>--node-deployment</c>: every node of the segment calls DeleteVolume for the same PV, possibly at once. Both
    /// nodes answer OK; the agent deletes once and tells the other <c>deleted:false</c>.
    /// </summary>
    [LinuxFact]
    public async Task ConcurrentDeletes_FromTwoNodes_BothOk_OneDeletes()
    {
        var other = await _h.ForVmB();
        for (var i = 0; i < 20; i++)
        {
            var name = $"pvc-{i}";
            _h.AddVolume(name);

            var results = await AgentHarness.Within(Task.WhenAll(
                _h.Provisioner.DeleteAsync(_h.VolumeId(name), CancellationToken.None),
                other.DeleteAsync(_h.VolumeId(name), CancellationToken.None),
                _h.Provisioner.DeleteAsync(_h.VolumeId(name), CancellationToken.None)));

            Assert.All(results, r => Assert.Equal(CsiStatus.Ok, r));
            Assert.Null(_h.Volume(name));
        }

        Assert.Equal(60, _h.Requests(DeleteVolumeRequest.TypeName));
        var lines = _h.Logs.Everything.Split('\n');
        Assert.Equal(20, lines.Count(l => l.Contains(": deleted [", StringComparison.Ordinal)));
        Assert.Equal(40, lines.Count(l => l.Contains(": already gone [", StringComparison.Ordinal)));
        Assert.Contains(_h.Agent.Received(DeleteVolumeRequest.TypeName), r => r.VmId == AgentHarness.VmB);
    }
}
