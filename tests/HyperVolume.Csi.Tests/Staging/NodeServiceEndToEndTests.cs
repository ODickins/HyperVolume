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
/// the fake device layer swapped in for the Linux one. NodeGetInfo → NodeStage → NodePublish → NodeUnpublish → NodeUnstage.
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
            "--key-file", keyFile, "--plugin-dir", Directory.CreateDirectory(_folder.File("plugin")).FullName, "--disk-identity", "strict");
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
