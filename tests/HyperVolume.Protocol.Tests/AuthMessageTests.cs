using System.Text;

namespace HyperVolume.Protocol.Tests;

public class AuthMessageTests
{
    private static string Utf8(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    [Fact]
    public void Ping_EncodesWithTypeOnly_AndDecodes()
    {
        Assert.Equal("""{"type":"ping"}""", Utf8(ProtocolCodec.Encode(new AgentRequest(new PingRequest()))));
        Assert.IsType<PingRequest>(Assert.IsType<AgentRequest>(ProtocolCodec.DecodeRequest("""{"type":"ping","authKey":"ignored"}"""u8).Value).Value);
    }

    [Fact]
    public void Pong_EncodesVersionsAndAuthRequired_AndRoundTrips()
    {
        var json = ProtocolCodec.Encode(new AgentResponse(new PongResponse { AgentVersion = "0.1.0" }));

        Assert.Equal("""{"type":"pong","protocolVersion":1,"agentVersion":"0.1.0","authRequired":true}""", Utf8(json));
        Assert.IsType<PongResponse>(Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(json).Value).Value);
    }

    [Theory]
    [InlineData(UnauthorizedReason.MissingKey, "missingKey")]
    [InlineData(UnauthorizedReason.InvalidKey, "invalidKey")]
    [InlineData(UnauthorizedReason.RateLimited, "rateLimited")]
    public void Unauthorized_Encodes(UnauthorizedReason reason, string wire)
    {
        var json = Utf8(ProtocolCodec.Encode(new AgentResponse(new UnauthorizedResponse { Reason = reason, Message = "m" })));

        Assert.Equal($$"""{"type":"unauthorized","protocolVersion":1,"reason":"{{wire}}","message":"m"}""", json);
    }

    [Theory]
    [InlineData(UnauthorizedReason.MissingKey, "missingKey")]
    [InlineData(UnauthorizedReason.InvalidKey, "invalidKey")]
    public void RateLimited_CarriesTheCause_AndRoundTrips(UnauthorizedReason cause, string wire)
    {
        // R2-008: an additive, optional field.
        var json = ProtocolCodec.Encode(new AgentResponse(new UnauthorizedResponse { Reason = UnauthorizedReason.RateLimited, Message = "m", Cause = cause }));

        Assert.Equal($$"""{"type":"unauthorized","protocolVersion":1,"reason":"rateLimited","message":"m","cause":"{{wire}}"}""", Utf8(json));
        var decoded = Assert.IsType<UnauthorizedResponse>(Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(json).Value).Value);
        Assert.Equal(cause, decoded.Cause);
        Assert.Null(Assert.IsType<UnauthorizedResponse>(Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(
            """{"type":"unauthorized","protocolVersion":1,"reason":"invalidKey","message":"m"}"""u8).Value).Value).Cause);
    }

    [Fact]
    public void AuthKey_IsATopLevelString_OmittedWhenNull()
    {
        var withKey = Utf8(ProtocolCodec.Encode(new AgentRequest(new CreateVolumeRequest { Name = "pvc-a", SizeBytes = 1, AuthKey = new AuthKey("k-1") })));

        Assert.Equal("""{"type":"createVolume","authKey":"k-1","name":"pvc-a","sizeBytes":1}""", withKey);
        var decoded = Assert.IsType<CreateVolumeRequest>(Assert.IsType<AgentRequest>(ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes(withKey)).Value).Value);
        Assert.Equal("k-1", decoded.AuthKey!.Value);
        Assert.Equal("""{"type":"capacity"}""", Utf8(ProtocolCodec.Encode(new AgentRequest(new CapacityRequest()))));
    }

    [Fact]
    public void NonStringAuthKey_IsInvalidMessage()
    {
        var error = Assert.IsType<ProtocolError>(ProtocolCodec.DecodeRequest("""{"type":"handshake","authKey":42}"""u8).Value);

        Assert.Equal(ErrorCode.InvalidMessage, error.Code);
    }

    [Fact]
    public void PoolKeyUnavailable_HasItsWireName()
    {
        var json = Utf8(ProtocolCodec.Encode(new AgentResponse(new ErrorResponse { Code = ErrorCode.PoolKeyUnavailable, Message = "m" })));

        Assert.Contains("\"code\":\"poolKeyUnavailable\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void AuthKey_ToString_IsRedacted()
    {
        Assert.DoesNotContain("s3cret", new AuthKey("s3cret").ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", new ListVolumesRequest { AuthKey = new AuthKey("s3cret") }.ToString(), StringComparison.Ordinal);
    }
}
