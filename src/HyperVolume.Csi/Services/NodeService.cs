using Csi.V1;
using Grpc.Core;
using HyperVolume.Csi.Configuration;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Rules;
using HyperVolume.Csi.Staging;

namespace HyperVolume.Csi.Services;

/// <summary>
/// CSI Node in node mode: a thin adapter. Every decision lives in <c>Staging/</c> (<see cref="NodeInfoProvider"/>,
/// <see cref="NodeStager"/>, <see cref="NodeUnstager"/>, <see cref="NodePublisher"/>) and <c>Rules/</c>; this class only copies fields out of the request (never logging it)
/// and turns a failed <see cref="CsiStatus"/> into an <see cref="RpcException"/>. RPCs not overridden here answer
/// Unimplemented (the generated base).
/// </summary>
public sealed class NodeService(NodeInfoProvider info, NodePublisher publisher, NodeStager stager, NodeUnstager unstager, NodeExpander expander,
    VolumeStatsProvider stats)
    : Node.NodeBase
{
    public override Task<NodeGetCapabilitiesResponse> NodeGetCapabilities(NodeGetCapabilitiesRequest request, ServerCallContext context) =>
        Task.FromResult(Capabilities.Node(CsiMode.Node));

    public override async Task<NodeGetInfoResponse> NodeGetInfo(NodeGetInfoRequest request, ServerCallContext context)
    {
        switch ((await info.GetAsync(context.CancellationToken).ConfigureAwait(false)).Value)
        {
            case NodeInfo node:
                var response = new NodeGetInfoResponse
                {
                    NodeId = node.NodeId,
                    MaxVolumesPerNode = node.MaxVolumesPerNode,
                    AccessibleTopology = new Topology(),
                };
                response.AccessibleTopology.Segments[CreateVolumeRules.TopologyKey] = node.StorageId;
                return response;
            case CsiStatus status:
                throw Failed(status);
            default:
                throw new InvalidOperationException();
        }
    }

    public override async Task<NodeStageVolumeResponse> NodeStageVolume(NodeStageVolumeRequest request, ServerCallContext context)
    {
        var status = await stager.StageAsync(
            new StageRequest(request.VolumeId, request.StagingTargetPath, request.VolumeCapability), context.CancellationToken).ConfigureAwait(false);
        return status.IsOk ? new NodeStageVolumeResponse() : throw Failed(status);
    }

    public override async Task<NodeUnstageVolumeResponse> NodeUnstageVolume(NodeUnstageVolumeRequest request, ServerCallContext context)
    {
        var status = await unstager.UnstageAsync(request.VolumeId, request.StagingTargetPath, context.CancellationToken).ConfigureAwait(false);
        return status.IsOk ? new NodeUnstageVolumeResponse() : throw Failed(status);
    }

    public override async Task<NodePublishVolumeResponse> NodePublishVolume(NodePublishVolumeRequest request, ServerCallContext context)
    {
        var status = await publisher.PublishAsync(
            new PublishRequest(request.VolumeId, request.StagingTargetPath, request.TargetPath, request.VolumeCapability, request.Readonly),
            context.CancellationToken).ConfigureAwait(false);
        return status.IsOk ? new NodePublishVolumeResponse() : throw Failed(status);
    }

    public override async Task<NodeUnpublishVolumeResponse> NodeUnpublishVolume(NodeUnpublishVolumeRequest request, ServerCallContext context)
    {
        var status = await publisher.UnpublishAsync(request.VolumeId, request.TargetPath, context.CancellationToken).ConfigureAwait(false);
        return status.IsOk ? new NodeUnpublishVolumeResponse() : throw Failed(status);
    }

    public override async Task<NodeExpandVolumeResponse> NodeExpandVolume(NodeExpandVolumeRequest request, ServerCallContext context)
    {
        var outcome = await expander.ExpandAsync(
            new ExpandRequest(
                request.VolumeId, request.VolumePath, request.StagingTargetPath, request.CapacityRange?.RequiredBytes ?? 0,
                request.CapacityRange?.LimitBytes ?? 0, request.VolumeCapability),
            context.CancellationToken).ConfigureAwait(false);
        return outcome.Value switch
        {
            VolumeExpanded expanded => new NodeExpandVolumeResponse { CapacityBytes = expanded.CapacityBytes },
            CsiStatus status => throw Failed(status),
            _ => throw new InvalidOperationException(),
        };
    }

    public override async Task<NodeGetVolumeStatsResponse> NodeGetVolumeStats(NodeGetVolumeStatsRequest request, ServerCallContext context)
    {
        switch ((await stats.GetStatsAsync(request.VolumeId, request.VolumePath, context.CancellationToken).ConfigureAwait(false)).Value)
        {
            case FilesystemUsage usage:
                var response = new NodeGetVolumeStatsResponse();
                response.Usage.Add(new VolumeUsage
                {
                    Unit = VolumeUsage.Types.Unit.Bytes, Total = usage.TotalBytes, Available = usage.AvailableBytes, Used = usage.UsedBytes,
                });
                response.Usage.Add(new VolumeUsage
                {
                    Unit = VolumeUsage.Types.Unit.Inodes, Total = usage.TotalInodes, Available = usage.FreeInodes, Used = usage.UsedInodes,
                });
                return response;
            case CsiStatus status:
                throw Failed(status);
            default:
                throw new InvalidOperationException();
        }
    }

    public override async Task<NodeGetVolumeHealthResponse> NodeGetVolumeHealth(NodeGetVolumeHealthRequest request, ServerCallContext context)
    {
        switch ((await stats.GetHealthAsync(request.VolumeId, request.VolumePublishPath, request.StagingTargetPath, context.CancellationToken).ConfigureAwait(false)).Value)
        {
            case VolumeHealthReport report:
                var health = new VolumeHealth { VolumeId = request.VolumeId };
                health.HealthStatuses.Add(report.Entries.Select(e => new VolumeHealth.Types.VolumeHealthEntry
                {
                    Status = e.Status == Rules.VolumeHealthStatus.Inaccessible ? VolumeHealthErrorType.Inaccessible : VolumeHealthErrorType.Degraded,
                    Reason = e.Reason,
                    Message = e.Message,
                }));
                return new NodeGetVolumeHealthResponse { VolumeHealth = health };
            case CsiStatus status:
                throw Failed(status);
            default:
                throw new InvalidOperationException();
        }
    }

    private static RpcException Failed(CsiStatus status) => new(new Status(status.Code, status.Message));
}
