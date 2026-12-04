extern alias driver;

using driver::HyperVolume.Csi.Provisioning;
using driver::HyperVolume.Csi.Rules;
using Grpc.Core;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Protocol;
using static HyperVolume.Csi.Tests.Provisioning.ProvisioningHarness;
using Mode = driver::Csi.V1.VolumeCapability.Types.AccessMode.Types.Mode;
using V1 = driver::Csi.V1;

namespace HyperVolume.Csi.Tests.Provisioning;

/// <summary>ValidateVolumeCapabilities (design §5, §11) through <see cref="VolumeProvisioner"/> against the fake agent.</summary>
public sealed class ValidateVolumeCapabilitiesTests : IAsyncLifetime
{
    private ProvisioningHarness _h = null!;

    public async Task InitializeAsync() => _h = await StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private Task<ValidateVolumeResult> Validate(
        string? volumeId = null,
        IReadOnlyCollection<V1.VolumeCapability>? capabilities = null,
        IReadOnlyCollection<string>? parameters = null,
        IReadOnlyCollection<string>? context = null,
        IReadOnlyCollection<string>? mutable = null) =>
        _h.Provisioner.ValidateAsync(
            new ValidateRequest(volumeId ?? _h.VolumeId("pvc-a"), capabilities ?? [Capability()], parameters ?? [], context ?? [], mutable ?? []),
            CancellationToken.None);

    private static CsiStatus StatusOf(ValidateVolumeResult result) => result.Value as CsiStatus ?? CsiStatus.Ok;

    [LinuxFact]
    public async Task Supported_IsConfirmed()
    {
        _h.AddVolume("pvc-a");

        var result = await Validate(
            capabilities: [Capability(), Capability(Mode.SingleNodeReaderOnly, flags: "noatime")],
            parameters: ["csi.storage.k8s.io/pvc/name"]);

        Assert.IsType<ValidationConfirmed>(result.Value);
        Assert.Equal(1, _h.Requests(GetVolumeRequest.TypeName));
    }

    public static TheoryData<string, V1.VolumeCapability[], string[], string[], string[], string> Unsupported => new()
    {
        // what, capabilities, parameters, volume_context keys, mutable_parameters keys, message fragment
        { "multi-node mode", [Capability(Mode.MultiNodeReaderOnly)], [], [], [], "single-node" },
        { "block", [new V1.VolumeCapability { Block = new(), AccessMode = new() { Mode = Mode.SingleNodeWriter } }], [], [], [], "block" },
        { "unknown filesystem", [Capability(fsType: "btrfs")], [], [], [], "btrfs" },
        { "one of two unsupported", [Capability(), Capability(Mode.MultiNodeMultiWriter)], [], [], [], "single-node" },
        { "mount flag off the allow-list", [Capability(flags: "nouuid")], [], [], [], "nouuid" },
        { "unknown parameter", [Capability()], ["replicas"], [], [], "'replicas'" },
        { "volume_context we never issued", [Capability()], [], ["foo"], [], "volume_context" },
        { "mutable parameters", [Capability()], [], [], ["iops"], "mutable_parameters" },
    };

    [LinuxTheory]
    [MemberData(nameof(Unsupported))]
    public async Task Unsupported_IsOk_WithoutConfirmed_AndAMessage(
        string what, V1.VolumeCapability[] capabilities, string[] parameters, string[] context, string[] mutable, string fragment)
    {
        _h.AddVolume("pvc-a");

        var result = await Validate(capabilities: capabilities, parameters: parameters, context: context, mutable: mutable);

        var notConfirmed = Assert.IsType<ValidationNotConfirmed>(result.Value);
        Assert.True(notConfirmed.Message.Contains(fragment, StringComparison.Ordinal), $"{what}: {notConfirmed.Message}");
    }

    [LinuxFact]
    public async Task EmptyId_OrNoCapabilities_IsInvalidArgument()
    {
        Assert.Equal(StatusCode.InvalidArgument, StatusOf(await Validate(volumeId: "")).Code);
        Assert.Equal(StatusCode.InvalidArgument, StatusOf(await Validate(capabilities: [])).Code);
        Assert.Equal(0, _h.Requests(GetVolumeRequest.TypeName));
    }

