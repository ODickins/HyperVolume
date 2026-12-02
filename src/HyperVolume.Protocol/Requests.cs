using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

/// <summary>Asks the agent to describe itself and the host as seen by the calling VM.</summary>
public sealed record HandshakeRequest
{
    public const string TypeName = "handshake";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;
}

/// <summary>Every request a guest can send to the agent.</summary>
[JsonConverter(typeof(AgentRequestJsonConverter))]
public union AgentRequest(HandshakeRequest);
