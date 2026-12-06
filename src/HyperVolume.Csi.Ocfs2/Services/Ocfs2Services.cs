using Csi.V1;
using Grpc.Core;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Ocfs2.Agent;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Csi.Ocfs2.Staging;
using HyperVolume.Csi.Rules;
using HyperVolume.Csi.Staging;

namespace HyperVolume.Csi.Ocfs2.Services;

/// <summary>The OCFS2 driver's capabilities (plan 07 D10); advertise only what is implemented.</summary>
public static class Ocfs2Capabilities
{
    public static GetPluginCapabilitiesResponse Plugin(Ocfs2Mode mode)
    {
        var response = new GetPluginCapabilitiesResponse();
        response.Capabilities.Add(new PluginCapability { Service = new PluginCapability.Types.Service { Type = PluginCapability.Types.Service.Types.Type.ControllerService } });
        if (mode == Ocfs2Mode.Node)
        {
            response.Capabilities.Add(new PluginCapability { Service = new PluginCapability.Types.Service { Type = PluginCapability.Types.Service.Types.Type.VolumeAccessibilityConstraints } });
        }

        response.Capabilities.Add(new PluginCapability
        {
            VolumeExpansion = new PluginCapability.Types.VolumeExpansion { Type = PluginCapability.Types.VolumeExpansion.Types.Type.Online },
        });
        return response;
    }

    public static ControllerGetCapabilitiesResponse Controller(Ocfs2Mode mode)
    {
        var response = new ControllerGetCapabilitiesResponse();
        if (mode == Ocfs2Mode.Node)
        {
            response.Capabilities.Add(Rpc(ControllerServiceCapability.Types.RPC.Types.Type.CreateDeleteVolume));
            response.Capabilities.Add(Rpc(ControllerServiceCapability.Types.RPC.Types.Type.SingleNodeMultiWriter));
        }

        return response;
    }

    public static NodeGetCapabilitiesResponse Node(Ocfs2Mode mode)
    {
        var response = new NodeGetCapabilitiesResponse();
        if (mode == Ocfs2Mode.Node)
        {
            response.Capabilities.Add(Rpc(NodeServiceCapability.Types.RPC.Types.Type.StageUnstageVolume));
            response.Capabilities.Add(Rpc(NodeServiceCapability.Types.RPC.Types.Type.ExpandVolume));
            response.Capabilities.Add(Rpc(NodeServiceCapability.Types.RPC.Types.Type.GetVolumeStats));
            response.Capabilities.Add(Rpc(NodeServiceCapability.Types.RPC.Types.Type.GetVolumeHealth));
            response.Capabilities.Add(Rpc(NodeServiceCapability.Types.RPC.Types.Type.SingleNodeMultiWriter));
        }
        else
        {
            response.Capabilities.Add(Rpc(NodeServiceCapability.Types.RPC.Types.Type.ExpandVolume));
        }

        return response;
    }

    private static ControllerServiceCapability Rpc(ControllerServiceCapability.Types.RPC.Types.Type type) =>
        new() { Rpc = new ControllerServiceCapability.Types.RPC { Type = type } };

    private static NodeServiceCapability Rpc(NodeServiceCapability.Types.RPC.Types.Type type) =>
        new() { Rpc = new NodeServiceCapability.Types.RPC { Type = type } };
}

public sealed class Ocfs2IdentityService(Ocfs2Options options) : Identity.IdentityBase
{
    public override Task<GetPluginInfoResponse> GetPluginInfo(GetPluginInfoRequest request, ServerCallContext context) =>
        Task.FromResult(new GetPluginInfoResponse { Name = Ocfs2Driver.Name, VendorVersion = Ocfs2Driver.VendorVersion });

    public override Task<GetPluginCapabilitiesResponse> GetPluginCapabilities(GetPluginCapabilitiesRequest request, ServerCallContext context) =>
        Task.FromResult(Ocfs2Capabilities.Plugin(options.Mode));

    public override Task<ProbeResponse> Probe(ProbeRequest request, ServerCallContext context) => Task.FromResult(new ProbeResponse { Ready = true });
}

public sealed class Ocfs2ResizerControllerService : Controller.ControllerBase
{
    public override Task<ControllerGetCapabilitiesResponse> ControllerGetCapabilities(ControllerGetCapabilitiesRequest request, ServerCallContext context) =>
        Task.FromResult(Ocfs2Capabilities.Controller(Ocfs2Mode.Resizer));
}

