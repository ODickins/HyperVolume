using HyperVolume.Protocol;

namespace HyperVolume.Agent.Handlers;

/// <summary>Turns one request line into exactly one response. Never throws (except on shutdown cancellation).</summary>
public sealed class RequestDispatcher(HandshakeHandler handshake, VolumeRequestHandler volumes, PoolRequestHandler pools, ILogger<RequestDispatcher> logger)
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
            return request switch
            {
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

    private ErrorResponse Reject(ProtocolError error, CallerContext caller)
    {
        logger.LogWarning("Rejected message from VM {VmId}: {Code}: {Message}", caller.VmId, error.Code, error.Message);
        return error.ToResponse();
    }
}
