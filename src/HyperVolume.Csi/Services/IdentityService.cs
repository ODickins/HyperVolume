using Csi.V1;
using Grpc.Core;
using HyperVolume.Csi.Configuration;

namespace HyperVolume.Csi.Services;

/// <summary>CSI Identity, both modes.</summary>
public sealed class IdentityService(CsiOptions options) : Identity.IdentityBase
{
    public override Task<GetPluginInfoResponse> GetPluginInfo(GetPluginInfoRequest request, ServerCallContext context) =>
        Task.FromResult(new GetPluginInfoResponse { Name = PluginInfo.Name, VendorVersion = PluginInfo.VendorVersion });

    public override Task<GetPluginCapabilitiesResponse> GetPluginCapabilities(GetPluginCapabilitiesRequest request, ServerCallContext context) =>
        Task.FromResult(Capabilities.Plugin(options.Mode));

    /// <summary>Process health only: answering at all means ready. Never reflects agent health (design §5).</summary>
    public override Task<ProbeResponse> Probe(ProbeRequest request, ServerCallContext context) =>
        Task.FromResult(new ProbeResponse { Ready = true });
}
