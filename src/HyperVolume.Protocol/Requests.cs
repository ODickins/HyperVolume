using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

/// <summary>Asks the agent to describe itself and the host as seen by the calling VM.</summary>
public sealed record HandshakeRequest : IAuthenticatedRequest
{
    public const string TypeName = "handshake";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }
}

/// <summary>
/// Creates an empty dynamic VHDX <c>&lt;name&gt;.vhdx</c> in the caller's pool. Idempotent: an existing volume of the
/// same size is a success, a different size is <see cref="ErrorCode.AlreadyExists"/>.
/// <see cref="SizeBytes"/> is rounded up to a whole MiB.
/// </summary>
public sealed record CreateVolumeRequest : IAuthenticatedRequest
{
    public const string TypeName = "createVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }

    public required string Name { get; init; }

    public required long SizeBytes { get; init; }

    /// <summary>
    /// Optional: create a <b>shared</b> volume (attached with SCSI persistent reservations, to several VMs at once; raw
    /// block, multi-node). Fixed at create. Omitted = false (an exclusive volume).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Shared { get; init; }

    /// <summary>
    /// Optional: the storage ID the caller believes this volume lives on (the first part of a CSI volume ID). When
    /// present and different from the VHDX root's current storage ID, the request is refused with
    /// <see cref="ErrorCode.StorageIdMismatch"/> before anything is touched. Absent = no check.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedStorageId { get; init; }
}

/// <summary>Hot-attaches a volume of the caller's pool to the calling VM (never to any other VM). Idempotent.</summary>
public sealed record AttachVolumeRequest : IAuthenticatedRequest
{
    public const string TypeName = "attachVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }

    public required string Name { get; init; }

    /// <summary>
    /// Optional: the kind of volume the caller expects (true = shared). The agent compares it with the volume's own kind
    /// and refuses a difference with <see cref="ErrorCode.VolumeKindMismatch"/>. Omitted = false (exclusive).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Shared { get; init; }

    /// <summary>
    /// Optional: the storage ID the caller believes this volume lives on (the first part of a CSI volume ID). When
    /// present and different from the VHDX root's current storage ID, the request is refused with
    /// <see cref="ErrorCode.StorageIdMismatch"/> before anything is touched. Absent = no check.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedStorageId { get; init; }
}

/// <summary>Detaches a volume from the calling VM. Never deletes the VHDX. Idempotent.</summary>
public sealed record DetachVolumeRequest : IAuthenticatedRequest
{
    public const string TypeName = "detachVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }

    public required string Name { get; init; }

    /// <summary>
    /// Optional: the storage ID the caller believes this volume lives on (the first part of a CSI volume ID). When
    /// present and different from the VHDX root's current storage ID, the request is refused with
    /// <see cref="ErrorCode.StorageIdMismatch"/> before anything is touched. Absent = no check.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedStorageId { get; init; }
}

/// <summary>
/// Expands a volume of the caller's pool (never shrinks). Allowed while the volume is free or attached to the caller.
/// <see cref="SizeBytes"/> is rounded up to a whole MiB.
/// </summary>
public sealed record ResizeVolumeRequest : IAuthenticatedRequest
{
    public const string TypeName = "resizeVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }

    public required string Name { get; init; }

    public required long SizeBytes { get; init; }

    /// <summary>
    /// Optional: the storage ID the caller believes this volume lives on (the first part of a CSI volume ID). When
    /// present and different from the VHDX root's current storage ID, the request is refused with
    /// <see cref="ErrorCode.StorageIdMismatch"/> before anything is touched. Absent = no check.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedStorageId { get; init; }
}

/// <summary>
/// Permanently deletes a volume's VHDX from the caller's pool. Refused while the volume has a live lease or is
/// attached to any VM on this host; detach first. Idempotent: an already-deleted volume is a success.
/// </summary>
public sealed record DeleteVolumeRequest : IAuthenticatedRequest
{
    public const string TypeName = "deleteVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }

    public required string Name { get; init; }

    /// <summary>
    /// Optional: the storage ID the caller believes this volume lives on (the first part of a CSI volume ID). When
    /// present and different from the VHDX root's current storage ID, the request is refused with
    /// <see cref="ErrorCode.StorageIdMismatch"/> before anything is touched. Absent = no check.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedStorageId { get; init; }
}

/// <summary>Every request a guest can send to the agent. Every case except <see cref="PingRequest"/> carries <c>authKey</c>.</summary>
[JsonConverter(typeof(AgentRequestJsonConverter))]
public union AgentRequest(
    PingRequest,
    HandshakeRequest,
    CreateVolumeRequest,
    AttachVolumeRequest,
    DetachVolumeRequest,
    ResizeVolumeRequest,
    DeleteVolumeRequest,
    CapacityRequest,
    ListVolumesRequest,
    GetVolumeRequest);
