using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

/// <summary>
/// Which kind of shared volume a request addresses. A data volume is named by its CSI name; the pool's single OCFS2
/// heartbeat volume (<c>_o2hb</c>, a name no CSI volume can have) is addressed by <see cref="O2hb"/> instead of a name.
/// </summary>
public enum SharedVolumeKind
{
    /// <summary>An OCFS2 data volume, named by its CSI name.</summary>
    [JsonStringEnumMemberName("ocfs2")]
    Ocfs2,

    /// <summary>The pool's OCFS2 global heartbeat volume.</summary>
    [JsonStringEnumMemberName("o2hb")]
    O2hb,
}

/// <summary>What the current first-format claimant does with its claim (<see cref="FormatSharedVolumeRequest"/>).</summary>
public enum SharedFormatAction
{
    /// <summary>Pushes the claim's expiry forward (and records the intended filesystem UUID when one is given).</summary>
    [JsonStringEnumMemberName("renew")]
    Renew,

    /// <summary>The format succeeded: the volume is marked formatted with the given UUID. Idempotent for the same generation and UUID.</summary>
    [JsonStringEnumMemberName("done")]
    Done,

    /// <summary>The claimant gives up (for example it found a signature that isn't its own); recorded on the claim.</summary>
    [JsonStringEnumMemberName("abandon")]
    Abandon,
}

/// <summary>
/// Creates a shared (VHD Set) volume in the caller's pool, or the pool's heartbeat volume when <see cref="Kind"/> is
/// <see cref="SharedVolumeKind.O2hb"/> (then <see cref="Name"/> is absent). Idempotent: an existing volume of the same
/// size is a success, a different size is <see cref="ErrorCode.AlreadyExists"/>. Reply: <see cref="SharedVolumeResponse"/>.
/// </summary>
public sealed record CreateSharedVolumeRequest : IAuthenticatedRequest
{
    public const string TypeName = "createSharedVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }

    /// <summary>The CSI volume name; absent when <see cref="Kind"/> is <see cref="SharedVolumeKind.O2hb"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }

    /// <summary>Absent = <see cref="SharedVolumeKind.Ocfs2"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SharedVolumeKind? Kind { get; init; }

    public required long SizeBytes { get; init; }

    /// <summary>OCFS2 node slots the volume is formatted for (the StorageClass's <c>ocfs2.hypervolume.io/slots</c>).</summary>
    public required int Slots { get; init; }

    /// <summary>Optional; as on the volume requests: a different root's storage ID is <see cref="ErrorCode.StorageIdMismatch"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedStorageId { get; init; }
}

/// <summary>
/// Attaches a shared volume of the caller's pool (by <see cref="Name"/>, or the heartbeat volume by <see cref="Kind"/>)
/// to the calling VM and takes the caller's holder lease. Idempotent. Reply: <see cref="SharedVolumeAttachedResponse"/>.
/// </summary>
public sealed record AttachSharedVolumeRequest : IAuthenticatedRequest
{
    public const string TypeName = "attachSharedVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }

    /// <summary>The CSI volume name; absent when <see cref="Kind"/> is <see cref="SharedVolumeKind.O2hb"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }

    /// <summary>Absent = <see cref="SharedVolumeKind.Ocfs2"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SharedVolumeKind? Kind { get; init; }

    /// <summary>Optional; as on the volume requests: a different root's storage ID is <see cref="ErrorCode.StorageIdMismatch"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedStorageId { get; init; }
}

/// <summary>
/// Acts on the first-format claim of a shared volume. Only the current claim (same <see cref="Generation"/>, the
/// claiming VM) may act; anything else is <see cref="ErrorCode.LeaseConflict"/>. Reply: <see cref="SharedVolumeFormatResponse"/>.
/// </summary>
public sealed record FormatSharedVolumeRequest : IAuthenticatedRequest
{
    public const string TypeName = "formatSharedVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }

    /// <summary>The CSI volume name; absent when <see cref="Kind"/> is <see cref="SharedVolumeKind.O2hb"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }

    /// <summary>Absent = <see cref="SharedVolumeKind.Ocfs2"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SharedVolumeKind? Kind { get; init; }

    /// <summary>The claim generation the caller holds (from <see cref="SharedFormatClaim.Generation"/>).</summary>
    public required long Generation { get; init; }

    public required SharedFormatAction Action { get; init; }

    /// <summary>
    /// With <c>abandon</c>: the claimant's mkfs failed, its process has exited and a checked flush succeeded, so the next
    /// claimant may wipe a signature carrying this claim's UUID (plan 07 D7). Omitted = false.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AfterFailedMkfs { get; init; }

    /// <summary>The filesystem UUID: the intended one on <c>renew</c>, the formatted one on <c>done</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Uuid { get; init; }

    /// <summary>Optional; as on the volume requests: a different root's storage ID is <see cref="ErrorCode.StorageIdMismatch"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedStorageId { get; init; }
}

/// <summary>
/// Detaches a shared volume from the calling VM and releases the caller's own holder lease. Never deletes anything.
/// Idempotent. Reply: <see cref="VolumeDetachedResponse"/>.
/// </summary>
public sealed record DetachSharedVolumeRequest : IAuthenticatedRequest
{
    public const string TypeName = "detachSharedVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }

