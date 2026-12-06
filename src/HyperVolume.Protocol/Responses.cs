using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

/// <summary>
/// A managed VHDX currently attached to the calling VM. <see cref="Name"/> is the CSI volume name (= PV name).
/// <see cref="ControllerVmbusId"/> is the SCSI controller's VMBus device ID as the guest sees it
/// (<c>/sys/bus/vmbus/devices/&lt;id&gt;</c>); null if the agent couldn't read it. In the guest, LUN = <see cref="ControllerLocation"/>.
/// <see cref="AttachedFile"/> is the file name (no folder) of the file Hyper-V actually has attached: <c>&lt;name&gt;.vhdx</c>,
/// or a checkpoint <c>.avhdx</c> when <see cref="InCheckpointChain"/> is true.
/// </summary>
public sealed record AttachedDisk(
    string Pool,
    string Name,
    int ControllerNumber,
    int ControllerLocation,
    Guid? ControllerVmbusId,
    string AttachedFile,
    bool InCheckpointChain);

/// <summary>Machine-readable handshake warnings.</summary>
public enum HandshakeWarningCode
{
    /// <summary>The calling VM's checkpoint type isn't Disabled: a checkpoint (including a backup's) would chain its HyperVolume disks.</summary>
    [JsonStringEnumMemberName("checkpointsEnabled")]
    CheckpointsEnabled,

    /// <summary>The calling VM has checkpoints now; attaching is refused until they are merged or deleted.</summary>
    [JsonStringEnumMemberName("hasCheckpoints")]
    HasCheckpoints,

    /// <summary>Another live agent on this storage has applied a different cluster.json (the hosts and hashes are in the agent log).</summary>
    [JsonStringEnumMemberName("configOutOfSync")]
    ConfigOutOfSync,

    /// <summary>Another live agent reports a different storage ID for this VHDX root: hosts may be looking at different copies of it.</summary>
    [JsonStringEnumMemberName("storageIdMismatch")]
    StorageIdMismatch,

    /// <summary>
    /// The agent on this VM's host can't list its VMs (Hyper-V/VMMS not answering). It keeps holding the leases it last
    /// saw, changes nothing, and volumes can't be attached or detached on this host until Hyper-V answers again.
    /// </summary>
    [JsonStringEnumMemberName("hyperVUnavailable")]
    HyperVUnavailable,

    /// <summary>
    /// The calling VM's automatic stop action is Save: a host shutdown would save it with its volumes' state in memory.
    /// Node VMs should shut down (<c>Set-VM -AutomaticStopAction ShutDown</c>, which Hyper-V accepts only while the VM is off).
    /// </summary>
    [JsonStringEnumMemberName("vmAutomaticStopSaves")]
    VmAutomaticStopSaves,
}

public sealed record HandshakeWarning(HandshakeWarningCode Code, string Message);

/// <summary>Where the agent's cluster settings came from.</summary>
public enum ClusterConfigSource
{
    /// <summary><c>&lt;VhdRoot&gt;\_config\cluster.json</c> on the shared storage.</summary>
    [JsonStringEnumMemberName("shared")]
    Shared,

    /// <summary>The local last-known-good copy (cluster.json unreachable or invalid at startup).</summary>
    [JsonStringEnumMemberName("lastKnownGood")]
    LastKnownGood,

    /// <summary>No cluster settings: every mutating request returns <c>clusterConfigUnavailable</c>.</summary>
    [JsonStringEnumMemberName("none")]
    None,
}

/// <summary>
/// Where the agent's cluster settings came from (hash, schema version and apply time are host-side only: the agent log
/// and <c>_hosts</c> status files).
/// </summary>
public sealed record ClusterConfigInfo(ClusterConfigSource Source);

/// <summary>
/// The pool the calling VM belongs to. <see cref="Name"/> is the pool's folder name under the VHDX root
/// (<c>_default</c> for the default pool). Usage is the sum of the pool's virtual sizes in GiB (2^30 bytes), rounded to 2 decimals.
/// </summary>
public sealed record PoolDetails(
    string Name,
    long? QuotaGB,
    double UsedVirtualGB);

/// <summary>Reply to <see cref="HandshakeRequest"/> when the calling VM may use the agent.</summary>
public sealed record HandshakeResponse
{
    public const string TypeName = "handshake";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string AgentVersion { get; init; }

    /// <summary>The Hyper-V host's short name (for debugging; never its FQDN).</summary>
    public required string HostName { get; init; }

    /// <summary>The caller's VM ID as seen by the host on the socket. Never taken from the request.</summary>
    public required Guid CallerVmId { get; init; }

    /// <summary>
    /// False until the agent's inventory includes the calling VM (first reconcile not finished, or the VM is
    /// brand new). <see cref="Pool"/> is then null and <see cref="AttachedDisks"/> empty; retry shortly.
    /// </summary>
    public required bool InventoryReady { get; init; }

    /// <summary>The caller's pool; null while <see cref="InventoryReady"/> is false.</summary>
    public PoolDetails? Pool { get; init; }

    /// <summary>Managed disks attached to the calling VM, as of the agent's latest inventory.</summary>
    public required IReadOnlyList<AttachedDisk> AttachedDisks { get; init; }

    /// <summary>SCSI controllers on the calling VM (the agent never adds one). Null while not ready.</summary>
    public int? ScsiControllerCount { get; init; }

    /// <summary>Free locations across those controllers (any device, DVD drives included, takes one). Null while not ready.</summary>
    public int? ScsiFreeSlots { get; init; }

    /// <summary>HyperVolume disks attached to the calling VM. Null while not ready.</summary>
    public int? ManagedAttachedCount { get; init; }

    /// <summary>
    /// <see cref="ManagedAttachedCount"/> + <see cref="ScsiFreeSlots"/>: how many HyperVolume disks this VM can hold
    /// (future CSI <c>NodeGetInfo.max_volumes_per_node</c>). Null while not ready.
    /// </summary>
    public int? MaxManagedVolumes { get; init; }

    /// <summary>Conditions the node plugin should surface (checkpoints). Empty when there are none or while not ready.</summary>
    public IReadOnlyList<HandshakeWarning> Warnings { get; init; } = [];

    /// <summary>
    /// The storage ID from the VHDX root's marker: the stable identity of the storage this host can reach (future CSI
    /// topology key). Null while the root is unavailable.
    /// </summary>
    public Guid? StorageId { get; init; }

    /// <summary>The cluster settings in use; null only from an agent that doesn't report it.</summary>
    public ClusterConfigInfo? ClusterConfig { get; init; }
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

/// <summary>
/// Reply to <see cref="HandshakeRequest"/> when the calling VM has no usable pool. Every other request will be denied.
/// Sent before any key check (a refused VM has no pool, so no key), so it carries no host name and a generic message:
/// the details are in the agent log.
/// </summary>
public sealed record HandshakeRefusedResponse
{
    public const string TypeName = "handshakeRefused";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string AgentVersion { get; init; }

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
    CapacityResponse,
    VolumeListResponse,
    VolumeInfoResponse,
    SharedVolumeResponse,
    SharedVolumeAttachedResponse,
    SharedVolumeFormatResponse,
    SharedVolumeInfoResponse,
    SharedVolumeSizeResponse,
    SharedNodeStatusResponse,
    SharedClusterRecordResponse,
    SharedRefusedResponse,
    PongResponse,
    UnauthorizedResponse,
    ErrorResponse);
