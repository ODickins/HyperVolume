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

/// <summary>CreateVolume (design §5, §6, §11) through <see cref="VolumeProvisioner"/> against the fake agent.</summary>
public sealed class CreateVolumeTests : IAsyncLifetime
{
    private const long MiB = Sizes.MiB;
    private const long GiB = Sizes.GiB;
    private const string Key = CreateVolumeRules.TopologyKey;

    private ProvisioningHarness _h = null!;

    public async Task InitializeAsync() => _h = await StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [LinuxFact]
    public async Task Creates_TheVolume_WithIdSizeAndTopology()
    {
        var volume = Provisioned(await _h.Create(Request(required: 2 * GiB)));

        Assert.Equal(_h.VolumeId("pvc-a"), volume.VolumeId);
        Assert.Equal(2 * GiB, volume.CapacityBytes);
        Assert.Equal(_h.StorageId, volume.StorageId);
        Assert.True(volume.Created);
        Assert.Equal(2 * GiB, _h.Volume("pvc-a")!.SizeBytes);
    }

    [LinuxFact]
    public async Task SendsExpectedStorageId_FromTheHandshake()
    {
        Provisioned(await _h.Create(Request()));

        // A changed root (cache still holds the old ID): the agent refuses atomically → FailedPrecondition, nothing created.
        _h.Model.StorageId = Guid.Parse("0e7f1a2b-3c4d-4e5f-8a9b-0c1d2e3f4a5b");
        var status = StatusOf(await _h.Create(Request(name: "pvc-b")));

        Assert.Equal(StatusCode.FailedPrecondition, status.Code);
        Assert.StartsWith("agent: storageIdMismatch", status.Message, StringComparison.Ordinal);
        Assert.Null(_h.Volume("pvc-b"));
    }

    [LinuxFact]
    public async Task Retry_SameNameAndSize_IsIdempotent()
    {
        var first = Provisioned(await _h.Create(Request(required: GiB)));
        var again = Provisioned(await _h.Create(Request(required: GiB)));

        Assert.Equal(first.VolumeId, again.VolumeId);
        Assert.Equal(first.CapacityBytes, again.CapacityBytes);
        Assert.False(again.Created);
        Assert.Single(_h.Model.Volumes);
    }

    [LinuxFact]
    public async Task Retry_RangeThatRoundsToTheSameSize_IsIdempotent()
    {
        Provisioned(await _h.Create(Request(required: GiB)));
        var again = Provisioned(await _h.Create(Request(required: GiB - 1000, limit: 2 * GiB)));

        Assert.Equal(GiB, again.CapacityBytes);
    }

    [LinuxFact]
    public async Task SameName_DifferentSize_IsAlreadyExists()
    {
        Provisioned(await _h.Create(Request(required: GiB)));

        var status = StatusOf(await _h.Create(Request(required: 2 * GiB)));

        Assert.Equal(StatusCode.AlreadyExists, status.Code);
        Assert.StartsWith("agent: alreadyExists", status.Message, StringComparison.Ordinal);
        Assert.Equal(GiB, _h.Volume("pvc-a")!.SizeBytes);
    }

    public static TheoryData<long, long, long?, string> Sizes_ => new()
    {
        // required, limit, created size (null = OutOfRange, no agent call), why
        { 0, 0, GiB, "nothing asked: the 1 GiB default" },
        { 100 * MiB, 0, 300 * MiB, "under the xfs minimum: raised to 300 MiB" },
        { 300 * MiB + 1, 0, 301 * MiB, "rounded up to a whole MiB" },
        { 0, 500 * MiB, 500 * MiB, "only a limit under the default: the limit" },
        { 100 * MiB, 200 * MiB, null, "limit under the xfs minimum" },
        { 2 * GiB, GiB, null, "required over limit" },
        { 65L * 1024 * GiB, 0, null, "over 64 TiB" },
    };

