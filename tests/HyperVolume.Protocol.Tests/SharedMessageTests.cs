using System.Text;

namespace HyperVolume.Protocol.Tests;

/// <summary>Exact encodings and round trips of the shared-volume (plan 07) messages.</summary>
public class SharedMessageTests
{
    private const string StorageId = "6f1d2c3b-4a59-4e68-9f7a-8b9c0d1e2f3a";
    private static readonly Guid VmA = Guid.Parse("9fb76e3e-96b6-475b-b29f-fc92db5d87a1");
    private static readonly Guid VmB = Guid.Parse("0a6e1c2d-3b4f-4a5e-8d7c-6b5a49382716");
    private static readonly Guid Vmbus = Guid.Parse("f8b3781a-1e82-4818-a1c3-63d806ec15bb");
    private static readonly DateTimeOffset Expires = new(2026, 12, 6, 12, 20, 0, TimeSpan.Zero);

    private static string Utf8(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    /// <summary>Encodes exactly as <paramref name="json"/>, decodes to the same case, and re-encodes identically.</summary>
    private static object AssertRequest(AgentRequest request, string json)
    {
        Assert.Equal(json, Utf8(ProtocolCodec.Encode(request)));
        var decoded = Assert.IsType<AgentRequest>(ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes(json)).Value);
        Assert.IsType(request.Value!.GetType(), decoded.Value);
        Assert.Equal(json, Utf8(ProtocolCodec.Encode(decoded)));
        return decoded.Value!;
    }

