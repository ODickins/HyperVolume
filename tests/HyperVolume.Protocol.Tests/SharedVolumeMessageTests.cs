using System.Text;

namespace HyperVolume.Protocol.Tests;

/// <summary>Plan 07: the shared-volume fields are optional, omitted when false/absent, and round-trip.</summary>
public class SharedVolumeMessageTests
{
    private static string Utf8(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    public static TheoryData<string, AgentRequest> Requests => new()
    {
        { """{"type":"createVolume","name":"pvc-a","sizeBytes":1073741824,"shared":true}""", new CreateVolumeRequest { Name = "pvc-a", SizeBytes = 1073741824, Shared = true } },
        { """{"type":"attachVolume","name":"pvc-a","shared":true}""", new AttachVolumeRequest { Name = "pvc-a", Shared = true } },
        { """{"type":"attachVolume","name":"pvc-a","shared":false}""", new AttachVolumeRequest { Name = "pvc-a", Shared = false } },
    };

    [Theory]
    [MemberData(nameof(Requests))]
    public void Request_WithShared_EncodesExactly_AndRoundTrips(string json, AgentRequest request)
    {
        Assert.Equal(json, Utf8(ProtocolCodec.Encode(request)));
        var decoded = Assert.IsType<AgentRequest>(ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes(json)).Value);
        Assert.Equal(request.Value, decoded.Value);
    }

    [Fact]
    public void AttachRequest_WithoutShared_DecodesAsNull()
    {
        var decoded = Assert.IsType<AgentRequest>(ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes("""{"type":"attachVolume","name":"pvc-a"}""")).Value);
        Assert.Null(Assert.IsType<AttachVolumeRequest>(decoded.Value).Shared);
    }

    [Theory]
    [InlineData(ErrorCode.VolumeKindMismatch, "volumeKindMismatch")]
    [InlineData(ErrorCode.SharedVolumeResize, "sharedVolumeResize")]
    [InlineData(ErrorCode.SharedVolumesUnavailable, "sharedVolumesUnavailable")]
    public void NewErrorCodes_Encode(ErrorCode code, string wire)
    {
        var json = Utf8(ProtocolCodec.Encode(new AgentResponse(new ErrorResponse { Code = code, Message = "m" })));
        Assert.Contains($"\"code\":\"{wire}\"", json);
    }

    [Fact]
    public void VolumeInfo_SharedWithHolders_RoundTrips()
    {
        var holder = new VolumeHolder(Guid.Parse("9fb76e3e-96b6-475b-b29f-fc92db5d87a1"), "k3s-1", "HV01", new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero), false);
        var info = new VolumeInfoResponse
        {
            Pool = "p", Name = "pvc-a", VirtualSizeBytes = 1024, LeaseOwnerVmId = null, LeaseOwnerVmName = null, LeaseOwnerHostName = null,
            LeaseExpiresUtc = null, Attached = true, Shared = true, Holders = [holder], InCheckpointChain = false, CheckpointChildCount = 0,
            AttachedToCaller = false, AttachedThroughChain = false, ControllerNumber = null, ControllerLocation = null, ControllerVmbusId = null,
            AttachedFile = null,
        };
        var json = Utf8(ProtocolCodec.Encode(new AgentResponse(info)));
        Assert.Contains("\"shared\":true", json);
        Assert.Contains("\"holders\":[{\"vmId\":\"9fb76e3e-96b6-475b-b29f-fc92db5d87a1\",\"vmName\":\"k3s-1\",\"hostName\":\"HV01\"", json);
        var decoded = Assert.IsType<VolumeInfoResponse>(Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(Encoding.UTF8.GetBytes(json)).Value).Value);
        Assert.True(decoded.Shared);
        Assert.Equal(holder, Assert.Single(decoded.Holders!));
    }

    [Fact]
    public void AttachedDisk_Shared_IsWrittenOnlyWhenTrue()
    {
        var shared = new AttachedDisk("p", "pvc-a", 0, 1, null, "pvc-a.vhdx", false, Shared: true);
        var handshakeJson = System.Text.Json.JsonSerializer.Serialize(shared, ProtocolJsonContext.Default.AttachedDisk);
        Assert.Contains("\"shared\":true", handshakeJson);
        var exclusive = System.Text.Json.JsonSerializer.Serialize(shared with { Shared = false }, ProtocolJsonContext.Default.AttachedDisk);
        Assert.DoesNotContain("shared", exclusive);
    }
}
