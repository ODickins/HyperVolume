using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

/// <summary>Reply to <see cref="CreateVolumeRequest"/> and <see cref="ResizeVolumeRequest"/>.</summary>
public sealed record VolumeResponse
{
    public const string TypeName = "volume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string Pool { get; init; }

    public required string Name { get; init; }

    public required string Path { get; init; }

    /// <summary>The volume's virtual size as the guest sees it.</summary>
    public required long SizeBytes { get; init; }

    /// <summary>True if this request created the VHDX; false if it already existed with this size.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Created { get; init; }

    /// <summary>True if this request grew the VHDX; false if it already had this size.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Resized { get; init; }
}

/// <summary>Reply to <see cref="AttachVolumeRequest"/>: where the disk sits on the calling VM. In the guest, LUN = <see cref="ControllerLocation"/>.</summary>
public sealed record VolumeAttachedResponse
{
    public const string TypeName = "volumeAttached";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string Pool { get; init; }

    public required string Name { get; init; }

    public required string Path { get; init; }

    public required long SizeBytes { get; init; }

    public required int ControllerNumber { get; init; }

    public required int ControllerLocation { get; init; }

    /// <summary>False if the disk was already attached to the caller.</summary>
    public required bool NewlyAttached { get; init; }
}

/// <summary>Reply to <see cref="DetachVolumeRequest"/>.</summary>
public sealed record VolumeDetachedResponse
{
    public const string TypeName = "volumeDetached";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string Pool { get; init; }

    public required string Name { get; init; }

    /// <summary>False if the disk wasn't attached to the caller (nothing to do).</summary>
    public required bool WasAttached { get; init; }
}

/// <summary>Reply to <see cref="DeleteVolumeRequest"/>.</summary>
public sealed record VolumeDeletedResponse
{
    public const string TypeName = "volumeDeleted";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string Pool { get; init; }

    public required string Name { get; init; }

    /// <summary>False if the volume didn't exist (already deleted).</summary>
    public required bool Deleted { get; init; }
}
