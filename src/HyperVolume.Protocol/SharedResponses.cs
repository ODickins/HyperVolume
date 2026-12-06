using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

/// <summary>
/// Why a shared-volume request was refused. Kept apart from <see cref="ErrorCode"/>: shared requests answer these
/// with <see cref="SharedRefusedResponse"/>, and existing meanings with the existing <see cref="ErrorResponse"/>.
/// </summary>
public enum SharedRefusalReason
{
    /// <summary>Shared volumes aren't enabled on this storage (the cluster settings' opt-in).</summary>
    [JsonStringEnumMemberName("sharedVolumesUnavailable")]
    SharedVolumesUnavailable,

    /// <summary>The volume's folder holds a file the agent didn't record; nothing was deleted.</summary>
    [JsonStringEnumMemberName("sharedVolumeUnexpectedFiles")]
    SharedVolumeUnexpectedFiles,

    /// <summary>The calling VM's automatic critical error action is Pause; OCFS2 nodes need None.</summary>
    [JsonStringEnumMemberName("vmCriticalErrorPause")]
    VmCriticalErrorPause,

    /// <summary>The calling VM is clustered with a setting that would save it (the message names the setting).</summary>
    [JsonStringEnumMemberName("vmClusterSavePath")]
    VmClusterSavePath,

    /// <summary>The calling VM's automatic stop action is Save.</summary>
    [JsonStringEnumMemberName("vmStopActionSave")]
    VmStopActionSave,

    /// <summary>A cluster record put asked for a change the agent doesn't allow.</summary>
    [JsonStringEnumMemberName("clusterRecordChangeRefused")]
    ClusterRecordChangeRefused,
}

/// <summary>The first-format claim on a shared volume: who may run mkfs, under which generation, until when.</summary>
/// <param name="Ours">The claim belongs to the calling VM (only then may it format, renew, finish or abandon).</param>
/// <param name="Uuid">
/// Only when <paramref name="Ours"/>: the filesystem UUID this claim recorded with <c>renew {uuid}</c> (absent until
/// then), so a claimant that restarted can recognise its own interrupted mkfs (plan 07 D7).
/// </param>
/// <param name="PreviousUuid">
/// Only when <paramref name="Ours"/>: the immediately previous claim's UUID, present only when that claim expired or was
/// abandoned after a failed mkfs: a signature carrying it is that claimant's interrupted mkfs, which may be wiped.
/// </param>
public sealed record SharedFormatClaim(
    long Generation,
    DateTimeOffset ExpiresUtc,
    bool Ours,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Uuid = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PreviousUuid = null);

/// <summary>Where a shared volume is attached to the caller (as on <see cref="VolumeInfoResponse"/>).</summary>
/// <param name="ControllerVmbusId">Null when attached but the controller's VMBus ID can't be read.</param>
public sealed record SharedVolumePlacement(int ControllerNumber, int ControllerLocation, Guid? ControllerVmbusId);

/// <summary>A shared disk attached to the caller (<see cref="SharedNodeStatusResponse.SharedDisks"/>).</summary>
public sealed record SharedNodeDisk
{
    /// <summary>The CSI volume name; absent for the heartbeat volume (<see cref="Kind"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }

    /// <summary>Set for the heartbeat volume; absent for a data volume.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SharedVolumeKind? Kind { get; init; }

    /// <summary>Null when the controller's VMBus ID can't be read.</summary>
    public required Guid? ControllerVmbusId { get; init; }

    public required int ControllerLocation { get; init; }

    public required long SizeBytes { get; init; }
}

/// <summary>A VM's automatic critical error action (Hyper-V <c>AutomaticCriticalErrorAction</c>).</summary>
public enum VmCriticalErrorAction
{
    [JsonStringEnumMemberName("none")]
    None,

    [JsonStringEnumMemberName("pause")]
    Pause,

    [JsonStringEnumMemberName("unknown")]
    Unknown,
}

/// <summary>A VM's automatic stop action (Hyper-V <c>AutomaticStopAction</c>).</summary>
public enum VmStopAction
{
    [JsonStringEnumMemberName("turnOff")]
    TurnOff,

    [JsonStringEnumMemberName("save")]
    Save,

    [JsonStringEnumMemberName("shutDown")]
    ShutDown,

    [JsonStringEnumMemberName("unknown")]
    Unknown,
}

/// <summary>Reply to <see cref="CreateSharedVolumeRequest"/> and <see cref="ResizeSharedVolumeRequest"/>.</summary>
public sealed record SharedVolumeResponse
{
    public const string TypeName = "sharedVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string Pool { get; init; }

    public required string Name { get; init; }

    /// <summary>The volume's virtual size as the guest sees it.</summary>
    public required long SizeBytes { get; init; }

    /// <summary>Create: true if this request created the volume; false if it already existed with this size.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Created { get; init; }

