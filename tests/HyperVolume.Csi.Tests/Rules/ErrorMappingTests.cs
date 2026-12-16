extern alias driver;

using driver::HyperVolume.Csi.Agent;
using driver::HyperVolume.Csi.Rules;
using Grpc.Core;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>Design §11, every agent result × every RPC. One row per result; a new <see cref="ErrorCode"/> fails until it has a row.</summary>
public sealed class ErrorMappingTests
{
    private const StatusCode OK = StatusCode.OK;
    private const StatusCode Unav = StatusCode.Unavailable;
    private const StatusCode Dead = StatusCode.DeadlineExceeded;
    private const StatusCode Range = StatusCode.OutOfRange;
    private const StatusCode Exist = StatusCode.AlreadyExists;
    private const StatusCode Inval = StatusCode.InvalidArgument;
    private const StatusCode NotF = StatusCode.NotFound;
    private const StatusCode Prec = StatusCode.FailedPrecondition;
    private const StatusCode Abrt = StatusCode.Aborted;
    private const StatusCode Exhs = StatusCode.ResourceExhausted;
    private const StatusCode Intl = StatusCode.Internal;
    private const StatusCode Auth = StatusCode.Unauthenticated;

    public static TheoryData<string, StatusCode, StatusCode, StatusCode, StatusCode, StatusCode, StatusCode, StatusCode, string> Table => new()
    {
        // agent result           Create Delete Valid. Stage  Unstg. Expand Info   why
        { "notReady",                 Unav, Unav, Unav, Unav, Unav, Unav, Unav, "transient: retry" },
        { "vhdRootUnavailable",       Unav, Unav, Unav, Unav, Unav, Unav, Unav, "transient" },
        { "clusterConfigUnavailable", Unav, Unav, Unav, Unav, Unav, Unav, Unav, "transient" },
        { "poolKeyUnavailable",       Unav, Unav, Unav, Unav, Unav, Unav, Unav, "transient" },
        { "keyUnavailable",           Unav, Unav, Unav, Unav, Unav, Unav, Unav, "our key file unreadable; nothing sent" },
        { "unreachable",              Unav, Unav, Unav, Unav, Unav, Unav, Unav, "connection failure" },
        { "connectionLost",           Unav, Unav, Unav, Unav, Unav, Unav, Unav, "connection failure" },
        { "badReply",                 Unav, Unav, Unav, Unav, Unav, Unav, Unav, "connection failure (desynchronised or unexpected reply)" },
        { "timeout:sent",             Dead, Dead, Dead, Dead, Dead, Dead, Dead, "client timeout" },
        { "timeout:unsent",           Dead, Dead, Dead, Dead, Dead, Dead, Dead, "client timeout before a connection" },
        { "quotaExceeded",            Range, Intl, Intl, Abrt, Intl, Range, Intl, "final for create/expand (no reschedule)" },
        { "insufficientSpace",        Range, Intl, Intl, Abrt, Intl, Range, Intl, "as quota" },
        { "alreadyExists",            Exist, Intl, Intl, Abrt, Intl, Intl, Intl, "same name, other size" },
        { "invalidArgument",          Inval, Inval, Inval, Abrt, Inval, Inval, Intl, "stage: never final from the agent" },
        { "notFound",                 Intl, OK,   NotF, NotF, OK,   NotF, Intl, "delete/unstage: already gone = done" },
        { "volumeInUse",              Intl, Prec, Intl, Prec, Intl, Unav, Intl, "another VM holds it (stage: final, positive evidence; expand: retried)" },
        { "leaseConflict",            Intl, Intl, Intl, Abrt, Intl, Abrt, Intl, "attached to us with a conflicting lease: never final" },
        { "noFreeSlot",               Intl, Intl, Intl, Exhs, Intl, Intl, Intl, "stage: ResourceExhausted (non-final in kubelet)" },
        { "storageIdMismatch",        Prec, Prec, Prec, Abrt, Abrt, Prec, Intl, "stage/unstage: Aborted (a disk may be attached)" },
        { "inCheckpointChain",        Intl, Prec, Intl, Abrt, Prec, Unav, Intl, "checkpoints: wait for a human (expand: retried, never FailedPrecondition)" },
        { "vmHasCheckpoints",         Intl, Prec, Intl, Abrt, Prec, Unav, Intl, "checkpoints" },
        { "poolSuspended",            Prec, Intl, Intl, Abrt, Intl, Unav, Intl, "admin suspended the pool: create/expand wait for a resume (expand: kubelet stops retrying on FailedPrecondition)" },
        { "unauthorized:invalidKey",  Auth, Auth, Auth, Abrt, Auth, Auth, Auth, "wrong Secret" },
        { "unauthorized:missingKey",  Auth, Auth, Auth, Abrt, Auth, Auth, Auth, "no key sent" },
        { "poolRefused",              Prec, Prec, Prec, Abrt, Prec, Prec, Prec, "VM without a usable pool" },
        { "handshakeRefused",         Prec, Prec, Prec, Abrt, Prec, Prec, Prec, "as poolRefused" },
        { "controllerUnresolved",     Intl, Intl, Intl, Abrt, Intl, Intl, Intl, "other agent error" },
        { "hyperVError",              Intl, Intl, Intl, Abrt, Intl, Intl, Intl, "other agent error" },
        { "internalError",            Intl, Intl, Intl, Abrt, Intl, Intl, Intl, "other agent error" },
        { "invalidJson",              Intl, Intl, Intl, Abrt, Intl, Intl, Intl, "protocol error (never sent by us)" },
        { "missingType",              Intl, Intl, Intl, Abrt, Intl, Intl, Intl, "protocol error" },
        { "unknownType",              Intl, Intl, Intl, Abrt, Intl, Intl, Intl, "protocol error (agent too old)" },
        { "invalidMessage",           Intl, Intl, Intl, Abrt, Intl, Intl, Intl, "protocol error" },
        { "messageTooLarge",          Intl, Intl, Intl, Abrt, Intl, Intl, Intl, "protocol error" },
        { "invalidToken",             Intl, Intl, Intl, Abrt, Intl, Intl, Intl, "listVolumes only" },
    };

