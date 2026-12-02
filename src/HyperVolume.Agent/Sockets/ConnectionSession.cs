using System.Net.Sockets;
using HyperVolume.Agent.Handlers;
using HyperVolume.Protocol;
using HyperVolume.Transport;

namespace HyperVolume.Agent.Sockets;

/// <param name="MaxFailedRequests">
/// After this many failed requests on one connection, it is closed: <c>unauthorized</c> replies, and, on a connection
/// that has never sent an authorised request, <c>poolKeyUnavailable</c> and <c>vhdRootUnavailable</c> too (R4-004).
/// </param>
/// <param name="MaxProtocolErrors">
/// After this many replies to messages that couldn't be decoded (<c>invalidJson</c>, <c>missingType</c>,
/// <c>unknownType</c>, <c>invalidMessage</c>) on one connection, it is closed.
/// </param>
/// <param name="IdleTimeout">
/// A connection with no request for this long is closed. Blank lines are not requests: they don't reset the timer.
/// </param>
public sealed record ConnectionLimits(TimeSpan IdleTimeout, int MaxMessageBytes, int MaxFailedRequests = 3, int MaxProtocolErrors = 10)
{
    public static ConnectionLimits Default { get; } = new(TimeSpan.FromSeconds(30), ProtocolInfo.MaxMessageBytes);

    /// <summary>
    /// Hard lifetime of a connection that hasn't sent an authorised request yet (only <c>ping</c>s, blank lines, failures):
    /// counted from when it opened, whatever it sends, so keyless callers can't hold connection slots for ever.
    /// </summary>
    public TimeSpan UnauthenticatedLifetime { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Request/response loop for one connection: one NDJSON response per NDJSON request. Closed after
/// <see cref="ConnectionLimits.IdleTimeout"/> without a request (blank lines don't count), and after
/// <see cref="ConnectionLimits.UnauthenticatedLifetime"/> if no request on it has passed authorisation yet. With an
/// <see cref="AdmittedConnection"/>, it reports its first authorised request (from then on it is never evicted) and
/// closes when <see cref="ConnectionAdmission"/> evicts it to make room (R3-001). Deadlines use
/// <paramref name="timeProvider"/> (monotonic clock and timers), so tests drive them deterministically.
/// </summary>
public sealed class ConnectionSession(RequestDispatcher dispatcher, ConnectionLimits limits, TimeProvider timeProvider, ILogger<ConnectionSession> logger)
{
    public Task RunAsync(Stream stream, CallerContext caller, CancellationToken cancellationToken) =>
        RunAsync(stream, caller, connection: null, cancellationToken);

    /// <param name="connection">The connection's admission slot, or null when it isn't subject to admission (tests).</param>
    /// <param name="cancellationToken">Agent shutdown.</param>
    public async Task RunAsync(Stream stream, CallerContext caller, AdmittedConnection? connection, CancellationToken cancellationToken)
    {
        logger.LogDebug("Connection from VM {VmId} opened", caller.VmId);
        // Shutdown or eviction: either ends the connection, whatever it is doing.
        using var scope = connection is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connection.Evicted);
        var token = scope?.Token ?? cancellationToken;
        Action? onAuthorised = connection is null ? null : connection.MarkAuthorised;
        var reader = new NdjsonLineReader(stream, limits.MaxMessageBytes);
        var failures = 0;
        var protocolErrors = 0;
        var opened = timeProvider.GetTimestamp();
        var lastRequest = opened;
        var authorised = false;
        try
        {
            while (true)
            {
                // Both deadlines are absolute: a blank line doesn't move either, a ping only moves the idle one.
                var now = timeProvider.GetTimestamp();
                var wait = limits.IdleTimeout - timeProvider.GetElapsedTime(lastRequest, now);
                var lifetimeBound = false;
                if (!authorised)
                {
                    var lifetimeLeft = limits.UnauthenticatedLifetime - timeProvider.GetElapsedTime(opened, now);
                    if (lifetimeLeft < wait)
                    {
                        wait = lifetimeLeft;
                        lifetimeBound = true;
                    }
                }

                LineReadResult read;
                try
                {
                    if (wait <= TimeSpan.Zero)
                    {
                        throw new OperationCanceledException();
                    }

                    using var timer = new CancellationTokenSource(wait, timeProvider);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timer.Token);
                    read = await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    if (lifetimeBound)
                    {
                        logger.LogDebug("Connection from VM {VmId} sent no authorised request within {Lifetime}; closing", caller.VmId, limits.UnauthenticatedLifetime);
                    }
                    else
                    {
                        logger.LogDebug("Connection from VM {VmId} idle for {Timeout}; closing", caller.VmId, limits.IdleTimeout);
                    }

                    return;
                }

                switch (read)
                {
                    case EndOfStream:
                        return;

                    case LineTooLong tooLong:
                        logger.LogWarning("Message from VM {VmId} exceeded {MaxBytes} bytes; closing connection", caller.VmId, tooLong.MaxBytes);
                        await SendAsync(stream, new ErrorResponse
                        {
                            Code = ErrorCode.MessageTooLarge,
                            Message = $"Messages are limited to {tooLong.MaxBytes} bytes per line.",
                        }, token).ConfigureAwait(false);
                        return;

                    case LineRead line when IsBlank(line.Bytes.Span):
                        continue;

                    case LineRead line:
                        var pending = dispatcher.DispatchRequestAsync(line.Bytes.Span, caller, token, onAuthorised);
                        var outcome = await pending.ConfigureAwait(false);
                        var response = outcome.Response;
                        authorised |= outcome.Authorised;
                        lastRequest = timeProvider.GetTimestamp();
                        await SendAsync(stream, response, token).ConfigureAwait(false);
                        if (IsFailure(response, authorised) && ++failures >= limits.MaxFailedRequests)
                        {
                            logger.LogDebug("Closing connection from VM {VmId} after {Count} failed requests", caller.VmId, failures);
                            return;
                        }

                        if (response.Value is ErrorResponse { Code: ErrorCode.InvalidJson or ErrorCode.MissingType or ErrorCode.UnknownType or ErrorCode.InvalidMessage }
                            && ++protocolErrors >= limits.MaxProtocolErrors)
                        {
                            logger.LogDebug("Closing connection from VM {VmId} after {Count} malformed messages", caller.VmId, protocolErrors);
                            return;
                        }

                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (connection is { IsEvicted: true })
        {
            logger.LogDebug("Connection from VM {VmId} closed to make room for a new one: it never sent an authorised request", caller.VmId);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            logger.LogWarning(ex, "Connection from VM {VmId} failed", caller.VmId);
        }
        finally
        {
            logger.LogDebug("Connection from VM {VmId} closed", caller.VmId);
        }
    }

    private async Task SendAsync(Stream stream, AgentResponse response, CancellationToken cancellationToken)
    {
        using var timer = new CancellationTokenSource(limits.IdleTimeout, timeProvider);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        await NdjsonLineWriter.WriteLineAsync(stream, ProtocolCodec.Encode(response), timeout.Token).ConfigureAwait(false);
    }

    private static bool IsFailure(AgentResponse response, bool authorised) =>
        response.Value is UnauthorizedResponse
        || (!authorised && response.Value is ErrorResponse { Code: ErrorCode.PoolKeyUnavailable or ErrorCode.VhdRootUnavailable });

    private static bool IsBlank(ReadOnlySpan<byte> line) => line.Trim(" \t\r"u8).IsEmpty;
}
