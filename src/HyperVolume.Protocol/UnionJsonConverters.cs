using System.Text.Json;
using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

/// <summary>Writes the active case of <see cref="AgentRequest"/>; reads it back by the <c>type</c> discriminator.</summary>
public sealed class AgentRequestJsonConverter : JsonConverter<AgentRequest>
{
    public override AgentRequest Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var root = JsonElement.ParseValue(ref reader);
        if (ProtocolCodec.ReadType(root, out var type) is { } readError)
        {
            throw new JsonException(readError.Message);
        }

        return ProtocolCodec.DecodeRequest(root, type!) switch
        {
            AgentRequest request => request,
            ProtocolError error => throw new JsonException(error.Message),
        };
    }

    public override void Write(Utf8JsonWriter writer, AgentRequest value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case HandshakeRequest handshake:
                JsonSerializer.Serialize(writer, handshake, ProtocolJsonContext.Default.HandshakeRequest);
                break;
            default:
                throw new JsonException("Cannot serialise an empty AgentRequest.");
        }
    }
}

/// <summary>Writes the active case of <see cref="AgentResponse"/>; reads it back by the <c>type</c> discriminator.</summary>
public sealed class AgentResponseJsonConverter : JsonConverter<AgentResponse>
{
    public override AgentResponse Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var root = JsonElement.ParseValue(ref reader);
        if (ProtocolCodec.ReadType(root, out var type) is { } readError)
        {
            throw new JsonException(readError.Message);
        }

        return ProtocolCodec.DecodeResponse(root, type!) switch
        {
            AgentResponse response => response,
            ProtocolError error => throw new JsonException(error.Message),
        };
    }

    public override void Write(Utf8JsonWriter writer, AgentResponse value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case HandshakeResponse handshake:
                JsonSerializer.Serialize(writer, handshake, ProtocolJsonContext.Default.HandshakeResponse);
                break;
            case HandshakeRefusedResponse refused:
                JsonSerializer.Serialize(writer, refused, ProtocolJsonContext.Default.HandshakeRefusedResponse);
                break;
            case ErrorResponse error:
                JsonSerializer.Serialize(writer, error, ProtocolJsonContext.Default.ErrorResponse);
                break;
            default:
                throw new JsonException("Cannot serialise an empty AgentResponse.");
        }
    }
}