    private static object AssertResponse(AgentResponse response, string json)
    {
        Assert.Equal(json, Utf8(ProtocolCodec.Encode(response)));
        var decoded = Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(Encoding.UTF8.GetBytes(json)).Value);
        Assert.IsType(response.Value!.GetType(), decoded.Value);
        Assert.Equal(json, Utf8(ProtocolCodec.Encode(decoded)));
        return decoded.Value!;
    }

    private static SharedClusterRecord Record(bool full) => new()
    {
        ClusterName = "hvocfs2",
        Port = 7777,
        DeadThreshold = 31,
        IdleTimeoutMs = 30000,
        KeepaliveDelayMs = 2000,
        ReconnectDelayMs = 2000,
        FenceMethod = SharedFenceMethod.Reset,
        Generation = full ? 3 : 1,
        HeartbeatRegionUuid = full ? "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c" : null,
        NextNodeNumber = full ? 2 : 0,
        Nodes = full
            ? [new SharedClusterNode("node-a", "k8s-a", VmA, "10.0.5.11", 0), new SharedClusterNode("node-b", "k8s-b", VmB, "10.0.5.12", 1)]
            : [],
        RebindApproved = full ? new SharedRebindApproval("node-b", Expires) : null,
    };

    private const string MinimalRecordJson =
        """{"clusterName":"hvocfs2","port":7777,"deadThreshold":31,"idleTimeoutMs":30000,"keepaliveDelayMs":2000,"reconnectDelayMs":2000,"fenceMethod":"reset","generation":1,"nextNodeNumber":0,"nodes":[]}""";

    private const string FullRecordJson =
        """{"clusterName":"hvocfs2","port":7777,"deadThreshold":31,"idleTimeoutMs":30000,"keepaliveDelayMs":2000,"reconnectDelayMs":2000,"fenceMethod":"reset","generation":3,"heartbeatRegionUuid":"0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c","nextNodeNumber":2,"nodes":[{"hostname":"node-a","nodeName":"k8s-a","vmId":"9fb76e3e-96b6-475b-b29f-fc92db5d87a1","ip":"10.0.5.11","number":0},{"hostname":"node-b","nodeName":"k8s-b","vmId":"0a6e1c2d-3b4f-4a5e-8d7c-6b5a49382716","ip":"10.0.5.12","number":1}],"rebindApproved":{"hostname":"node-b","expiresUtc":"2026-12-06T12:20:00+00:00"}}""";

    // ---- Requests ----

    [Fact]
    public void CreateSharedVolume_Minimal()
    {
        var request = new CreateSharedVolumeRequest { Name = "pvc-a", SizeBytes = 1073741824, Slots = 8 };
        Assert.Equal(request, AssertRequest(request, """{"type":"createSharedVolume","name":"pvc-a","sizeBytes":1073741824,"slots":8}"""));
    }

    [Fact]
    public void CreateSharedVolume_Full()
    {
        var request = new CreateSharedVolumeRequest
        {
            AuthKey = new AuthKey("k"), Name = "pvc-a", Kind = SharedVolumeKind.Ocfs2, SizeBytes = 1073741824, Slots = 8, ExpectedStorageId = StorageId,
        };
        Assert.Equal(request, AssertRequest(request,
            $$"""{"type":"createSharedVolume","authKey":"k","name":"pvc-a","kind":"ocfs2","sizeBytes":1073741824,"slots":8,"expectedStorageId":"{{StorageId}}"}"""));
    }

    [Fact]
    public void CreateSharedVolume_Heartbeat_HasNoName()
    {
        var request = new CreateSharedVolumeRequest { Kind = SharedVolumeKind.O2hb, SizeBytes = 1073741824, Slots = 32 };
        Assert.Equal(request, AssertRequest(request, """{"type":"createSharedVolume","kind":"o2hb","sizeBytes":1073741824,"slots":32}"""));
    }

    [Theory]
    [InlineData("""{"type":"createSharedVolume","name":"pvc-a","slots":8}""")]
    [InlineData("""{"type":"createSharedVolume","name":"pvc-a","sizeBytes":1}""")]
    [InlineData("""{"type":"createSharedVolume","name":"pvc-a","sizeBytes":1,"slots":8,"kind":"raw"}""")]
    [InlineData("""{"type":"formatSharedVolume","name":"pvc-a","generation":1}""")]
    [InlineData("""{"type":"formatSharedVolume","name":"pvc-a","generation":1,"action":"wipe"}""")]
    [InlineData("""{"type":"resizeSharedVolume","sizeBytes":1}""")]
    [InlineData("""{"type":"deleteSharedVolume"}""")]
    [InlineData("""{"type":"getSharedVolumeSize"}""")]
    [InlineData("""{"type":"putSharedClusterRecord","expectedGeneration":0}""")]
    public void Requests_MissingOrInvalidRequiredFields_AreInvalidMessages(string json) =>
        Assert.Equal(ErrorCode.InvalidMessage, Assert.IsType<ProtocolError>(ProtocolCodec.DecodeRequest(Encoding.UTF8.GetBytes(json)).Value).Code);

    [Fact]
    public void AttachSharedVolume_ByName_AndByKind()
    {
        var byName = new AttachSharedVolumeRequest { Name = "pvc-a" };
        Assert.Equal(byName, AssertRequest(byName, """{"type":"attachSharedVolume","name":"pvc-a"}"""));

        var byKind = new AttachSharedVolumeRequest { AuthKey = new AuthKey("k"), Kind = SharedVolumeKind.O2hb, ExpectedStorageId = StorageId };
        Assert.Equal(byKind, AssertRequest(byKind, $$"""{"type":"attachSharedVolume","authKey":"k","kind":"o2hb","expectedStorageId":"{{StorageId}}"}"""));
    }

    [Theory]
    [InlineData(SharedFormatAction.Renew, "renew")]
    [InlineData(SharedFormatAction.Done, "done")]
    [InlineData(SharedFormatAction.Abandon, "abandon")]
    public void FormatSharedVolume_Minimal(SharedFormatAction action, string wire)
    {
        var request = new FormatSharedVolumeRequest { Name = "pvc-a", Generation = 4, Action = action };
        Assert.Equal(request, AssertRequest(request, $$"""{"type":"formatSharedVolume","name":"pvc-a","generation":4,"action":"{{wire}}"}"""));
    }

    [Fact]
    public void FormatSharedVolume_Full()
    {
        var request = new FormatSharedVolumeRequest
        {
            AuthKey = new AuthKey("k"), Kind = SharedVolumeKind.O2hb, Generation = 1, Action = SharedFormatAction.Done,
            Uuid = "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c", ExpectedStorageId = StorageId,
        };
        Assert.Equal(request, AssertRequest(request,
            $$"""{"type":"formatSharedVolume","authKey":"k","kind":"o2hb","generation":1,"action":"done","uuid":"0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c","expectedStorageId":"{{StorageId}}"}"""));
    }

    [Fact]
    public void DetachSharedVolume_MinimalAndFull()
    {
        var minimal = new DetachSharedVolumeRequest { Name = "pvc-a" };
        Assert.Equal(minimal, AssertRequest(minimal, """{"type":"detachSharedVolume","name":"pvc-a"}"""));

        var full = new DetachSharedVolumeRequest { AuthKey = new AuthKey("k"), Kind = SharedVolumeKind.O2hb, ExpectedStorageId = StorageId };
        Assert.Equal(full, AssertRequest(full, $$"""{"type":"detachSharedVolume","authKey":"k","kind":"o2hb","expectedStorageId":"{{StorageId}}"}"""));
    }

    [Fact]
    public void ResizeSharedVolume_MinimalAndFull()
    {
        var minimal = new ResizeSharedVolumeRequest { Name = "pvc-a", SizeBytes = 2147483648 };
        Assert.Equal(minimal, AssertRequest(minimal, """{"type":"resizeSharedVolume","name":"pvc-a","sizeBytes":2147483648}"""));

        var full = minimal with { AuthKey = new AuthKey("k"), ExpectedStorageId = StorageId };
        Assert.Equal(full, AssertRequest(full, $$"""{"type":"resizeSharedVolume","authKey":"k","name":"pvc-a","sizeBytes":2147483648,"expectedStorageId":"{{StorageId}}"}"""));
    }

    [Fact]
    public void DeleteSharedVolume_MinimalAndFull()
    {
        var minimal = new DeleteSharedVolumeRequest { Name = "pvc-a" };
        Assert.Equal(minimal, AssertRequest(minimal, """{"type":"deleteSharedVolume","name":"pvc-a"}"""));

        var full = minimal with { AuthKey = new AuthKey("k"), ExpectedStorageId = StorageId };
        Assert.Equal(full, AssertRequest(full, $$"""{"type":"deleteSharedVolume","authKey":"k","name":"pvc-a","expectedStorageId":"{{StorageId}}"}"""));
    }

    [Fact]
    public void GetSharedVolume_MinimalAndFull()
    {
        var minimal = new GetSharedVolumeRequest { Name = "pvc-a" };
        Assert.Equal(minimal, AssertRequest(minimal, """{"type":"getSharedVolume","name":"pvc-a"}"""));

        var full = new GetSharedVolumeRequest { AuthKey = new AuthKey("k"), Kind = SharedVolumeKind.O2hb, ExpectedStorageId = StorageId };
        Assert.Equal(full, AssertRequest(full, $$"""{"type":"getSharedVolume","authKey":"k","kind":"o2hb","expectedStorageId":"{{StorageId}}"}"""));
    }

    [Fact]
    public void GetSharedVolumeSize_MinimalAndFull()
    {
        var minimal = new GetSharedVolumeSizeRequest { Name = "pvc-a" };
        Assert.Equal(minimal, AssertRequest(minimal, """{"type":"getSharedVolumeSize","name":"pvc-a"}"""));

        var full = minimal with { AuthKey = new AuthKey("k"), ExpectedStorageId = StorageId };
        Assert.Equal(full, AssertRequest(full, $$"""{"type":"getSharedVolumeSize","authKey":"k","name":"pvc-a","expectedStorageId":"{{StorageId}}"}"""));
    }

    [Fact]
    public void GetSharedNodeStatus_MinimalAndFull()
    {
        var minimal = new GetSharedNodeStatusRequest();
        Assert.Equal(minimal, AssertRequest(minimal, """{"type":"getSharedNodeStatus"}"""));

        var full = new GetSharedNodeStatusRequest { AuthKey = new AuthKey("k"), ExpectedStorageId = StorageId };
        Assert.Equal(full, AssertRequest(full, $$"""{"type":"getSharedNodeStatus","authKey":"k","expectedStorageId":"{{StorageId}}"}"""));
    }

    [Fact]
    public void GetSharedClusterRecord_MinimalAndFull()
    {
        var minimal = new GetSharedClusterRecordRequest();
        Assert.Equal(minimal, AssertRequest(minimal, """{"type":"getSharedClusterRecord"}"""));

        var full = new GetSharedClusterRecordRequest { AuthKey = new AuthKey("k"), ExpectedStorageId = StorageId };
        Assert.Equal(full, AssertRequest(full, $$"""{"type":"getSharedClusterRecord","authKey":"k","expectedStorageId":"{{StorageId}}"}"""));
    }

    [Fact]
    public void PutSharedClusterRecord_MinimalRecord()
    {
        var decoded = (PutSharedClusterRecordRequest)AssertRequest(
            new PutSharedClusterRecordRequest { Record = Record(full: false), ExpectedGeneration = 0 },
            $$"""{"type":"putSharedClusterRecord","record":{{MinimalRecordJson}},"expectedGeneration":0}""");

        Assert.Null(decoded.Record.HeartbeatRegionUuid);
        Assert.Null(decoded.Record.RebindApproved);
        Assert.Empty(decoded.Record.Nodes);
    }

    [Fact]
    public void PutSharedClusterRecord_FullRecord()
    {
        var decoded = (PutSharedClusterRecordRequest)AssertRequest(
            new PutSharedClusterRecordRequest { AuthKey = new AuthKey("k"), Record = Record(full: true), ExpectedGeneration = 2, ExpectedStorageId = StorageId },
            $$"""{"type":"putSharedClusterRecord","authKey":"k","record":{{FullRecordJson}},"expectedGeneration":2,"expectedStorageId":"{{StorageId}}"}""");

        Assert.Equal("k", decoded.AuthKey?.Value);
        Assert.Equal(Record(full: true).Nodes, decoded.Record.Nodes);
        Assert.Equal(new SharedRebindApproval("node-b", Expires), decoded.Record.RebindApproved);
    }

    [Fact]
    public void EverySharedRequest_IsAuthenticated_AndCarriesExpectedStorageId()
    {
        Type[] types =
        [
            typeof(CreateSharedVolumeRequest), typeof(AttachSharedVolumeRequest), typeof(FormatSharedVolumeRequest),
            typeof(DetachSharedVolumeRequest), typeof(ResizeSharedVolumeRequest), typeof(DeleteSharedVolumeRequest),
            typeof(GetSharedVolumeRequest), typeof(GetSharedVolumeSizeRequest), typeof(GetSharedNodeStatusRequest),
            typeof(GetSharedClusterRecordRequest), typeof(PutSharedClusterRecordRequest),
        ];

        foreach (var type in types)
        {
            Assert.True(typeof(IAuthenticatedRequest).IsAssignableFrom(type), type.Name);
            Assert.Equal(typeof(string), type.GetProperty("ExpectedStorageId")?.PropertyType);
        }
    }

    // ---- Responses ----

    [Fact]
    public void SharedVolume_Created()
    {
        var response = new SharedVolumeResponse { Pool = "_default", Name = "pvc-a", SizeBytes = 1073741824, Created = true };
        Assert.Equal(response, AssertResponse(response,
            """{"type":"sharedVolume","protocolVersion":1,"pool":"_default","name":"pvc-a","sizeBytes":1073741824,"created":true}"""));
    }

    [Fact]
    public void SharedVolume_Resized_AndNeitherFlag()
    {
        var resized = new SharedVolumeResponse { Pool = "p", Name = "pvc-a", SizeBytes = 2147483648, Resized = false };
        Assert.Equal(resized, AssertResponse(resized,
            """{"type":"sharedVolume","protocolVersion":1,"pool":"p","name":"pvc-a","sizeBytes":2147483648,"resized":false}"""));

        var bare = new SharedVolumeResponse { Pool = "p", Name = "pvc-a", SizeBytes = 1 };
        Assert.Equal(bare, AssertResponse(bare, """{"type":"sharedVolume","protocolVersion":1,"pool":"p","name":"pvc-a","sizeBytes":1}"""));
    }

    [Fact]
    public void SharedVolumeAttached_Formatted()
    {
        var response = new SharedVolumeAttachedResponse
        {
            Pool = "p", Name = "pvc-a", ControllerNumber = 0, ControllerLocation = 3, ControllerVmbusId = Vmbus,
            VirtualSizeBytes = 1073741824, AlreadyAttached = true, VirtualDiskId = "{ABC}", Slots = 8, Formatted = true,
            FsUuid = "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c",
        };
        Assert.Equal(response, AssertResponse(response,
            """{"type":"sharedVolumeAttached","protocolVersion":1,"pool":"p","name":"pvc-a","controllerNumber":0,"controllerLocation":3,"controllerVmbusId":"f8b3781a-1e82-4818-a1c3-63d806ec15bb","virtualSizeBytes":1073741824,"alreadyAttached":true,"virtualDiskId":"{ABC}","slots":8,"formatted":true,"fsUuid":"0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c"}"""));
    }

    [Fact]
    public void SharedVolumeAttached_Unformatted_WithClaim_AndNullDiskId()
    {
        var response = new SharedVolumeAttachedResponse
        {
            Pool = "p", Name = "_o2hb", ControllerNumber = 1, ControllerLocation = 0, ControllerVmbusId = Vmbus,
            VirtualSizeBytes = 1073741824, AlreadyAttached = false, VirtualDiskId = null, Slots = 32, Formatted = false,
            Claim = new SharedFormatClaim(5, Expires, Ours: true),
        };
        Assert.Equal(response, AssertResponse(response,
            """{"type":"sharedVolumeAttached","protocolVersion":1,"pool":"p","name":"_o2hb","controllerNumber":1,"controllerLocation":0,"controllerVmbusId":"f8b3781a-1e82-4818-a1c3-63d806ec15bb","virtualSizeBytes":1073741824,"alreadyAttached":false,"virtualDiskId":null,"slots":32,"formatted":false,"claim":{"generation":5,"expiresUtc":"2026-12-06T12:20:00+00:00","ours":true}}"""));
    }

    [Fact]
    public void SharedVolumeFormat_WithAndWithoutClaim()
    {
        var claimed = new SharedVolumeFormatResponse { Formatted = false, Claim = new SharedFormatClaim(2, Expires, Ours: false) };
        Assert.Equal(claimed, AssertResponse(claimed,
            """{"type":"sharedVolumeFormat","protocolVersion":1,"formatted":false,"claim":{"generation":2,"expiresUtc":"2026-12-06T12:20:00+00:00","ours":false}}"""));

        var done = new SharedVolumeFormatResponse { Formatted = true };
        Assert.Equal(done, AssertResponse(done, """{"type":"sharedVolumeFormat","protocolVersion":1,"formatted":true}"""));

        var withUuid = new SharedVolumeFormatResponse { Formatted = true, FsUuid = "0d4c8f2e-1111-2222-3333-444455556666" };
        Assert.Equal(withUuid, AssertResponse(withUuid,
            """{"type":"sharedVolumeFormat","protocolVersion":1,"formatted":true,"fsUuid":"0d4c8f2e-1111-2222-3333-444455556666"}"""));
    }

    [Fact]
    public void SharedVolumeInfo_Minimal()
    {
        var decoded = (SharedVolumeInfoResponse)AssertResponse(
            new SharedVolumeInfoResponse { Pool = "p", Name = "pvc-a", SizeBytes = 1073741824, Formatted = false, HolderVmIds = [], AttachedToCaller = false },
            """{"type":"sharedVolumeInfo","protocolVersion":1,"pool":"p","name":"pvc-a","sizeBytes":1073741824,"formatted":false,"holderVmIds":[],"attachedToCaller":false}""");

        Assert.Null(decoded.Placement);
        Assert.Null(decoded.VirtualDiskId);
        Assert.Null(decoded.FsUuid);
    }

    [Fact]
    public void SharedVolumeInfo_Full()
    {
        var decoded = (SharedVolumeInfoResponse)AssertResponse(
            new SharedVolumeInfoResponse
            {
                Pool = "p", Name = "pvc-a", SizeBytes = 1073741824, Formatted = true, HolderVmIds = [VmA, VmB], AttachedToCaller = true,
                Placement = new SharedVolumePlacement(0, 4, null), VirtualDiskId = "{ABC}", FsUuid = "0b5e",
            },
            """{"type":"sharedVolumeInfo","protocolVersion":1,"pool":"p","name":"pvc-a","sizeBytes":1073741824,"formatted":true,"holderVmIds":["9fb76e3e-96b6-475b-b29f-fc92db5d87a1","0a6e1c2d-3b4f-4a5e-8d7c-6b5a49382716"],"attachedToCaller":true,"placement":{"controllerNumber":0,"controllerLocation":4,"controllerVmbusId":null},"virtualDiskId":"{ABC}","fsUuid":"0b5e"}""");

        Assert.Equal([VmA, VmB], decoded.HolderVmIds);
        Assert.Equal(new SharedVolumePlacement(0, 4, null), decoded.Placement);
    }

    [Fact]
    public void SharedVolumeSize()
    {
        var response = new SharedVolumeSizeResponse { SizeBytes = 1073741824 };
        Assert.Equal(response, AssertResponse(response, """{"type":"sharedVolumeSize","protocolVersion":1,"sizeBytes":1073741824}"""));
    }

    [Fact]
    public void SharedNodeStatus_Minimal()
    {
        var decoded = (SharedNodeStatusResponse)AssertResponse(
            new SharedNodeStatusResponse
            {
                CriticalErrorAction = VmCriticalErrorAction.None, AutomaticStopAction = VmStopAction.ShutDown, Clustered = false,
                CheckpointCount = 0, SharedDisks = [],
            },
            """{"type":"sharedNodeStatus","protocolVersion":1,"criticalErrorAction":"none","automaticStopAction":"shutDown","clustered":false,"checkpointCount":0,"sharedDisks":[]}""");

        Assert.Null(decoded.ClusterSettingsOk);
        Assert.Null(decoded.ClusterProblem);
    }

    [Fact]
    public void SharedNodeStatus_Full()
    {
        SharedNodeDisk[] disks =
        [
            new() { Kind = SharedVolumeKind.O2hb, ControllerVmbusId = Vmbus, ControllerLocation = 0, SizeBytes = 1073741824 },
            new() { Name = "pvc-a", ControllerVmbusId = null, ControllerLocation = 1, SizeBytes = 2147483648 },
        ];
        var decoded = (SharedNodeStatusResponse)AssertResponse(
            new SharedNodeStatusResponse
            {
                CriticalErrorAction = VmCriticalErrorAction.Pause, AutomaticStopAction = VmStopAction.Save, Clustered = true,
                ClusterSettingsOk = false, ClusterProblem = "OfflineAction", CheckpointCount = 2, SharedDisks = disks,
            },
            """{"type":"sharedNodeStatus","protocolVersion":1,"criticalErrorAction":"pause","automaticStopAction":"save","clustered":true,"clusterSettingsOk":false,"clusterProblem":"OfflineAction","checkpointCount":2,"sharedDisks":[{"kind":"o2hb","controllerVmbusId":"f8b3781a-1e82-4818-a1c3-63d806ec15bb","controllerLocation":0,"sizeBytes":1073741824},{"name":"pvc-a","controllerVmbusId":null,"controllerLocation":1,"sizeBytes":2147483648}]}""");

        Assert.Equal(disks, decoded.SharedDisks);
    }

    [Theory]
    [InlineData(VmCriticalErrorAction.Unknown, VmStopAction.TurnOff, "unknown", "turnOff")]
    [InlineData(VmCriticalErrorAction.None, VmStopAction.Unknown, "none", "unknown")]
    public void SharedNodeStatus_EnumValues(VmCriticalErrorAction critical, VmStopAction stop, string criticalWire, string stopWire)
    {
        var json = Utf8(ProtocolCodec.Encode(new AgentResponse(new SharedNodeStatusResponse
        {
            CriticalErrorAction = critical, AutomaticStopAction = stop, Clustered = false, CheckpointCount = 0, SharedDisks = [],
        })));

        Assert.Contains($"\"criticalErrorAction\":\"{criticalWire}\",\"automaticStopAction\":\"{stopWire}\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void SharedClusterRecord_None()
    {
        var decoded = (SharedClusterRecordResponse)AssertResponse(new SharedClusterRecordResponse(), """{"type":"sharedClusterRecord","protocolVersion":1}""");
        Assert.Null(decoded.Record);
    }

    [Fact]
    public void SharedClusterRecord_MinimalAndFull()
    {
        Assert.Empty(((SharedClusterRecordResponse)AssertResponse(new SharedClusterRecordResponse { Record = Record(full: false) },
            $$"""{"type":"sharedClusterRecord","protocolVersion":1,"record":{{MinimalRecordJson}}}""")).Record!.Nodes);

        var full = ((SharedClusterRecordResponse)AssertResponse(new SharedClusterRecordResponse { Record = Record(full: true) },
            $$"""{"type":"sharedClusterRecord","protocolVersion":1,"record":{{FullRecordJson}}}""")).Record!;
        Assert.Equal(Record(full: true).Nodes, full.Nodes);
        Assert.Equal(Record(full: true) with { Nodes = full.Nodes }, full);
    }

    [Theory]
    [InlineData(SharedRefusalReason.SharedVolumesUnavailable, "sharedVolumesUnavailable")]
    [InlineData(SharedRefusalReason.SharedVolumeUnexpectedFiles, "sharedVolumeUnexpectedFiles")]
    [InlineData(SharedRefusalReason.VmCriticalErrorPause, "vmCriticalErrorPause")]
    [InlineData(SharedRefusalReason.VmClusterSavePath, "vmClusterSavePath")]
    [InlineData(SharedRefusalReason.VmStopActionSave, "vmStopActionSave")]
    [InlineData(SharedRefusalReason.ClusterRecordChangeRefused, "clusterRecordChangeRefused")]
    public void SharedRefused_EveryReason(SharedRefusalReason reason, string wire)
    {
        var response = new SharedRefusedResponse { Reason = reason, Message = "m" };
        Assert.Equal(response, AssertResponse(response, $$"""{"type":"sharedRefused","protocolVersion":1,"reason":"{{wire}}","message":"m"}"""));
    }

    [Fact]
    public void SharedRefusalReason_HasExactlyThePlannedValues() =>
        Assert.Equal(6, Enum.GetValues<SharedRefusalReason>().Length);

    [Fact]
    public void SharedRequests_RoundTripThroughJsonSerializer()
    {
        var request = new AgentRequest(new GetSharedVolumeRequest { Kind = SharedVolumeKind.O2hb });
        var json = System.Text.Json.JsonSerializer.Serialize(request, ProtocolJsonContext.Default.AgentRequest);
        Assert.Equal("""{"type":"getSharedVolume","kind":"o2hb"}""", json);
        Assert.Equal(request.Value, System.Text.Json.JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.AgentRequest).Value);
    }

    [Fact]
    public void SharedResponses_RoundTripThroughJsonSerializer()
    {
        var response = new AgentResponse(new SharedVolumeSizeResponse { SizeBytes = 5 });
        var json = System.Text.Json.JsonSerializer.Serialize(response, ProtocolJsonContext.Default.AgentResponse);
        Assert.Equal("""{"type":"sharedVolumeSize","protocolVersion":1,"sizeBytes":5}""", json);
        Assert.Equal(response.Value, System.Text.Json.JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.AgentResponse).Value);
    }

    [Fact]
    public void FormatSharedVolume_AbandonAfterFailedMkfs_IsWrittenOnlyWhenTrue()
    {
        var abandon = new FormatSharedVolumeRequest { Name = "pvc-a", Generation = 3, Action = SharedFormatAction.Abandon, AfterFailedMkfs = true };
        var json = System.Text.Encoding.UTF8.GetString(ProtocolCodec.Encode(new AgentRequest(abandon)));
        Assert.Contains("\"afterFailedMkfs\":true", json);
        var plain = System.Text.Encoding.UTF8.GetString(ProtocolCodec.Encode(new AgentRequest(abandon with { AfterFailedMkfs = false })));
        Assert.DoesNotContain("afterFailedMkfs", plain);
        var decoded = Assert.IsType<AgentRequest>(ProtocolCodec.DecodeRequest(System.Text.Encoding.UTF8.GetBytes(json)).Value);
        Assert.True(Assert.IsType<FormatSharedVolumeRequest>(decoded.Value).AfterFailedMkfs);
    }
}