public sealed class Ocfs2ResizerNodeService : Node.NodeBase
{
    public override Task<NodeGetCapabilitiesResponse> NodeGetCapabilities(NodeGetCapabilitiesRequest request, ServerCallContext context) =>
        Task.FromResult(Ocfs2Capabilities.Node(Ocfs2Mode.Resizer));
}

/// <summary>
/// CreateVolume / DeleteVolume / ValidateVolumeCapabilities for OCFS2 volumes (plan 07 D10). The existing driver never
/// sees these IDs: a different provisioner name.
/// </summary>
public sealed class Ocfs2Provisioner(ISharedAgentClient agent, AgentHandshakeCache handshakes, O2cbState o2cb, ILogger<Ocfs2Provisioner> logger)
{
    public async Task<(CreateVolumeResponse? Response, CsiStatus Status)> CreateAsync(CreateVolumeRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.Name))
        {
            return (null, Invalid("name is missing"));
        }

        if (Ocfs2CapabilityRules.CheckAll(request.VolumeCapabilities).Value is CsiStatus capabilityProblem)
        {
            return (null, capabilityProblem);
        }

        if (request.VolumeContentSource is not null)
        {
            return (null, Invalid("volume content sources (snapshots, clones) aren't supported"));
        }

        int slots;
        switch (Ocfs2CreateRules.Slots(request.Parameters).Value)
        {
            case SlotsChosen chosen:
                slots = chosen.Slots;
                break;
            case CsiStatus status:
                return (null, status);
            default:
                throw new InvalidOperationException();
        }

        if (!o2cb.IsReady)
        {
            return (null, new CsiStatus(StatusCode.ResourceExhausted, "OCFS2 isn't ready on this node: " + o2cb.Reason));
        }

        if (handshakes.Current is not { StorageId: { } storageGuid })
        {
            return (null, new CsiStatus(StatusCode.Unavailable, "the agent isn't ready: " + handshakes.Readiness.Reason));
        }

        var storageId = storageGuid.ToString("D");
        if (Ocfs2CreateRules.CheckTopology(request.AccessibilityRequirements, storageId) is { IsOk: false } topology)
        {
            return (null, topology);
        }

        long size;
        switch (Ocfs2CreateRules.ChooseSize(request.CapacityRange?.RequiredBytes ?? 0, request.CapacityRange?.LimitBytes ?? 0, slots).Value)
        {
            case SizeChosen chosen:
                size = chosen.Bytes;
                break;
            case CsiStatus status:
                return (null, status);
            default:
                throw new InvalidOperationException();
        }

        var name = Ocfs2VolumeIds.AgentNameFor(request.Name);
        var created = await agent.CreateAsync(SharedVolumeRef.Data(name), size, slots, storageId, cancellationToken).ConfigureAwait(false);
        if (!Ocfs2ErrorMapping.TryGet(created, out var volume, out var failure))
        {
            return (null, Ocfs2ErrorMapping.Map(Ocfs2Rpc.CreateVolume, failure));
        }

        logger.LogInformation("Created OCFS2 volume {Name} ({Bytes} bytes, {Slots} slots, created {Created})", name, volume.SizeBytes, slots, volume.Created);
        var response = new CreateVolumeResponse
        {
            Volume = new Volume { VolumeId = Ocfs2VolumeIds.Format(storageId, name), CapacityBytes = volume.SizeBytes },
        };
        var topologySegment = new Topology();
        topologySegment.Segments[Ocfs2Driver.StorageTopologyKey] = storageId;
        topologySegment.Segments[Ocfs2Driver.EnabledTopologyKey] = "true";
        response.Volume.AccessibleTopology.Add(topologySegment);
        return (response, CsiStatus.Ok);
    }

    public async Task<CsiStatus> DeleteAsync(string volumeId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(volumeId))
        {
            return Invalid("volume_id is missing");
        }

        if (Ocfs2VolumeIds.Parse(volumeId).Value is not Ocfs2VolumeId volume)
        {
            // Not an ID this driver makes: nothing of ours to delete (CSI: deleting an unknown volume succeeds).
            return CsiStatus.Ok;
        }

        var deleted = await agent.DeleteAsync(volume.Name, volume.StorageId, cancellationToken).ConfigureAwait(false);
        if (!Ocfs2ErrorMapping.TryGet(deleted, out var reply, out var failure))
        {
            return Ocfs2ErrorMapping.Map(Ocfs2Rpc.DeleteVolume, failure);
        }

        logger.LogInformation("Deleted OCFS2 volume {VolumeId} (existed {Existed})", volumeId, reply.Deleted);
        return CsiStatus.Ok;
    }

    public async Task<(ValidateVolumeCapabilitiesResponse? Response, CsiStatus Status)> ValidateAsync(ValidateVolumeCapabilitiesRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.VolumeId))
        {
            return (null, Invalid("volume_id is missing"));
        }

        if (request.VolumeCapabilities.Count == 0)
        {
            return (null, Invalid("volume_capabilities is missing"));
        }

        if (Ocfs2VolumeIds.Parse(request.VolumeId).Value is not Ocfs2VolumeId volume)
        {
            return (null, new CsiStatus(StatusCode.NotFound, $"volume {request.VolumeId} isn't a volume this driver could have created"));
        }

        var get = await agent.GetAsync(SharedVolumeRef.Data(volume.Name), volume.StorageId, cancellationToken).ConfigureAwait(false);
        if (!Ocfs2ErrorMapping.TryGet(get, out _, out var failure))
        {
            return (null, Ocfs2ErrorMapping.Map(Ocfs2Rpc.ValidateVolumeCapabilities, failure));
        }

        var response = new ValidateVolumeCapabilitiesResponse();
        switch (Ocfs2CapabilityRules.CheckAll(request.VolumeCapabilities).Value)
        {
            case CsiStatus problem:
                response.Message = problem.Message;
                break;
            default:
                if (request.Parameters.Keys.Any(k => !Ocfs2CreateRules.AcceptedParameters.Contains(k)))
                {
                    response.Message = "unknown parameters";
                    break;
                }

                response.Confirmed = new ValidateVolumeCapabilitiesResponse.Types.Confirmed();
                response.Confirmed.VolumeCapabilities.Add(request.VolumeCapabilities);
                response.Confirmed.Parameters.Add(request.Parameters);
                break;
        }

        return (response, CsiStatus.Ok);
    }

    private static CsiStatus Invalid(string message) => new(StatusCode.InvalidArgument, message);
}

