using System.Collections.Concurrent;
using System.Net.Sockets;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Transport;

namespace HyperVolume.Agent.Sockets;

/// <summary>
/// Listens on AF_HYPERV with the wildcard VM ID and serves each connection concurrently.
/// If binding fails (Hyper-V off, service ID not registered) it logs and retries instead of exiting. Connections are
/// admitted by <see cref="ConnectionAdmission"/> (host-wide and per-VM limits) before anything is read from them.
/// </summary>
public sealed class HyperVSocketListener(AgentOptions options, ConnectionSession session, ConnectionAdmission admission, ILogger<HyperVSocketListener> logger)
    : BackgroundService
{
    private const int Backlog = 64;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<long, Task> _connections = new();
    private readonly VmLogThrottle _unrecognisedLog = new(TimeProvider.System);
    private long _nextConnectionId;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var serviceId = HyperVServiceId.FromPort((uint)options.Port);
        string? lastError = null;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var listener = HyperVSockets.CreateStreamSocket();
                listener.Bind(new HyperVolumeSocketEndPoint(HyperVSockets.WildcardVmId, serviceId));
                listener.Listen(Backlog);
                logger.LogInformation("Listening on Hyper-V socket port {Port} (service ID {ServiceId})", options.Port, serviceId);
                lastError = null;
                await AcceptLoopAsync(listener, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (ex.Message != lastError)
                {
                    logger.LogError(ex,
                        "Cannot listen on Hyper-V socket port {Port} (service ID {ServiceId}); retrying every {RetrySeconds} s. Check that Hyper-V is enabled and the service ID is registered under GuestCommunicationServices.",
                        options.Port, serviceId, RetryDelay.TotalSeconds);
                }
                else
                {
                    logger.LogDebug("Still cannot listen on Hyper-V socket port {Port}: {Error}", options.Port, ex.Message);
                }

                lastError = ex.Message;
            }

            try
            {
                await Task.Delay(RetryDelay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        await Task.WhenAll(_connections.Values).ConfigureAwait(false);
    }

    private async Task AcceptLoopAsync(Socket listener, CancellationToken stoppingToken)
    {
        while (true)
        {
            var client = await listener.AcceptAsync(stoppingToken).ConfigureAwait(false);

            // Security invariant: the caller's identity comes from the socket, never from a message.
            if (RemoteVmId(client) is not { } vmId)
            {
                if (_unrecognisedLog.ShouldLog(Guid.Empty, out var suppressed))
                {
                    logger.LogWarning("Refused a connection from an unrecognised endpoint. {Suppressed} similar refusal(s) were not logged.", suppressed);
                }

                client.Dispose();
                continue;
            }

            if (admission.TryAdmit(vmId).Value is not ConnectionAdmitted)
            {
                client.Dispose();
                continue;
            }

            var id = Interlocked.Increment(ref _nextConnectionId);
            _connections[id] = Task.Run(() => ServeAsync(id, client, vmId, stoppingToken), CancellationToken.None);
        }
    }

    private static Guid? RemoteVmId(Socket client)
    {
        try
        {
            return client.RemoteEndPoint is HyperVolumeSocketEndPoint remote ? remote.VmId : null;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    private async Task ServeAsync(long id, Socket client, Guid vmId, CancellationToken stoppingToken)
    {
        try
        {
            using (client)
            {
                await using var stream = new NetworkStream(client, ownsSocket: false);
                await session.RunAsync(stream, new CallerContext(vmId), stoppingToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Connection {ConnectionId} failed", id);
        }
        finally
        {
            admission.Release(vmId);
            _connections.TryRemove(id, out _);
        }
    }
}
