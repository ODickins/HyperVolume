extern alias driver;

using Csi.V1;
using driver::HyperVolume.Csi.Agent;
using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Staging;
using Grpc.Core;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Tests.Devices;
using Microsoft.Extensions.DependencyInjection;
using static HyperVolume.Csi.Tests.AgentHarness;

namespace HyperVolume.Csi.Tests.Staging;

/// <summary>
/// The whole node-mode host over gRPC (a client generated from the same csi.proto): the fake agent on a Unix socket and
/// the fake device layer swapped in for the Linux one. NodeGetInfo → NodeStage → NodePublish → NodeUnpublish → NodeUnstage,
/// and the same with the Controller's CreateVolume and DeleteVolume at both ends.
/// </summary>
public sealed class NodeServiceEndToEndTests : IAsyncLifetime
{
    private readonly TempFolder _folder = new();
    private FakeAgentModel _model = null!;
    private FakeAgentServer _agent = null!;
    private RunningDriver _driver = null!;
    private FakeMounter _mounter = null!;
    private FakeGuest _guest = null!;

    public async Task InitializeAsync()
    {
        _model = new FakeAgentModel(TimeProvider.System);
        _model.AddPool(PoolName, Key);
        _model.AddVm(VmA, "node-a", PoolName);
        _agent = new FakeAgentServer(_model, TimeProvider.System, _folder.Path);
        var socket = _agent.Listen(VmA);
        var keyFile = _folder.File("authKey");
        await File.WriteAllTextAsync(keyFile, Key + "\n");
        _mounter = new FakeMounter();
        _guest = new FakeGuest(_model, VmA, _mounter);
        var lifetime = new FakeLifetime();
        var inspector = new FakeInspector(_guest, _mounter, lifetime);

        _driver = await RunningDriver.StartAsync(
            _folder,
            "node",
            services =>
            {
                services.AddSingleton<IAgentTransport>(new UnixSocketAgentTransport(socket));
                services.AddSingleton<IBlockDeviceLocator>(_guest);
                services.AddSingleton<IDeviceInspector>(inspector);
                services.AddSingleton<IFormatter>(new FakeFormatter(inspector, lifetime));
                services.AddSingleton<IMounter>(_mounter);
                services.AddSingleton<IDiskIdentityProbe>(new FakeIdentityProbe(_guest));
                services.AddSingleton(StagingHarness.FastTimings);
            },
            "--key-file", keyFile, "--plugin-dir", Directory.CreateDirectory(_folder.File("plugin")).FullName, "--disk-identity", "strict",
            "--kubelet-dir", _folder.Path); // staging and target paths below lie in it, as kubelet's do
    }

    public async Task DisposeAsync()
    {
        await _driver.DisposeAsync();
        await _agent.DisposeAsync();
        _folder.Dispose();
    }

    private static VolumeCapability Capability(bool readOnlyMode = false) => new()
    {
        Mount = new VolumeCapability.Types.MountVolume { FsType = "xfs" },
        AccessMode = new VolumeCapability.Types.AccessMode
        {
            Mode = readOnlyMode ? VolumeCapability.Types.AccessMode.Types.Mode.SingleNodeReaderOnly : VolumeCapability.Types.AccessMode.Types.Mode.SingleNodeWriter,
        },
    };

    [LinuxFact]
    public async Task NodeGetInfo_ThenTheWholeVolumeLifecycle()
    {
        var node = new Node.NodeClient(_driver.Channel);
        _model.AddVolume(PoolName, "pvc-e2e", 1L << 30);
        var volumeId = $"{_model.StorageId:D}/pvc-e2e";
        var staging = Directory.CreateDirectory(_folder.File("staging")).FullName;
        var target = _folder.File("target");

        var info = await node.NodeGetInfoAsync(new NodeGetInfoRequest());
        Assert.Equal(VmA.ToString("D"), info.NodeId);
        Assert.Equal(59, info.MaxVolumesPerNode);
        Assert.Equal(_model.StorageId!.Value.ToString("D"), info.AccessibleTopology.Segments["csi.hypervolume.io/storage"]);

        var stage = new NodeStageVolumeRequest { VolumeId = volumeId, StagingTargetPath = staging, VolumeCapability = Capability() };
        stage.Secrets.Add("ignored", "x");
        await node.NodeStageVolumeAsync(stage);
        Assert.Equal(VmA, _model.Volume(PoolName, "pvc-e2e")!.AttachedTo);
        Assert.NotNull(_mounter.TopAt(staging));

        await node.NodePublishVolumeAsync(new NodePublishVolumeRequest
        {
            VolumeId = volumeId, StagingTargetPath = staging, TargetPath = target, VolumeCapability = Capability(), Readonly = true,
        });
        Assert.Contains("ro", _mounter.TopAt(target)!.Options.Split(','));

        await node.NodeUnpublishVolumeAsync(new NodeUnpublishVolumeRequest { VolumeId = volumeId, TargetPath = target });
        Assert.Null(_mounter.TopAt(target));
        Assert.False(Directory.Exists(target));

        await node.NodeUnstageVolumeAsync(new NodeUnstageVolumeRequest { VolumeId = volumeId, StagingTargetPath = staging });
        Assert.Null(_mounter.TopAt(staging));
        Assert.Null(_model.Volume(PoolName, "pvc-e2e")!.AttachedTo);
    }

