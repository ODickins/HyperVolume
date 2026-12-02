using System.Text;
using System.Text.Json;

namespace HyperVolume.Protocol.Tests;

public class ProtocolCodecTests
{
    private static readonly Guid VmId = Guid.Parse("8f2b6c1e-3a4d-4e5f-9a0b-1c2d3e4f5a6b");

    private static HandshakeResponse SampleHandshake() => new()
    {
        AgentVersion = "0.1.0",
        HostName = "HV01",
        HostFqdn = "hv01.example.local",
        CallerVmId = VmId,
        VhdRoot = @"C:\ClusterStorage\Volume1\hypervolume",
        VhdRootAvailable = true,
        AttachedDisks = [new AttachedDisk(@"C:\ClusterStorage\Volume1\hypervolume\pvc-1.vhdx", 0, 3)],
    };

    private static string Utf8(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    [Fact]
    public void HandshakeRequest_EncodesWithTypeOnly()
    {
        var json = Utf8(ProtocolCodec.Encode(new AgentRequest(new HandshakeRequest())));

        Assert.Equal("""{"type":"handshake"}""", json);
    }

    [Fact]
    public void HandshakeRequest_Decodes()
    {
        var result = ProtocolCodec.DecodeRequest("""{"type":"handshake"}"""u8);

        var request = Assert.IsType<AgentRequest>(result.Value);
        Assert.IsType<HandshakeRequest>(request.Value);
    }

    [Fact]
    public void HandshakeRequest_IgnoresUnknownProperties()
    {
        var result = ProtocolCodec.DecodeRequest("""{"type":"handshake","vmId":"00000000-0000-0000-0000-000000000001"}"""u8);

        Assert.IsType<AgentRequest>(result.Value);
    }

    [Fact]
    public void HandshakeResponse_EncodesAllFieldsWithTypeFirst()
    {
        var json = Utf8(ProtocolCodec.Encode(new AgentResponse(SampleHandshake())));

        Assert.Equal(
            """{"type":"handshake","protocolVersion":1,"agentVersion":"0.1.0","hostName":"HV01","hostFqdn":"hv01.example.local","callerVmId":"8f2b6c1e-3a4d-4e5f-9a0b-1c2d3e4f5a6b","vhdRoot":"C:\\ClusterStorage\\Volume1\\hypervolume","vhdRootAvailable":true,"attachedDisks":[{"path":"C:\\ClusterStorage\\Volume1\\hypervolume\\pvc-1.vhdx","controllerNumber":0,"controllerLocation":3}]}""",
            json);
    }

    [Fact]
    public void HandshakeResponse_RoundTrips()
    {
        var original = SampleHandshake();

        var decoded = ProtocolCodec.DecodeResponse(ProtocolCodec.Encode(new AgentResponse(original)));

        var response = Assert.IsType<AgentResponse>(decoded.Value);
        var handshake = Assert.IsType<HandshakeResponse>(response.Value);
        Assert.Equal(original.ProtocolVersion, handshake.ProtocolVersion);
        Assert.Equal(original.AgentVersion, handshake.AgentVersion);
        Assert.Equal(original.HostName, handshake.HostName);
        Assert.Equal(original.HostFqdn, handshake.HostFqdn);
        Assert.Equal(original.CallerVmId, handshake.CallerVmId);
        Assert.Equal(original.VhdRoot, handshake.VhdRoot);
        Assert.Equal(original.VhdRootAvailable, handshake.VhdRootAvailable);
        Assert.Equal(original.AttachedDisks, handshake.AttachedDisks);
    }

    [Fact]
    public void HandshakeResponse_NullVhdRootAndNoDisks_Encodes()
    {
        var response = SampleHandshake() with { VhdRoot = null, VhdRootAvailable = false, AttachedDisks = [] };

        using var doc = JsonDocument.Parse(ProtocolCodec.Encode(new AgentResponse(response)));

        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("vhdRoot").ValueKind);
        Assert.False(doc.RootElement.GetProperty("vhdRootAvailable").GetBoolean());
        Assert.Equal(0, doc.RootElement.GetProperty("attachedDisks").GetArrayLength());
    }

