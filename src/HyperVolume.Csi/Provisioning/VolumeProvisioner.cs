using Csi.V1;
using Grpc.Core;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Rules;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Provisioning;

/// <summary>
/// A CreateVolume request, already split out of the protobuf message (never logged whole; <c>secrets</c> never copied).
/// </summary>
/// <param name="ParameterKeys">The StorageClass parameters' keys (values are never needed: every accepted one is ignored).</param>
public sealed record CreateRequest(
    string Name,
    long RequiredBytes,
    long LimitBytes,
    IReadOnlyCollection<VolumeCapability> Capabilities,
    IReadOnlyCollection<string> ParameterKeys,
    IReadOnlyCollection<string> MutableParameterKeys,
    bool HasContentSource,
    TopologyRequirement? AccessibilityRequirements);

/// <summary>The volume CreateVolume returns: ID, the agent's size, and the storage it is reachable from.</summary>
/// <param name="Created">The agent created it now (false: a retry found it with this size).</param>
public sealed record ProvisionedVolume(string VolumeId, long CapacityBytes, string StorageId, bool Created);

public union CreateVolumeResult(ProvisionedVolume, CsiStatus);

/// <summary>A ValidateVolumeCapabilities request, split out of the protobuf message (<c>secrets</c> never copied).</summary>
public sealed record ValidateRequest(
    string VolumeId,
    IReadOnlyCollection<VolumeCapability> Capabilities,
    IReadOnlyCollection<string> ParameterKeys,
    IReadOnlyCollection<string> VolumeContextKeys,
    IReadOnlyCollection<string> MutableParameterKeys);

/// <summary>The volume exists: whether everything asked for is supported (CSI: an OK answer either way).</summary>
public union ValidateVolumeResult(ValidationConfirmed, ValidationNotConfirmed, CsiStatus);

/// <summary>A GetCapacity request, split out of the protobuf message (parameters aren't needed: capacity doesn't depend on them).</summary>
public sealed record CapacityQuery(Topology? AccessibleTopology, IReadOnlyCollection<VolumeCapability> Capabilities);

public union GetCapacityResult(CapacityAnswer, CsiStatus);

