using System.Text.Json;

namespace HyperVolume.Protocol.Tests;

/// <summary>The union converters must also work through plain JsonSerializer calls, not just ProtocolCodec.</summary>
public class UnionConverterTests
{
    [Fact]
    public void AgentRequest_RoundTripsThroughJsonSerializer()
    {
        var json = JsonSerializer.Serialize(new AgentRequest(new HandshakeRequest()), ProtocolJsonContext.Default.AgentRequest);

        var back = JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.AgentRequest);

        Assert.Equal("""{"type":"handshake"}""", json);
        Assert.IsType<HandshakeRequest>(back.Value);
    }

    [Fact]
    public void AgentResponse_ErrorCase_RoundTripsThroughJsonSerializer()
    {
        var original = new ErrorResponse { Code = ErrorCode.InternalError, Message = "boom" };

        var json = JsonSerializer.Serialize(new AgentResponse(original), ProtocolJsonContext.Default.AgentResponse);
        var back = JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.AgentResponse);

        Assert.Equal(original, Assert.IsType<ErrorResponse>(back.Value));
    }

    [Fact]
    public void AgentRequest_UnknownType_ThrowsJsonException()
    {
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize("""{"type":"nope"}""", ProtocolJsonContext.Default.AgentRequest));
    }

    [Fact]
    public void AgentRequest_MissingType_ThrowsJsonException()
    {
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize("{}", ProtocolJsonContext.Default.AgentRequest));
    }

    [Fact]
    public void EmptyUnion_ThrowsOnSerialise()
    {
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Serialize(default(AgentResponse), ProtocolJsonContext.Default.AgentResponse));
    }
}
