using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

public enum ErrorCode
{
    [JsonStringEnumMemberName("invalidJson")]
    InvalidJson,

    [JsonStringEnumMemberName("missingType")]
    MissingType,

    [JsonStringEnumMemberName("unknownType")]
    UnknownType,

    [JsonStringEnumMemberName("invalidMessage")]
    InvalidMessage,

    [JsonStringEnumMemberName("messageTooLarge")]
    MessageTooLarge,

    [JsonStringEnumMemberName("internalError")]
    InternalError,

    /// <summary>The VHDX root folder is offline, missing its marker, or not writable. Retry later.</summary>
    [JsonStringEnumMemberName("vhdRootUnavailable")]
    VhdRootUnavailable,

    /// <summary>A request field is invalid (bad volume name, size out of range, shrinking a volume).</summary>
    [JsonStringEnumMemberName("invalidArgument")]
    InvalidArgument,

    /// <summary>No such volume in the caller's pool.</summary>
    [JsonStringEnumMemberName("notFound")]
    NotFound,

    /// <summary>The volume exists with a different size.</summary>
    [JsonStringEnumMemberName("alreadyExists")]
    AlreadyExists,

    /// <summary>Another VM holds the volume (attached, or a live lease).</summary>
    [JsonStringEnumMemberName("volumeInUse")]
    VolumeInUse,

    /// <summary>
    /// The pool's limits don't allow it: its quota (sum of virtual sizes), its per-volume cap (<c>MaxVolumeGB</c>) or its
    /// volume count (<c>MaxVolumes</c>). The message says which.
    /// </summary>
    [JsonStringEnumMemberName("quotaExceeded")]
    QuotaExceeded,

    /// <summary>Temporary: the agent doesn't know the caller or the pool usage yet, or a lease file is busy. Retry.</summary>
    [JsonStringEnumMemberName("notReady")]
    NotReady,

    /// <summary>The calling VM has no usable pool (see the handshake's <c>handshakeRefused</c> reason).</summary>
    [JsonStringEnumMemberName("poolRefused")]
    PoolRefused,

    /// <summary>Every location on the VM's SCSI controllers is taken.</summary>
    [JsonStringEnumMemberName("noFreeSlot")]
    NoFreeSlot,

    /// <summary>A Hyper-V operation failed; the message has the details.</summary>
    [JsonStringEnumMemberName("hyperVError")]
    HyperVError,

    /// <summary>
    /// The disk is attached, but its SCSI controller's VMBus ID couldn't be read, so the guest can't safely find it.
    /// The disk stays attached and the lease held; retry the attach, or detach.
    /// </summary>
    [JsonStringEnumMemberName("controllerUnresolved")]
    ControllerUnresolved,

    /// <summary>The CSV has no free space beyond the reserve (<c>Capacity:ReservePercent</c>).</summary>
    [JsonStringEnumMemberName("insufficientSpace")]
    InsufficientSpace,

    /// <summary><c>listVolumes</c>: the <c>startingToken</c> isn't one the agent issued.</summary>
    [JsonStringEnumMemberName("invalidToken")]
    InvalidToken,

    /// <summary>
    /// A Hyper-V checkpoint has chained the volume (it is attached through an <c>.avhdx</c>, or a child <c>.avhdx</c> exists).
    /// Retry: refused until the checkpoint is merged or deleted. The message names the VM and the chain.
    /// </summary>
    [JsonStringEnumMemberName("inCheckpointChain")]
    InCheckpointChain,

    /// <summary>The calling VM has checkpoints, so a disk attached now would be chained when they're applied. Retry once they're gone.</summary>
    [JsonStringEnumMemberName("vmHasCheckpoints")]
    VmHasCheckpoints,

    /// <summary>
    /// The agent has no cluster settings (no valid <c>cluster.json</c> and no last-known-good copy), so it changes
    /// nothing. Retry: it keeps polling and resumes once a valid configuration appears.
    /// </summary>
    [JsonStringEnumMemberName("clusterConfigUnavailable")]
    ClusterConfigUnavailable,

    /// <summary>
    /// The caller's pool key file (<c>_keys\&lt;pool folder&gt;.json</c> in the VHDX root) can't be used right now (missing in a
    /// pool in use, unreadable, not trusted because of its or <c>_keys</c>' ACL, being written by another host).
    /// Retry: it needs a human if it persists; the agent never overwrites it.
    /// </summary>
    [JsonStringEnumMemberName("poolKeyUnavailable")]
    PoolKeyUnavailable,

    /// <summary>
    /// <c>attachVolume</c>: the disk <b>is</b> attached to the caller, but its lease is held by another VM or is corrupt and
    /// unexpired (split brain or corruption; the agent's reconciler logs it). Not retryable by the agent alone, but not
    /// final either: the caller must not treat it as "not attached to me".
    /// </summary>
    [JsonStringEnumMemberName("leaseConflict")]
    LeaseConflict,

    /// <summary>
    /// The request's <c>expectedStorageId</c> isn't the VHDX root's current storage ID: the volume belongs to a different
    /// root (or a copy of this one, or the ID was regenerated). Nothing was touched. Not retryable.
    /// </summary>
    [JsonStringEnumMemberName("storageIdMismatch")]
    StorageIdMismatch,

    /// <summary>
    /// <c>createVolume</c> / <c>resizeVolume</c>: an administrator has suspended the caller's pool (<c>Suspended</c> in
    /// cluster.json, <c>pool set --suspend</c>), so no volume may be created or grown in it. Attach, detach, delete, get
    /// and list still work. Retry: refused until the pool is resumed.
    /// </summary>
    [JsonStringEnumMemberName("poolSuspended")]
    PoolSuspended,

    /// <summary>
    /// <c>attachVolume</c>: the volume's kind (shared or exclusive, fixed at create by its <c>.shared</c> marker) isn't the
    /// one the request expects (<see cref="AttachVolumeRequest.Shared"/>), or the caller's existing attachment disagrees
    /// with it. Nothing was touched (an existing attachment stays). Not retryable.
    /// </summary>
    [JsonStringEnumMemberName("volumeKindMismatch")]
    VolumeKindMismatch,

    /// <summary><c>resizeVolume</c>: the volume is shared; shared VHDX can't be resized while in use. Not retryable.</summary>
    [JsonStringEnumMemberName("sharedVolumeResize")]
    SharedVolumeResize,

    /// <summary>
    /// <c>createVolume</c> with <see cref="CreateVolumeRequest.Shared"/>: shared volumes can't be created here (disabled in
    /// cluster.json, a live host's agent doesn't support them, or the VHDX root isn't on a Cluster Shared Volume or SOFS
    /// share). The message says which. Not retryable.
    /// </summary>
    [JsonStringEnumMemberName("sharedVolumesUnavailable")]
    SharedVolumesUnavailable,
}

/// <summary>A message that could not be decoded or processed.</summary>
public sealed record ProtocolError(ErrorCode Code, string Message)
{
    public ErrorResponse ToResponse() => new() { Code = Code, Message = Message };
}

/// <summary>Result of decoding a request line.</summary>
public union RequestDecodeResult(AgentRequest, ProtocolError);

/// <summary>Result of decoding a response line.</summary>
public union ResponseDecodeResult(AgentResponse, ProtocolError);
