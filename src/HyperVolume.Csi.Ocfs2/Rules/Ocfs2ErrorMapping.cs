using System.Collections.Frozen;
using Grpc.Core;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Ocfs2.Agent;
using HyperVolume.Csi.Rules;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.Rules;

/// <summary>The OCFS2 driver's RPCs that call the agent (columns of <see cref="Ocfs2ErrorMapping"/>).</summary>
public enum Ocfs2Rpc
{
    CreateVolume,
    DeleteVolume,
    ValidateVolumeCapabilities,
    NodeStage,
    NodeUnstage,
    NodeExpand,
    NodeGetInfo,
}

/// <summary>Why a shared request has no expected reply.</summary>
public union SharedFailure(AgentError, AgentUnauthorized, AgentKeyUnavailable, AgentTransportFailure, AgentTimeout, SharedRefusedResponse);

/// <summary>
/// The OCFS2 driver's own error mapping (plan 07 D10; the existing <c>Rules/ErrorMapping</c> table is unchanged): the
/// existing driver's classes (<see cref="ErrorMapping.Classify(ErrorCode)"/>) in an OCFS2 table, plus
/// <c>sharedRefused</c>: <c>FailedPrecondition</c> at CreateVolume/DeleteVolume/Validate and NodeExpand, <c>Aborted</c>
/// at NodeStage/NodeUnstage (the final-code rule: the VM-setting refusals come before "attached to the caller?", so the
/// volume may already be attached), <c>Unavailable</c> at NodeGetInfo.
/// </summary>
public static class Ocfs2ErrorMapping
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

    /// <summary>The shared-refusal row; not a <see cref="FailureClass"/> (that enum belongs to the existing driver).</summary>
    private static readonly StatusCode[] Refused = [Precondition, Precondition, Precondition, Aborted, Aborted, Precondition, Unavailable];

    private static readonly FrozenDictionary<FailureClass, StatusCode[]> Table = new Dictionary<FailureClass, StatusCode[]>
    {
        //                                  Create        Delete        Validate      NodeStage    NodeUnstage   NodeExpand    NodeGetInfo
        [FailureClass.Transient] =         [Unavailable,  Unavailable,  Unavailable,  Unavailable, Unavailable,  Unavailable,  Unavailable],
        [FailureClass.Timeout] =           [Deadline,     Deadline,     Deadline,     Deadline,    Deadline,     Deadline,     Deadline],
        [FailureClass.QuotaOrSpace] =      [Range,        Internal,     Internal,     Aborted,     Internal,     Range,        Internal],
        [FailureClass.AlreadyExists] =     [Exists,       Internal,     Internal,     Aborted,     Internal,     Internal,     Internal],
        [FailureClass.InvalidArgument] =   [Invalid,      Invalid,      Invalid,      Aborted,     Invalid,      Invalid,      Internal],
        [FailureClass.NotFound] =          [Internal,     Ok,           NotFound,     NotFound,    Ok,           NotFound,     Internal],
        [FailureClass.VolumeInUse] =       [Internal,     Precondition, Internal,     Precondition, Internal,    Unavailable,  Internal],
        [FailureClass.LeaseConflict] =     [Internal,     Internal,     Internal,     Aborted,     Internal,     Aborted,      Internal],
        [FailureClass.NoFreeSlot] =        [Internal,     Internal,     Internal,     Exhausted,   Internal,     Internal,     Internal],
        [FailureClass.StorageIdMismatch] = [Precondition, Precondition, Precondition, Aborted,     Aborted,      Precondition, Internal],
        [FailureClass.Checkpoints] =       [Internal,     Precondition, Internal,     Aborted,     Precondition, Unavailable,  Internal],
        [FailureClass.PoolSuspended] =     [Precondition, Internal,     Internal,     Aborted,     Internal,     Unavailable,  Internal],
        [FailureClass.Unauthorized] =      [Unauthenticated, Unauthenticated, Unauthenticated, Aborted, Unauthenticated, Unauthenticated, Unauthenticated],
        [FailureClass.PoolRefused] =       [Precondition, Precondition, Precondition, Aborted,     Precondition, Precondition, Precondition],
        [FailureClass.Other] =             [Internal,     Internal,     Internal,     Aborted,     Internal,     Internal,     Internal],
    }.ToFrozenDictionary();

    public static StatusCode CodeFor(SharedFailure failure, Ocfs2Rpc rpc) => failure.Value switch
    {
        SharedRefusedResponse => Refused[(int)rpc],
        AgentError error => Table[ErrorMapping.Classify(error.Code)][(int)rpc],
        AgentUnauthorized => Table[FailureClass.Unauthorized][(int)rpc],
        AgentKeyUnavailable or AgentTransportFailure => Table[FailureClass.Transient][(int)rpc],
        AgentTimeout => Table[FailureClass.Timeout][(int)rpc],
        _ => Table[FailureClass.Other][(int)rpc],
    };

    public static CsiStatus Map(Ocfs2Rpc rpc, SharedFailure failure)
    {
        var code = CodeFor(failure, rpc);
        return code == StatusCode.OK ? CsiStatus.Ok : new CsiStatus(code, Describe(failure));
    }

    public static string Describe(SharedFailure failure) => failure.Value switch
    {
        SharedRefusedResponse refused => $"agent: sharedRefused: {ErrorMapping.WireName(refused.Reason)}: {refused.Message}",
        AgentError error => ErrorMapping.Describe(error),
        AgentUnauthorized unauthorized => ErrorMapping.Describe(unauthorized),
        AgentKeyUnavailable unavailable => ErrorMapping.Describe(unavailable),
        AgentTransportFailure transport => ErrorMapping.Describe(transport),
        AgentTimeout timeout => ErrorMapping.Describe(timeout),
        _ => "agent: unknown failure",
    };

    /// <summary>Whether this is the agent's <c>error</c> with <paramref name="code"/>.</summary>
    public static bool Is(SharedFailure failure, ErrorCode code) => failure.Value is AgentError error && error.Code == code;

    public static bool TryGet<T>(SharedResult<T> result, out T reply, out SharedFailure failure)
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
            case SharedRefusedResponse refused:
                failure = refused;
                break;
            default:
                throw new InvalidOperationException("A shared result with no value.");
        }

        reply = null!;
        return false;
    }

    /// <summary>The metric's result label for anything but the expected reply (bounded: codes and kinds only).</summary>
    public static string ResultLabel<T>(SharedResult<T> result)
        where T : class => result.Value switch
        {
            SharedRefusedResponse refused => "sharedRefused:" + ErrorMapping.WireName(refused.Reason),
            AgentError error => ErrorMapping.WireName(error.Code),
            AgentUnauthorized => "unauthorized",
            AgentKeyUnavailable => "keyUnavailable",
            AgentTransportFailure failure => ErrorMapping.WireName(failure.Kind),
            AgentTimeout => "timeout",
            _ => "other",
        };
}
