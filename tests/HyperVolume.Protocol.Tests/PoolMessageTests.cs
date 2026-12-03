using System.Text;
using System.Text.Json;

namespace HyperVolume.Protocol.Tests;

public class PoolMessageTests
{
    private static string Utf8(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    private static AgentRequest DecodeRequest(string json) =>
        Assert.IsType<AgentRequest>(ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes(json)).Value);

    [Fact]
    public void CapacityRequest_RoundTrips()
    {
        Assert.Equal("""{"type":"capacity"}""", Utf8(ProtocolCodec.Encode(new AgentRequest(new CapacityRequest()))));
        Assert.IsType<CapacityRequest>(DecodeRequest("""{"type":"capacity"}""").Value);
    }

    [Fact]
    public void ListVolumesRequest_FieldsAreOptional()
    {
        Assert.Equal(new ListVolumesRequest(), DecodeRequest("""{"type":"listVolumes"}""").Value);
        Assert.Equal(new ListVolumesRequest { MaxEntries = 10, StartingToken = "abc" },
            DecodeRequest("""{"type":"listVolumes","maxEntries":10,"startingToken":"abc"}""").Value);
        Assert.Equal(ErrorCode.InvalidMessage, Assert.IsType<ProtocolError>(
            ProtocolCodec.DecodeRequest("""{"type":"listVolumes","maxEntries":"lots"}"""u8).Value).Code);
    }

    [Fact]
    public void CapacityResponse_EncodesExactly_AndRoundTrips()
    {
        var response = new CapacityResponse
        {
            Pool = "_default", CsvTotalBytes = 1000, CsvFreeBytes = 500, ReserveBytes = 100,
            QuotaBytes = null, UsedVirtualBytes = 300, UsedFileBytes = 30, AllocatableBytes = 400,
        };

        var bytes = ProtocolCodec.Encode(new AgentResponse(response));

        Assert.Equal(
            """{"type":"capacity","protocolVersion":1,"pool":"_default","csvTotalBytes":1000,"csvFreeBytes":500,"reserveBytes":100,"quotaBytes":null,"usedVirtualBytes":300,"usedFileBytes":30,"allocatableBytes":400}""",
            Utf8(bytes));
        Assert.Equal(response, Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(bytes).Value).Value);
    }

    [Fact]
    public void VolumeListResponse_EncodesExactly_AndRoundTrips()
    {
        var response = new VolumeListResponse
        {
            Pool = "p",
            Volumes =
            [
                new VolumeListEntry
                {
                    Name = "pvc-a", Path = "/r/p/pvc-a.vhdx", VirtualSizeBytes = 1073741824, FileSizeBytes = 4194304,
                    LeaseOwnerVmId = Guid.Parse("9fb76e3e-96b6-475b-b29f-fc92db5d87a1"), LeaseOwnerVmName = "K3S", LeaseOwnerHostName = "HV01",
                    LeaseExpiresUtc = new DateTimeOffset(2026, 12, 2, 12, 2, 0, TimeSpan.Zero), Attached = true,
                    InCheckpointChain = true, CheckpointChildCount = 2,
                },
                new VolumeListEntry
                {
                    Name = "pvc-b", Path = "/r/p/pvc-b.vhdx", VirtualSizeBytes = null, FileSizeBytes = 0,
                    LeaseOwnerVmId = null, LeaseOwnerVmName = null, LeaseOwnerHostName = null, LeaseExpiresUtc = null, Attached = false,
                    InCheckpointChain = false, CheckpointChildCount = 0,
                },
            ],
            NextToken = "YWZ0ZXI6cHZjLWI",
        };

        var bytes = ProtocolCodec.Encode(new AgentResponse(response));

        Assert.Equal(
            """{"type":"volumeList","protocolVersion":1,"pool":"p","volumes":[{"name":"pvc-a","path":"/r/p/pvc-a.vhdx","virtualSizeBytes":1073741824,"fileSizeBytes":4194304,"leaseOwnerVmId":"9fb76e3e-96b6-475b-b29f-fc92db5d87a1","leaseOwnerVmName":"K3S","leaseOwnerHostName":"HV01","leaseExpiresUtc":"2026-12-02T12:02:00+00:00","attached":true,"inCheckpointChain":true,"checkpointChildCount":2},{"name":"pvc-b","path":"/r/p/pvc-b.vhdx","virtualSizeBytes":null,"fileSizeBytes":0,"leaseOwnerVmId":null,"leaseOwnerVmName":null,"leaseOwnerHostName":null,"leaseExpiresUtc":null,"attached":false,"inCheckpointChain":false,"checkpointChildCount":0}],"nextToken":"YWZ0ZXI6cHZjLWI"}""",
            Utf8(bytes));
        var decoded = Assert.IsType<VolumeListResponse>(Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(bytes).Value).Value);
        Assert.Equal(response.Volumes, decoded.Volumes);
        Assert.Equal(response.NextToken, decoded.NextToken);
    }

    [Fact]
    public void VolumeListResponse_LastPage_HasNullNextToken()
    {
        using var doc = JsonDocument.Parse(ProtocolCodec.Encode(new AgentResponse(new VolumeListResponse { Pool = "p", Volumes = [], NextToken = null })));

        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("nextToken").ValueKind);
    }

    [Theory]
    [InlineData(ErrorCode.InsufficientSpace, "insufficientSpace")]
    [InlineData(ErrorCode.InvalidToken, "invalidToken")]
    [InlineData(ErrorCode.QuotaExceeded, "quotaExceeded")]
    public void NewErrorCodes_Encode(ErrorCode code, string wire) =>
        Assert.Contains($"\"code\":\"{wire}\"", Utf8(ProtocolCodec.Encode(new AgentResponse(new ErrorResponse { Code = code, Message = "m" }))), StringComparison.Ordinal);

    [Fact]
    public void HandshakeResponse_SlotFields_Encode()
    {
        var response = new HandshakeResponse
        {
            AgentVersion = "0.1.0", HostName = "HV01", HostFqdn = "hv01", CallerVmId = Guid.Empty, VhdRootAvailable = true,
            InventoryReady = true, AttachedDisks = [],
            ScsiControllerCount = 1, ScsiFreeSlots = 61, ManagedAttachedCount = 2, MaxManagedVolumes = 63,
        };

        using var doc = JsonDocument.Parse(ProtocolCodec.Encode(new AgentResponse(response)));

        Assert.Equal(1, doc.RootElement.GetProperty("scsiControllerCount").GetInt32());
        Assert.Equal(61, doc.RootElement.GetProperty("scsiFreeSlots").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("managedAttachedCount").GetInt32());
        Assert.Equal(63, doc.RootElement.GetProperty("maxManagedVolumes").GetInt32());
    }
}

