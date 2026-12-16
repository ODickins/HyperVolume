using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json.Serialization;
using Grpc.Core;
using HyperVolume.Csi.Agent;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Rules;

/// <summary>The CSI RPCs that call the agent, for <see cref="ErrorMapping"/>.</summary>
public enum CsiRpc
{
    CreateVolume,
    DeleteVolume,
    ValidateVolumeCapabilities,

    /// <summary>The <c>attachVolume</c> call of NodeStage (§7's final-code rule then applies on top: <see cref="NodeStageRules"/>).</summary>
    NodeStage,

    /// <summary>NodeUnstage's <c>getVolume</c> and <c>detachVolume</c> calls.</summary>
    NodeUnstage,
    NodeExpand,

    /// <summary>NodeGetInfo / readiness (<c>handshake</c>).</summary>
    NodeGetInfo,

    /// <summary>GetCapacity's <c>capacity</c> call (capacity tracking): like NodeGetInfo, never OK.</summary>
    GetCapacity,
}

/// <summary>Any agent call's answer other than the expected reply.</summary>
public union AgentFailure(AgentError, AgentUnauthorized, AgentKeyUnavailable, AgentTransportFailure, AgentTimeout, HandshakeRefusedResponse);

/// <summary>The rows of design §11's table: agent results that map alike.</summary>
public enum FailureClass
{
    /// <summary><c>notReady</c>, <c>vhdRootUnavailable</c>, <c>clusterConfigUnavailable</c>, <c>poolKeyUnavailable</c>, connection failures, an unreadable key file.</summary>
    Transient,

    /// <summary>The client's own timeout (counted from enqueue).</summary>
    Timeout,

    /// <summary><c>quotaExceeded</c>, <c>insufficientSpace</c>.</summary>
    QuotaOrSpace,
    AlreadyExists,
    InvalidArgument,

    /// <summary>Confirmed by the agent's three-way stat.</summary>
    NotFound,
    VolumeInUse,

    /// <summary>Attached to the caller, but its lease is another VM's or corrupt.</summary>
    LeaseConflict,
    NoFreeSlot,
    StorageIdMismatch,

    /// <summary><c>inCheckpointChain</c>, <c>vmHasCheckpoints</c>.</summary>
    Checkpoints,

    /// <summary><c>poolSuspended</c>: an administrator stopped creates and expansions in the pool.</summary>
    PoolSuspended,

    /// <summary><c>unauthorized</c> (<c>missingKey</c>, <c>invalidKey</c>).</summary>
    Unauthorized,

    /// <summary><c>poolRefused</c>, <c>handshakeRefused</c>.</summary>
    PoolRefused,

    /// <summary><c>controllerUnresolved</c>, <c>hyperVError</c>, protocol errors, any other agent code.</summary>
    Other,
}

/// <summary>
/// Design §11: agent result × RPC → gRPC status. The message always starts with the agent code
/// (<c>agent: volumeInUse: …</c>): node-RPC errors reach the pod as kubelet events through it. §11's "—" cells (results an
/// RPC isn't expected to see) map as <see cref="FailureClass.Other"/>. Two columns aren't in §11 and are derived:
/// ValidateVolumeCapabilities (§5: <c>notFound</c> → NotFound, otherwise as CreateVolume), NodeGetInfo (handshake:
/// as CreateVolume, never OK) and GetCapacity (as NodeGetInfo).
/// </summary>
public static class ErrorMapping
{
    private const StatusCode Ok = StatusCode.OK;
    private const StatusCode Unavailable = StatusCode.Unavailable;
    private const StatusCode Deadline = StatusCode.DeadlineExceeded;
    private const StatusCode Range = StatusCode.OutOfRange;
    private const StatusCode Exists = StatusCode.AlreadyExists;
    private const StatusCode Invalid = StatusCode.InvalidArgument;
    private const StatusCode NotFound = StatusCode.NotFound;
    private const StatusCode Precondition = StatusCode.FailedPrecondition;
    private const StatusCode Aborted = StatusCode.Aborted;
    private const StatusCode Exhausted = StatusCode.ResourceExhausted;
    private const StatusCode Internal = StatusCode.Internal;
    private const StatusCode Unauthenticated = StatusCode.Unauthenticated;

