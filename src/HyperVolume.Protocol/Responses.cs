using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

/// <summary>A VHDX currently attached to the calling VM.</summary>
public sealed record AttachedDisk(string Path, int ControllerNumber, int ControllerLocation);

/// <summary>Reply to <see cref="HandshakeRequest"/>.</summary>
public sealed record HandshakeResponse
{
    public const string TypeName = "handshake";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string AgentVersion { get; init; }

    public required string HostName { get; init; }

    public required string HostFqdn { get; init; }

    /// <summary>The caller's VM ID as seen by the host on the socket. Never taken from the request.</summary>
    public required Guid CallerVmId { get; init; }

    /// <summary>Configured VHDX root folder, or null when not configured.</summary>
    public string? VhdRoot { get; init; }

    public required bool VhdRootAvailable { get; init; }

    public required IReadOnlyList<AttachedDisk> AttachedDisks { get; init; }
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
public union AgentResponse(HandshakeResponse, ErrorResponse);