public class GetVolumeMessageTests
{
    private static string Utf8(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    [Theory]
    [InlineData("""{"type":"getVolume","name":"pvc-a"}""", null)]
    [InlineData("""{"type":"getVolume","name":"pvc-a","expectedStorageId":"6f1d2c3b-4a59-4e68-9f7a-8b9c0d1e2f3a"}""", "6f1d2c3b-4a59-4e68-9f7a-8b9c0d1e2f3a")]
    public void GetVolumeRequest_EncodesExactly_AndRoundTrips(string json, string? expectedStorageId)
    {
        var request = new AgentRequest(new GetVolumeRequest { Name = "pvc-a", ExpectedStorageId = expectedStorageId });

        Assert.Equal(json, Utf8(ProtocolCodec.Encode(request)));
        var decoded = Assert.IsType<AgentRequest>(ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes(json)).Value);
        Assert.Equal(request.Value, decoded.Value);
    }

    [Fact]
    public void GetVolumeRequest_CarriesTheAuthKey()
    {
        var decoded = Assert.IsType<AgentRequest>(ProtocolCodec.DecodeRequest("""{"type":"getVolume","authKey":"k","name":"pvc-a"}"""u8).Value);
        var get = Assert.IsType<GetVolumeRequest>(decoded.Value);
        Assert.Equal("k", get.AuthKey?.Value);
        Assert.IsAssignableFrom<IAuthenticatedRequest>(get);
    }