public sealed class Ocfs2ControllerService(Ocfs2Provisioner provisioner) : Controller.ControllerBase
{
    public override Task<ControllerGetCapabilitiesResponse> ControllerGetCapabilities(ControllerGetCapabilitiesRequest request, ServerCallContext context) =>
        Task.FromResult(Ocfs2Capabilities.Controller(Ocfs2Mode.Node));

    public override async Task<CreateVolumeResponse> CreateVolume(CreateVolumeRequest request, ServerCallContext context)
    {
        var (response, status) = await provisioner.CreateAsync(request, context.CancellationToken).ConfigureAwait(false);
        return response ?? throw Failed(status);
    }

    public override async Task<DeleteVolumeResponse> DeleteVolume(DeleteVolumeRequest request, ServerCallContext context)
    {
        var status = await provisioner.DeleteAsync(request.VolumeId, context.CancellationToken).ConfigureAwait(false);
        return status.IsOk ? new DeleteVolumeResponse() : throw Failed(status);
    }

    public override async Task<ValidateVolumeCapabilitiesResponse> ValidateVolumeCapabilities(ValidateVolumeCapabilitiesRequest request, ServerCallContext context)
    {
        var (response, status) = await provisioner.ValidateAsync(request, context.CancellationToken).ConfigureAwait(false);
        return response ?? throw Failed(status);
    }

    internal static RpcException Failed(CsiStatus status) => new(new Status(status.Code, status.Message));
}

