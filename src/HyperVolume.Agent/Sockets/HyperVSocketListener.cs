using System.Collections.Concurrent;
using System.Net.Sockets;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Transport;

namespace HyperVolume.Agent.Sockets;

/// <summary>An accepted connection as the listener sees it: a socket in production, a fake in tests.</summary>
internal interface IAcceptedClient : IDisposable
{
    /// <summary>The caller's VM ID from the socket's remote endpoint, or null when it isn't a Hyper-V endpoint (or can't be read).</summary>
    Guid? RemoteVmId { get; }

    Stream OpenStream();
}

/// <summary>A bound, listening socket as the listener sees it: AF_HYPERV in production, a fake in tests.</summary>
internal interface IListeningSocket : IDisposable
{
    ValueTask<IAcceptedClient> AcceptAsync(CancellationToken cancellationToken);
}

/// <summary>An AF_HYPERV socket bound to the wildcard VM ID and listening on the agent's service ID.</summary>
internal sealed class ListeningSocket : IListeningSocket
{
    private const int Backlog = 64;
    private readonly Socket _socket = HyperVSockets.CreateStreamSocket();

    public ListeningSocket(Guid serviceId)
    {
        try
        {
            _socket.Bind(new HyperVolumeSocketEndPoint(HyperVSockets.WildcardVmId, serviceId));
            _socket.Listen(Backlog);
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
    }

    public async ValueTask<IAcceptedClient> AcceptAsync(CancellationToken cancellationToken) =>
        new SocketClient(await _socket.AcceptAsync(cancellationToken).ConfigureAwait(false));

    public void Dispose() => _socket.Dispose();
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
            catch (Exception ex) when (ex is SocketException or ArgumentException or ObjectDisposedException or InvalidOperationException)
            {
                // A peer that reset already, or a malformed address: not a caller we can identify (R4-002).
                return null;
            }
        }
    }

    public Stream OpenStream() => new NetworkStream(socket, ownsSocket: false);

    public void Dispose() => socket.Dispose();
}

