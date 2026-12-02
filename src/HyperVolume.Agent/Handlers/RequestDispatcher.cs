using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Pools;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Handlers;

/// <summary>
/// Turns one request line into exactly one response. Never throws (except on shutdown cancellation). Every request
/// except <c>ping</c> goes through <see cref="RequestAuthoriser"/> first (VM identity → pool, and that pool's key).
/// </summary>
public sealed class RequestDispatcher(
    RequestAuthoriser authoriser,
    HandshakeHandler handshake, VolumeRequestHandler volumes, PoolRequestHandler pools, ProtocolErrorLog protocolErrors,
    ILogger<RequestDispatcher> logger)
{
    public Task<AgentResponse> DispatchAsync(ReadOnlySpan<byte> line, CallerContext caller, CancellationToken cancellationToken) =>
        ProtocolCodec.DecodeRequest(line) switch
        {
            AgentRequest request => HandleAsync(request, caller, cancellationToken),
            ProtocolError error => Task.FromResult<AgentResponse>(Reject(error, caller)),
        };

    private async Task<AgentResponse> HandleAsync(AgentRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        try
        {
            if (request.Value is PingRequest)
            {
                return new PongResponse { AgentVersion = AgentInfo.Version };
            }

            var key = (request.Value as IAuthenticatedRequest)?.AuthKey;
            switch ((await authoriser.AuthoriseAsync(key, caller.VmId, cancellationToken).ConfigureAwait(false)).Value)
            {
                case Authorised authorised:
                    caller = caller with { AuthorisedPool = authorised.Pool.Name };
                    break;
                case PoolRefused refused:
                    // No pool: the existing refusal (handshakeRefused for a handshake, poolRefused otherwise), built from
                    // the authoriser's own result. Never hand a handler an unauthorised context: the inventory may have
                    // changed since, and a handler would read it again.
                    return request.Value is HandshakeRequest
                        ? handshake.Refused(refused, caller)
                        : new ErrorResponse { Code = ErrorCode.PoolRefused, Message = HandshakeHandler.RefusalMessage };
                case ErrorResponse error:
                    return error;
                case UnauthorizedResponse unauthorized:
                    return unauthorized;
                default:
                    return new ErrorResponse { Code = ErrorCode.InternalError, Message = "Unexpected authorisation result." };
            }

            return request switch
            {
                PingRequest => new PongResponse { AgentVersion = AgentInfo.Version },
                HandshakeRequest handshakeRequest => handshake.Handle(handshakeRequest, caller),
                CreateVolumeRequest create => await volumes.CreateAsync(create, caller, cancellationToken).ConfigureAwait(false),
                AttachVolumeRequest attach => await volumes.AttachAsync(attach, caller, cancellationToken).ConfigureAwait(false),
                DetachVolumeRequest detach => await volumes.DetachAsync(detach, caller, cancellationToken).ConfigureAwait(false),
                ResizeVolumeRequest resize => await volumes.ResizeAsync(resize, caller, cancellationToken).ConfigureAwait(false),
                DeleteVolumeRequest delete => await volumes.DeleteAsync(delete, caller, cancellationToken).ConfigureAwait(false),
                CapacityRequest capacity => await pools.CapacityAsync(capacity, caller, cancellationToken).ConfigureAwait(false),
                ListVolumesRequest list => await pools.ListVolumesAsync(list, caller, cancellationToken).ConfigureAwait(false),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Request from VM {VmId} failed", caller.VmId);
            return new ErrorResponse { Code = ErrorCode.InternalError, Message = "The agent could not process the request; see the agent log." };
        }
    }

    /// <summary>
    /// A message that couldn't be decoded. The reply (to the sender only) keeps the parser's detail; the log gets only the
    /// code, never the parser's message (it can quote characters of the message, an <c>authKey</c> included), and at most
    /// once per minute per VM.
    /// </summary>
    private ErrorResponse Reject(ProtocolError error, CallerContext caller)
    {
        if (protocolErrors.ShouldLog(caller.VmId, out var suppressed))
        {
            logger.LogWarning(
                "Rejected a malformed message from VM {VmId}: {Code}. {Suppressed} similar message(s) from this VM were not logged.",
                caller.VmId, error.Code, suppressed);
        }

        return error.ToResponse();
    }
}
