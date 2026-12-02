using System.Collections.Concurrent;
using System.Net.Sockets;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Transport;

namespace HyperVolume.Agent.Sockets;

/// <summary>An accepted connection as the listener sees it: a socket in production, a fake in tests.</summary>
internal interface IAcceptedClient : IDisposable
{
    /// <summary>The caller's VM ID from the socket's remote endpoint, or null when it isn't a Hyper-V endpoint.</summary>
    Guid? RemoteVmId { get; }

    Stream OpenStream();
}

/// <summary>
/// An accepted socket. The caller's identity comes from the socket's remote endpoint, never from a
/// message.
/// </summary>
internal sealed class SocketClient(Socket socket) : IAcceptedClient
{
    public Guid? RemoteVmId
    {
        get
        {
            try
            {
                return socket.RemoteEndPoint is HyperVolumeSocketEndPoint remote ? remote.VmId : null;
            }
            catch (SocketException)
            {
                return null;
            }
        }
    }

    public Stream OpenStream() => new NetworkStream(socket, ownsSocket: false);

    public void Dispose() => socket.Dispose();
}

/// <summary>
/// Listens on AF_HYPERV with the wildcard VM ID and serves each connection concurrently.
/// If binding fails (Hyper-V off, service ID not registered) it logs and retries instead of exiting. Connections are
/// admitted by <see cref="ConnectionAdmission"/> (host-wide and per-VM limits, evicting never-authorised connections to
/// make room) before anything is read from them.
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
            Accept(new SocketClient(client), stoppingToken);
        }
    }

    /// <summary>Connections being served (tests).</summary>
    internal int OpenConnections => _connections.Count;

    /// <summary>Every connection task currently tracked (tests await them).</summary>
    internal Task WhenAllServed() => Task.WhenAll(_connections.Values);

    /// <summary>
    /// Admits an accepted connection and serves it in the background, or closes it at once (unrecognised endpoint, or
    /// refused by <see cref="ConnectionAdmission"/>). Never throws.
    /// </summary>
    internal void Accept(IAcceptedClient client, CancellationToken stoppingToken)
    {
        // Security invariant: the caller's identity comes from the socket, never from a message.
        if (client.RemoteVmId is not { } vmId)
        {
            if (_unrecognisedLog.ShouldLog(Guid.Empty, out var suppressed))
            {
                logger.LogWarning("Refused a connection from an unrecognised endpoint. {Suppressed} similar refusal(s) were not logged.", suppressed);
            }

            client.Dispose();
            return;
        }

        if (admission.TryAdmit(vmId).Value is not ConnectionAdmitted { Connection: var slot })
        {
            client.Dispose();
            return;
        }

        // R3-005: tracked before it starts, so its own removal (in ServeAsync's finally) always comes after the add; a
        // connection that closed at once used to finish first and leave its completed task in the table for ever.
        var id = Interlocked.Increment(ref _nextConnectionId);
        var serve = new Task<Task>(() => ServeAsync(id, client, vmId, slot, stoppingToken));
        _connections[id] = serve.Unwrap();
        serve.Start(TaskScheduler.Default);
    }

    private async Task ServeAsync(long id, IAcceptedClient client, Guid vmId, AdmittedConnection slot, CancellationToken stoppingToken)
    {
        // The slot is released exactly once whatever happens (Dispose is idempotent, and a no-op after an eviction).
        using (slot)
        {
            try
            {
                using (client)
                {
                    await using var stream = client.OpenStream();
                    await session.RunAsync(stream, new CallerContext(vmId), slot, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Connection {ConnectionId} failed", id);
            }
            finally
            {
                _connections.TryRemove(id, out _);
            }
        }
    }
}