/// <summary>
/// The Controller service in node mode (distributed provisioning, design §1, §5, §6): external-provisioner
/// <c>--node-deployment</c> on each node calls CreateVolume on the node the pod was scheduled to, and DeleteVolume on
/// every node of the PV's segment. Everything is through this node's own agent; idempotency is the agent's (create by
/// name + size, delete of a missing volume = <c>deleted:false</c>), so there is no CSI-side lock.
/// </summary>
public sealed class VolumeProvisioner(IAgentClient agent, AgentHandshakeCache handshake, ILogger<VolumeProvisioner> logger)
{
    /// <summary>
    /// CreateVolume: request checks (all final, nothing touched) → this node's storage ID from the readiness loop's
    /// handshake (not ready → <c>Unavailable</c>) → topology (<c>ResourceExhausted</c> when it names only other storage)
    /// → agent <c>createVolume(name, size, expectedStorageId)</c> → errors through <see cref="ErrorMapping"/>.
    /// </summary>
    public async Task<CreateVolumeResult> CreateAsync(CreateRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.Name))
        {
            return Invalid("name is missing");
        }

        if (request.Capabilities.Count == 0)
        {
            return Invalid("volume_capabilities are missing");
        }

        if (request.HasContentSource)
        {
            return Invalid("volume_content_source isn't supported (no snapshots or clones in v1)");
        }

        string fsType;
        switch (CapabilityRules.CheckAll(request.Capabilities).Value)
        {
            case SupportedCapabilities supported:
                fsType = supported.FsType;
                break;
            case UnsupportedCapability unsupported:
                return unsupported.ToStatus();
            default:
                throw new InvalidOperationException("A capability check with no value.");
        }

        if (ControllerRules.CheckMountFlags(fsType, request.Capabilities).Value is MountFlagsRefused flags)
        {
            return flags.ToStatus();
        }

        if (ControllerRules.CheckParameters(request.ParameterKeys).Value is ParametersRefused parameters)
        {
            return parameters.ToStatus();
        }

        if (ControllerRules.CheckMutableParameters(request.MutableParameterKeys).Value is ParametersRefused mutable)
        {
            return mutable.ToStatus();
        }

        long size;
        switch (CreateVolumeRules.ChooseSize(request.RequiredBytes, request.LimitBytes, fsType).Value)
        {
            case ChosenSize chosen:
                size = chosen.Bytes;
                break;
            case SizeOutOfRange outOfRange:
                return outOfRange.ToStatus();
            default:
                throw new InvalidOperationException("A size decision with no value.");
        }

        // This node's storage, from the readiness loop (§10: never a handshake of our own). The agent re-checks it
        // atomically through expectedStorageId, so a stale cache can't create a volume on another root.
        if (!handshake.IsReady || handshake.Current is not { StorageId: { } storageGuid })
        {
            return new CsiStatus(StatusCode.Unavailable, $"the agent isn't ready: {handshake.Readiness.Reason}");
        }

        var storageId = storageGuid.ToString("D");
        if (CreateVolumeRules.CheckTopology(request.AccessibilityRequirements, storageId).Value is TopologyRefused refused)
        {
            return refused.ToStatus();
        }

        var name = VolumeIds.AgentNameFor(request.Name);
        var result = await agent.CreateVolumeAsync(name, size, storageId, cancellationToken).ConfigureAwait(false);
        if (!ErrorMapping.TryGetReply(result, out var volume, out var failure))
        {
            var status = ErrorMapping.Map(CsiRpc.CreateVolume, failure);
            logger.LogWarning("CreateVolume {Name} ({Size} bytes) failed: {Code} {Message}", name, size, status.Code, status.Message);
            return status;
        }

        var created = volume.Created ?? false;
        logger.LogInformation(
            "CreateVolume {Name}: {Outcome}, {Size} bytes on storage {StorageId}", name, created ? "created" : "already existed", volume.SizeBytes, storageId);
        return new ProvisionedVolume(VolumeIds.Format(storageId, name), volume.SizeBytes, storageId, created);
    }

    /// <summary>
    /// GetCapacity (capacity tracking, Stage 13; <see cref="CapacityRules"/>): this node's storage ID from the readiness
    /// loop's handshake (not ready → <c>Unavailable</c>, so the provisioner retries and keeps the last published value)
    /// → another segment or an unsupported capability → nothing available → agent <c>capacity</c> (the caller's pool)
    /// → errors through <see cref="ErrorMapping"/>. Asked once a minute per StorageClass by each node's provisioner.
    /// </summary>
    public async Task<GetCapacityResult> GetCapacityAsync(CapacityQuery query, CancellationToken cancellationToken)
    {
        if (!handshake.IsReady || handshake.Current is not { StorageId: { } storageGuid })
        {
            return new CsiStatus(StatusCode.Unavailable, $"the agent isn't ready: {handshake.Readiness.Reason}");
        }

        var storageId = storageGuid.ToString("D");
        if (CapacityRules.Scope(query.AccessibleTopology, query.Capabilities, storageId).Value is CapacityElsewhere elsewhere)
        {
            logger.LogDebug("GetCapacity: nothing available here: {Reason}", elsewhere.Reason);
            return CapacityAnswer.None;
        }

        var result = await agent.CapacityAsync(cancellationToken).ConfigureAwait(false);
        if (!ErrorMapping.TryGetReply(result, out var capacity, out var failure))
        {
            // Debug: the provisioner logs the failure and retries, and the readiness loop already reports an agent outage.
            var status = ErrorMapping.Map(CsiRpc.GetCapacity, failure);
            logger.LogDebug("GetCapacity failed: {Code} {Message}", status.Code, status.Message);
            return status;
        }

        var answer = CapacityRules.Answer(capacity.AllocatableBytes, capacity.QuotaBytes, capacity.UsedVirtualBytes);
        logger.LogDebug(
            "GetCapacity on storage {StorageId}, pool {Pool}: {Available} bytes available, largest volume {Maximum} bytes",
            storageId, capacity.Pool, answer.AvailableBytes, answer.MaximumVolumeBytes);
        return answer;
    }

    /// <summary>
    /// DeleteVolume (design §5): cheap, no handshake. Empty ID → <c>InvalidArgument</c>; malformed → OK (this driver
    /// never issued it); else agent <c>deleteVolume(name, expectedStorageId = the ID's storage)</c>: <c>deleted</c>
    /// true or false → OK; errors through <see cref="ErrorMapping"/> (<c>storageIdMismatch</c> and <c>volumeInUse</c> →
    /// <c>FailedPrecondition</c>, never OK; <c>notReady</c> → <c>Unavailable</c>). With <c>--node-deployment</c> every
    /// node of the segment calls this for the same PV, possibly at once: the agent serialises deletes per volume
    /// (<c>VolumeLocks</c>) and answers the losers <c>deleted:false</c>, so no CSI-side lock is needed.
    /// </summary>
    public async Task<CsiStatus> DeleteAsync(string volumeId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(volumeId))
        {
            return Invalid("volume_id is missing");
        }

        if (VolumeIds.Parse(volumeId).Value is not ParsedVolumeId id)
        {
            logger.LogInformation("DeleteVolume {VolumeId}: not a volume ID this driver issues; nothing to delete", volumeId);
            return CsiStatus.Ok;
        }

        var result = await agent.DeleteVolumeAsync(id.Name, id.StorageId, cancellationToken).ConfigureAwait(false);
        if (!ErrorMapping.TryGetReply(result, out var deleted, out var failure))
        {
            var status = ErrorMapping.Map(CsiRpc.DeleteVolume, failure);
            if (!status.IsOk)
            {
                logger.LogWarning("DeleteVolume {VolumeId} failed: {Code} {Message}", volumeId, status.Code, status.Message);
            }

            return status;
        }

        logger.LogInformation("DeleteVolume {VolumeId}: {Outcome}", volumeId, deleted.Deleted ? "deleted" : "already gone");
        return CsiStatus.Ok;
    }

    /// <summary>
    /// ValidateVolumeCapabilities (design §5): empty ID or no capabilities → <c>InvalidArgument</c>; malformed ID →
    /// <c>NotFound</c>; agent <c>getVolume(name, expectedStorageId)</c> (errors through <see cref="ErrorMapping"/>:
    /// <c>notFound</c> → <c>NotFound</c>, <c>storageIdMismatch</c> → <c>FailedPrecondition</c>); then
    /// <see cref="ControllerRules.Validate"/>: confirmed, or not confirmed with a message (OK, per the CSI spec).
    /// </summary>
    public async Task<ValidateVolumeResult> ValidateAsync(ValidateRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.VolumeId))
        {
            return Invalid("volume_id is missing");
        }

        if (request.Capabilities.Count == 0)
        {
            return Invalid("volume_capabilities are missing");
        }

        ParsedVolumeId id;
        switch (VolumeIds.Parse(request.VolumeId).Value)
        {
            case ParsedVolumeId parsed:
                id = parsed;
                break;
            case MalformedVolumeId malformed:
                return new CsiStatus(StatusCode.NotFound, $"volume {request.VolumeId} isn't a volume this driver could have created: {malformed.Reason}");
            default:
                throw new InvalidOperationException("A volume ID parse with no value.");
        }

        var result = await agent.GetVolumeAsync(id.Name, id.StorageId, cancellationToken).ConfigureAwait(false);
        if (!ErrorMapping.TryGetReply(result, out _, out var failure))
        {
            return ErrorMapping.Map(CsiRpc.ValidateVolumeCapabilities, failure);
        }

        return ControllerRules.Validate(request.Capabilities, request.ParameterKeys, request.VolumeContextKeys, request.MutableParameterKeys).Value switch
        {
            ValidationConfirmed confirmed => confirmed,
            ValidationNotConfirmed notConfirmed => notConfirmed,
            _ => throw new InvalidOperationException("A validation decision with no value."),
        };
    }

    private static CsiStatus Invalid(string message) => new(StatusCode.InvalidArgument, message);
}
