using System.Text;
using System.Text.Json;

namespace HyperVolume.Protocol.Tests;

public class VolumeMessageTests
{
    private static string Utf8(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    public static TheoryData<string, AgentRequest> Requests => new()
    {
        { """{"type":"createVolume","name":"pvc-a","sizeBytes":1073741824}""", new CreateVolumeRequest { Name = "pvc-a", SizeBytes = 1073741824 } },
        { """{"type":"attachVolume","name":"pvc-a"}""", new AttachVolumeRequest { Name = "pvc-a" } },
        { """{"type":"detachVolume","name":"pvc-a"}""", new DetachVolumeRequest { Name = "pvc-a" } },
        { """{"type":"resizeVolume","name":"pvc-a","sizeBytes":2147483648}""", new ResizeVolumeRequest { Name = "pvc-a", SizeBytes = 2147483648 } },
        { """{"type":"deleteVolume","name":"pvc-a"}""", new DeleteVolumeRequest { Name = "pvc-a" } },
    };

    [Theory]
    [MemberData(nameof(Requests))]
    public void Request_EncodesExactly_AndRoundTrips(string json, AgentRequest request)
    {
        Assert.Equal(json, Utf8(ProtocolCodec.Encode(request)));

        var decoded = Assert.IsType<AgentRequest>(ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes(json)).Value);
        Assert.Equal(request.Value, decoded.Value);
    }

    public static TheoryData<string, AgentRequest> RequestsWithStorageId => new()
    {
        { """{"type":"createVolume","name":"pvc-a","sizeBytes":1073741824,"expectedStorageId":"6f1d2c3b-4a59-4e68-9f7a-8b9c0d1e2f3a"}""", new CreateVolumeRequest { Name = "pvc-a", SizeBytes = 1073741824, ExpectedStorageId = StorageId } },
        { """{"type":"attachVolume","name":"pvc-a","expectedStorageId":"6f1d2c3b-4a59-4e68-9f7a-8b9c0d1e2f3a"}""", new AttachVolumeRequest { Name = "pvc-a", ExpectedStorageId = StorageId } },
        { """{"type":"detachVolume","name":"pvc-a","expectedStorageId":"6f1d2c3b-4a59-4e68-9f7a-8b9c0d1e2f3a"}""", new DetachVolumeRequest { Name = "pvc-a", ExpectedStorageId = StorageId } },
        { """{"type":"resizeVolume","name":"pvc-a","sizeBytes":2147483648,"expectedStorageId":"6f1d2c3b-4a59-4e68-9f7a-8b9c0d1e2f3a"}""", new ResizeVolumeRequest { Name = "pvc-a", SizeBytes = 2147483648, ExpectedStorageId = StorageId } },
        { """{"type":"deleteVolume","name":"pvc-a","expectedStorageId":"6f1d2c3b-4a59-4e68-9f7a-8b9c0d1e2f3a"}""", new DeleteVolumeRequest { Name = "pvc-a", ExpectedStorageId = StorageId } },
    };

    private const string StorageId = "6f1d2c3b-4a59-4e68-9f7a-8b9c0d1e2f3a";

