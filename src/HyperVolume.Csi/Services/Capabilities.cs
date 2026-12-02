using Csi.V1;
using HyperVolume.Csi.Configuration;

namespace HyperVolume.Csi.Services;

/// <summary>
/// What each mode advertises (design §4, M1). Advertise only what is implemented: a later stage that implements an
/// RPC adds its capability here in the same change. Fresh messages each call (protobuf messages are mutable).
/// </summary>
public static class Capabilities
{
    public static GetPluginCapabilitiesResponse Plugin(CsiMode mode)
    {
        var response = new GetPluginCapabilitiesResponse();
        response.Capabilities.Add(Service(PluginCapability.Types.Service.Types.Type.ControllerService));
        switch (mode)
        {
            case CsiMode.Node:
                response.Capabilities.Add(Service(PluginCapability.Types.Service.Types.Type.VolumeAccessibilityConstraints));
                break;
            case CsiMode.Resizer:
                // external-resizer requires CONTROLLER_SERVICE and an expansion capability; it then reads
                // NodeGetCapabilities to choose trivial mode.
                response.Capabilities.Add(new PluginCapability
                {
                    VolumeExpansion = new PluginCapability.Types.VolumeExpansion { Type = PluginCapability.Types.VolumeExpansion.Types.Type.Online },
                });
                break;
        }

        return response;
    }

    public static ControllerGetCapabilitiesResponse Controller(CsiMode mode)
    {
        var response = new ControllerGetCapabilitiesResponse();
        if (mode == CsiMode.Node)
        {
            response.Capabilities.Add(Rpc(ControllerServiceCapability.Types.RPC.Types.Type.CreateDeleteVolume));
            response.Capabilities.Add(Rpc(ControllerServiceCapability.Types.RPC.Types.Type.SingleNodeMultiWriter));
        }

        return response;
    }

    public static NodeGetCapabilitiesResponse Node(CsiMode mode)
    {
        var response = new NodeGetCapabilitiesResponse();
        switch (mode)
        {
            case CsiMode.Node:
                response.Capabilities.Add(Rpc(NodeServiceCapability.Types.RPC.Types.Type.StageUnstageVolume));
                response.Capabilities.Add(Rpc(NodeServiceCapability.Types.RPC.Types.Type.SingleNodeMultiWriter));
                break;
            case CsiMode.Resizer:
                response.Capabilities.Add(Rpc(NodeServiceCapability.Types.RPC.Types.Type.ExpandVolume));
                break;
        }

        return response;
    }

    private static PluginCapability Service(PluginCapability.Types.Service.Types.Type type) =>
        new() { Service = new PluginCapability.Types.Service { Type = type } };

    private static ControllerServiceCapability Rpc(ControllerServiceCapability.Types.RPC.Types.Type type) =>
        new() { Rpc = new ControllerServiceCapability.Types.RPC { Type = type } };

    private static NodeServiceCapability Rpc(NodeServiceCapability.Types.RPC.Types.Type type) =>
        new() { Rpc = new NodeServiceCapability.Types.RPC { Type = type } };
}