    [Fact]
    public void ErrorResponse_EncodesCodeAsString()
    {
        var error = new ErrorResponse { Code = ErrorCode.UnknownType, Message = "nope" };

        var json = Utf8(ProtocolCodec.Encode(new AgentResponse(error)));

        Assert.Equal("""{"type":"error","protocolVersion":1,"code":"unknownType","message":"nope"}""", json);
    }

    [Theory]
    [InlineData(ErrorCode.InvalidJson, "invalidJson")]
    [InlineData(ErrorCode.MissingType, "missingType")]
    [InlineData(ErrorCode.UnknownType, "unknownType")]
    [InlineData(ErrorCode.InvalidMessage, "invalidMessage")]
    [InlineData(ErrorCode.MessageTooLarge, "messageTooLarge")]
    [InlineData(ErrorCode.InternalError, "internalError")]
    [InlineData(ErrorCode.VhdRootUnavailable, "vhdRootUnavailable")]
    public void ErrorResponse_RoundTripsEveryCode(ErrorCode code, string wireName)
    {
        var bytes = ProtocolCodec.Encode(new AgentResponse(new ErrorResponse { Code = code, Message = "m" }));
        using var doc = JsonDocument.Parse(bytes);
        Assert.Equal(wireName, doc.RootElement.GetProperty("code").GetString());

        var response = Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(bytes).Value);
        var error = Assert.IsType<ErrorResponse>(response.Value);
        Assert.Equal(code, error.Code);
        Assert.Equal(1, error.ProtocolVersion);
    }

    [Fact]
    public void UnknownRequestType_IsUnknownTypeError()
    {
        var result = ProtocolCodec.DecodeRequest("""{"type":"formatDisk"}"""u8);

        var error = Assert.IsType<ProtocolError>(result.Value);
        Assert.Equal(ErrorCode.UnknownType, error.Code);
        Assert.Contains("formatDisk", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownRequestType_LongNameIsTruncatedInMessage()
    {
        var type = new string('x', 1000);

        var result = ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes($$"""{"type":"{{type}}"}"""));

        var error = Assert.IsType<ProtocolError>(result.Value);
        Assert.True(error.Message.Length < 200);
    }

    [Theory]
    [InlineData("{\"type\":\"handshake\"")]
    [InlineData("not json")]
    [InlineData("""{"type":"handshake"} {"type":"handshake"}""")]
    [InlineData("")]
    public void MalformedJson_IsInvalidJsonError(string line)
    {
        var result = ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes(line));

        Assert.Equal(ErrorCode.InvalidJson, Assert.IsType<ProtocolError>(result.Value).Code);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"type":5}""")]
    [InlineData("""{"Type":"handshake"}""")]
    public void MissingOrNonStringType_IsMissingTypeError(string line)
    {
        var result = ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes(line));

        Assert.Equal(ErrorCode.MissingType, Assert.IsType<ProtocolError>(result.Value).Code);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"handshake\"")]
    [InlineData("42")]
    public void NonObject_IsInvalidMessageError(string line)
    {
        var result = ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes(line));

        Assert.Equal(ErrorCode.InvalidMessage, Assert.IsType<ProtocolError>(result.Value).Code);
    }

    [Fact]
    public void ExcessiveNesting_IsInvalidJsonError()
    {
        var line = """{"type":"handshake","x":""" + new string('[', 100) + new string(']', 100) + "}";

        var result = ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes(line));

        Assert.Equal(ErrorCode.InvalidJson, Assert.IsType<ProtocolError>(result.Value).Code);
    }

    [Fact]
    public void HandshakeResponse_MissingRequiredField_IsInvalidMessage()
    {
        var result = ProtocolCodec.DecodeResponse("""{"type":"handshake","protocolVersion":1}"""u8);

        Assert.Equal(ErrorCode.InvalidMessage, Assert.IsType<ProtocolError>(result.Value).Code);
    }

    [Fact]
    public void UnknownResponseType_IsUnknownTypeError()
    {
        var result = ProtocolCodec.DecodeResponse("""{"type":"mystery","protocolVersion":1}"""u8);

        Assert.Equal(ErrorCode.UnknownType, Assert.IsType<ProtocolError>(result.Value).Code);
    }
}
