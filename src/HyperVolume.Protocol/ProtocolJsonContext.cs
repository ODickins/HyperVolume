using System.Text.Json;
using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    UseStringEnumConverter = true,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(HandshakeRequest))]
[JsonSerializable(typeof(HandshakeResponse))]
[JsonSerializable(typeof(HandshakeRefusedResponse))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(AgentRequest))]
[JsonSerializable(typeof(AgentResponse))]
public sealed partial class ProtocolJsonContext : JsonSerializerContext;
