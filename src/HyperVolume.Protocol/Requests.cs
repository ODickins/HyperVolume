using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

/// <summary>Asks the agent to describe itself and the host as seen by the calling VM.</summary>
public sealed record HandshakeRequest
{
    public const string TypeName = "handshake";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;
}

/// <summary>
/// Creates an empty dynamic VHDX <c>&lt;name&gt;.vhdx</c> in the caller's pool. Idempotent: an existing volume of the
/// same size is a success, a different size is <see cref="ErrorCode.AlreadyExists"/>.
/// <see cref="SizeBytes"/> is rounded up to a whole MiB.
/// </summary>
public sealed record CreateVolumeRequest
{
    public const string TypeName = "createVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    public required string Name { get; init; }

    public required long SizeBytes { get; init; }
}

/// <summary>Hot-attaches a volume of the caller's pool to the calling VM (never to any other VM). Idempotent.</summary>
public sealed record AttachVolumeRequest
{
    public const string TypeName = "attachVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    public required string Name { get; init; }
}

/// <summary>Detaches a volume from the calling VM. Never deletes the VHDX. Idempotent.</summary>
public sealed record DetachVolumeRequest
{
    public const string TypeName = "detachVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    public required string Name { get; init; }
}

/// <summary>
/// Expands a volume of the caller's pool (never shrinks). Allowed while the volume is free or attached to the caller.
/// <see cref="SizeBytes"/> is rounded up to a whole MiB.
/// </summary>
public sealed record ResizeVolumeRequest
{
    public const string TypeName = "resizeVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    public required string Name { get; init; }

    public required long SizeBytes { get; init; }
}

/// <summary>
/// Permanently deletes a volume's VHDX from the caller's pool. Refused while the volume has a live lease or is
/// attached to any VM on this host; detach first. Idempotent: an already-deleted volume is a success.
/// </summary>
public sealed record DeleteVolumeRequest
{
    public const string TypeName = "deleteVolume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    public required string Name { get; init; }
}

/// <summary>Every request a guest can send to the agent.</summary>
[JsonConverter(typeof(AgentRequestJsonConverter))]
public union AgentRequest(
    HandshakeRequest,
    CreateVolumeRequest,
    AttachVolumeRequest,
    DetachVolumeRequest,
    ResizeVolumeRequest,
    DeleteVolumeRequest,
    CapacityRequest,
    ListVolumesRequest);