    [LinuxFact]
    public async Task CreateVolume_ThenTheNodeLifecycle_ThenDeleteVolume()
    {
        var controller = new Controller.ControllerClient(_driver.Channel);
        var node = new Node.NodeClient(_driver.Channel);
        var storageId = _model.StorageId!.Value.ToString("D");
        var staging = Directory.CreateDirectory(_folder.File("staging")).FullName;
        var target = _folder.File("target");

        // external-provisioner calls NodeGetInfo at startup: by then the readiness loop has a handshake.
        await node.NodeGetInfoAsync(new NodeGetInfoRequest());

        var create = new CreateVolumeRequest
        {
            Name = "pvc-0b1c2d3e-4f50-4a6b-8c7d-9e0f1a2b3c4d",
            CapacityRange = new CapacityRange { RequiredBytes = 100L << 20 },
            VolumeCapabilities = { Capability() },
            AccessibilityRequirements = new TopologyRequirement
            {
                Requisite = { new Topology { Segments = { ["csi.hypervolume.io/storage"] = storageId } } },
                Preferred = { new Topology { Segments = { ["csi.hypervolume.io/storage"] = storageId } } },
            },
        };
        create.Parameters.Add("csi.storage.k8s.io/pvc/name", "data");
        create.Parameters.Add("csi.storage.k8s.io/pvc/namespace", "default");
        create.Parameters.Add("csi.storage.k8s.io/pv/name", create.Name);
        create.Secrets.Add("ignored", "x");
        var created = (await controller.CreateVolumeAsync(create)).Volume;
        var again = (await controller.CreateVolumeAsync(create)).Volume;

        Assert.Equal($"{storageId}/{create.Name}", created.VolumeId);
        Assert.Equal(300L << 20, created.CapacityBytes); // the xfs minimum
        Assert.Equal(storageId, Assert.Single(created.AccessibleTopology).Segments["csi.hypervolume.io/storage"]);
        Assert.Empty(created.VolumeContext);
        Assert.Equal(created, again);

        var validate = new ValidateVolumeCapabilitiesRequest { VolumeId = created.VolumeId, VolumeCapabilities = { Capability(), Capability(readOnlyMode: true) } };
        validate.Parameters.Add(create.Parameters);
        var confirmed = (await controller.ValidateVolumeCapabilitiesAsync(validate)).Confirmed;
        Assert.Equal(validate.VolumeCapabilities, confirmed.VolumeCapabilities);
        Assert.Equal(validate.Parameters, confirmed.Parameters);

        await node.NodeStageVolumeAsync(new NodeStageVolumeRequest { VolumeId = created.VolumeId, StagingTargetPath = staging, VolumeCapability = Capability() });
        await node.NodePublishVolumeAsync(new NodePublishVolumeRequest
        {
            VolumeId = created.VolumeId, StagingTargetPath = staging, TargetPath = target, VolumeCapability = Capability(),
        });
        Assert.NotNull(_mounter.TopAt(target));

        // Still attached: DeleteVolume refuses (FailedPrecondition, the provisioner retries) and nothing is lost.
        var inUse = await Assert.ThrowsAsync<RpcException>(() => controller.DeleteVolumeAsync(new DeleteVolumeRequest { VolumeId = created.VolumeId }).ResponseAsync);
        Assert.Equal(StatusCode.FailedPrecondition, inUse.StatusCode);
        Assert.StartsWith("agent: volumeInUse", inUse.Status.Detail, StringComparison.Ordinal);

        await node.NodeUnpublishVolumeAsync(new NodeUnpublishVolumeRequest { VolumeId = created.VolumeId, TargetPath = target });
        await node.NodeUnstageVolumeAsync(new NodeUnstageVolumeRequest { VolumeId = created.VolumeId, StagingTargetPath = staging });

        await controller.DeleteVolumeAsync(new DeleteVolumeRequest { VolumeId = created.VolumeId });
        Assert.Empty(_model.Volumes);
        await controller.DeleteVolumeAsync(new DeleteVolumeRequest { VolumeId = created.VolumeId });

        var gone = await Assert.ThrowsAsync<RpcException>(() => controller.ValidateVolumeCapabilitiesAsync(validate).ResponseAsync);
        Assert.Equal(StatusCode.NotFound, gone.StatusCode);
    }

