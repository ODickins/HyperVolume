using HyperVolume.Protocol;

namespace HyperVolume.Csi.Agent;

/// <summary>The agent answered with an <c>error</c> reply.</summary>
public sealed record AgentError(ErrorCode Code, string Message)
{
    /// <summary>The codes the agent documents as retryable (CLAUDE.md, Wire protocol).</summary>
    public bool IsRetryable => Code is ErrorCode.NotReady or ErrorCode.VhdRootUnavailable or ErrorCode.InCheckpointChain
        or ErrorCode.VmHasCheckpoints or ErrorCode.ClusterConfigUnavailable or ErrorCode.PoolKeyUnavailable;
}

/// <summary>The agent refused the key (<c>unauthorized</c>), after the client's one re-read-and-retry where allowed.</summary>
public sealed record AgentUnauthorized(UnauthorizedReason Reason, string Message);

/// <summary>The key file (the mounted <c>hypervolume-auth</c> Secret) couldn't be read; nothing was sent.</summary>
public sealed record AgentKeyUnavailable(string Message);

public enum AgentTransportFailureKind
{
    /// <summary>No connection could be opened (connect failed, or the client is backing off after failures).</summary>
    Unreachable,

    /// <summary>The connection closed or failed before the reply, also after the one reconnect-and-resend.</summary>
    ConnectionLost,

    /// <summary>The reply couldn't be decoded, or isn't a reply to this request.</summary>
    BadReply,
}

/// <summary>The request didn't get a reply for a reason other than a timeout.</summary>
public sealed record AgentTransportFailure(AgentTransportFailureKind Kind, string Message);

/// <summary>No reply within <paramref name="Timeout"/>, counted from when the request was queued.</summary>
/// <param name="Sent">The request reached a connection (so the agent may have acted on it), or was still waiting for one.</param>
public sealed record AgentTimeout(TimeSpan Timeout, bool Sent);

/// <summary>A typed agent call: the expected reply, or why there isn't one.</summary>
public union AgentResult<T>(T, AgentError, AgentUnauthorized, AgentKeyUnavailable, AgentTransportFailure, AgentTimeout)
    where T : class;

/// <summary><c>handshake</c>: like <see cref="AgentResult{T}"/>, plus the agent's refusal of a VM without a usable pool.</summary>
public union HandshakeResult(
    HandshakeResponse,
    HandshakeRefusedResponse,
    AgentError,
    AgentUnauthorized,
    AgentKeyUnavailable,
    AgentTransportFailure,
    AgentTimeout);

/// <summary>What the connection pool returns for one request: the agent's reply, or why there is none.</summary>
public union AgentExchangeResult(AgentResponse, AgentKeyUnavailable, AgentTransportFailure, AgentTimeout);
