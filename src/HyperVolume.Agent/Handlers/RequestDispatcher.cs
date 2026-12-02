using HyperVolume.Protocol;

namespace HyperVolume.Agent.Handlers;

/// <summary>Turns one request line into exactly one response. Never throws.</summary>
public sealed class RequestDispatcher(HandshakeHandler handshake, ILogger<RequestDispatcher> logger)
{
    public AgentResponse Dispatch(ReadOnlySpan<byte> line, CallerContext caller) =>
        ProtocolCodec.DecodeRequest(line) switch
        {
            AgentRequest request => Handle(request, caller),
            ProtocolError error => Reject(error, caller),
        };

    private AgentResponse Handle(AgentRequest request, CallerContext caller)
    {
        try
        {
            return request switch
            {
                HandshakeRequest handshakeRequest => handshake.Handle(handshakeRequest, caller),
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Request from VM {VmId} failed", caller.VmId);
            return new ErrorResponse { Code = ErrorCode.InternalError, Message = "The agent could not process the request; see the agent log." };
        }
    }

    private ErrorResponse Reject(ProtocolError error, CallerContext caller)
    {
        logger.LogWarning("Rejected message from VM {VmId}: {Code}: {Message}", caller.VmId, error.Code, error.Message);
        return error.ToResponse();
    }
}