    private static readonly CsiRpc[] Columns =
    [
        CsiRpc.CreateVolume, CsiRpc.DeleteVolume, CsiRpc.ValidateVolumeCapabilities, CsiRpc.NodeStage,
        CsiRpc.NodeUnstage, CsiRpc.NodeExpand, CsiRpc.NodeGetInfo,
    ];

    [Theory]
    [MemberData(nameof(Table))]
    public void Map_FollowsTheTable(
        string result, StatusCode create, StatusCode delete, StatusCode validate, StatusCode stage, StatusCode unstage,
        StatusCode expand, StatusCode info, string why)
    {
        StatusCode[] expected = [create, delete, validate, stage, unstage, expand, info];
        var failure = Failure(result);

        for (var i = 0; i < Columns.Length; i++)
        {
            var status = ErrorMapping.Map(Columns[i], failure);
            Assert.True(expected[i] == status.Code, $"{result} at {Columns[i]}: expected {expected[i]}, got {status.Code} ({why})");
            if (status.Code != OK)
            {
                Assert.StartsWith("agent: ", status.Message, StringComparison.Ordinal);
                Assert.Contains(result.Split(':')[0], status.Message, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Table))]
    public void GetCapacity_MapsAsNodeGetInfo(
        string result, StatusCode create, StatusCode delete, StatusCode validate, StatusCode stage, StatusCode unstage,
        StatusCode expand, StatusCode info, string why)
    {
        _ = (create, delete, validate, stage, unstage, expand);
        var status = ErrorMapping.Map(CsiRpc.GetCapacity, Failure(result));
        Assert.True(info == status.Code, $"{result} at GetCapacity: expected {info} (as NodeGetInfo), got {status.Code} ({why})");
    }

    [Fact]
    public void Table_HasARowForEveryAgentErrorCode()
    {
        var rows = Table.Select(row => (string)row[0]).ToHashSet(StringComparer.Ordinal);

        foreach (var code in Enum.GetValues<ErrorCode>())
        {
            Assert.True(rows.Contains(ErrorMapping.WireName(code)), $"no row for {code}");
        }
    }

    [Fact]
    public void NodeStage_IsFinalOnlyForTheThreePositiveAnswers()
    {
        // §7: of the attach answers only notFound and volumeInUse may be final (noFreeSlot is ResourceExhausted: non-final).
        foreach (var row in Table)
        {
            var status = ErrorMapping.Map(CsiRpc.NodeStage, Failure((string)row[0]));
            var final = CsiStatus.IsFinalInKubelet(status.Code);
            Assert.True(final == ((string)row[0] is "notFound" or "volumeInUse"), (string)row[0]);
        }
    }

    [Fact]
    public void Message_CarriesTheAgentCodeAndMessage()
    {
        var status = ErrorMapping.Map(CsiRpc.NodeStage, new AgentError(ErrorCode.VolumeInUse, "held by vm-2 on host-b"));

        Assert.Equal("agent: volumeInUse: held by vm-2 on host-b", status.Message);
        Assert.Equal(
            "agent: timeout: no reply within 90 s (the request was sent)",
            ErrorMapping.Map(CsiRpc.NodeStage, new AgentTimeout(TimeSpan.FromSeconds(90), Sent: true)).Message);
        Assert.Equal("", ErrorMapping.Map(CsiRpc.DeleteVolume, new AgentError(ErrorCode.NotFound, "gone")).Message);
    }

    [Fact]
    public void WireName_MatchesTheProtocolsJsonNames()
    {
        Assert.Equal("hyperVError", ErrorMapping.WireName(ErrorCode.HyperVError));
        Assert.Equal("vhdRootUnavailable", ErrorMapping.WireName(ErrorCode.VhdRootUnavailable));
        Assert.Equal("invalidKey", ErrorMapping.WireName(UnauthorizedReason.InvalidKey));
        Assert.Equal("connectionLost", ErrorMapping.WireName(AgentTransportFailureKind.ConnectionLost));
    }

    [Fact]
    public void TryGetReply_SplitsReplyAndFailure()
    {
        AgentResult<VolumeDeletedResponse> ok = new VolumeDeletedResponse { Pool = "p", Name = "n", Deleted = true };
        AgentResult<VolumeDeletedResponse> failed = new AgentTimeout(TimeSpan.FromSeconds(1), Sent: false);

        Assert.True(ErrorMapping.TryGetReply(ok, out var reply, out _));
        Assert.True(reply.Deleted);
        Assert.False(ErrorMapping.TryGetReply(failed, out _, out var failure));
        Assert.IsType<AgentTimeout>(failure.Value);
    }

    internal static AgentFailure Failure(string result) => result switch
    {
        "keyUnavailable" => new AgentKeyUnavailable("the key file can't be read"),
        "unreachable" => new AgentTransportFailure(AgentTransportFailureKind.Unreachable, "connect failed"),
        "connectionLost" => new AgentTransportFailure(AgentTransportFailureKind.ConnectionLost, "reset"),
        "badReply" => new AgentTransportFailure(AgentTransportFailureKind.BadReply, "unexpected reply"),
        "timeout:sent" => new AgentTimeout(TimeSpan.FromSeconds(90), Sent: true),
        "timeout:unsent" => new AgentTimeout(TimeSpan.FromSeconds(90), Sent: false),
        "unauthorized:invalidKey" => new AgentUnauthorized(UnauthorizedReason.InvalidKey, "wrong key"),
        "unauthorized:missingKey" => new AgentUnauthorized(UnauthorizedReason.MissingKey, "no key"),
        "handshakeRefused" => new HandshakeRefusedResponse
        {
            AgentVersion = "0.1.0", CallerVmId = Guid.NewGuid(), Reason = PoolRefusalReason.NoPool, Message = "no pool",
        },
        _ => new AgentError(Enum.GetValues<ErrorCode>().Single(c => ErrorMapping.WireName(c) == result), "detail"),
    };
}