    [LinuxTheory]
    [MemberData(nameof(Sizes_))]
    public async Task Size_FollowsTheRules(long required, long limit, long? size, string why)
    {
        var result = await _h.Create(Request(required: required, limit: limit));

        if (size is { } expected)
        {
            Assert.True(Provisioned(result).CapacityBytes == expected, why);
            Assert.Equal(expected, _h.Volume("pvc-a")!.SizeBytes);
        }
        else
        {
            Assert.True(StatusOf(result).Code == StatusCode.OutOfRange, why);
            Assert.Equal(0, _h.Requests(CreateVolumeRequest.TypeName));
        }
    }

    [LinuxTheory]
    [InlineData("pvc-0b1c2d3e-4f50-4a6b-8c7d-9e0f1a2b3c4d", "pvc-0b1c2d3e-4f50-4a6b-8c7d-9e0f1a2b3c4d", "the default PV name, as is")]
    [InlineData("Upper-Case", "v-", "not a valid agent name → hashed")]
    [InlineData("x", "x", "short and valid")]
    public async Task Name_MapsToTheAgentName(string coName, string expectedPrefix, string why)
    {
        var volume = Provisioned(await _h.Create(Request(name: coName)));

        var name = volume.VolumeId[(_h.StorageId.Length + 1)..];
        Assert.True(name.StartsWith(expectedPrefix, StringComparison.Ordinal), why);
        Assert.Equal(VolumeIds.AgentNameFor(coName), name);
        Assert.NotNull(_h.Volume(name));
    }

    [LinuxFact]
    public async Task LongName_IsHashed_Deterministically()
    {
        var coName = "pvc-" + new string('a', 120);

        var first = Provisioned(await _h.Create(Request(name: coName)));
        var again = Provisioned(await _h.Create(Request(name: coName)));

        var name = first.VolumeId[(_h.StorageId.Length + 1)..];
        Assert.Matches("^v-[0-9a-f]{32}$", name);
        Assert.Equal(first.VolumeId, again.VolumeId);
        Assert.True(first.VolumeId.Length <= VolumeIds.MaxIdBytes);
        Assert.IsType<ParsedVolumeId>(VolumeIds.Parse(first.VolumeId).Value);
    }

    public static TheoryData<string?, string?, StatusCode, string> Topologies => new()
    {
        // requisite, preferred ("key=value|next"; null = no requirement), code, why
        { null, null, StatusCode.OK, "absent → this node's storage" },
        { "", "", StatusCode.OK, "no segments → as absent" },
        { "{here}", "", StatusCode.OK, "requisite includes this storage" },
        { "", "{here}", StatusCode.OK, "preferred includes this storage" },
        { "{other}|{here}", "{other}", StatusCode.OK, "one of several" },
        { "{other}", "{other}", StatusCode.ResourceExhausted, "excludes this storage → reschedule" },
        { "topology.kubernetes.io/zone=a", "", StatusCode.ResourceExhausted, "a segment without our key" },
    };

    [LinuxTheory]
    [MemberData(nameof(Topologies))]
    public async Task Topology_FollowsTheRules(string? requisite, string? preferred, StatusCode code, string why)
    {
        V1.TopologyRequirement? requirement = null;
        if (requisite is not null || preferred is not null)
        {
            requirement = new V1.TopologyRequirement();
            requirement.Requisite.AddRange(Segments(requisite));
            requirement.Preferred.AddRange(Segments(preferred));
        }

        var status = StatusOf(await _h.Create(Request(topology: requirement)));

        Assert.True(status.Code == code, $"{why}: {status}");
        Assert.Equal(code == StatusCode.OK ? 1 : 0, _h.Requests(CreateVolumeRequest.TypeName));
    }

