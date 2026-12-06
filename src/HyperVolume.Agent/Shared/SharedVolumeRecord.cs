using System.Text.Json;
using System.Text.Json.Serialization;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Shared;

/// <summary><c>volume.json</c>'s <c>kind</c>: an OCFS2 data volume or the pool's heartbeat volume.</summary>
public enum SharedRecordKind
{
    [JsonStringEnumMemberName("ocfs2")]
    Ocfs2,

    [JsonStringEnumMemberName("o2hb")]
    O2hb,
}

/// <summary><c>volume.json</c>'s <c>state</c>: written <c>creating</c> before the VHD Set is made, <c>ready</c> once it is.</summary>
public enum SharedRecordState
{
    [JsonStringEnumMemberName("creating")]
    Creating,

    [JsonStringEnumMemberName("ready")]
    Ready,
}

/// <summary>
/// The first-format claim (plan 07 D7): which VM may run the one mkfs this volume ever gets, under which generation,
/// until when. <see cref="Uuid"/> is the filesystem UUID the claimant recorded before mkfs (<c>renew {uuid}</c>);
/// <see cref="PreviousUuid"/> is the previous claim's, kept only when that claim expired or was abandoned after a
/// failed mkfs (its mkfs is then provably over, so a signature with that UUID may be wiped).
/// </summary>
public sealed record SharedClaim
{
    public required long Generation { get; init; }

    public required Guid VmId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Uuid { get; init; }

    public required DateTimeOffset RenewedUtc { get; init; }

    public required DateTimeOffset ExpiresUtc { get; init; }

    public bool Abandoned { get; init; }

    public bool AbandonedAfterFailedMkfs { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousUuid { get; init; }

    public bool IsExpired(DateTimeOffset now) => now >= ExpiresUtc;
}

/// <summary>
/// <c>VhdRoot\_shared\&lt;pool&gt;\&lt;name&gt;\volume.json</c> (plan 07 D3): what the agent knows about a shared volume
/// that Hyper-V can't always tell it (a set in use elsewhere): its size, members, slots and format state. Written only
/// under <c>volume.lock</c>, always as a temp file moved over the old one.
/// </summary>
public sealed record SharedVolumeRecord
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>Larger files are unreadable (never parsed).</summary>
    public const int MaxBytes = 64 * 1024;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public required string Pool { get; init; }

    public required string Name { get; init; }

    public required SharedRecordKind Kind { get; init; }

    public required long SizeBytes { get; init; }

    public string? VirtualDiskId { get; init; }

    /// <summary>The VHD Set's member file names (no folders): exactly one <c>disk_&lt;GUID&gt;.avhdx</c> once ready.</summary>
    public required IReadOnlyList<string> Members { get; init; }

    public required int Slots { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    public required string AgentVersion { get; init; }

    public required SharedRecordState State { get; init; }

    public bool Formatted { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FsUuid { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SharedClaim? Claim { get; init; }

    [JsonIgnore]
    public bool IsReady => State == SharedRecordState.Ready;
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true, RespectNullableAnnotations = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(SharedVolumeRecord))]
[JsonSerializable(typeof(SharedClusterRecord))]
internal sealed partial class SharedJsonContext : JsonSerializerContext;