    /// <summary>The CSI volume name; absent when <see cref="Kind"/> is <see cref="SharedVolumeKind.O2hb"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }

    /// <summary>Absent = <see cref="SharedVolumeKind.Ocfs2"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SharedVolumeKind? Kind { get; init; }

    /// <summary>Optional; as on the volume requests: a different root's storage ID is <see cref="ErrorCode.StorageIdMismatch"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedStorageId { get; init; }
}

/// <summary>
/// Grows a shared volume of the caller's pool online (never shrinks). The caller must be a holder.
/// Reply: <see cref="SharedVolumeResponse"/> with <see cref="SharedVolumeResponse.Resized"/>.
/// </summary>
public sealed record ResizeSharedVolumeRequest : IAuthenticatedRequest
{
    public const string TypeName = "resizeSharedVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }

    public required string Name { get; init; }

    public required long SizeBytes { get; init; }

    /// <summary>Optional; as on the volume requests: a different root's storage ID is <see cref="ErrorCode.StorageIdMismatch"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedStorageId { get; init; }
}

/// <summary>
/// Permanently deletes a shared volume of the caller's pool. Refused while any holder lease file exists or any VM on
/// this host has it attached. Idempotent: an already-deleted volume is a success. Reply: <see cref="VolumeDeletedResponse"/>.
/// </summary>
public sealed record DeleteSharedVolumeRequest : IAuthenticatedRequest
{
    public const string TypeName = "deleteSharedVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }

    public required string Name { get; init; }

    /// <summary>Optional; as on the volume requests: a different root's storage ID is <see cref="ErrorCode.StorageIdMismatch"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedStorageId { get; init; }
}

/// <summary>
/// One shared volume of the caller's pool (by <see cref="Name"/>, or the heartbeat volume by <see cref="Kind"/>), with
/// the caller's own placement. Read-only. A missing volume is <see cref="ErrorCode.NotFound"/>. Reply: <see cref="SharedVolumeInfoResponse"/>.
/// </summary>
public sealed record GetSharedVolumeRequest : IAuthenticatedRequest
{
    public const string TypeName = "getSharedVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }

    /// <summary>The CSI volume name; absent when <see cref="Kind"/> is <see cref="SharedVolumeKind.O2hb"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }

    /// <summary>Absent = <see cref="SharedVolumeKind.Ocfs2"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SharedVolumeKind? Kind { get; init; }

    /// <summary>Optional; as on the volume requests: a different root's storage ID is <see cref="ErrorCode.StorageIdMismatch"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedStorageId { get; init; }
}

/// <summary>
/// A shared volume's recorded size (from its <c>volume.json</c>; no listing, no Hyper-V call). Read-only.
/// Reply: <see cref="SharedVolumeSizeResponse"/>.
/// </summary>
public sealed record GetSharedVolumeSizeRequest : IAuthenticatedRequest
{
    public const string TypeName = "getSharedVolumeSize";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }

    public required string Name { get; init; }

    /// <summary>Optional; as on the volume requests: a different root's storage ID is <see cref="ErrorCode.StorageIdMismatch"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedStorageId { get; init; }
}

/// <summary>
/// The calling VM's settings that matter to OCFS2 and the shared disks it has attached. Read-only.
/// Reply: <see cref="SharedNodeStatusResponse"/>.
/// </summary>
public sealed record GetSharedNodeStatusRequest : IAuthenticatedRequest
{
    public const string TypeName = "getSharedNodeStatus";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }

    /// <summary>Optional; as on the volume requests: a different root's storage ID is <see cref="ErrorCode.StorageIdMismatch"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedStorageId { get; init; }
}

/// <summary>Reads the caller's pool's OCFS2 cluster record. Read-only. Reply: <see cref="SharedClusterRecordResponse"/>.</summary>
public sealed record GetSharedClusterRecordRequest : IAuthenticatedRequest
{
    public const string TypeName = "getSharedClusterRecord";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }

    /// <summary>Optional; as on the volume requests: a different root's storage ID is <see cref="ErrorCode.StorageIdMismatch"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedStorageId { get; init; }
}

/// <summary>
/// Replaces the caller's pool's OCFS2 cluster record (compare-and-swap on its generation: a mismatch is
/// <see cref="ErrorCode.LeaseConflict"/>). The agent allows only the transitions the cluster record rules permit; any
/// other change is <see cref="SharedRefusalReason.ClusterRecordChangeRefused"/>. Reply: <see cref="SharedClusterRecordResponse"/>.
/// </summary>
public sealed record PutSharedClusterRecordRequest : IAuthenticatedRequest
{
    public const string TypeName = "putSharedClusterRecord";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }

    /// <summary>The whole new record.</summary>
    public required SharedClusterRecord Record { get; init; }

    /// <summary>The generation of the stored record this put replaces; 0 for the creating put (no record yet).</summary>
    public required long ExpectedGeneration { get; init; }

    /// <summary>Optional; as on the volume requests: a different root's storage ID is <see cref="ErrorCode.StorageIdMismatch"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedStorageId { get; init; }
}