    private IEnumerable<V1.Topology> Segments(string? text)
    {
        foreach (var segment in (text ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var topology = new V1.Topology();
            var expanded = segment.Replace("{here}", $"{Key}={_h.StorageId}", StringComparison.Ordinal)
                .Replace("{other}", $"{Key}=9a8b7c6d-0000-4000-8000-000000000001", StringComparison.Ordinal);
            var equals = expanded.IndexOf('=', StringComparison.Ordinal);
            topology.Segments[expanded[..equals]] = expanded[(equals + 1)..];
            yield return topology;
        }
    }

    public static TheoryData<string, CreateRequest, string> Refusals => new()
    {
        // what, request, expected message fragment — all InvalidArgument before the agent is asked
        { "empty name", Request(name: ""), "name is missing" },
        { "no capabilities", Request(capabilities: []), "volume_capabilities are missing" },
        { "snapshot or clone source", Request(contentSource: true), "volume_content_source" },
        { "block access", Request(capabilities: [new V1.VolumeCapability { Block = new(), AccessMode = new() { Mode = Mode.SingleNodeWriter } }]), "block" },
        { "multi-node mode", Request(capabilities: [Capability(Mode.MultiNodeMultiWriter)]), "single-node" },
        { "unknown filesystem", Request(capabilities: [Capability(fsType: "btrfs")]), "isn't supported" },
        { "two filesystems", Request(capabilities: [Capability(), Capability(fsType: "ext4")]), "ext4" },
        { "mount flag not on the allow-list", Request(capabilities: [Capability(flags: "norecovery")]), "norecovery" },
        { "nouuid", Request(capabilities: [Capability(flags: "nouuid")]), "never allowed" },
        { "unknown parameter", Request(parameters: ["fsType"]), "'fsType'" },
        { "unknown prefixed parameter", Request(parameters: ["csi.storage.k8s.io/pvc/name", "csi.storage.k8s.io/fstype"]), "csi.storage.k8s.io/fstype" },
        { "mutable parameters", Request(mutableParameters: ["iops"]), "mutable_parameters" },
    };

    [LinuxTheory]
    [MemberData(nameof(Refusals))]
    public async Task InvalidRequests_AreRefused_BeforeTheAgent(string what, CreateRequest request, string fragment)
    {
        var status = StatusOf(await _h.Create(request));

        Assert.True(status.Code == StatusCode.InvalidArgument, $"{what}: {status}");
        Assert.Contains(fragment, status.Message, StringComparison.Ordinal);
        Assert.Equal(0, _h.Requests(CreateVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task ExtraCreateMetadata_IsAcceptedAndIgnored()
    {
        var volume = Provisioned(await _h.Create(Request(
            parameters: ["csi.storage.k8s.io/pvc/name", "csi.storage.k8s.io/pvc/namespace", "csi.storage.k8s.io/pv/name"])));

        Assert.Equal(_h.VolumeId("pvc-a"), volume.VolumeId);
    }

    [LinuxFact]
    public async Task AllowedMountFlags_AndSeveralCapabilities_AreAccepted()
    {
        var volume = await _h.Create(Request(capabilities: [Capability(flags: "noatime"), Capability(Mode.SingleNodeReaderOnly, flags: "logbufs=8")]));

        Provisioned(volume);
    }

    [LinuxFact]
    public async Task NotReady_IsUnavailable_WithoutCallingTheAgent()
    {
        await using var h = await StartAsync(ready: false);

        var status = StatusOf(await h.Create(Request()));

        Assert.Equal(StatusCode.Unavailable, status.Code);
        Assert.Equal(0, h.Requests(CreateVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task HandshakeWithoutStorageId_IsUnavailable()
    {
        await using var h = await StartAsync(ready: false);
        h.Model.RootAvailable = false;
        await h.RefreshHandshake();

        Assert.Equal(StatusCode.Unavailable, StatusOf(await h.Create(Request())).Code);
    }

    public static TheoryData<ErrorCode, StatusCode> AgentErrors => new()
    {
        // §11 CreateVolume column, every agent code (injected after the key check)
        { ErrorCode.NotReady, StatusCode.Unavailable },
        { ErrorCode.VhdRootUnavailable, StatusCode.Unavailable },
        { ErrorCode.ClusterConfigUnavailable, StatusCode.Unavailable },
        { ErrorCode.PoolKeyUnavailable, StatusCode.Unavailable },
        { ErrorCode.QuotaExceeded, StatusCode.OutOfRange },
        { ErrorCode.InsufficientSpace, StatusCode.OutOfRange },
        { ErrorCode.AlreadyExists, StatusCode.AlreadyExists },
        { ErrorCode.InvalidArgument, StatusCode.InvalidArgument },
        { ErrorCode.NotFound, StatusCode.Internal },
        { ErrorCode.VolumeInUse, StatusCode.Internal },
        { ErrorCode.LeaseConflict, StatusCode.Internal },
        { ErrorCode.NoFreeSlot, StatusCode.Internal },
        { ErrorCode.StorageIdMismatch, StatusCode.FailedPrecondition },
        { ErrorCode.InCheckpointChain, StatusCode.Internal },
        { ErrorCode.VmHasCheckpoints, StatusCode.Internal },
        { ErrorCode.PoolRefused, StatusCode.FailedPrecondition },
        { ErrorCode.PoolSuspended, StatusCode.FailedPrecondition },
        { ErrorCode.ControllerUnresolved, StatusCode.Internal },
        { ErrorCode.HyperVError, StatusCode.Internal },
    };

    [LinuxTheory]
    [MemberData(nameof(AgentErrors))]
    public async Task AgentErrors_MapByTheTable(ErrorCode code, StatusCode expected)
    {
        _h.Agent.Server.Faults.FailNextWith(CreateVolumeRequest.TypeName, code);

        var status = StatusOf(await _h.Create(Request()));

        Assert.Equal(expected, status.Code);
        Assert.StartsWith($"agent: {ErrorMapping.WireName(code)}", status.Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task Quota_IsOutOfRange_FromTheModel()
    {
        _h.Model.Pools[AgentHarness.PoolName].QuotaBytes = GiB;

        var status = StatusOf(await _h.Create(Request(required: 2 * GiB)));

        Assert.Equal(StatusCode.OutOfRange, status.Code);
        Assert.StartsWith("agent: quotaExceeded", status.Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task NoSpace_IsOutOfRange_FromTheModel()
    {
        _h.Model.CsvFreeBytes = _h.Model.ReserveBytes;

        Assert.Equal(StatusCode.OutOfRange, StatusOf(await _h.Create(Request())).Code);
    }

    [LinuxFact]
    public async Task MissingKey_IsUnauthenticated()
    {
        _h.Agent.Server.Faults.Add(CreateVolumeRequest.TypeName, new FakeFault.Unauthorized(UnauthorizedReason.MissingKey));

        Assert.Equal(StatusCode.Unauthenticated, StatusOf(await _h.Create(Request())).Code);
    }

    [LinuxFact]
    public async Task UnreachableAgent_IsUnavailable()
    {
        _h.Agent.Transport.Fail = true;
        _h.Agent.Server.DropAllConnections();

        var status = StatusOf(await _h.Create(Request()));

        Assert.Equal(StatusCode.Unavailable, status.Code);
        Assert.StartsWith("agent: ", status.Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task Timeout_IsDeadlineExceeded()
    {
        _h.Agent.Server.Faults.NeverReplyNext(CreateVolumeRequest.TypeName);

        var create = _h.Create(Request());
        await AgentHarness.Eventually(() => _h.Agent.Server.HeldReplies == 1, "the create to be held");
        await _h.Agent.Advance(_h.Agent.Options.VolumeOperationTimeout);
        var status = StatusOf(await AgentHarness.Within(create));

        Assert.Equal(StatusCode.DeadlineExceeded, status.Code);
    }

    [LinuxFact]
    public async Task LogsTheOutcome_ByAgentName()
    {
        Provisioned(await _h.Create(Request()));

        Assert.Contains("CreateVolume pvc-a: created", _h.Logs.Everything, StringComparison.Ordinal);
    }
}