public sealed class Ocfs2NodeService(
    Ocfs2NodeInfo info, Ocfs2Stager stager, Ocfs2Unstager unstager, Ocfs2Publisher publisher, Ocfs2Expander expander, Ocfs2Stats stats) : Node.NodeBase
{
    public override Task<NodeGetCapabilitiesResponse> NodeGetCapabilities(NodeGetCapabilitiesRequest request, ServerCallContext context) =>
        Task.FromResult(Ocfs2Capabilities.Node(Ocfs2Mode.Node));

    public override async Task<NodeGetInfoResponse> NodeGetInfo(NodeGetInfoRequest request, ServerCallContext context)
    {
        var (answer, status) = await info.GetAsync(context.CancellationToken).ConfigureAwait(false);
        if (answer is null)
        {
            throw Ocfs2ControllerService.Failed(status);
        }

        var response = new NodeGetInfoResponse { NodeId = answer.NodeId, MaxVolumesPerNode = answer.MaxVolumesPerNode, AccessibleTopology = new Topology() };
        response.AccessibleTopology.Segments[Ocfs2Driver.StorageTopologyKey] = answer.StorageId;
        response.AccessibleTopology.Segments[Ocfs2Driver.EnabledTopologyKey] = "true";
        return response;
    }

    public override async Task<NodeStageVolumeResponse> NodeStageVolume(NodeStageVolumeRequest request, ServerCallContext context)
    {
        var status = await stager.StageAsync(new Ocfs2StageRequest(request.VolumeId, request.StagingTargetPath, request.VolumeCapability), context.CancellationToken).ConfigureAwait(false);
        return status.IsOk ? new NodeStageVolumeResponse() : throw Ocfs2ControllerService.Failed(status);
    }

    public override async Task<NodeUnstageVolumeResponse> NodeUnstageVolume(NodeUnstageVolumeRequest request, ServerCallContext context)
    {
        var status = await unstager.UnstageAsync(request.VolumeId, request.StagingTargetPath, context.CancellationToken).ConfigureAwait(false);
        return status.IsOk ? new NodeUnstageVolumeResponse() : throw Ocfs2ControllerService.Failed(status);
    }

    public override async Task<NodePublishVolumeResponse> NodePublishVolume(NodePublishVolumeRequest request, ServerCallContext context)
    {
        var status = await publisher.PublishAsync(
            new Ocfs2PublishRequest(request.VolumeId, request.StagingTargetPath, request.TargetPath, request.VolumeCapability, request.Readonly), context.CancellationToken).ConfigureAwait(false);
        return status.IsOk ? new NodePublishVolumeResponse() : throw Ocfs2ControllerService.Failed(status);
    }

    public override async Task<NodeUnpublishVolumeResponse> NodeUnpublishVolume(NodeUnpublishVolumeRequest request, ServerCallContext context)
    {
        var status = await publisher.UnpublishAsync(request.VolumeId, request.TargetPath, context.CancellationToken).ConfigureAwait(false);
        return status.IsOk ? new NodeUnpublishVolumeResponse() : throw Ocfs2ControllerService.Failed(status);
    }

    public override async Task<NodeExpandVolumeResponse> NodeExpandVolume(NodeExpandVolumeRequest request, ServerCallContext context)
    {
        var outcome = await expander.ExpandAsync(
            new Ocfs2ExpandRequest(request.VolumeId, request.VolumePath, request.StagingTargetPath, request.CapacityRange?.RequiredBytes ?? 0, request.CapacityRange?.LimitBytes ?? 0),
            context.CancellationToken).ConfigureAwait(false);
        return outcome.Value switch
        {
            VolumeExpanded expanded => new NodeExpandVolumeResponse { CapacityBytes = expanded.CapacityBytes },
            CsiStatus status => throw Ocfs2ControllerService.Failed(status),
            _ => throw new InvalidOperationException(),
        };
    }

    public override async Task<NodeGetVolumeStatsResponse> NodeGetVolumeStats(NodeGetVolumeStatsRequest request, ServerCallContext context)
    {
        switch ((await stats.GetStatsAsync(request.VolumeId, request.VolumePath, context.CancellationToken).ConfigureAwait(false)).Value)
        {
            case FilesystemUsage usage:
                var response = new NodeGetVolumeStatsResponse();
                response.Usage.Add(new VolumeUsage { Unit = VolumeUsage.Types.Unit.Bytes, Total = usage.TotalBytes, Available = usage.AvailableBytes, Used = usage.UsedBytes });
                response.Usage.Add(new VolumeUsage { Unit = VolumeUsage.Types.Unit.Inodes, Total = usage.TotalInodes, Available = usage.FreeInodes, Used = usage.UsedInodes });
                return response;
            case CsiStatus status:
                throw Ocfs2ControllerService.Failed(status);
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
                    Status = e.Status == VolumeHealthStatus.Inaccessible ? VolumeHealthErrorType.Inaccessible : VolumeHealthErrorType.Degraded,
                    Reason = e.Reason,
                    Message = e.Message,
                }));
                return new NodeGetVolumeHealthResponse { VolumeHealth = health };
            case CsiStatus status:
                throw Ocfs2ControllerService.Failed(status);
            default:
                throw new InvalidOperationException();
        }
    }
}
