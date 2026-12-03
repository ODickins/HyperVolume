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

    private static CsiStatus Invalid(string message) => new(StatusCode.InvalidArgument, message);
}
