using System.Net.Sockets;
using HyperVolume.Protocol;
using HyperVolume.Transport;

namespace HyperVolume.Csi.FakeAgent;

/// <summary>The agent's connection rules (<c>ConnectionLimits</c>, <c>ConnectionAdmission</c>) with the agent's defaults.</summary>
public sealed record FakeConnectionLimits
{
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan UnauthenticatedLifetime { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan AuthorisationLapse { get; init; } = TimeSpan.FromSeconds(60);

    public int MaxFailedRequests { get; init; } = 3;

    public int MaxProtocolErrors { get; init; } = 10;

    public int MaxConnectionsPerVm { get; init; } = 16;

    public int MaxUnauthorisedPerVm { get; init; } = 4;

    public TimeSpan EvictionGrace { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>One request the fake received: on which connection, from which VM, when (fake clock), with which key, and the reply.</summary>
public sealed record FakeRequestRecord(long ConnectionId, Guid VmId, string Type, DateTimeOffset At, string? PresentedKey, string Reply, bool Authorised);

/// <summary>Why a connection ended.</summary>
public enum FakeCloseReason
{
    Open,
    ClientClosed,
    IdleTimeout,
    UnauthenticatedLifetime,
    AuthorisationLapsed,
    TooManyFailures,
    TooManyProtocolErrors,
    MessageTooLarge,
    Dropped,
    Refused,
    Evicted,
    ServerStopped,
}

/// <summary>A connection the fake accepted, and how it ended (<see cref="FakeCloseReason.Open"/> while open).</summary>
public sealed record FakeConnectionRecord(long Id, Guid VmId, DateTimeOffset OpenedAt, FakeCloseReason Reason, DateTimeOffset? ClosedAt);

/// <summary>
/// The fake agent: serves <see cref="FakeAgentModel"/> with the real <see cref="ProtocolCodec"/> over newline-delimited
/// JSON on Unix sockets. <b>Caller VM:</b> each VM gets its own socket (<see cref="Listen"/>), standing in for the VM ID
/// the real agent takes from the Hyper-V socket. Applies the agent's connection rules (<see cref="Limits"/>): one
/// request at a time; idle close; unauthenticated lifetime; authorisation lapse; close after 3 failed requests
/// (cumulative); per-VM caps with eviction of idle, unauthorised connections past their grace, else refusal (accept
/// then close at once). Every timing reads the injected <see cref="TimeProvider"/>. Records requests and connections.
/// </summary>
public sealed class FakeAgentServer : IAsyncDisposable
{
    private readonly TimeProvider _time;
    private readonly string _directory;
    private readonly Lock _gate = new();
    private readonly List<Listener> _listeners = [];
    private readonly List<Session> _sessions = [];
    private readonly List<FakeRequestRecord> _requests = [];
    private readonly List<FakeConnectionRecord> _connections = [];
    private readonly Dictionary<Guid, int> _maxNeverAuthorised = [];
    private readonly CancellationTokenSource _stopping = new();
    private long _nextConnection;
    private int _held;

    public FakeAgentServer(FakeAgentModel model, TimeProvider timeProvider, string socketDirectory)
    {
        Model = model;
        _time = timeProvider;
        _directory = socketDirectory;
    }

    public FakeAgentModel Model { get; }

    public FakeAgentFaults Faults { get; } = new();

    public FakeConnectionLimits Limits { get; set; } = new();

    /// <summary>Accept connections, then close them at once (the agent refusing a connection over its limits).</summary>
    public bool RefuseConnections { get; set; }

    public IReadOnlyList<FakeRequestRecord> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    public IReadOnlyList<FakeConnectionRecord> Connections
    {
        get
        {
            lock (_gate)
            {
                return [.. _connections];
            }
        }
    }

    /// <summary>Replies being held right now by a <see cref="FakeFault.Delay"/> or <see cref="FakeFault.NeverReply"/> (its timer exists).</summary>
    public int HeldReplies => Volatile.Read(ref _held);

    /// <summary>Open connections from <paramref name="vmId"/>.</summary>
    public int OpenConnections(Guid vmId)
    {
        lock (_gate)
        {
            return _sessions.Count(s => s.VmId == vmId);
        }
    }

    /// <summary>The most connections from <paramref name="vmId"/> that had never passed the key check, at any admission.</summary>
    public int MaxNeverAuthorisedAtOnce(Guid vmId)
    {
        lock (_gate)
        {
            return _maxNeverAuthorised.GetValueOrDefault(vmId);
        }
    }

    /// <summary>Starts listening for <paramref name="vmId"/> on its own socket and returns the socket's path.</summary>
    public string Listen(Guid vmId, string? path = null)
    {
        path ??= Path.Combine(_directory, $"agent-{vmId.ToString("N")[..8]}.sock");
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(path));
        socket.Listen(32);
        var listener = new Listener(vmId, path, socket);
        lock (_gate)
        {
            _listeners.Add(listener);
        }

        listener.Loop = Task.Run(() => AcceptLoopAsync(listener));
        return path;
    }

    /// <summary>Stops listening for <paramref name="vmId"/> (connects then fail); open connections stay.</summary>
    public void StopListening(Guid vmId)
    {
        List<Listener> stopped;
        lock (_gate)
        {
            stopped = _listeners.Where(l => l.VmId == vmId).ToList();
            _listeners.RemoveAll(l => l.VmId == vmId);
        }

        foreach (var listener in stopped)
        {
            listener.Socket.Dispose();
            File.Delete(listener.Path);
        }
    }

    /// <summary>Closes every open connection (an agent restart, seen from the guest).</summary>
    public void DropAllConnections()
    {
        List<Session> sessions;
        lock (_gate)
        {
            sessions = [.. _sessions];
        }

        foreach (var session in sessions)
        {
            session.Close(FakeCloseReason.Dropped);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stopping.Cancel();
        List<Listener> listeners;
        List<Session> sessions;
        lock (_gate)
        {
            listeners = [.. _listeners];
            _listeners.Clear();
            sessions = [.. _sessions];
        }

        foreach (var listener in listeners)
        {
            listener.Socket.Dispose();
        }

        foreach (var session in sessions)
        {
            session.Close(FakeCloseReason.ServerStopped);
        }

        await Task.WhenAll(listeners.Select(l => l.Loop ?? Task.CompletedTask).Concat(sessions.Select(s => s.Loop ?? Task.CompletedTask)))
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stopping.Dispose();
    }

    private async Task AcceptLoopAsync(Listener listener)
    {
        while (!_stopping.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.Socket.AcceptAsync(_stopping.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException)
            {
                return;
            }

            Admit(listener.VmId, client);
        }
    }

    /// <summary><c>ConnectionAdmission.TryAdmit</c>: per-VM caps, evicting an idle unauthorised connection past its grace.</summary>
    private void Admit(Guid vmId, Socket client)
    {
        var now = _time.GetTimestamp();
        Session? victim = null;
        Session session;
        lock (_gate)
        {
            var id = ++_nextConnection;
            _connections.Add(new FakeConnectionRecord(id, vmId, _time.GetUtcNow(), FakeCloseReason.Open, null));
            var mine = _sessions.Where(s => s.VmId == vmId).ToList();
            var unauthorised = mine.Count(s => !s.IsAuthorised(now));
            if (RefuseConnections || mine.Count >= Limits.MaxConnectionsPerVm || unauthorised >= Limits.MaxUnauthorisedPerVm)
            {
                victim = RefuseConnections ? null : mine
                    .Where(s => !s.InFlight && !s.IsAuthorised(now) && _time.GetElapsedTime(s.OpenedAt, now) >= Limits.EvictionGrace)
                    .OrderBy(s => s.LastAuthorisedAt is null ? 0 : 1).ThenBy(s => s.Id)
                    .FirstOrDefault();
                if (victim is null)
                {
                    SetClosedLocked(id, FakeCloseReason.Refused);
                    client.Dispose();
                    return;
                }
            }

            session = new Session(this, id, vmId, client, now);
            _sessions.Add(session);
            var neverAuthorised = _sessions.Count(s => s.VmId == vmId && s != victim && s.LastAuthorisedAt is null);
            _maxNeverAuthorised[vmId] = Math.Max(_maxNeverAuthorised.GetValueOrDefault(vmId), neverAuthorised);
        }

        victim?.Close(FakeCloseReason.Evicted);
        session.Loop = Task.Run(session.RunAsync);
    }

    private void SetClosedLocked(long id, FakeCloseReason reason)
    {
        var index = _connections.FindIndex(c => c.Id == id);
        if (index >= 0 && _connections[index].Reason == FakeCloseReason.Open)
        {
            _connections[index] = _connections[index] with { Reason = reason, ClosedAt = _time.GetUtcNow() };
        }
    }

    private sealed class Listener(Guid vmId, string path, Socket socket)
    {
        public Guid VmId { get; } = vmId;

        public string Path { get; } = path;

        public Socket Socket { get; } = socket;

        public Task? Loop { get; set; }
    }

    /// <summary><c>ConnectionSession.RunAsync</c>, against the fake model.</summary>
    private sealed class Session(FakeAgentServer server, long id, Guid vmId, Socket socket, long openedAt)
    {
        private readonly CancellationTokenSource _closed = new();
        private readonly NetworkStream _stream = new(socket, ownsSocket: true);
        private FakeCloseReason? _closeReason;

        public long Id { get; } = id;

        public Guid VmId { get; } = vmId;

        public long OpenedAt { get; } = openedAt;

        public long? LastAuthorisedAt { get; private set; }

        public bool InFlight { get; private set; }

        public Task? Loop { get; set; }

        private TimeProvider Time => server._time;

        public bool IsAuthorised(long now) =>
            LastAuthorisedAt is { } at && Time.GetElapsedTime(at, now) < server.Limits.AuthorisationLapse;

        public void Close(FakeCloseReason reason)
        {
            lock (server._gate)
            {
                _closeReason ??= reason;
            }

            try
            {
                _closed.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _stream.Dispose();
        }

        public async Task RunAsync()
        {
            var limits = server.Limits;
            var reader = new NdjsonLineReader(_stream, ProtocolInfo.MaxMessageBytes);
            var lastRequest = OpenedAt;
            var failures = 0;
            var protocolErrors = 0;
            var reason = FakeCloseReason.ClientClosed;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, server._stopping.Token);
            try
            {
                while (true)
                {
                    var now = Time.GetTimestamp();
                    var wait = limits.IdleTimeout - Time.GetElapsedTime(lastRequest, now);
                    var lifetime = LastAuthorisedAt is { } at
                        ? limits.AuthorisationLapse - Time.GetElapsedTime(at, now)
                        : limits.UnauthenticatedLifetime - Time.GetElapsedTime(OpenedAt, now);
                    var lifetimeBound = lifetime < wait;
                    var lifetimeReason = LastAuthorisedAt is null ? FakeCloseReason.UnauthenticatedLifetime : FakeCloseReason.AuthorisationLapsed;
                    if (lifetimeBound)
                    {
                        wait = lifetime;
                    }

                    if (wait <= TimeSpan.Zero)
                    {
                        reason = lifetimeBound ? lifetimeReason : FakeCloseReason.IdleTimeout;
                        return;
                    }

                    LineReadResult read;
                    using (var timer = new CancellationTokenSource(wait, Time))
                    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, timer.Token))
                    {
                        try
                        {
                            read = await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (timer.IsCancellationRequested && !stop.IsCancellationRequested)
                        {
                            reason = lifetimeBound ? lifetimeReason : FakeCloseReason.IdleTimeout;
                            return;
                        }
                    }

                    if (read.Value is EndOfStream)
                    {
                        return;
                    }

                    if (read.Value is LineTooLong)
                    {
                        await SendAsync(new ErrorResponse { Code = ErrorCode.MessageTooLarge, Message = "Too large." }, stop.Token).ConfigureAwait(false);
                        reason = FakeCloseReason.MessageTooLarge;
                        return;
                    }

                    var line = ((LineRead)read.Value!).Bytes;
                    if (line.Span.Trim(" \t\r"u8).IsEmpty)
                    {
                        continue;
                    }

                    lock (server._gate)
                    {
                        InFlight = true;
                    }

                    AgentResponse response;
                    bool authorised;
                    string type;
                    string? presentedKey = null;
                    switch (ProtocolCodec.DecodeRequest(line.Span))
                    {
                        case AgentRequest request:
                            type = TypeOf(request);
                            presentedKey = (request.Value as IAuthenticatedRequest)?.AuthKey?.Value;
                            var fault = server.Faults.Take(type);
                            switch (fault)
                            {
                                case FakeFault.Drop:
                                    reason = FakeCloseReason.Dropped;
                                    server.Record(Id, VmId, type, presentedKey, "(dropped)", false);
                                    return;
                                case FakeFault.NeverReply:
                                    server.Record(Id, VmId, type, presentedKey, "(no reply)", false);
                                    Interlocked.Increment(ref server._held);
                                    await Task.Delay(Timeout.InfiniteTimeSpan, stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                                    Interlocked.Decrement(ref server._held);
                                    return;
                                case FakeFault.Delay delay:
                                    var held = Task.Delay(delay.By, Time, stop.Token);
                                    Interlocked.Increment(ref server._held);
                                    try
                                    {
                                        await held.ConfigureAwait(false);
                                    }
                                    finally
                                    {
                                        Interlocked.Decrement(ref server._held);
                                    }

                                    break;
                            }

                            (response, authorised) = server.Model.Handle(request, VmId);
                            switch (fault)
                            {
                                case FakeFault.Fail fail:
                                    response = new ErrorResponse { Code = fail.Code, Message = $"Injected {fail.Code}." };
                                    break;
                                case FakeFault.Unauthorized unauthorized:
                                    response = new UnauthorizedResponse { Reason = unauthorized.Reason, Message = "Injected." };
                                    authorised = false;
                                    break;
                            }

                            break;
                        case ProtocolError error:
                            type = "(malformed)";
                            response = error.ToResponse();
                            authorised = false;
                            protocolErrors++;
                            break;
                        default:
                            throw new InvalidOperationException();
                    }

                    lastRequest = Time.GetTimestamp();
                    lock (server._gate)
                    {
                        if (authorised)
                        {
                            LastAuthorisedAt = lastRequest;
                        }

                        InFlight = false;
                    }

                    server.Record(Id, VmId, type, presentedKey, ReplyName(response), authorised);
                    await SendAsync(response, stop.Token).ConfigureAwait(false);

                    if ((response.Value is UnauthorizedResponse
                         || (LastAuthorisedAt is null && response.Value is ErrorResponse { Code: ErrorCode.PoolKeyUnavailable or ErrorCode.VhdRootUnavailable }))
                        && ++failures >= limits.MaxFailedRequests)
                    {
                        reason = FakeCloseReason.TooManyFailures;
                        return;
                    }

                    if (protocolErrors >= limits.MaxProtocolErrors)
                    {
                        reason = FakeCloseReason.TooManyProtocolErrors;
                        return;
                    }
                }
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
            }
            finally
            {
                lock (server._gate)
                {
                    _closeReason ??= reason;
                    server._sessions.Remove(this);
                    server.SetClosedLocked(Id, _closeReason.Value);
                }

                _stream.Dispose();
                _closed.Dispose();
            }
        }

        private async Task SendAsync(AgentResponse response, CancellationToken cancellationToken) =>
            await NdjsonLineWriter.WriteLineAsync(_stream, ProtocolCodec.Encode(response), cancellationToken).ConfigureAwait(false);
    }

    private void Record(long connectionId, Guid vmId, string type, string? presentedKey, string reply, bool authorised)
    {
        lock (_gate)
        {
            _requests.Add(new FakeRequestRecord(connectionId, vmId, type, _time.GetUtcNow(), presentedKey, reply, authorised));
        }
    }

    internal static string TypeOf(AgentRequest request) => request switch
    {
        PingRequest => PingRequest.TypeName,
        HandshakeRequest => HandshakeRequest.TypeName,
        CreateVolumeRequest => CreateVolumeRequest.TypeName,
        AttachVolumeRequest => AttachVolumeRequest.TypeName,
        DetachVolumeRequest => DetachVolumeRequest.TypeName,
        ResizeVolumeRequest => ResizeVolumeRequest.TypeName,
        DeleteVolumeRequest => DeleteVolumeRequest.TypeName,
        CapacityRequest => CapacityRequest.TypeName,
        ListVolumesRequest => ListVolumesRequest.TypeName,
        GetVolumeRequest => GetVolumeRequest.TypeName,
        CreateSharedVolumeRequest => CreateSharedVolumeRequest.TypeName,
        AttachSharedVolumeRequest => AttachSharedVolumeRequest.TypeName,
        FormatSharedVolumeRequest => FormatSharedVolumeRequest.TypeName,
        DetachSharedVolumeRequest => DetachSharedVolumeRequest.TypeName,
        ResizeSharedVolumeRequest => ResizeSharedVolumeRequest.TypeName,
        DeleteSharedVolumeRequest => DeleteSharedVolumeRequest.TypeName,
        GetSharedVolumeRequest => GetSharedVolumeRequest.TypeName,
        GetSharedVolumeSizeRequest => GetSharedVolumeSizeRequest.TypeName,
        GetSharedNodeStatusRequest => GetSharedNodeStatusRequest.TypeName,
        GetSharedClusterRecordRequest => GetSharedClusterRecordRequest.TypeName,
        PutSharedClusterRecordRequest => PutSharedClusterRecordRequest.TypeName,
    };

    /// <summary>The reply's <c>type</c>, plus the code or reason for errors (e.g. <c>error:notFound</c>).</summary>
    internal static string ReplyName(AgentResponse response) => response.Value switch
    {
        ErrorResponse error => $"error:{error.Code}",
        UnauthorizedResponse unauthorized => $"unauthorized:{unauthorized.Reason}",
        HandshakeRefusedResponse refused => $"handshakeRefused:{refused.Reason}",
        var other => other?.GetType().GetProperty("Type")?.GetValue(other) as string ?? "unknown",
    };
}