    /// <summary>One row per failure class; columns in <see cref="CsiRpc"/> order.</summary>
    /// <remarks>
    /// NodeExpand never answers FailedPrecondition for a condition that clears by itself (volumeInUse, checkpoints,
    /// poolSuspended): kubelet reads FailedPrecondition from NodeExpandVolume as "not expandable on this node until it is
    /// mounted again" and stops retrying until the pod restarts (seen on a real host: a resumed pool's expansion stayed
    /// NodeResizeInProgress). Unavailable is retried with back-off. storageIdMismatch stays FailedPrecondition: only a
    /// restage clears it.
    /// </remarks>
    private static readonly FrozenDictionary<FailureClass, StatusCode[]> Table = new Dictionary<FailureClass, StatusCode[]>
    {
        //                                  Create        Delete        Validate      NodeStage  NodeUnstage   NodeExpand    NodeGetInfo  GetCapacity
        [FailureClass.Transient] =       [Unavailable,  Unavailable,  Unavailable,  Unavailable, Unavailable, Unavailable,  Unavailable, Unavailable],
        [FailureClass.Timeout] =         [Deadline,     Deadline,     Deadline,     Deadline,  Deadline,      Deadline,     Deadline, Deadline],
        [FailureClass.QuotaOrSpace] =    [Range,        Internal,     Internal,     Aborted,   Internal,      Range,        Internal, Internal],
        [FailureClass.AlreadyExists] =   [Exists,       Internal,     Internal,     Aborted,   Internal,      Internal,     Internal, Internal],
        [FailureClass.InvalidArgument] = [Invalid,      Invalid,      Invalid,      Aborted,   Invalid,       Invalid,      Internal, Internal],
        [FailureClass.NotFound] =        [Internal,     Ok,           NotFound,     NotFound,  Ok,            NotFound,     Internal, Internal],
        [FailureClass.VolumeInUse] =     [Internal,     Precondition, Internal,     Precondition, Internal,   Unavailable,  Internal, Internal],
        [FailureClass.LeaseConflict] =   [Internal,     Internal,     Internal,     Aborted,   Internal,      Aborted,      Internal, Internal],
        [FailureClass.NoFreeSlot] =      [Internal,     Internal,     Internal,     Exhausted, Internal,      Internal,     Internal, Internal],
        [FailureClass.StorageIdMismatch] = [Precondition, Precondition, Precondition, Aborted, Aborted,       Precondition, Internal, Internal],
        [FailureClass.Checkpoints] =     [Internal,     Precondition, Internal,     Aborted,   Precondition,  Unavailable,  Internal, Internal],
        [FailureClass.PoolSuspended] =   [Precondition, Internal,     Internal,     Aborted,   Internal,      Unavailable,  Internal, Internal],
        [FailureClass.Unauthorized] =    [Unauthenticated, Unauthenticated, Unauthenticated, Aborted, Unauthenticated, Unauthenticated, Unauthenticated, Unauthenticated],
        [FailureClass.PoolRefused] =     [Precondition, Precondition, Precondition, Aborted,   Precondition,  Precondition, Precondition, Precondition],
        [FailureClass.Other] =           [Internal,     Internal,     Internal,     Aborted,   Internal,      Internal,     Internal, Internal],
    }.ToFrozenDictionary();

    /// <summary>The gRPC code for a failure class at an RPC (the table, as data).</summary>
    public static StatusCode CodeFor(FailureClass failureClass, CsiRpc rpc) => Table[failureClass][(int)rpc];

    /// <summary>The status an RPC answers for an agent failure; the message names the agent code first.</summary>
    public static CsiStatus Map(CsiRpc rpc, AgentFailure failure)
    {
        var code = CodeFor(Classify(failure), rpc);
        return code == StatusCode.OK ? CsiStatus.Ok : new CsiStatus(code, Describe(failure));
    }

    public static FailureClass Classify(AgentFailure failure) => failure.Value switch
    {
        AgentError error => Classify(error.Code),
        AgentUnauthorized => FailureClass.Unauthorized,
        AgentKeyUnavailable => FailureClass.Transient,
        AgentTransportFailure => FailureClass.Transient,
        AgentTimeout => FailureClass.Timeout,
        HandshakeRefusedResponse => FailureClass.PoolRefused,
        _ => FailureClass.Other,
    };

