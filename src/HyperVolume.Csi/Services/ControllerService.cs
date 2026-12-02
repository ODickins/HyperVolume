using Csi.V1;
using Grpc.Core;
using HyperVolume.Csi.Configuration;

namespace HyperVolume.Csi.Services;

/// <summary>
/// CSI Controller in node mode (distributed provisioning). Every RPC not overridden here answers Unimplemented
/// (the generated base); CreateVolume, DeleteVolume and ValidateVolumeCapabilities arrive in Stage 7.
/// </summary>
public sealed class ControllerService : Controller.ControllerBase
{
    public override Task<ControllerGetCapabilitiesResponse> ControllerGetCapabilities(ControllerGetCapabilitiesRequest request, ServerCallContext context) =>
        Task.FromResult(Capabilities.Controller(CsiMode.Node));
}
