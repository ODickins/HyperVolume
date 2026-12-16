extern alias driver;

using driver::HyperVolume.Csi.Configuration;
using driver::HyperVolume.Csi.Services;
using System.Xml.Linq;
using V1 = driver::Csi.V1;

namespace HyperVolume.Csi.Tests;

/// <summary>Design §4 (M2): advertise only what is implemented.</summary>
public sealed class CapabilityTests
{
    [LinuxFact]
    public void PluginInfo_IsTheDriverName_AndTheProductVersion()
    {
        var version = XDocument.Load(Path.Combine(Repo.Root().FullName, "Directory.Build.props"))
            .Descendants("Version").Single().Value;

        Assert.Equal("csi.hypervolume.io", PluginInfo.Name);
        Assert.Equal(version, PluginInfo.VendorVersion);
    }

    [LinuxFact]
    public async Task Identity_AnswersFromTheMode()
    {
        var node = new IdentityService(Options.Load("--mode", "resizer") with { Mode = CsiMode.Node });
        var resizer = new IdentityService(Options.Load("--mode", "resizer"));

        var info = await node.GetPluginInfo(new V1.GetPluginInfoRequest(), null!);
        Assert.Equal(PluginInfo.Name, info.Name);
        Assert.Equal(PluginInfo.VendorVersion, info.VendorVersion);
        Assert.True((await resizer.Probe(new V1.ProbeRequest(), null!)).Ready);
        Assert.Equal(Capabilities.Plugin(CsiMode.Node), await node.GetPluginCapabilities(new V1.GetPluginCapabilitiesRequest(), null!));
        Assert.Equal(Capabilities.Plugin(CsiMode.Resizer), await resizer.GetPluginCapabilities(new V1.GetPluginCapabilitiesRequest(), null!));
    }

    [LinuxFact]
    public void NodeMode_Plugin_IsControllerService_AccessibilityConstraints_AndOnlineExpansion()
    {
        var capabilities = Capabilities.Plugin(CsiMode.Node).Capabilities;

        Assert.Equal(3, capabilities.Count);
        Assert.Equal(
            [V1.PluginCapability.Types.Service.Types.Type.ControllerService, V1.PluginCapability.Types.Service.Types.Type.VolumeAccessibilityConstraints],
            capabilities.Take(2).Select(c => c.Service.Type));
        Assert.Equal(V1.PluginCapability.Types.VolumeExpansion.Types.Type.Online, capabilities[2].VolumeExpansion.Type);
    }

    [LinuxFact]
    public void ResizerMode_Plugin_IsControllerServiceAndOnlineExpansion()
    {
        var capabilities = Capabilities.Plugin(CsiMode.Resizer).Capabilities;

        Assert.Equal(2, capabilities.Count);
        Assert.Equal(V1.PluginCapability.Types.Service.Types.Type.ControllerService, capabilities[0].Service.Type);
        Assert.Equal(V1.PluginCapability.Types.VolumeExpansion.Types.Type.Online, capabilities[1].VolumeExpansion.Type);
    }

    [LinuxFact]
    public async Task NodeMode_Controller_IsCreateDelete_SingleNodeMultiWriter_AndGetCapacity()
    {
        var controller = (ControllerService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ControllerService)); // no dependencies needed
        var response = await controller.ControllerGetCapabilities(new V1.ControllerGetCapabilitiesRequest(), null!);

        Assert.Equal(
            [
                V1.ControllerServiceCapability.Types.RPC.Types.Type.CreateDeleteVolume,
                V1.ControllerServiceCapability.Types.RPC.Types.Type.SingleNodeMultiWriter,
                V1.ControllerServiceCapability.Types.RPC.Types.Type.GetCapacity,
            ],
            response.Capabilities.Select(c => c.Rpc.Type));
    }

    [LinuxFact]
    public async Task NodeMode_Node_IsStageUnstage_SingleNodeMultiWriter_Expand_Stats_AndHealth()
    {
        var node = (NodeService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(NodeService)); // no dependencies needed
        var response = await node.NodeGetCapabilities(new V1.NodeGetCapabilitiesRequest(), null!);

        Assert.Equal(
            [
                V1.NodeServiceCapability.Types.RPC.Types.Type.StageUnstageVolume, V1.NodeServiceCapability.Types.RPC.Types.Type.SingleNodeMultiWriter,
                V1.NodeServiceCapability.Types.RPC.Types.Type.ExpandVolume, V1.NodeServiceCapability.Types.RPC.Types.Type.GetVolumeStats,
                V1.NodeServiceCapability.Types.RPC.Types.Type.GetVolumeHealth,
            ],
            response.Capabilities.Select(c => c.Rpc.Type));
    }

    [LinuxFact]
    public async Task ResizerMode_Controller_IsEmpty()
    {
        var response = await new ResizerControllerService().ControllerGetCapabilities(new V1.ControllerGetCapabilitiesRequest(), null!);

        Assert.Empty(response.Capabilities);
    }

    [LinuxFact]
    public async Task ResizerMode_Node_IsExpandVolumeOnly()
    {
        var response = await new ResizerNodeService().NodeGetCapabilities(new V1.NodeGetCapabilitiesRequest(), null!);

        Assert.Equal([V1.NodeServiceCapability.Types.RPC.Types.Type.ExpandVolume], response.Capabilities.Select(c => c.Rpc.Type));
    }

    [LinuxFact]
    public void Capabilities_AreFreshMessagesEachCall()
    {
        Assert.NotSame(Capabilities.Node(CsiMode.Node), Capabilities.Node(CsiMode.Node));
    }
}