    public static FailureClass Classify(ErrorCode code) => code switch
    {
        ErrorCode.NotReady or ErrorCode.VhdRootUnavailable or ErrorCode.ClusterConfigUnavailable or ErrorCode.PoolKeyUnavailable
            => FailureClass.Transient,
        ErrorCode.QuotaExceeded or ErrorCode.InsufficientSpace => FailureClass.QuotaOrSpace,
        ErrorCode.AlreadyExists => FailureClass.AlreadyExists,
        ErrorCode.InvalidArgument => FailureClass.InvalidArgument,
        ErrorCode.NotFound => FailureClass.NotFound,
        ErrorCode.VolumeInUse => FailureClass.VolumeInUse,
        ErrorCode.LeaseConflict => FailureClass.LeaseConflict,
        ErrorCode.NoFreeSlot => FailureClass.NoFreeSlot,
        ErrorCode.StorageIdMismatch => FailureClass.StorageIdMismatch,
        ErrorCode.InCheckpointChain or ErrorCode.VmHasCheckpoints => FailureClass.Checkpoints,
        ErrorCode.PoolSuspended => FailureClass.PoolSuspended,
        ErrorCode.PoolRefused => FailureClass.PoolRefused,
        _ => FailureClass.Other,
    };

    /// <summary><c>agent: &lt;code&gt;: &lt;message&gt;</c>, with a code for the client-side failures too.</summary>
    public static string Describe(AgentFailure failure) => failure.Value switch
    {
        AgentError error => $"agent: {WireName(error.Code)}: {error.Message}",
        AgentUnauthorized unauthorized =>
            $"agent: unauthorized: {WireName(unauthorized.Reason)}: {unauthorized.Message} (check the hypervolume-auth Secret)",
        AgentKeyUnavailable unavailable => $"agent: keyUnavailable: {unavailable.Message}",
        AgentTransportFailure transport => $"agent: {WireName(transport.Kind)}: {transport.Message}",
        AgentTimeout timeout =>
            $"agent: timeout: no reply within {timeout.Timeout.TotalSeconds:0} s ({(timeout.Sent ? "the request was sent" : "the request wasn't sent")})",
        HandshakeRefusedResponse refused => $"agent: handshakeRefused: {WireName(refused.Reason)}: {refused.Message}",
        _ => "agent: unknown failure",
    };

    /// <summary>Splits an agent call's result into its reply or its failure.</summary>
    public static bool TryGetReply<T>(AgentResult<T> result, out T reply, out AgentFailure failure)
        where T : class
    {
        switch (result.Value)
        {
            case T ok:
                reply = ok;
                failure = default!;
                return true;
            case AgentError error:
                failure = error;
                break;
            case AgentUnauthorized unauthorized:
                failure = unauthorized;
                break;
            case AgentKeyUnavailable unavailable:
                failure = unavailable;
                break;
            case AgentTransportFailure transport:
                failure = transport;
                break;
            case AgentTimeout timeout:
                failure = timeout;
                break;
            default:
                throw new InvalidOperationException("An agent result with no value.");
        }

        reply = null!;
        return false;
    }

    /// <summary>Splits a handshake's result into the handshake or its failure (a refusal included).</summary>
    public static bool TryGetHandshake(HandshakeResult result, out HandshakeResponse handshake, out AgentFailure failure)
    {
        handshake = null!;
        failure = default!;
        switch (result.Value)
        {
            case HandshakeResponse ok:
                handshake = ok;
                return true;
            case HandshakeRefusedResponse refused:
                failure = refused;
                return false;
            case AgentError error:
                failure = error;
                return false;
            case AgentUnauthorized unauthorized:
                failure = unauthorized;
                return false;
            case AgentKeyUnavailable unavailable:
                failure = unavailable;
                return false;
            case AgentTransportFailure transport:
                failure = transport;
                return false;
            case AgentTimeout timeout:
                failure = timeout;
                return false;
            default:
                throw new InvalidOperationException("A handshake result with no value.");
        }
    }

    /// <summary>An enum value as it appears on the wire (<see cref="JsonStringEnumMemberNameAttribute"/>), else camelCase.</summary>
    /// <remarks>
    /// The annotation keeps every enum field (and its attributes) in the Native AOT image, so the attribute lookup
    /// below always sees what the source declares.
    /// </remarks>
    public static string WireName<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] TEnum>(TEnum value)
        where TEnum : struct, Enum
    {
        var name = value.ToString();
        var attribute = typeof(TEnum).GetField(name)?.GetCustomAttribute<JsonStringEnumMemberNameAttribute>();
        return attribute?.Name ?? (name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..]);
    }
}
