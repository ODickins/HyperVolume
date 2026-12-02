using Csi.V1;
using Grpc.Core;
using HyperVolume.Csi.Configuration;

namespace HyperVolume.Csi.Services;

/// <summary>
/// CSI Node in node mode. Every RPC not overridden here answers Unimplemented (the generated base); NodeGetInfo,
/// NodeStage/Unstage and NodePublish/Unpublish arrive in Stage 6.
/// </summary>
public sealed class NodeService : Node.NodeBase
{
    public override Task<NodeGetCapabilitiesResponse> NodeGetCapabilities(NodeGetCapabilitiesRequest request, ServerCallContext context) =>
        Task.FromResult(Capabilities.Node(CsiMode.Node));
}