    [LinuxTheory]
    [InlineData("nope")]
    [InlineData("5d0c4a5e-0f4b-4c7a-9b1e-2f6a8e3d7c11/UPPER")]
    public async Task MalformedId_IsNotFound_WithoutTheAgent(string volumeId)
    {
        Assert.Equal(StatusCode.NotFound, StatusOf(await Validate(volumeId: volumeId)).Code);
        Assert.Equal(0, _h.Requests(GetVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task Missing_IsNotFound()
    {
        var status = StatusOf(await Validate());

        Assert.Equal(StatusCode.NotFound, status.Code);
        Assert.StartsWith("agent: notFound", status.Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task Missing_IsNotFound_EvenWithUnsupportedCapabilities()
    {
        Assert.Equal(StatusCode.NotFound, StatusOf(await Validate(capabilities: [Capability(Mode.MultiNodeMultiWriter)])).Code);
    }

    [LinuxFact]
    public async Task AnotherStorage_IsFailedPrecondition()
    {
        _h.AddVolume("pvc-a");

        var status = StatusOf(await Validate(volumeId: "9a8b7c6d-0000-4000-8000-000000000001/pvc-a"));

        Assert.Equal(StatusCode.FailedPrecondition, status.Code);
        Assert.StartsWith("agent: storageIdMismatch", status.Message, StringComparison.Ordinal);
    }

    public static TheoryData<ErrorCode, StatusCode> AgentErrors => new()
    {
        // §11's ValidateVolumeCapabilities column (getVolume), every agent code
        { ErrorCode.NotReady, StatusCode.Unavailable },
        { ErrorCode.VhdRootUnavailable, StatusCode.Unavailable },
        { ErrorCode.ClusterConfigUnavailable, StatusCode.Unavailable },
        { ErrorCode.PoolKeyUnavailable, StatusCode.Unavailable },
        { ErrorCode.QuotaExceeded, StatusCode.Internal },
        { ErrorCode.InsufficientSpace, StatusCode.Internal },
        { ErrorCode.AlreadyExists, StatusCode.Internal },
        { ErrorCode.InvalidArgument, StatusCode.InvalidArgument },
        { ErrorCode.NotFound, StatusCode.NotFound },
        { ErrorCode.VolumeInUse, StatusCode.Internal },
        { ErrorCode.LeaseConflict, StatusCode.Internal },
        { ErrorCode.NoFreeSlot, StatusCode.Internal },
        { ErrorCode.StorageIdMismatch, StatusCode.FailedPrecondition },
        { ErrorCode.InCheckpointChain, StatusCode.Internal },
        { ErrorCode.VmHasCheckpoints, StatusCode.Internal },
        { ErrorCode.PoolRefused, StatusCode.FailedPrecondition },
        { ErrorCode.ControllerUnresolved, StatusCode.Internal },
        { ErrorCode.HyperVError, StatusCode.Internal },
    };

    [LinuxTheory]
    [MemberData(nameof(AgentErrors))]
    public async Task AgentErrors_MapByTheTable(ErrorCode code, StatusCode expected)
    {
        _h.AddVolume("pvc-a");
        _h.Agent.Server.Faults.FailNextWith(GetVolumeRequest.TypeName, code);

        var status = StatusOf(await Validate());

        Assert.Equal(expected, status.Code);
        Assert.StartsWith($"agent: {ErrorMapping.WireName(code)}", status.Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task MissingKey_IsUnauthenticated()
    {
        _h.AddVolume("pvc-a");
        _h.Agent.Server.Faults.Add(GetVolumeRequest.TypeName, new FakeFault.Unauthorized(UnauthorizedReason.MissingKey));

        Assert.Equal(StatusCode.Unauthenticated, StatusOf(await Validate()).Code);
    }

    [LinuxFact]
    public async Task Timeout_IsDeadlineExceeded()
    {
        _h.AddVolume("pvc-a");
        _h.Agent.Server.Faults.NeverReplyNext(GetVolumeRequest.TypeName);

        var validate = Validate();
        await AgentHarness.Eventually(() => _h.Agent.Server.HeldReplies == 1, "the getVolume to be held");
        await _h.Agent.Advance(_h.Agent.Options.RequestTimeout);

        Assert.Equal(StatusCode.DeadlineExceeded, StatusOf(await AgentHarness.Within(validate)).Code);
    }
}
