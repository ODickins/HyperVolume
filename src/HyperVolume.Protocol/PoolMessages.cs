using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

/// <summary>How much more can be allocated in the caller's pool (future CSI <c>GetCapacity</c>).</summary>
public sealed record CapacityRequest : IAuthenticatedRequest
{
    public const string TypeName = "capacity";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }
}

/// <summary>
/// The caller's pool's volumes, sorted by name, a page at a time (future CSI <c>ListVolumes</c>).
/// <see cref="MaxEntries"/> null or 0 means the cap (1000); larger values are capped.
/// <see cref="StartingToken"/> is a previous response's <c>nextToken</c>.
/// </summary>
public sealed record ListVolumesRequest : IAuthenticatedRequest
{
    public const string TypeName = "listVolumes";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    /// <summary>The caller's pool key (see <see cref="AuthKey"/>). Never logged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AuthKey? AuthKey { get; init; }

    public int? MaxEntries { get; init; }

    public string? StartingToken { get; init; }
}

/// <summary>
/// Reply to <see cref="CapacityRequest"/>. <see cref="AllocatableBytes"/> = min(quota remaining if a quota is set, the CSV's
/// free space beyond the reserve), never below 0. The CSV figures themselves stay on the host.
/// </summary>
public sealed record CapacityResponse
{
    public const string TypeName = "capacity";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string Pool { get; init; }

    /// <summary>Null = unlimited.</summary>
    public required long? QuotaBytes { get; init; }

    public required long UsedVirtualBytes { get; init; }

    public required long AllocatableBytes { get; init; }
}

/// <summary>
/// One holder of a shared volume: a VM with a live holder lease (<c>&lt;name&gt;@&lt;vmId&gt;.lease</c>), on any host.
/// <see cref="Pinned"/>: its VM is Saved, so the lease never expires on its own (<see cref="ExpiresUtc"/> is a sentinel).
/// </summary>
public sealed record VolumeHolder(Guid VmId, string VmName, string HostName, DateTimeOffset ExpiresUtc, bool Pinned);

/// <summary>
/// One volume in a <see cref="VolumeListResponse"/>. Lease fields come from the lease file on the shared volume (so they
/// cover every host) and are all null without a lease (for a shared volume they describe the exclusive lease, normally
/// absent; its holders are in <see cref="Holders"/>). <see cref="Attached"/> = an unexpired lease exists.
/// </summary>
public sealed record VolumeListEntry
{
    public required string Name { get; init; }

    /// <summary>Null if Hyper-V couldn't read it.</summary>
    public required long? VirtualSizeBytes { get; init; }

    public required Guid? LeaseOwnerVmId { get; init; }

    public required string? LeaseOwnerVmName { get; init; }

    public required string? LeaseOwnerHostName { get; init; }

    public required DateTimeOffset? LeaseExpiresUtc { get; init; }

    /// <summary>
    /// The lease is pinned: its VM is Saved (or was being saved at a host shutdown), so it never expires on its own
    /// (<see cref="LeaseExpiresUtc"/> is a far-future sentinel). Freed when the VM is resumed or turned off, or by an
    /// administrator. False without a lease.
    /// </summary>
    public bool LeasePinned { get; init; }

    /// <summary>When the lease was pinned; null when it isn't (or the pinning agent didn't record it).</summary>
    public DateTimeOffset? LeasePinnedUtc { get; init; }

    /// <summary>An unexpired lease exists: the exclusive lease, or (shared volume) any holder lease; any VM, any host.</summary>
    public required bool Attached { get; init; }

    /// <summary>The volume is shared (multi-node raw block; its kind is fixed at create). Omitted when false.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Shared { get; init; }

    /// <summary>A shared volume's VMs with an unexpired holder lease (any host); null (omitted) for an exclusive volume.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<VolumeHolder>? Holders { get; init; }


    /// <summary>A Hyper-V checkpoint has chained this volume (attached through an <c>.avhdx</c>, or a child file exists).</summary>
    public required bool InCheckpointChain { get; init; }

