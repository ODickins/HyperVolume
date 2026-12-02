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
/// Reply to <see cref="CapacityRequest"/>. CSV figures are for the volume holding the pool folder.
/// <see cref="AllocatableBytes"/> = min(quota remaining if a quota is set, csvFree − reserve), never below 0.
/// </summary>
public sealed record CapacityResponse
{
    public const string TypeName = "capacity";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string Pool { get; init; }

    public required long CsvTotalBytes { get; init; }

    public required long CsvFreeBytes { get; init; }

    public required long ReserveBytes { get; init; }

    /// <summary>Null = unlimited.</summary>
    public required long? QuotaBytes { get; init; }

    public required long UsedVirtualBytes { get; init; }

    public required long UsedFileBytes { get; init; }

    public required long AllocatableBytes { get; init; }
}

/// <summary>
/// One volume in a <see cref="VolumeListResponse"/>. Lease fields come from the lease file on the shared volume (so they
/// cover every host) and are all null without a lease. <see cref="Attached"/> = an unexpired lease exists.
/// </summary>
public sealed record VolumeListEntry
{
    public required string Name { get; init; }

    public required string Path { get; init; }

    /// <summary>Null if Hyper-V couldn't read it.</summary>
    public required long? VirtualSizeBytes { get; init; }

    public required long FileSizeBytes { get; init; }

    public required Guid? LeaseOwnerVmId { get; init; }

    public required string? LeaseOwnerVmName { get; init; }

    public required string? LeaseOwnerHostName { get; init; }

    public required DateTimeOffset? LeaseExpiresUtc { get; init; }

    public required bool Attached { get; init; }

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
