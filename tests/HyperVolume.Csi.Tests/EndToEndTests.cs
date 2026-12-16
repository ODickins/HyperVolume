using Csi.V1;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;

namespace HyperVolume.Csi.Tests;

/// <summary>The real host on a temporary Unix socket, called through a client generated from the same csi.proto.</summary>
public sealed class EndToEndTests : IDisposable
{
    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [LinuxFact]
    public async Task NodeMode_AnswersIdentityAndCapabilities()
    {
        await using var driver = await RunningDriver.StartAsync(_folder, "node");
        var identity = new Identity.IdentityClient(driver.Channel);

        var info = await identity.GetPluginInfoAsync(new GetPluginInfoRequest());
        Assert.Equal("csi.hypervolume.io", info.Name);
        Assert.Matches(@"^\d+\.\d+\.\d+", info.VendorVersion);
        Assert.True((await identity.ProbeAsync(new ProbeRequest())).Ready);

        var plugin = await identity.GetPluginCapabilitiesAsync(new GetPluginCapabilitiesRequest());
        Assert.Equal(
            [PluginCapability.Types.Service.Types.Type.ControllerService, PluginCapability.Types.Service.Types.Type.VolumeAccessibilityConstraints],
            plugin.Capabilities.Where(c => c.Service is not null).Select(c => c.Service.Type));
        Assert.Equal(
            [PluginCapability.Types.VolumeExpansion.Types.Type.Online],
            plugin.Capabilities.Where(c => c.VolumeExpansion is not null).Select(c => c.VolumeExpansion.Type));

        var controller = await new Controller.ControllerClient(driver.Channel).ControllerGetCapabilitiesAsync(new ControllerGetCapabilitiesRequest());
        Assert.Equal(
            [
                ControllerServiceCapability.Types.RPC.Types.Type.CreateDeleteVolume,
                ControllerServiceCapability.Types.RPC.Types.Type.SingleNodeMultiWriter,
                ControllerServiceCapability.Types.RPC.Types.Type.GetCapacity,
            ],
            controller.Capabilities.Select(c => c.Rpc.Type));

        var node = await new Node.NodeClient(driver.Channel).NodeGetCapabilitiesAsync(new NodeGetCapabilitiesRequest());
        Assert.Equal(
            NodeModeNodeCapabilities,
            node.Capabilities.Select(c => c.Rpc.Type));
    }

    [LinuxFact]
    public async Task IdleConnections_AreNeverClosed_SoTheSidecarsKeepTheirs()
    {
        // Found on real hosts: with Kestrel's 130 s default the provisioner's connection was closed after every quiet
        // spell and the sidecar exited on its next call; with InfiniteTimeSpan it closed on the next heartbeat.
        await using var driver = await RunningDriver.StartAsync(_folder, "resizer");
        var kestrel = driver.App.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions>>().Value;

        Assert.Equal(TimeSpan.FromDays(365), kestrel.Limits.KeepAliveTimeout);
    }

    /// <summary>Design §4, node mode, M2.</summary>
    internal static NodeServiceCapability.Types.RPC.Types.Type[] NodeModeNodeCapabilities { get; } =
    [
        NodeServiceCapability.Types.RPC.Types.Type.StageUnstageVolume,
        NodeServiceCapability.Types.RPC.Types.Type.SingleNodeMultiWriter,
        NodeServiceCapability.Types.RPC.Types.Type.ExpandVolume,
        NodeServiceCapability.Types.RPC.Types.Type.GetVolumeStats,
        NodeServiceCapability.Types.RPC.Types.Type.GetVolumeHealth,
    ];

