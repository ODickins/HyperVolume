using System.Net.Sockets;
using HyperVolume.Agent.Handlers;
using HyperVolume.Protocol;
using HyperVolume.Transport;

namespace HyperVolume.Agent.Sockets;

public sealed record ConnectionLimits(TimeSpan IdleTimeout, int MaxMessageBytes)
{
    public static ConnectionLimits Default { get; } = new(TimeSpan.FromSeconds(30), ProtocolInfo.MaxMessageBytes);
}

/// <summary>Request/response loop for one connection: one NDJSON response per NDJSON request.</summary>
public sealed class ConnectionSession(RequestDispatcher dispatcher, ConnectionLimits limits, ILogger<ConnectionSession> logger)
{
    public async Task RunAsync(Stream stream, CallerContext caller, CancellationToken cancellationToken)
    {
        logger.LogDebug("Connection from VM {VmId} opened", caller.VmId);
        var reader = new NdjsonLineReader(stream, limits.MaxMessageBytes);
        try
        {
            while (true)
            {
                LineReadResult read;
                using (var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    idle.CancelAfter(limits.IdleTimeout);
                    try
                    {
                        read = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        logger.LogDebug("Connection from VM {VmId} idle for {Timeout}; closing", caller.VmId, limits.IdleTimeout);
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
                        var pending = dispatcher.DispatchAsync(line.Bytes.Span, caller, cancellationToken);
                        await SendAsync(stream, await pending.ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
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
