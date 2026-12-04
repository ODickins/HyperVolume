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
        CallerVmId = VmId,
        InventoryReady = true,
        Pool = new PoolDetails("prod-k3s", 2000, 12.5),
        AttachedDisks = [new AttachedDisk("prod-k3s", "pvc-0f3c", 0, 3, Guid.Parse("39163581-238b-4ddc-bff0-8769639443fe"), "pvc-0f3c.vhdx", false)],
        StorageId = Guid.Parse("5b8e1c2d-7a64-4f1e-9c3b-2d0e8f7a6b51"),
        ClusterConfig = new ClusterConfigInfo(ClusterConfigSource.LastKnownGood),
    };

    private static HandshakeRefusedResponse SampleRefusal(PoolRefusalReason reason) => new()
    {
        AgentVersion = "0.1.0",
        CallerVmId = VmId,
        Reason = reason,
        Message = "why",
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
            """{"type":"handshake","protocolVersion":1,"agentVersion":"0.1.0","hostName":"HV01","callerVmId":"8f2b6c1e-3a4d-4e5f-9a0b-1c2d3e4f5a6b","inventoryReady":true,"pool":{"name":"prod-k3s","quotaGB":2000,"usedVirtualGB":12.5},"attachedDisks":[{"pool":"prod-k3s","name":"pvc-0f3c","controllerNumber":0,"controllerLocation":3,"controllerVmbusId":"39163581-238b-4ddc-bff0-8769639443fe","attachedFile":"pvc-0f3c.vhdx","inCheckpointChain":false}],"scsiControllerCount":null,"scsiFreeSlots":null,"managedAttachedCount":null,"maxManagedVolumes":null,"warnings":[],"storageId":"5b8e1c2d-7a64-4f1e-9c3b-2d0e8f7a6b51","clusterConfig":{"source":"lastKnownGood"}}""",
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
        Assert.Equal(original.CallerVmId, handshake.CallerVmId);
        Assert.Equal(original.InventoryReady, handshake.InventoryReady);
        Assert.Equal(original.Pool, handshake.Pool);
        Assert.Equal(original.AttachedDisks, handshake.AttachedDisks);
    }

    [Fact]
    public void HandshakeResponse_CheckpointFields_EncodeAndRoundTrip()
    {
        var response = SampleHandshake() with
        {
            AttachedDisks = [new AttachedDisk("p", "pvc-a", 0, 2, Guid.Parse("39163581-238b-4ddc-bff0-8769639443fe"), "pvc-a_6F1C2D3E-0000-4000-8000-0000000000E2.avhdx", true)],
            Warnings =
            [
                new HandshakeWarning(HandshakeWarningCode.CheckpointsEnabled, "enabled"),
                new HandshakeWarning(HandshakeWarningCode.HasCheckpoints, "has"),
            ],
        };

        var bytes = ProtocolCodec.Encode(new AgentResponse(response));
        using var doc = JsonDocument.Parse(bytes);

        var disk = doc.RootElement.GetProperty("attachedDisks")[0];
        Assert.True(disk.GetProperty("inCheckpointChain").GetBoolean());
        Assert.EndsWith(".avhdx", disk.GetProperty("attachedFile").GetString(), StringComparison.Ordinal);
        Assert.Equal("""[{"code":"checkpointsEnabled","message":"enabled"},{"code":"hasCheckpoints","message":"has"}]""",
            doc.RootElement.GetProperty("warnings").GetRawText());
        var decoded = Assert.IsType<HandshakeResponse>(Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(bytes).Value).Value);
        Assert.Equal(response.AttachedDisks, decoded.AttachedDisks);
        Assert.Equal(response.Warnings, decoded.Warnings);
    }

    [Theory]
    [InlineData(ErrorCode.InCheckpointChain, "inCheckpointChain")]
    [InlineData(ErrorCode.VmHasCheckpoints, "vmHasCheckpoints")]
    [InlineData(ErrorCode.LeaseConflict, "leaseConflict")]
    [InlineData(ErrorCode.ClusterConfigUnavailable, "clusterConfigUnavailable")]
    public void CheckpointErrorCodes_EncodeCamelCase(ErrorCode code, string wire)
    {
        var bytes = ProtocolCodec.Encode(new AgentResponse(new ErrorResponse { Code = code, Message = "m" }));
        using var doc = JsonDocument.Parse(bytes);
        Assert.Equal(wire, doc.RootElement.GetProperty("code").GetString());
    }


    [Fact]
    public void HandshakeResponse_HyperVUnavailableAndStopActionWarnings_RoundTrip()
    {
        var response = SampleHandshake() with
        {
            Warnings =
            [
                new HandshakeWarning(HandshakeWarningCode.HyperVUnavailable, "hv"),
                new HandshakeWarning(HandshakeWarningCode.VmAutomaticStopSaves, "save"),
            ],
        };

        var bytes = ProtocolCodec.Encode(new AgentResponse(response));
        using var doc = JsonDocument.Parse(bytes);

        Assert.Equal("""[{"code":"hyperVUnavailable","message":"hv"},{"code":"vmAutomaticStopSaves","message":"save"}]""", doc.RootElement.GetProperty("warnings").GetRawText());
        var decoded = Assert.IsType<HandshakeResponse>(Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(bytes).Value).Value);
        Assert.Equal(response.Warnings, decoded.Warnings);
    }

    [Fact]
    public void HandshakeResponse_SyncWarnings_StorageId_AndClusterConfig_RoundTrip()
    {
        var response = SampleHandshake() with
        {
            Warnings =
            [
                new HandshakeWarning(HandshakeWarningCode.ConfigOutOfSync, "sync"),
                new HandshakeWarning(HandshakeWarningCode.StorageIdMismatch, "id"),
            ],
            ClusterConfig = new ClusterConfigInfo(ClusterConfigSource.None),
            StorageId = null,
        };

        var bytes = ProtocolCodec.Encode(new AgentResponse(response));
        using var doc = JsonDocument.Parse(bytes);

        Assert.Equal("""[{"code":"configOutOfSync","message":"sync"},{"code":"storageIdMismatch","message":"id"}]""", doc.RootElement.GetProperty("warnings").GetRawText());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("storageId").ValueKind);
        Assert.Equal("""{"source":"none"}""", doc.RootElement.GetProperty("clusterConfig").GetRawText());
        var decoded = Assert.IsType<HandshakeResponse>(Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(bytes).Value).Value);
        Assert.Equal(response.Warnings, decoded.Warnings);
        Assert.Equal(response.ClusterConfig, decoded.ClusterConfig);
    }
    [Fact]
    public void HandshakeResponse_UnresolvedController_EncodesNullVmbusId_AndRoundTrips()
    {
        var response = SampleHandshake() with { AttachedDisks = [new AttachedDisk("p", "pvc-a", 1, 7, null, "pvc-a.vhdx", false)] };

        var bytes = ProtocolCodec.Encode(new AgentResponse(response));
        using var doc = JsonDocument.Parse(bytes);

        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("attachedDisks")[0].GetProperty("controllerVmbusId").ValueKind);
        var decoded = Assert.IsType<HandshakeResponse>(Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(bytes).Value).Value);
        Assert.Equal(response.AttachedDisks, decoded.AttachedDisks);
    }

    [Fact]
    public void HandshakeResponse_NotReady_EncodesNullPoolAndNoDisks()
    {
        var response = SampleHandshake() with { InventoryReady = false, Pool = null, AttachedDisks = [] };

        using var doc = JsonDocument.Parse(ProtocolCodec.Encode(new AgentResponse(response)));

        Assert.False(doc.RootElement.TryGetProperty("vhdRoot", out _));
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("pool").ValueKind);
        Assert.False(doc.RootElement.TryGetProperty("vhdRootAvailable", out _));
        Assert.False(doc.RootElement.TryGetProperty("hostFqdn", out _));
        Assert.False(doc.RootElement.GetProperty("inventoryReady").GetBoolean());
        Assert.Equal(0, doc.RootElement.GetProperty("attachedDisks").GetArrayLength());
    }

    [Fact]
    public void HandshakeResponse_DefaultPoolWithUnlimitedQuota_Encodes()
    {
        var response = SampleHandshake() with { Pool = new PoolDetails("_default", null, 0) };

        using var doc = JsonDocument.Parse(ProtocolCodec.Encode(new AgentResponse(response)));

        var pool = doc.RootElement.GetProperty("pool");
        Assert.Equal("_default", pool.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, pool.GetProperty("quotaGB").ValueKind);
        Assert.Equal("""{"name":"_default","quotaGB":null,"usedVirtualGB":0}""", pool.GetRawText());
    }

    [Fact]
    public void HandshakeRefused_EncodesAllFieldsWithTypeFirst()
    {
        var json = Utf8(ProtocolCodec.Encode(new AgentResponse(SampleRefusal(PoolRefusalReason.ConflictingTags))));

        Assert.Equal(
            """{"type":"handshakeRefused","protocolVersion":1,"agentVersion":"0.1.0","callerVmId":"8f2b6c1e-3a4d-4e5f-9a0b-1c2d3e4f5a6b","reason":"conflictingTags","message":"why"}""",
            json);
    }

    [Theory]
    [InlineData(PoolRefusalReason.NoPool, "noPool")]
    [InlineData(PoolRefusalReason.ConflictingTags, "conflictingTags")]
    [InlineData(PoolRefusalReason.InvalidPoolName, "invalidPoolName")]
    [InlineData(PoolRefusalReason.PoolNotAllowed, "poolNotAllowed")]
    [InlineData(PoolRefusalReason.VmNotAllowed, "vmNotAllowed")]
    public void HandshakeRefused_RoundTripsEveryReason(PoolRefusalReason reason, string wireName)
    {
        var bytes = ProtocolCodec.Encode(new AgentResponse(SampleRefusal(reason)));
        using var doc = JsonDocument.Parse(bytes);
        Assert.Equal(wireName, doc.RootElement.GetProperty("reason").GetString());

        var response = Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(bytes).Value);
        var refused = Assert.IsType<HandshakeRefusedResponse>(response.Value);
        Assert.Equal(reason, refused.Reason);
        Assert.Equal("why", refused.Message);
        Assert.Equal(VmId, refused.CallerVmId);
        Assert.Equal(ProtocolInfo.Version, refused.ProtocolVersion);
    }

    [Fact]
    public void HandshakeRefused_UnknownReason_IsInvalidMessage()
    {
        var result = ProtocolCodec.DecodeResponse("""{"type":"handshakeRefused","protocolVersion":1,"agentVersion":"x","callerVmId":"8f2b6c1e-3a4d-4e5f-9a0b-1c2d3e4f5a6b","reason":"bored","message":"m"}"""u8);

        Assert.Equal(ErrorCode.InvalidMessage, Assert.IsType<ProtocolError>(result.Value).Code);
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
    [InlineData(ErrorCode.InvalidArgument, "invalidArgument")]
    [InlineData(ErrorCode.NotFound, "notFound")]
    [InlineData(ErrorCode.AlreadyExists, "alreadyExists")]
    [InlineData(ErrorCode.VolumeInUse, "volumeInUse")]
    [InlineData(ErrorCode.QuotaExceeded, "quotaExceeded")]
    [InlineData(ErrorCode.NotReady, "notReady")]
    [InlineData(ErrorCode.PoolRefused, "poolRefused")]
    [InlineData(ErrorCode.NoFreeSlot, "noFreeSlot")]
    [InlineData(ErrorCode.HyperVError, "hyperVError")]
    public void ErrorResponse_RoundTripsEveryCode(ErrorCode code, string wireName)
    {
        var bytes = ProtocolCodec.Encode(new AgentResponse(new ErrorResponse { Code = code, Message = "m" }));
        using var doc = JsonDocument.Parse(bytes);
        Assert.Equal(wireName, doc.RootElement.GetProperty("code").GetString());

        var response = Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(bytes).Value);
        var error = Assert.IsType<ErrorResponse>(response.Value);
        Assert.Equal(code, error.Code);
        Assert.Equal(ProtocolInfo.Version, error.ProtocolVersion);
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