    [LinuxFact]
    public async Task ControllerErrors_OverGrpc()
    {
        var controller = new Controller.ControllerClient(_driver.Channel);
        await new Node.NodeClient(_driver.Channel).NodeGetInfoAsync(new NodeGetInfoRequest());

        var elsewhere = new CreateVolumeRequest
        {
            Name = "pvc-x",
            VolumeCapabilities = { Capability() },
            AccessibilityRequirements = new TopologyRequirement
            {
                Requisite = { new Topology { Segments = { ["csi.hypervolume.io/storage"] = "9a8b7c6d-0000-4000-8000-000000000001" } } },
            },
        };
        Assert.Equal(StatusCode.ResourceExhausted, (await Assert.ThrowsAsync<RpcException>(() => controller.CreateVolumeAsync(elsewhere).ResponseAsync)).StatusCode);

        var unknown = new CreateVolumeRequest { Name = "pvc-x", VolumeCapabilities = { Capability() } };
        unknown.Parameters.Add("replicas", "value-never-echoed-7f3");
        var refused = await Assert.ThrowsAsync<RpcException>(() => controller.CreateVolumeAsync(unknown).ResponseAsync);
        Assert.Equal(StatusCode.InvalidArgument, refused.StatusCode);
        Assert.Contains("'replicas'", refused.Status.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("value-never-echoed", refused.Status.Detail, StringComparison.Ordinal);

        Assert.Empty(_model.Volumes);
        await controller.DeleteVolumeAsync(new DeleteVolumeRequest { VolumeId = "not-ours" });

        var validate = new ValidateVolumeCapabilitiesRequest
        {
            VolumeId = $"{_model.StorageId:D}/pvc-v",
            VolumeCapabilities = { new VolumeCapability { Mount = new(), AccessMode = new() { Mode = VolumeCapability.Types.AccessMode.Types.Mode.MultiNodeMultiWriter } } },
        };
        _model.AddVolume(PoolName, "pvc-v", 1L << 30);
        var unconfirmed = await controller.ValidateVolumeCapabilitiesAsync(validate);
        Assert.Null(unconfirmed.Confirmed);
        Assert.Contains("single-node", unconfirmed.Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task Errors_CarryTheCode_AndTheAgentCodeInTheMessage()
    {
        var node = new Node.NodeClient(_driver.Channel);
        var staging = Directory.CreateDirectory(_folder.File("staging")).FullName;

        var missing = await Assert.ThrowsAsync<RpcException>(() => node.NodeStageVolumeAsync(new NodeStageVolumeRequest
        {
            VolumeId = $"{_model.StorageId:D}/pvc-missing", StagingTargetPath = staging, VolumeCapability = Capability(),
        }).ResponseAsync);
        Assert.Equal(StatusCode.NotFound, missing.StatusCode);
        Assert.StartsWith("agent: notFound", missing.Status.Detail, StringComparison.Ordinal);

        var malformed = await Assert.ThrowsAsync<RpcException>(() => node.NodePublishVolumeAsync(new NodePublishVolumeRequest
        {
            VolumeId = "nope", StagingTargetPath = staging, TargetPath = _folder.File("t"), VolumeCapability = Capability(),
        }).ResponseAsync);
        Assert.Equal(StatusCode.NotFound, malformed.StatusCode);

        // Teardown never fails on a malformed ID.
        await node.NodeUnstageVolumeAsync(new NodeUnstageVolumeRequest { VolumeId = "nope", StagingTargetPath = staging });
        await node.NodeUnpublishVolumeAsync(new NodeUnpublishVolumeRequest { VolumeId = "nope", TargetPath = _folder.File("t") });
    }
}
