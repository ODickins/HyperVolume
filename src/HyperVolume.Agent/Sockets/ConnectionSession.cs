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

    /// <summary>
    /// A connection counts as authorised only this long after its last request that passed the key check (R4-003; a
    /// <c>ping</c> doesn't count). Then it has lapsed: evictable (<see cref="ConnectionAdmission"/>) and closed, like a
    /// never-authorised connection past its <see cref="UnauthenticatedLifetime"/>.
    /// </summary>
    public TimeSpan AuthorisationLapse { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Longest a reply may take to write (a peer that doesn't read its replies fills the send buffer); on a connection
    /// that isn't authorised, its remaining lifetime if shorter (R5-001). A send that times out closes the connection.
    /// </summary>
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Request/response loop for one connection: one NDJSON response per NDJSON request. Closed after
/// <see cref="ConnectionLimits.IdleTimeout"/> without a request (blank lines don't count), after
/// <see cref="ConnectionLimits.UnauthenticatedLifetime"/> if no request on it has passed authorisation yet, and
/// <see cref="ConnectionLimits.AuthorisationLapse"/> after its last authorised request otherwise. With an
/// <see cref="AdmittedConnection"/>, it reports requests in flight and authorised requests, and closes when
/// <see cref="ConnectionAdmission"/> evicts it to make room (R3-001). Deadlines use
/// <paramref name="timeProvider"/> (monotonic clock and timers), so tests drive them deterministically.
/// </summary>
public sealed class ConnectionSession(RequestDispatcher dispatcher, ConnectionLimits limits, TimeProvider timeProvider, ILogger<ConnectionSession> logger)
{
    /// <summary>R5-003: a guest can make connections fail as fast as it can connect; log that once a minute per VM.</summary>
    private readonly VmLogThrottle _failureLog = new(timeProvider);

    /// <summary>Connections the VM closed while idle (saved, migrated, restarted): Information once a minute per VM.</summary>
    private readonly VmLogThrottle _closedLog = new(timeProvider);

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
        Func<bool>? onAuthorised = connection is null ? null : connection.MarkAuthorised;
        var reader = new NdjsonLineReader(stream, limits.MaxMessageBytes);
        var failures = 0;
        var protocolErrors = 0;
        var opened = timeProvider.GetTimestamp();
        var lastRequest = opened;
        long? lastAuthorised = null;
        var midRequest = false;

        // Until the connection closes: never-authorised connections count from opening, others from their last authorised
        // request; with an admission slot, from the slot's own timestamp, so admission and session agree (R5-005).
        TimeSpan LifetimeLeft(long now) => lastAuthorised is { } at
            ? connection?.AuthorisationLeft() ?? limits.AuthorisationLapse - timeProvider.GetElapsedTime(at, now)
            : limits.UnauthenticatedLifetime - timeProvider.GetElapsedTime(opened, now);

        try
        {
            while (true)
            {
                // Both deadlines are absolute: a blank line doesn't move either, a ping only moves the idle one, and only
                // an authorised request moves the lifetime.
                var now = timeProvider.GetTimestamp();
                var wait = limits.IdleTimeout - timeProvider.GetElapsedTime(lastRequest, now);
                var lifetimeLeft = LifetimeLeft(now);
                var lifetimeBound = lifetimeLeft < wait;
                if (lifetimeBound)
                {
                    wait = lifetimeLeft;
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
                    var pending = reader.ReadLineAsync(deadline.Token);
                    if (!pending.IsCompleted)
                    {
                        connection?.NothingToRead(); // R5-002: its first request, if sent, would have been there
                    }

                    read = await pending.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    if (lifetimeBound)
                    {
                        logger.LogDebug("Connection from VM {VmId} sent no authorised request within its lifetime; closing", caller.VmId);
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
                        }, caller, LifetimeLeft(timeProvider.GetTimestamp()), token).ConfigureAwait(false);
                        return;

                    case LineRead line when IsBlank(line.Bytes.Span):
                        connection?.NothingToRead();
                        continue;

                    case LineRead line:
                        // R4-001: a connection with a request in flight is never evicted. R5-001: only while it is
                        // dispatched, unless it was authorised: a peer that doesn't read its replies decides how long a
                        // send takes, so an unauthorised reply (pong, failure, protocol error) must not keep it protected.
                        connection?.RequestStarted();
                        var inFlight = connection is not null;
                        midRequest = true;
                        AgentResponse response;
                        try
                        {
                            var outcome = await dispatcher.DispatchRequestAsync(line.Bytes.Span, caller, token, onAuthorised).ConfigureAwait(false);
                            response = outcome.Response;
                            lastRequest = timeProvider.GetTimestamp();
                            if (outcome.Authorised)
                            {
                                lastAuthorised = lastRequest;
                                connection?.AuthorisedRequestCompleted(); // R5-005: the slot owns the lapse timestamp
                            }

                            if (!outcome.Authorised && inFlight)
                            {
                                inFlight = false;
                                connection!.RequestEnded();
                            }

                            if (!await SendAsync(stream, response, caller, LifetimeLeft(lastRequest), token).ConfigureAwait(false))
                            {
                                return;
                            }
                        }
                        finally
                        {
                            if (inFlight)
                            {
                                connection!.RequestEnded();
                            }
                        }

                        midRequest = false;

                        if (IsFailure(response, everAuthorised: lastAuthorised is not null) && ++failures >= limits.MaxFailedRequests)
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
            logger.LogDebug("Connection from VM {VmId} closed to make room for a new one: it had no recent authorised request", caller.VmId);
        }
        catch (Exception ex) when (!midRequest && IsClosedByPeer(ex))
        {
            LogClosedByPeer(caller.VmId, ex);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            LogFailure(logger, _failureLog, caller.VmId, ex);
        }
        finally
        {
            logger.LogDebug("Connection from VM {VmId} closed", caller.VmId);
        }
    }

    /// <summary>
    /// Writes one reply within <see cref="ConnectionLimits.SendTimeout"/>, or <paramref name="lifetimeLeft"/> if shorter
    /// (R5-001). False when it timed out: the caller closes the connection. <b>Verify on a real host</b> how much an
    /// AF_HYPERV socket buffers and that a blocked send honours cancellation.
    /// </summary>
    private async Task<bool> SendAsync(Stream stream, AgentResponse response, CallerContext caller, TimeSpan lifetimeLeft, CancellationToken cancellationToken)
    {
        var limit = lifetimeLeft < limits.SendTimeout ? lifetimeLeft : limits.SendTimeout;
        if (limit > TimeSpan.Zero)
        {
            using var timer = new CancellationTokenSource(limit, timeProvider);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
            try
            {
                await NdjsonLineWriter.WriteLineAsync(stream, ProtocolCodec.Encode(response), timeout.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        logger.LogDebug("Connection from VM {VmId} didn't take its reply within {Timeout}; closing", caller.VmId, limit);
        return false;
    }

    /// <summary>
    /// A connection that failed (reset, I/O error): Warning at most once a minute per VM with a suppressed count, without
    /// the stack trace; every one at Debug with it (R5-003). Shared with the listener's own per-connection catch.
    /// </summary>
    internal static void LogFailure(ILogger logger, VmLogThrottle throttle, Guid vmId, Exception ex)
    {
        logger.LogDebug(ex, "Connection from VM {VmId} failed", vmId);
        if (throttle.ShouldLog(vmId, out var suppressed))
        {
            logger.LogWarning(
                "Connection from VM {VmId} failed: {Error}. {Suppressed} similar failure(s) for this VM were not logged.",
                vmId, $"{ex.GetType().Name}: {ex.Message}", suppressed);
        }
    }

    /// <summary>
    /// The guest's end went away: the connection was aborted or reset, or the stream ended abruptly. What every save,
    /// live migration, checkpoint, pause or reboot of the VM (or its driver reconnecting) does to a connection.
    /// </summary>
    internal static bool IsClosedByPeer(Exception ex) => ex switch
    {
        EndOfStreamException => true,
        SocketException socket => IsPeerGone(socket.SocketErrorCode),
        IOException { InnerException: SocketException socket } => IsPeerGone(socket.SocketErrorCode),
        _ => false,
    };

    private static bool IsPeerGone(SocketError error) =>
        error is SocketError.ConnectionAborted or SocketError.ConnectionReset or SocketError.Shutdown or SocketError.NotConnected or SocketError.Disconnecting;

    /// <summary>
    /// The guest closed the connection while it was idle between requests (no request in flight): Information at most
    /// once a minute per VM (its own throttle, so it never hides a <see cref="LogFailure"/> Warning), every one at Debug
    /// with the exception. A failure in the middle of a request stays a <see cref="LogFailure"/> Warning.
    /// </summary>
    private void LogClosedByPeer(Guid vmId, Exception ex)
    {
        logger.LogDebug(ex, "Connection from VM {VmId} was closed by the VM", vmId);
        if (_closedLog.ShouldLog(vmId, out _))
        {
            logger.LogInformation(
                "VM {VmId}'s connection was closed (the VM was saved, migrated, paused or restarted, or its driver reconnected)", vmId);
        }
    }

    private static bool IsFailure(AgentResponse response, bool everAuthorised) =>
        response.Value is UnauthorizedResponse
        || (!everAuthorised && response.Value is ErrorResponse { Code: ErrorCode.PoolKeyUnavailable or ErrorCode.VhdRootUnavailable });

    private static bool IsBlank(ReadOnlySpan<byte> line) => line.Trim(" \t\r"u8).IsEmpty;
}
