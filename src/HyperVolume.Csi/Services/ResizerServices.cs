using Csi.V1;
using Grpc.Core;
using HyperVolume.Csi.Configuration;

namespace HyperVolume.Csi.Services;

/// <summary>
/// Resizer mode's Controller: capabilities only (an empty list). Every other RPC answers Unimplemented. Resizer mode
/// is key-less and never talks to the agent, so nothing here may gain agent or key dependencies.
/// </summary>
public sealed class ResizerControllerService : Controller.ControllerBase
{
    public override Task<ControllerGetCapabilitiesResponse> ControllerGetCapabilities(ControllerGetCapabilitiesRequest request, ServerCallContext context) =>
        Task.FromResult(Capabilities.Controller(CsiMode.Resizer));
}

/// <summary>
/// Resizer mode's Node: <c>EXPAND_VOLUME</c> only, which puts external-resizer in trivial mode (expansion happens
/// node-side). Every other RPC answers Unimplemented.
/// </summary>
public sealed class ResizerNodeService : Node.NodeBase
{
    public override Task<NodeGetCapabilitiesResponse> NodeGetCapabilities(NodeGetCapabilitiesRequest request, ServerCallContext context) =>
        Task.FromResult(Capabilities.Node(CsiMode.Resizer));
}