    [Theory]
    [InlineData("""{"type":"getVolume"}""")]
    [InlineData("""{"type":"getVolume","name":null}""")]
    [InlineData("""{"type":"getVolume","name":"pvc-a","expectedStorageId":1}""")]
    public void GetVolumeRequest_MissingOrBadField_IsInvalidMessage(string json) =>
        Assert.Equal(ErrorCode.InvalidMessage, Assert.IsType<ProtocolError>(ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes(json)).Value).Code);

    [Fact]
    public void VolumeInfoResponse_AttachedToCaller_EncodesExactly_AndRoundTrips()
    {
        var response = new AgentResponse(new VolumeInfoResponse
        {
            Pool = "_default", Name = "pvc-a", Path = "/r/_default/pvc-a.vhdx", VirtualSizeBytes = 1073741824, FileSizeBytes = 4194304,
            LeaseOwnerVmId = Guid.Parse("9fb76e3e-96b6-475b-b29f-fc92db5d87a1"), LeaseOwnerVmName = "k8s-node-1", LeaseOwnerHostName = "HV01",
            LeaseExpiresUtc = new DateTimeOffset(2026, 12, 2, 12, 2, 0, TimeSpan.Zero), Attached = true, InCheckpointChain = false, CheckpointChildCount = 0,
            AttachedToCaller = true, AttachedThroughChain = false, ControllerNumber = 0, ControllerLocation = 2,
            ControllerVmbusId = Guid.Parse("39163581-238b-4ddc-bff0-8769639443fe"), AttachedPath = "/r/_default/pvc-a.vhdx",
            VirtualDiskId = "{0F1E2D3C-4B5A-4978-8695-A4B3C2D1E0F9}",
        });
        const string json = """{"type":"volumeInfo","protocolVersion":1,"pool":"_default","name":"pvc-a","path":"/r/_default/pvc-a.vhdx","virtualSizeBytes":1073741824,"fileSizeBytes":4194304,"leaseOwnerVmId":"9fb76e3e-96b6-475b-b29f-fc92db5d87a1","leaseOwnerVmName":"k8s-node-1","leaseOwnerHostName":"HV01","leaseExpiresUtc":"2026-12-02T12:02:00+00:00","attached":true,"inCheckpointChain":false,"checkpointChildCount":0,"attachedToCaller":true,"attachedThroughChain":false,"controllerNumber":0,"controllerLocation":2,"controllerVmbusId":"39163581-238b-4ddc-bff0-8769639443fe","attachedPath":"/r/_default/pvc-a.vhdx","virtualDiskId":"{0F1E2D3C-4B5A-4978-8695-A4B3C2D1E0F9}"}""";

        Assert.Equal(json, Utf8(ProtocolCodec.Encode(response)));
        var decoded = Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(Encoding.UTF8.GetBytes(json)).Value);
        Assert.Equal(response.Value, decoded.Value);
    }

    [Fact]
    public void VolumeInfoResponse_NotAttachedToCaller_HasNullPlacement()
    {
        var response = new AgentResponse(new VolumeInfoResponse
        {
            Pool = "p", Name = "pvc-a", Path = "x", VirtualSizeBytes = null, FileSizeBytes = 1,
            LeaseOwnerVmId = null, LeaseOwnerVmName = null, LeaseOwnerHostName = null, LeaseExpiresUtc = null, Attached = false,
            InCheckpointChain = false, CheckpointChildCount = 0, AttachedToCaller = false, AttachedThroughChain = false,
            ControllerNumber = null, ControllerLocation = null, ControllerVmbusId = null, AttachedPath = null,
        });
        var json = Utf8(ProtocolCodec.Encode(response));

        Assert.Contains("\"attachedToCaller\":false,\"attachedThroughChain\":false,\"controllerNumber\":null,\"controllerLocation\":null,\"controllerVmbusId\":null,\"attachedPath\":null,\"virtualDiskId\":null", json, StringComparison.Ordinal);
        Assert.Equal(response.Value, Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(Encoding.UTF8.GetBytes(json)).Value).Value);
    }

    [Fact]
    public void VolumeInfoResponse_MissingPlacementField_IsInvalidMessage() =>
        Assert.Equal(ErrorCode.InvalidMessage, Assert.IsType<ProtocolError>(ProtocolCodec.DecodeResponse(
            """{"type":"volumeInfo","protocolVersion":1,"pool":"p","name":"pvc-a","path":"x","virtualSizeBytes":null,"fileSizeBytes":1,"leaseOwnerVmId":null,"leaseOwnerVmName":null,"leaseOwnerHostName":null,"leaseExpiresUtc":null,"attached":false,"inCheckpointChain":false,"checkpointChildCount":0}"""u8).Value).Code);
}