    /// <summary>Resize: true if this request grew the volume; false if it already had this size.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Resized { get; init; }
}

/// <summary>
/// Reply to <see cref="AttachSharedVolumeRequest"/>: where the disk sits on the calling VM (as on
/// <see cref="VolumeAttachedResponse"/>) plus the volume's format state and, when it isn't formatted, the current claim.
/// </summary>
public sealed record SharedVolumeAttachedResponse
{
    public const string TypeName = "sharedVolumeAttached";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string Pool { get; init; }

    public required string Name { get; init; }

    /// <summary>Index of the SCSI controller in the VM (host-side numbering; not visible in the guest).</summary>
    public required int ControllerNumber { get; init; }

    /// <summary>Location on the controller = SCSI LUN in the guest.</summary>
    public required int ControllerLocation { get; init; }

    /// <summary>The controller's VMBus device ID, as the guest sees it.</summary>
    public required Guid ControllerVmbusId { get; init; }

    /// <summary>The volume's virtual size: the size of the block device in the guest.</summary>
    public required long VirtualSizeBytes { get; init; }

    /// <summary>True if the disk was already attached to the caller (an idempotent no-op).</summary>
    public required bool AlreadyAttached { get; init; }

    /// <summary>The virtual disk identifier as Hyper-V reports it; null if it couldn't be read. Always written (null included).</summary>
    public string? VirtualDiskId { get; init; }

    /// <summary>OCFS2 node slots the volume is formatted for.</summary>
    public required int Slots { get; init; }

    /// <summary>The volume has been formatted (a <c>done</c> was recorded): mount it, never format it.</summary>
    public required bool Formatted { get; init; }

    /// <summary>The recorded filesystem UUID once formatted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FsUuid { get; init; }

    /// <summary>The current first-format claim while not formatted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SharedFormatClaim? Claim { get; init; }
}

/// <summary>Reply to <see cref="FormatSharedVolumeRequest"/>.</summary>
public sealed record SharedVolumeFormatResponse
{
    public const string TypeName = "sharedVolumeFormat";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required bool Formatted { get; init; }

    /// <summary>The recorded filesystem UUID once formatted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FsUuid { get; init; }

    /// <summary>The claim after this action; absent once formatted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SharedFormatClaim? Claim { get; init; }
}

/// <summary>
/// Reply to <see cref="GetSharedVolumeRequest"/>. <see cref="HolderVmIds"/> are VM IDs only (holder leases, any host).
/// <see cref="Placement"/> is present only when <see cref="AttachedToCaller"/> is true.
/// </summary>
public sealed record SharedVolumeInfoResponse
{
    public const string TypeName = "sharedVolumeInfo";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string Pool { get; init; }

    public required string Name { get; init; }

    public required long SizeBytes { get; init; }

    public required bool Formatted { get; init; }

    public required IReadOnlyList<Guid> HolderVmIds { get; init; }

    /// <summary>Hyper-V lists the volume on the calling VM right now.</summary>
    public required bool AttachedToCaller { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SharedVolumePlacement? Placement { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VirtualDiskId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FsUuid { get; init; }
}

/// <summary>Reply to <see cref="GetSharedVolumeSizeRequest"/>: the size recorded in the volume's <c>volume.json</c>.</summary>
public sealed record SharedVolumeSizeResponse
{
    public const string TypeName = "sharedVolumeSize";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required long SizeBytes { get; init; }
}

/// <summary>Reply to <see cref="GetSharedNodeStatusRequest"/>: the calling VM's settings and its attached shared disks.</summary>
public sealed record SharedNodeStatusResponse
{
    public const string TypeName = "sharedNodeStatus";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required VmCriticalErrorAction CriticalErrorAction { get; init; }

    public required VmStopAction AutomaticStopAction { get; init; }

    /// <summary>The VM is a failover cluster role.</summary>
    public required bool Clustered { get; init; }

    /// <summary>When clustered: whether its cluster settings are acceptable for OCFS2; absent when not clustered or unknown.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ClusterSettingsOk { get; init; }

    /// <summary>When clustered and not acceptable: which setting (no host details).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ClusterProblem { get; init; }

    public required int CheckpointCount { get; init; }

    public required IReadOnlyList<SharedNodeDisk> SharedDisks { get; init; }
}

/// <summary>Reply to <see cref="GetSharedClusterRecordRequest"/> and <see cref="PutSharedClusterRecordRequest"/>.</summary>
public sealed record SharedClusterRecordResponse
{
    public const string TypeName = "sharedClusterRecord";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    /// <summary>The stored record; absent when the pool has none yet.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SharedClusterRecord? Record { get; init; }
}

/// <summary>A shared-volume request refused for a reason <see cref="ErrorCode"/> doesn't have.</summary>
public sealed record SharedRefusedResponse
{
    public const string TypeName = "sharedRefused";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required SharedRefusalReason Reason { get; init; }

    public required string Message { get; init; }
}