    /// <summary>Checkpoint differencing files (<c>.avhdx</c>) in the pool folder that descend from this volume.</summary>
    public required int CheckpointChildCount { get; init; }
}

/// <summary>Reply to <see cref="ListVolumesRequest"/>. <see cref="NextToken"/> is null on the last page.</summary>
public sealed record VolumeListResponse
{
    public const string TypeName = "volumeList";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string Pool { get; init; }

    public required IReadOnlyList<VolumeListEntry> Volumes { get; init; }

    public required string? NextToken { get; init; }
}

/// <summary>
/// One volume of the caller's pool, with the caller's own placement read fresh from Hyper-V (CSI <c>NodeUnstage</c>,
/// <c>ValidateVolumeCapabilities</c>). Read-only. A missing volume is <see cref="ErrorCode.NotFound"/>.
/// </summary>
public sealed record GetVolumeRequest : IAuthenticatedRequest
{
    public const string TypeName = "getVolume";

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
/// Reply to <see cref="GetVolumeRequest"/>: the <see cref="VolumeListEntry"/> fields (lease fields from the lease file,
/// covering every host) plus where the volume is attached to the <b>caller</b>, from a live Hyper-V listing taken for
/// this request. <see cref="AttachedToCaller"/> false → the placement fields are null. <see cref="AttachedThroughChain"/>:
/// the caller has it through a checkpoint <c>.avhdx</c> (<see cref="AttachedFile"/>), which must never be detached.
/// <see cref="ControllerVmbusId"/> is null when attached but the controller's VMBus ID can't be read.
/// </summary>
public sealed record VolumeInfoResponse
{
    public const string TypeName = "volumeInfo";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string Pool { get; init; }

    public required string Name { get; init; }

    /// <summary>Null if Hyper-V couldn't read it.</summary>
    public required long? VirtualSizeBytes { get; init; }

    public required Guid? LeaseOwnerVmId { get; init; }

    public required string? LeaseOwnerVmName { get; init; }

    public required string? LeaseOwnerHostName { get; init; }

    public required DateTimeOffset? LeaseExpiresUtc { get; init; }

    /// <summary>
    /// The lease is pinned: its VM is Saved (or was being saved at a host shutdown), so it never expires on its own
    /// (<see cref="LeaseExpiresUtc"/> is a far-future sentinel). Freed when the VM is resumed or turned off, or by an
    /// administrator. False without a lease.
    /// </summary>
    public bool LeasePinned { get; init; }

    /// <summary>When the lease was pinned; null when it isn't (or the pinning agent didn't record it).</summary>
    public DateTimeOffset? LeasePinnedUtc { get; init; }

    /// <summary>An unexpired lease exists: the exclusive lease, or (shared volume) any holder lease; any VM, any host.</summary>
    public required bool Attached { get; init; }

    /// <summary>The volume is shared (multi-node raw block; its kind is fixed at create). Omitted when false.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Shared { get; init; }

    /// <summary>A shared volume's VMs with an unexpired holder lease (any host); null (omitted) for an exclusive volume.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<VolumeHolder>? Holders { get; init; }


    public required bool InCheckpointChain { get; init; }

    public required int CheckpointChildCount { get; init; }

    /// <summary>Hyper-V lists the volume on the calling VM right now (directly or through a checkpoint chain).</summary>
    public required bool AttachedToCaller { get; init; }

    public required bool AttachedThroughChain { get; init; }

    public required int? ControllerNumber { get; init; }

    public required int? ControllerLocation { get; init; }

    public required Guid? ControllerVmbusId { get; init; }

    /// <summary>
    /// The file name (no folder) of the file Hyper-V has attached to the caller (<c>&lt;name&gt;.vhdx</c>, or an
    /// <c>.avhdx</c> through a chain); null when not attached.
    /// </summary>
    public required string? AttachedFile { get; init; }

    /// <summary>
    /// The <c>.vhdx</c>'s virtual disk identifier (as on <see cref="VolumeAttachedResponse.VirtualDiskId"/>) when it is
    /// attached to the caller directly; null otherwise, or when Hyper-V couldn't read it. Always written.
    /// </summary>
    public string? VirtualDiskId { get; init; }
}