    [Theory]
    [MemberData(nameof(RequestsWithStorageId))]
    public void Request_WithExpectedStorageId_EncodesExactly_AndRoundTrips(string json, AgentRequest request)
    {
        Assert.Equal(json, Utf8(ProtocolCodec.Encode(request)));

        var decoded = Assert.IsType<AgentRequest>(ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes(json)).Value);
        Assert.Equal(request.Value, decoded.Value);
    }

    [Theory]
    [InlineData("""{"type":"attachVolume","name":"pvc-a"}""")]
    [InlineData("""{"type":"attachVolume","name":"pvc-a","expectedStorageId":null}""")]
    public void Request_AbsentOrNullExpectedStorageId_DecodesAsNull(string json)
    {
        var decoded = Assert.IsType<AgentRequest>(ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes(json)).Value);
        Assert.Null(Assert.IsType<AttachVolumeRequest>(decoded.Value).ExpectedStorageId);
    }

    [Fact]
    public void Request_ExpectedStorageIdIsKeptVerbatim_TheAgentValidatesIt()
    {
        var decoded = Assert.IsType<AgentRequest>(ProtocolCodec.DecodeRequest("""{"type":"deleteVolume","name":"pvc-a","expectedStorageId":"not-a-uuid"}"""u8).Value);
        Assert.Equal("not-a-uuid", Assert.IsType<DeleteVolumeRequest>(decoded.Value).ExpectedStorageId);
    }

    [Theory]
    [InlineData("""{"type":"attachVolume","name":"pvc-a","expectedStorageId":42}""")]
    [InlineData("""{"type":"createVolume","name":"pvc-a","sizeBytes":5,"expectedStorageId":{}}""")]
    public void Request_NonStringExpectedStorageId_IsInvalidMessage(string json)
    {
        var error = Assert.IsType<ProtocolError>(ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes(json)).Value);
        Assert.Equal(ErrorCode.InvalidMessage, error.Code);
    }

    [Fact]
    public void StorageIdMismatch_ErrorCode_Encodes()
    {
        var json = Utf8(ProtocolCodec.Encode(new AgentResponse(new ErrorResponse { Code = ErrorCode.StorageIdMismatch, Message = "m" })));
        Assert.Equal("""{"type":"error","protocolVersion":1,"code":"storageIdMismatch","message":"m"}""", json);
    }

    [Theory]
    [InlineData("""{"type":"createVolume","name":"pvc-a"}""")]
    [InlineData("""{"type":"createVolume","sizeBytes":5}""")]
    [InlineData("""{"type":"attachVolume"}""")]
    [InlineData("""{"type":"resizeVolume","name":"pvc-a","sizeBytes":"big"}""")]
    [InlineData("""{"type":"deleteVolume","name":null}""")]
    public void Request_MissingOrBadField_IsInvalidMessage(string json)
    {
        var error = Assert.IsType<ProtocolError>(ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes(json)).Value);
        Assert.Equal(ErrorCode.InvalidMessage, error.Code);
    }

    [Fact]
    public void Request_VmIdFieldIsIgnored_NeverPartOfTheMessage()
    {
        var decoded = Assert.IsType<AgentRequest>(ProtocolCodec.DecodeRequest(
            """{"type":"attachVolume","name":"pvc-a","vmId":"8f2b6c1e-3a4d-4e5f-9a0b-1c2d3e4f5a6b"}"""u8).Value);

        Assert.Equal(new AttachVolumeRequest { Name = "pvc-a" }, decoded.Value);
    }

    [Fact]
    public void VolumeResponse_OmitsTheFlagThatDoesntApply()
    {
        var created = Utf8(ProtocolCodec.Encode(new AgentResponse(new VolumeResponse
        {
            Pool = "_default", Name = "pvc-a", Path = "/r/_default/pvc-a.vhdx", SizeBytes = 3145728, Created = true,
        })));

        Assert.Equal(
            """{"type":"volume","protocolVersion":1,"pool":"_default","name":"pvc-a","path":"/r/_default/pvc-a.vhdx","sizeBytes":3145728,"created":true}""",
            created);
    }

    [Fact]
    public void VolumeAttachedResponse_EncodesTheGuestLookupFields()
    {
        var json = Utf8(ProtocolCodec.Encode(new AgentResponse(new VolumeAttachedResponse
        {
            Pool = "_default", Name = "pvc-test-1", Path = "/r/_default/pvc-test-1.vhdx", ControllerNumber = 0, ControllerLocation = 2,
            ControllerVmbusId = Guid.Parse("{39163581-238B-4DDC-BFF0-8769639443FE}"), VirtualSizeBytes = 1073741824, AlreadyAttached = false,
            VirtualDiskId = "7c9e6679-7425-40de-944b-e07fc1f90ae7",
        })));

        Assert.Equal(
            """{"type":"volumeAttached","protocolVersion":1,"pool":"_default","name":"pvc-test-1","path":"/r/_default/pvc-test-1.vhdx","controllerNumber":0,"controllerLocation":2,"controllerVmbusId":"39163581-238b-4ddc-bff0-8769639443fe","virtualSizeBytes":1073741824,"alreadyAttached":false,"virtualDiskId":"7c9e6679-7425-40de-944b-e07fc1f90ae7"}""",
            json);
    }

    [Fact]
    public void VolumeAttachedResponse_WithoutADiskId_WritesNull_AndDecodesWithoutTheField()
    {
        var json = Utf8(ProtocolCodec.Encode(new AgentResponse(new VolumeAttachedResponse
        {
            Pool = "p", Name = "pvc-a", Path = "x", ControllerNumber = 0, ControllerLocation = 1,
            ControllerVmbusId = Guid.Parse("39163581-238b-4ddc-bff0-8769639443fe"), VirtualSizeBytes = 1, AlreadyAttached = false,
        })));
        Assert.EndsWith("\"alreadyAttached\":false,\"virtualDiskId\":null}", json, StringComparison.Ordinal);

        var decoded = Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(Encoding.UTF8.GetBytes(json.Replace(",\"virtualDiskId\":null", "", StringComparison.Ordinal))).Value);
        Assert.Null(Assert.IsType<VolumeAttachedResponse>(decoded.Value).VirtualDiskId);
    }

    [Fact]
    public void ControllerUnresolved_ErrorCode_Encodes()
    {
        var json = Utf8(ProtocolCodec.Encode(new AgentResponse(new ErrorResponse { Code = ErrorCode.ControllerUnresolved, Message = "m" })));

        Assert.Contains("\"code\":\"controllerUnresolved\"", json, StringComparison.Ordinal);
    }

    public static TheoryData<AgentResponse> Responses => new()
    {
        new AgentResponse(new VolumeResponse { Pool = "p", Name = "pvc-a", Path = "x", SizeBytes = 1, Resized = false }),
        new AgentResponse(new VolumeAttachedResponse
        {
            Pool = "p", Name = "pvc-a", Path = "x", ControllerNumber = 0, ControllerLocation = 3,
            ControllerVmbusId = Guid.Parse("39163581-238b-4ddc-bff0-8769639443fe"), VirtualSizeBytes = 1, AlreadyAttached = true,
            VirtualDiskId = "7c9e6679-7425-40de-944b-e07fc1f90ae7",
        }),
        new AgentResponse(new VolumeDetachedResponse { Pool = "p", Name = "pvc-a", WasAttached = true }),
        new AgentResponse(new VolumeDeletedResponse { Pool = "p", Name = "pvc-a", Deleted = false }),
    };

    [Theory]
    [MemberData(nameof(Responses))]
    public void Response_RoundTrips_WithVersion(AgentResponse response)
    {
        var bytes = ProtocolCodec.Encode(response);
        using var doc = JsonDocument.Parse(bytes);
        Assert.Equal(ProtocolInfo.Version, doc.RootElement.GetProperty("protocolVersion").GetInt32());

        var decoded = Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(bytes).Value);
        Assert.Equal(response.Value, decoded.Value);
    }
}