/// <summary>
/// Listens on AF_HYPERV with the wildcard VM ID and serves each connection concurrently.
/// If binding fails (Hyper-V off, service ID not registered) it logs and retries instead of exiting. A failure of one
/// connection (its accept, its endpoint, its admission) never stops the listener (R4-002). Connections are admitted by
/// <see cref="ConnectionAdmission"/> before anything is read from them.
/// </summary>
public sealed class HyperVSocketListener(AgentOptions options, ConnectionSession session, ConnectionAdmission admission, ILogger<HyperVSocketListener> logger)
    : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>Pause after consecutive failed accepts, so an error that persists can't spin the loop.</summary>
    private static readonly TimeSpan AcceptFailureDelay = TimeSpan.FromMilliseconds(100);

    private readonly ConcurrentDictionary<long, Task> _connections = new();
    private readonly VmLogThrottle _unrecognisedLog = new(TimeProvider.System);
    private readonly VmLogThrottle _acceptFailureLog = new(TimeProvider.System);
    private readonly VmLogThrottle _connectionFailureLog = new(TimeProvider.System);
    private long _nextConnectionId;
    private volatile bool _acceptedSinceBind;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await ListenWithRebindAsync(() => new ListeningSocket(HyperVServiceId.FromPort((uint)options.Port)), TimeProvider.System, stoppingToken)
            .ConfigureAwait(false);
        await Task.WhenAll(_connections.Values).ConfigureAwait(false);
    }

    /// <summary>
    /// Binds with <paramref name="bind"/> and runs the accept loop until shutdown, rebinding after a listener-level error
    /// or a failed bind. R5-008: an isolated error is retried at once, so one such error (should a guest ever be able to
    /// cause one) doesn't take the agent away from every VM for <see cref="RetryDelay"/>. An error is isolated when it is
    /// the first, or when the listener it ended accepted a connection or stayed up for <see cref="RetryDelay"/>; any other
    /// (a failed bind after an error, or an accept that fails straight after every bind) waits <see cref="RetryDelay"/>
    /// on <paramref name="time"/>, so a listener that can't stay up rebinds at most once per <see cref="RetryDelay"/>.
    /// </summary>
    internal async Task ListenWithRebindAsync(Func<IListeningSocket> bind, TimeProvider time, CancellationToken stoppingToken)
    {
        var serviceId = HyperVServiceId.FromPort((uint)options.Port);
        string? lastError = null;
        var retriedAtOnce = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            _acceptedSinceBind = false;
            long? boundAt = null;
            try
            {
                using var listener = bind();
                boundAt = time.GetTimestamp();
                logger.LogInformation("Listening on Hyper-V socket port {Port} (service ID {ServiceId})", options.Port, serviceId);
                await AcceptLoopAsync(listener.AcceptAsync, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (_acceptedSinceBind || (boundAt is { } at && time.GetElapsedTime(at) >= RetryDelay))
                {
                    retriedAtOnce = false; // the listener was healthy since the last error: this one is isolated
                    lastError = null;
                }

                if (ex.Message != lastError)
                {
                    logger.LogError(ex,
                        "Cannot listen on Hyper-V socket port {Port} (service ID {ServiceId}); retrying at once, then every {RetrySeconds} s while it keeps failing. Check that Hyper-V is enabled and the service ID is registered under GuestCommunicationServices.",
                        options.Port, serviceId, RetryDelay.TotalSeconds);
                }
                else
                {
                    logger.LogDebug("Still cannot listen on Hyper-V socket port {Port}: {Error}", options.Port, ex.Message);
                }

                lastError = ex.Message;
            }

            if (!retriedAtOnce)
            {
                retriedAtOnce = true;
                continue;
            }

            try
            {
                await Task.Delay(RetryDelay, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Accepts until cancelled. A failed accept of one connection (a peer that reset while queued, no buffer space under a
    /// flood) is logged (throttled) and skipped; only errors of the listening socket itself (closed, not listening) leave
    /// the loop, so the listener is rebound. <b>Verify on a real host</b> what AF_HYPERV reports for a guest that
    /// connects and resets at once, and under a connection flood, and that none of those per-connection errors is in the
    /// listener-level set below (<c>OperationAborted</c>, <c>Interrupted</c>, <c>NotSocket</c>, <c>InvalidArgument</c>,
    /// <c>Shutdown</c>; R5-008): that classification is a guess until then.
    /// </summary>
    internal async Task AcceptLoopAsync(Func<CancellationToken, ValueTask<IAcceptedClient>> accept, CancellationToken stoppingToken)
    {
        var failures = 0;
        while (true)
        {
            IAcceptedClient client;
            try
            {
                client = await accept(stoppingToken).ConfigureAwait(false);
                failures = 0;
                _acceptedSinceBind = true;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is not (SocketError.OperationAborted or SocketError.Interrupted
                or SocketError.NotSocket or SocketError.InvalidArgument or SocketError.Shutdown))
            {
                LogAcceptFailure("An incoming connection failed before it was accepted", ex);
                if (++failures > 1)
                {
                    await Task.Delay(AcceptFailureDelay, stoppingToken).ConfigureAwait(false);
                }

                continue;
            }

            Accept(client, stoppingToken);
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
        AdmittedConnection? slot = null;
        long id = 0;
        try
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

            if (admission.TryAdmit(vmId).Value is not ConnectionAdmitted { Connection: var admitted })
            {
                client.Dispose();
                return;
            }

            slot = admitted;

            // R3-005: tracked before it starts, so its own removal (in ServeAsync's finally) always comes after the add; a
            // connection that closed at once used to finish first and leave its completed task in the table for ever.
            id = Interlocked.Increment(ref _nextConnectionId);
            var serve = new Task<Task>(() => ServeAsync(id, client, vmId, admitted, stoppingToken));
            _connections[id] = serve.Unwrap();
            serve.Start(TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            // R4-002: one connection's failure must never reach the accept loop.
            LogAcceptFailure("Could not accept a connection", ex);
            _connections.TryRemove(id, out _);
            slot?.Dispose();
            try
            {
                client.Dispose();
            }
            catch (Exception disposeError) when (disposeError is SocketException or ObjectDisposedException or IOException)
            {
            }
        }
    }

    private void LogAcceptFailure(string what, Exception ex)
    {
        if (_acceptFailureLog.ShouldLog(Guid.Empty, out var suppressed))
        {
            logger.LogWarning(ex, "{What}; the listener carries on. {Suppressed} similar failure(s) were not logged.", what, suppressed);
        }
    }

    private async Task ServeAsync(long id, IAcceptedClient client, Guid vmId, AdmittedConnection slot, CancellationToken stoppingToken)
    {
        try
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
                    // R5-003: throttled per VM like every other per-connection event.
                    ConnectionSession.LogFailure(logger, _connectionFailureLog, vmId, ex);
                }
            }
        }
        finally
        {
            // Only after the slot is released: shutdown (and WhenAllServed) waits on a snapshot of this table, so a
            // connection removed before its release could let the wait finish with its slot still counted.
            _connections.TryRemove(id, out _);
        }
    }
}
