using System.Diagnostics;
using System.Net.Sockets;
using HyperVolume.Agent.Handlers;
using HyperVolume.Protocol;
using HyperVolume.Transport;

namespace HyperVolume.Agent.Sockets;

/// <param name="MaxRateLimitedResponses">After this many <c>rateLimited</c> replies on one connection, it is closed.</param>
/// <param name="MaxProtocolErrors">
/// After this many replies to messages that couldn't be decoded (<c>invalidJson</c>, <c>missingType</c>,
/// <c>unknownType</c>, <c>invalidMessage</c>) on one connection, it is closed.
/// </param>
/// <param name="IdleTimeout">
/// A connection with no request for this long is closed. Blank lines are not requests: they don't reset the timer.
/// </param>
public sealed record ConnectionLimits(TimeSpan IdleTimeout, int MaxMessageBytes, int MaxRateLimitedResponses = 3, int MaxProtocolErrors = 10)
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
/// <see cref="ConnectionLimits.UnauthenticatedLifetime"/> if no request on it has passed authorisation yet.
/// </summary>
public sealed class ConnectionSession(RequestDispatcher dispatcher, ConnectionLimits limits, ILogger<ConnectionSession> logger)
{
    public async Task RunAsync(Stream stream, CallerContext caller, CancellationToken cancellationToken)
    {
        logger.LogDebug("Connection from VM {VmId} opened", caller.VmId);
        var reader = new NdjsonLineReader(stream, limits.MaxMessageBytes);
        var rateLimited = 0;
        var protocolErrors = 0;
        var opened = Stopwatch.GetTimestamp();
        var lastRequest = opened;
        var authorised = false;
        try
        {
            while (true)
            {
                // Both deadlines are absolute: a blank line doesn't move either, a ping only moves the idle one.
                var now = Stopwatch.GetTimestamp();
                var wait = limits.IdleTimeout - Stopwatch.GetElapsedTime(lastRequest, now);
                var lifetimeBound = false;
                if (!authorised)
                {
                    var lifetimeLeft = limits.UnauthenticatedLifetime - Stopwatch.GetElapsedTime(opened, now);
                    if (lifetimeLeft < wait)
                    {
                        wait = lifetimeLeft;
                        lifetimeBound = true;
                    }
                }

                LineReadResult read;
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    try
                    {
                        if (wait <= TimeSpan.Zero)
                        {
                            throw new OperationCanceledException();
                        }

                        deadline.CancelAfter(wait);
                        read = await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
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
                        }, cancellationToken).ConfigureAwait(false);
                        return;

                    case LineRead line when IsBlank(line.Bytes.Span):
                        continue;

                    case LineRead line:
                        var pending = dispatcher.DispatchRequestAsync(line.Bytes.Span, caller, cancellationToken);
                        var outcome = await pending.ConfigureAwait(false);
                        var response = outcome.Response;
                        authorised |= outcome.Authorised;
                        lastRequest = Stopwatch.GetTimestamp();
                        await SendAsync(stream, response, cancellationToken).ConfigureAwait(false);
                        if (response.Value is UnauthorizedResponse { Reason: UnauthorizedReason.RateLimited }
                            && ++rateLimited >= limits.MaxRateLimitedResponses)
                        {
                            logger.LogDebug("Closing connection from rate-limited VM {VmId}", caller.VmId);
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
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limits.IdleTimeout);
        await NdjsonLineWriter.WriteLineAsync(stream, ProtocolCodec.Encode(response), timeout.Token).ConfigureAwait(false);
    }

    private static bool IsBlank(ReadOnlySpan<byte> line) => line.Trim(" \t\r"u8).IsEmpty;
}
