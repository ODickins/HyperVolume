using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Shared;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Handlers;

/// <summary>The reply to one request line. <see cref="Authorised"/>: the request passed the key check.</summary>
public sealed record DispatchResult(AgentResponse Response, bool Authorised);

/// <summary>
/// Turns one request line into exactly one response. Never throws (except on shutdown cancellation). Every request
/// except <c>ping</c> goes through <see cref="RequestAuthoriser"/> first (VM identity → pool, and that pool's key).
/// </summary>
public sealed class RequestDispatcher(
    RequestAuthoriser authoriser,
    HandshakeHandler handshake, VolumeRequestHandler volumes, PoolRequestHandler pools, ProtocolErrorLog protocolErrors,
    ILogger<RequestDispatcher> logger,
    SharedVolumeRequestHandler? shared = null)
{
    private readonly SharedVolumeRequestHandler _shared = shared ?? new SharedVolumeRequestHandler();

    public Task<AgentResponse> DispatchAsync(ReadOnlySpan<byte> line, CallerContext caller, CancellationToken cancellationToken) =>
        ResponseOf(DispatchRequestAsync(line, caller, cancellationToken));

    /// <summary>
    /// Like <see cref="DispatchAsync"/>, and says whether the request passed authorisation (connection lifetime).
    /// <paramref name="onAuthorised"/> runs as soon as the key check passes, before the handler (which can take a while);
    /// false means the connection was evicted meanwhile, and the handler doesn't run (R4-008).
    /// </summary>
    public Task<DispatchResult> DispatchRequestAsync(ReadOnlySpan<byte> line, CallerContext caller, CancellationToken cancellationToken, Func<bool>? onAuthorised = null) =>
        ProtocolCodec.DecodeRequest(line) switch
        {
            AgentRequest request => HandleAsync(request, caller, onAuthorised, cancellationToken),
            ProtocolError error => Task.FromResult(new DispatchResult(Reject(error, caller), Authorised: false)),
        };

    private static async Task<AgentResponse> ResponseOf(Task<DispatchResult> result) => (await result.ConfigureAwait(false)).Response;

    private async Task<DispatchResult> HandleAsync(AgentRequest request, CallerContext caller, Func<bool>? onAuthorised, CancellationToken cancellationToken)
    {
        var authorised = false;
        var evicted = false;
        try
        {
            if (request.Value is PingRequest)
            {
                return new DispatchResult(new PongResponse { AgentVersion = AgentInfo.Version }, Authorised: false);
            }

            var key = (request.Value as IAuthenticatedRequest)?.AuthKey;
            switch ((await authoriser.AuthoriseAsync(key, caller.VmId, cancellationToken).ConfigureAwait(false)).Value)
            {
                case Authorised ok:
                    caller = caller with { AuthorisedPool = ok.Pool.Name };
                    authorised = true;
                    if (onAuthorised?.Invoke() == false)
                    {
                        evicted = true;
                        throw new OperationCanceledException("The connection was closed before its request could run.");
                    }

                    break;
                case PoolRefused refused:
                    // No pool: the existing refusal (handshakeRefused for a handshake, poolRefused otherwise), built from
                    // the authoriser's own result. Never hand a handler an unauthorised context: the inventory may have
                    // changed since, and a handler would read it again.
                    return new DispatchResult(request.Value is HandshakeRequest
                        ? handshake.Refused(refused, caller)
                        : new ErrorResponse { Code = ErrorCode.PoolRefused, Message = HandshakeHandler.RefusalMessage }, Authorised: false);
                case ErrorResponse error:
                    return new DispatchResult(error, Authorised: false);
                case UnauthorizedResponse unauthorized:
                    return new DispatchResult(unauthorized, Authorised: false);
                default:
                    return new DispatchResult(new ErrorResponse { Code = ErrorCode.InternalError, Message = "Unexpected authorisation result." }, Authorised: false);
            }

            AgentResponse response = request switch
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
                GetVolumeRequest get => await pools.GetVolumeAsync(get, caller, cancellationToken).ConfigureAwait(false),
                CreateSharedVolumeRequest create => await _shared.CreateAsync(create, caller, cancellationToken).ConfigureAwait(false),
                AttachSharedVolumeRequest attach => await _shared.AttachAsync(attach, caller, cancellationToken).ConfigureAwait(false),
                FormatSharedVolumeRequest format => await _shared.FormatAsync(format, caller, cancellationToken).ConfigureAwait(false),
                DetachSharedVolumeRequest detach => await _shared.DetachAsync(detach, caller, cancellationToken).ConfigureAwait(false),
                ResizeSharedVolumeRequest resize => await _shared.ResizeAsync(resize, caller, cancellationToken).ConfigureAwait(false),
                DeleteSharedVolumeRequest delete => await _shared.DeleteAsync(delete, caller, cancellationToken).ConfigureAwait(false),
                GetSharedVolumeRequest get => await _shared.GetAsync(get, caller, cancellationToken).ConfigureAwait(false),
                GetSharedVolumeSizeRequest getSize => await _shared.GetSizeAsync(getSize, caller, cancellationToken).ConfigureAwait(false),
                GetSharedNodeStatusRequest status => await _shared.GetNodeStatusAsync(status, caller, cancellationToken).ConfigureAwait(false),
                GetSharedClusterRecordRequest getRecord => await _shared.GetClusterRecordAsync(getRecord, caller, cancellationToken).ConfigureAwait(false),
                PutSharedClusterRecordRequest putRecord => await _shared.PutClusterRecordAsync(putRecord, caller, cancellationToken).ConfigureAwait(false),
            };
            return new DispatchResult(response, authorised);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || evicted)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Request from VM {VmId} failed", caller.VmId);
            return new DispatchResult(new ErrorResponse { Code = ErrorCode.InternalError, Message = "The agent could not process the request; see the agent log." }, authorised);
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
