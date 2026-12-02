using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

/// <summary>
/// A managed VHDX currently attached to the calling VM. <see cref="Name"/> is the CSI volume name (= PV name).
/// <see cref="ControllerVmbusId"/> is the SCSI controller's VMBus device ID as the guest sees it
/// (<c>/sys/bus/vmbus/devices/&lt;id&gt;</c>); null if the agent couldn't read it. In the guest, LUN = <see cref="ControllerLocation"/>.
/// </summary>
public sealed record AttachedDisk(string Pool, string Name, string Path, int ControllerNumber, int ControllerLocation, Guid? ControllerVmbusId);

/// <summary>
/// The pool the calling VM belongs to. <see cref="Name"/> is the pool's folder name under the VHDX root
/// (<c>_default</c> for the default pool). Usage figures are in GiB (2^30 bytes), rounded to 2 decimals.
/// </summary>
public sealed record PoolDetails(
    string Name,
    string? Path,
    bool IsDefault,
    long? QuotaGB,
    double UsedVirtualGB,
    double UsedFileGB);

/// <summary>Reply to <see cref="HandshakeRequest"/> when the calling VM may use the agent.</summary>
public sealed record HandshakeResponse
{
    public const string TypeName = "handshake";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string AgentVersion { get; init; }

    public required string HostName { get; init; }

    public required string HostFqdn { get; init; }

    /// <summary>The caller's VM ID as seen by the host on the socket. Never taken from the request.</summary>
    public required Guid CallerVmId { get; init; }

    public required bool VhdRootAvailable { get; init; }

    /// <summary>
    /// False until the agent's inventory includes the calling VM (first reconcile not finished, or the VM is
    /// brand new). <see cref="Pool"/> is then null and <see cref="AttachedDisks"/> empty; retry shortly.
    /// </summary>
    public required bool InventoryReady { get; init; }

    /// <summary>The caller's pool; null while <see cref="InventoryReady"/> is false.</summary>
    public PoolDetails? Pool { get; init; }

    /// <summary>Managed disks attached to the calling VM, as of the agent's latest inventory.</summary>
    public required IReadOnlyList<AttachedDisk> AttachedDisks { get; init; }
}

/// <summary>Why a VM may not use the agent.</summary>
public enum PoolRefusalReason
{
    /// <summary>No pool tag, no override pattern matched, and the default pool is disabled.</summary>
    [JsonStringEnumMemberName("noPool")]
    NoPool,

    /// <summary>The VM's Notes contain two or more <c>hypervolume:pool=</c> tags with different values.</summary>
    [JsonStringEnumMemberName("conflictingTags")]
    ConflictingTags,

    /// <summary>The VM's pool tag is not a valid pool name.</summary>
    [JsonStringEnumMemberName("invalidPoolName")]
    InvalidPoolName,

    /// <summary>The tag names a pool with no override while <c>Pools:AllowImplicit</c> is false.</summary>
    [JsonStringEnumMemberName("poolNotAllowed")]
    PoolNotAllowed,

    /// <summary>The VM's name doesn't match <c>Reconciler:AllowedVmNamePatterns</c>.</summary>
    [JsonStringEnumMemberName("vmNotAllowed")]
    VmNotAllowed,
}

/// <summary>Reply to <see cref="HandshakeRequest"/> when the calling VM has no usable pool. Every other request will be denied.</summary>
public sealed record HandshakeRefusedResponse
{
    public const string TypeName = "handshakeRefused";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string AgentVersion { get; init; }

    public required string HostName { get; init; }

    public required Guid CallerVmId { get; init; }

    public required PoolRefusalReason Reason { get; init; }

    public required string Message { get; init; }
}

/// <summary>Reply sent when a request cannot be processed.</summary>
public sealed record ErrorResponse
{
    public const string TypeName = "error";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required ErrorCode Code { get; init; }

    public required string Message { get; init; }
}

/// <summary>Every response the agent can send.</summary>
[JsonConverter(typeof(AgentResponseJsonConverter))]
public union AgentResponse(
    HandshakeResponse,
    HandshakeRefusedResponse,
    VolumeResponse,
    VolumeAttachedResponse,
    VolumeDetachedResponse,
    VolumeDeletedResponse,
    ErrorResponse);