    [LinuxFact]
    public async Task ResizerMode_AnswersIdentityAndCapabilities()
    {
        await using var driver = await RunningDriver.StartAsync(_folder, "resizer");
        var identity = new Identity.IdentityClient(driver.Channel);

        Assert.Equal("csi.hypervolume.io", (await identity.GetPluginInfoAsync(new GetPluginInfoRequest())).Name);
        Assert.True((await identity.ProbeAsync(new ProbeRequest())).Ready);

        var plugin = (await identity.GetPluginCapabilitiesAsync(new GetPluginCapabilitiesRequest())).Capabilities;
        Assert.Equal(2, plugin.Count);
        Assert.Equal(PluginCapability.Types.Service.Types.Type.ControllerService, plugin[0].Service.Type);
        Assert.Equal(PluginCapability.Types.VolumeExpansion.Types.Type.Online, plugin[1].VolumeExpansion.Type);

        Assert.Empty((await new Controller.ControllerClient(driver.Channel).ControllerGetCapabilitiesAsync(new ControllerGetCapabilitiesRequest())).Capabilities);
        Assert.Equal(
            [NodeServiceCapability.Types.RPC.Types.Type.ExpandVolume],
            (await new Node.NodeClient(driver.Channel).NodeGetCapabilitiesAsync(new NodeGetCapabilitiesRequest())).Capabilities.Select(c => c.Rpc.Type));
    }

    [LinuxFact]
    public async Task ResizerMode_EveryOtherRpc_IsUnimplemented()
    {
        await using var driver = await RunningDriver.StartAsync(_folder, "resizer");
        var node = new Node.NodeClient(driver.Channel);
        var controller = new Controller.ControllerClient(driver.Channel);

        await AssertUnimplemented(node.NodeStageVolumeAsync(new NodeStageVolumeRequest { VolumeId = "s/v", StagingTargetPath = "/staging" }).ResponseAsync);
        await AssertUnimplemented(node.NodeExpandVolumeAsync(new NodeExpandVolumeRequest { VolumeId = "s/v", VolumePath = "/v" }).ResponseAsync);
        await AssertUnimplemented(node.NodeGetInfoAsync(new NodeGetInfoRequest()).ResponseAsync);
        await AssertUnimplemented(controller.CreateVolumeAsync(new CreateVolumeRequest { Name = "pvc-a" }).ResponseAsync);
        await AssertUnimplemented(controller.DeleteVolumeAsync(new DeleteVolumeRequest { VolumeId = "s/v" }).ResponseAsync);
        await AssertUnimplemented(controller.ValidateVolumeCapabilitiesAsync(new ValidateVolumeCapabilitiesRequest { VolumeId = "s/v" }).ResponseAsync);
        await AssertUnimplemented(controller.ControllerExpandVolumeAsync(new ControllerExpandVolumeRequest { VolumeId = "s/v" }).ResponseAsync);
    }

    [LinuxFact]
    public async Task NodeMode_ControllerRpcsNotAdvertised_AreUnimplemented()
    {
        await using var driver = await RunningDriver.StartAsync(_folder, "node");
        var controller = new Controller.ControllerClient(driver.Channel);

        await AssertUnimplemented(controller.ControllerPublishVolumeAsync(new ControllerPublishVolumeRequest { VolumeId = "s/v", NodeId = "n" }).ResponseAsync);
        await AssertUnimplemented(controller.ListVolumesAsync(new ListVolumesRequest()).ResponseAsync);
        await AssertUnimplemented(controller.ControllerExpandVolumeAsync(new ControllerExpandVolumeRequest { VolumeId = "s/v" }).ResponseAsync);
        await AssertUnimplemented(controller.CreateSnapshotAsync(new CreateSnapshotRequest { Name = "s", SourceVolumeId = "s/v" }).ResponseAsync);
    }

    [LinuxTheory]
    [InlineData("node")]
    [InlineData("resizer")]
    public async Task UnmappedServices_AreUnimplemented(string mode)
    {
        await using var driver = await RunningDriver.StartAsync(_folder, mode);

        await AssertUnimplemented(new GroupController.GroupControllerClient(driver.Channel)
            .GroupControllerGetCapabilitiesAsync(new GroupControllerGetCapabilitiesRequest()).ResponseAsync);
    }

    private static async Task AssertUnimplemented(Task call)
    {
        var error = await Assert.ThrowsAsync<RpcException>(() => call);
        Assert.Equal(StatusCode.Unimplemented, error.StatusCode);
    }
}
