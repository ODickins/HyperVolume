using Csi.V1;
using Grpc.Core;
using HyperVolume.Csi.Configuration;
using HyperVolume.Csi.Provisioning;
using HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Services;

/// <summary>
/// CSI Controller in node mode (distributed provisioning): a thin adapter. The work is in
/// <see cref="VolumeProvisioner"/> and <c>Rules/</c>; this class only copies fields out of the request (never logging
/// it, never copying <c>secrets</c>) and turns a failed <see cref="CsiStatus"/> into an <see cref="RpcException"/>. RPCs
/// not overridden here answer Unimplemented (the generated base).
/// </summary>
public sealed class ControllerService(VolumeProvisioner provisioner) : Controller.ControllerBase
{
    public override Task<ControllerGetCapabilitiesResponse> ControllerGetCapabilities(ControllerGetCapabilitiesRequest request, ServerCallContext context) =>
        Task.FromResult(Capabilities.Controller(CsiMode.Node));

    public override async Task<CreateVolumeResponse> CreateVolume(CreateVolumeRequest request, ServerCallContext context)
    {
        var create = new CreateRequest(
            request.Name,
            request.CapacityRange?.RequiredBytes ?? 0,
            request.CapacityRange?.LimitBytes ?? 0,
            [.. request.VolumeCapabilities],
            [.. request.Parameters.Keys],
            [.. request.MutableParameters.Keys],
            request.VolumeContentSource is not null,
            request.AccessibilityRequirements);
        switch ((await provisioner.CreateAsync(create, context.CancellationToken).ConfigureAwait(false)).Value)
        {
            case ProvisionedVolume volume:
                // volume_context stays empty: nothing downstream needs it (the ID carries the storage ID and name), and
                // it must never hold secrets or host paths.
                var topology = new Topology();
                topology.Segments[CreateVolumeRules.TopologyKey] = volume.StorageId;
                return new CreateVolumeResponse
                {
                    Volume = new Volume
                    {
                        VolumeId = volume.VolumeId,
                        CapacityBytes = volume.CapacityBytes,
                        AccessibleTopology = { topology },
                    },
                };
            case CsiStatus status:
                throw Failed(status);
            default:
                throw new InvalidOperationException();
        }
    }

    private static RpcException Failed(CsiStatus status) => new(new Status(status.Code, status.Message));
}
