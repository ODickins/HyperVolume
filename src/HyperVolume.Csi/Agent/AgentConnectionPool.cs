using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Agent;

/// <summary>Counters and state of <see cref="AgentConnectionPool"/> (tests, later metrics).</summary>
public sealed record AgentPoolStatus(
    int Idle,
    int Busy,
    bool Opening,
    int Waiting,
    int FailureStreak,
    TimeSpan BackoffRemaining,
    long Opened,
    long Closed,
    long KeepAlivesSent,
    long Retired,
    long DiscardedAfterTimeout,
    long ClosedAfterFailures);

internal union PoolAcquireResult(AgentConnection, AgentTransportFailure, AgentKeyUnavailable);

/// <summary>
/// The CSI's connections to its agent (design §10), shaped by the agent's connection rules (<c>ConnectionSession</c>,
/// <c>ConnectionAdmission</c>, <c>ConnectionLimits</c>):
/// <list type="bullet">
/// <item>At most <see cref="AgentClientOptions.MaxConnections"/> (2, at most 3), opened on demand and <b>one at a
/// time</b>: no connection is opened while another has not had an authorised reply yet (so the VM's budget of 4
/// unauthorised connections is never ours to fill). The first request on a new connection is a <c>handshake</c>, written
/// as soon as it connects (the agent's 2 s eviction grace and 30 s unauthenticated lifetime).</item>
/// <item>One request at a time per connection. Idle connections are reused most-recent first, so a spare one goes
/// unused and is retired after <see cref="AgentClientOptions.RetireUnusedAfter"/> (keep-alives don't count as use).</item>
/// <item>Keep-alive: a <c>handshake</c> <see cref="AgentClientOptions.KeepAliveAfterReply"/> (20 s) after the previous
/// reply on each idle connection, under the agent's 30 s idle close; at once after a request that took longer than
/// <see cref="AgentClientOptions.LongRequest"/>. A connection that never had an authorised reply, or whose authorisation
/// has lapsed, is closed instead (the agent closes it anyway). Keep-alives never open a connection.</item>
/// <item>A request that times out discards its connection (a late reply would answer the next request) and backs off
/// opening new ones, exponentially with jitter, as does a failed connect. A successful connect ends the connect
/// back-off; only a reply to a request other than a handshake ends the timeout back-off (a handshake doesn't touch the
/// CSV, so it doesn't show a hung one has recovered). With no
/// connection at all and a back-off running, requests fail at once (<see cref="AgentTransportFailureKind.Unreachable"/>).</item>
/// <item>A connection lost before the reply (EOF, reset) is replaced and the request resent once, after a short random
/// pause: agent operations are idempotent.</item>
/// <item>Failed requests are counted as the agent counts them; at its limit (3) the connection is dropped, as the agent
/// is closing it.</item>
/// <item>Timeouts run from enqueue (<see cref="ExchangeAsync"/>).</item>
/// <item>The key is read for every request (<see cref="AgentKeyReader"/>); after <c>invalidKey</c> it is re-read and the
/// request retried once, at most once per <see cref="AgentClientOptions.InvalidKeyRetryInterval"/> per process.</item>
/// </list>
/// All timing uses the injected <see cref="TimeProvider"/>. Thread-safe.
/// </summary>
public sealed class AgentConnectionPool : IAsyncDisposable
{
    private readonly IAgentTransport _transport;
    private readonly AgentKeyReader _keys;
    private readonly AgentClientOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<AgentConnectionPool> _logger;
    private readonly Lock _gate = new();
    private readonly List<AgentConnection> _idle = [];
    private readonly HashSet<AgentConnection> _busy = [];
    private readonly LinkedList<TaskCompletionSource<PoolAcquireResult>> _waiters = new();
    private readonly ITimer _timer;
    private bool _opening;
    private bool _disposed;
    private int _connectFailures;
    private int _timeouts;
    private long? _nextOpenAt;
    private string? _lastFailure;
    private long _nextId;
    private long _opened;
    private long _closed;
    private long _keepAlives;
    private long _retired;
    private long _discardedAfterTimeout;
    private long _closedAfterFailures;

    public AgentConnectionPool(IAgentTransport transport, AgentKeyReader keys, AgentClientOptions options, TimeProvider timeProvider, ILogger<AgentConnectionPool> logger)
    {
        if (options.MaxConnections is < 1 or > AgentClientOptions.MaxPoolSize)
        {
            throw new ArgumentOutOfRangeException(nameof(options), $"MaxConnections must be 1 to {AgentClientOptions.MaxPoolSize}.");
        }

        _transport = transport;
        _keys = keys;
        _options = options;
        _time = timeProvider;
        _logger = logger;
        _timer = timeProvider.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public AgentPoolStatus Status
    {
        get
        {
            lock (_gate)
            {
                return new AgentPoolStatus(
                    _idle.Count, _busy.Count, _opening, _waiters.Count, _connectFailures + _timeouts, BackoffRemainingLocked(_time.GetTimestamp()),
                    _opened, _closed, _keepAlives, _retired, _discardedAfterTimeout, _closedAfterFailures);
            }
        }
    }

    /// <summary>
    /// Sends one request and returns its reply. <paramref name="timeout"/> runs from now (enqueue), across waiting for a
    /// connection, a resend and an <c>invalidKey</c> retry. <paramref name="build"/> gets the key read for this attempt
    /// (null when <paramref name="needsKey"/> is false). Throws only when <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    public async Task<AgentExchangeResult> ExchangeAsync(Func<AuthKey?, AgentRequest> build, bool needsKey, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var token = linked.Token;
        bool TimedOut() => deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested;

        AuthKey? key = null;
        if (needsKey)
        {
            switch (_keys.Read())
            {
                case AuthKey read:
                    key = read;
                    break;
                case AgentKeyUnavailable unavailable:
                    return unavailable;
            }
        }

        var sent = false;
        var resent = false;
        var keyRetried = false;
        while (true)
        {
            AgentConnection connection;
            try
            {
                switch (await AcquireAsync(token).ConfigureAwait(false))
                {
                    case AgentConnection acquired:
                        connection = acquired;
                        break;
                    case AgentTransportFailure failure:
                        return failure;
                    case AgentKeyUnavailable unavailable:
                        return unavailable;
                    default:
                        throw new InvalidOperationException("Unexpected acquire result.");
                }
            }
            catch (OperationCanceledException) when (TimedOut())
            {
                return new AgentTimeout(timeout, sent);
            }

            var request = build(key);
            var started = _time.GetTimestamp();
            sent = true;
            ConnectionExchangeResult result;
            try
            {
                result = await connection.ExchangeAsync(request, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                var timedOut = TimedOut();
                Discard(connection, timedOut);
                if (!timedOut)
                {
                    throw;
                }

                _logger.LogWarning(
                    "The agent didn't answer a {RequestType} request within {Timeout}; its connection was closed",
                    NameOf(request), timeout);
                return new AgentTimeout(timeout, Sent: true);
            }

            switch (result)
            {
                case ConnectionLost lost:
                    Discard(connection, timedOut: false);
                    if (resent)
                    {
                        return new AgentTransportFailure(AgentTransportFailureKind.ConnectionLost, $"Lost the connection to the agent twice: {lost.Message}.");
                    }

                    resent = true;
                    _logger.LogDebug("Lost a connection to the agent ({Reason}); resending the {RequestType} request once", lost.Message, NameOf(request));
                    try
                    {
                        await Task.Delay(_options.ResendJitter * _options.Random(), _time, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (TimedOut())
                    {
                        return new AgentTimeout(timeout, Sent: true);
                    }

                    continue;

                case BadReply bad:
                    Discard(connection, timedOut: false);
                    return new AgentTransportFailure(AgentTransportFailureKind.BadReply, $"The agent's reply couldn't be read: {bad.Message}.");

                case AgentResponse response:
                    lock (_gate)
                    {
                        if (request.Value is not HandshakeRequest)
                        {
                            // A reply that may have needed the storage: requests aren't timing out any more. (A handshake
                            // doesn't touch the CSV, so it says nothing about a hung one.)
                            _timeouts = 0;
                            _nextOpenAt = _connectFailures > 0 ? _nextOpenAt : null;
                        }

                        CompletedLocked(connection, response, keepAlive: false, _time.GetElapsedTime(started));
                    }

                    if (needsKey && !keyRetried
                        && response.Value is UnauthorizedResponse { Reason: UnauthorizedReason.InvalidKey }
                        && _keys.TryBeginInvalidKeyRetry())
                    {
                        keyRetried = true;
                        _logger.LogInformation("The agent refused the key; re-reading the key file and retrying once");
                        switch (_keys.Read())
                        {
                            case AuthKey read:
                                key = read;
                                break;
                            case AgentKeyUnavailable unavailable:
                                return unavailable;
                        }

                        continue;
                    }

                    return response;
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        List<AgentConnection> connections;
        List<TaskCompletionSource<PoolAcquireResult>> waiters;
        lock (_gate)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            connections = [.. _idle, .. _busy];
            _idle.Clear();
            waiters = [.. _waiters];
            _waiters.Clear();
        }

        _timer.Dispose();
        foreach (var waiter in waiters)
        {
            waiter.TrySetResult(ShuttingDown());
        }

        foreach (var connection in connections)
        {
            connection.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private async Task<PoolAcquireResult> AcquireAsync(CancellationToken token)
    {
        TaskCompletionSource<PoolAcquireResult> waiter;
        LinkedListNode<TaskCompletionSource<PoolAcquireResult>> node;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_disposed)
            {
                return ShuttingDown();
            }

            if (_idle.Count > 0)
            {
                // Most recently used first (keep-alives don't count), so a spare connection goes unused and retires.
                var connection = _idle.MaxBy(c => c.LastUsedAt)!;
                _idle.Remove(connection);
                _busy.Add(connection);
                return connection;
            }

            var now = _time.GetTimestamp();
            if (_busy.Count == 0 && !_opening && BackoffRemainingLocked(now) > TimeSpan.Zero)
            {
                return BackoffFailureLocked(now);
            }

            waiter = new TaskCompletionSource<PoolAcquireResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            node = _waiters.AddLast(waiter);
            RunDueWorkLocked();
        }

        PoolAcquireResult result;
        using (token.Register(() =>
        {
            lock (_gate)
            {
                if (node.List is not null)
                {
                    _waiters.Remove(node);
                    waiter.TrySetCanceled(token);
                }
            }
        }))
        {
            result = await waiter.Task.ConfigureAwait(false);
        }

        if (result.Value is AgentConnection unused && token.IsCancellationRequested)
        {
            lock (_gate)
            {
                _busy.Remove(unused);
                ReturnLocked(unused);
                RunDueWorkLocked();
            }

            token.ThrowIfCancellationRequested();
        }

        return result;
    }

    private void OnTimer()
    {
        lock (_gate)
        {
            RunDueWorkLocked();
        }
    }

    /// <summary>Starts what is due (keep-alives, retirements, an open) and arms the timer for the next due time.</summary>
    private void RunDueWorkLocked()
    {
        if (_disposed)
        {
            return;
        }

        var now = _time.GetTimestamp();
        long? next = null;
        void Next(long at) => next = next is { } n && n <= at ? n : at;

        for (var i = _idle.Count - 1; i >= 0; i--)
        {
            var connection = _idle[i];
            var retireAt = connection.LastUsedAt + Ticks(_options.RetireUnusedAfter);
            if (now >= retireAt)
            {
                _idle.RemoveAt(i);
                CloseLocked(connection);
                _retired++;
                _logger.LogDebug("Retired agent connection {ConnectionId}: unused for {Unused}", connection.Id, _options.RetireUnusedAfter);
                continue;
            }

            if (now >= connection.KeepAliveDueAt)
            {
                _idle.RemoveAt(i);
                if (!IsAuthorisedLocked(connection, now))
                {
                    // Never authorised, or lapsed: the agent closes it soon whatever it is sent.
                    CloseLocked(connection);
                    continue;
                }

                _busy.Add(connection);
                _keepAlives++;
                _ = Task.Run(() => KeepAliveAsync(connection));
                continue;
            }

            Next(Math.Min(retireAt, connection.KeepAliveDueAt));
        }

        if (_waiters.Count > 0 && !_opening && _idle.Count + _busy.Count == 0 && BackoffRemainingLocked(now) > TimeSpan.Zero)
        {
            // The last connection just went and opening is backing off: answer now, as for a new request.
            var unreachable = BackoffFailureLocked(now);
            foreach (var waiter in _waiters)
            {
                waiter.TrySetResult(unreachable);
            }

            _waiters.Clear();
        }

        if (_waiters.Count > 0 && !_opening && _idle.Count + _busy.Count < _options.MaxConnections
            && !_busy.Any(c => c.LastAuthorisedAt is null) && !_idle.Any(c => c.LastAuthorisedAt is null))
        {
            if (_nextOpenAt is { } openAt && now < openAt)
            {
                Next(openAt);
            }
            else
            {
                _opening = true;
                _ = Task.Run(OpenAsync);
            }
        }

        _timer.Change(next is { } due ? TimeSpan.FromTicks(Math.Max(0, ToTicks(due - now))) : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Connects and sends the first handshake at once, then hands the connection to a waiting request.</summary>
    private async Task OpenAsync()
    {
        AgentConnection? connection = null;
        try
        {
            using var deadline = new CancellationTokenSource(_options.RequestTimeout, _time);
            AuthKey key;
            switch (_keys.Read())
            {
                case AuthKey read:
                    key = read;
                    break;
                case AgentKeyUnavailable unavailable:
                    OpenFailed(unavailable, unavailable.Message, backOff: false);
                    return;
                default:
                    throw new InvalidOperationException("Unexpected key read result.");
            }

            Stream stream;
            switch (await _transport.ConnectAsync(deadline.Token).ConfigureAwait(false))
            {
                case AgentStreamOpened opened:
                    stream = opened.Stream;
                    break;
                case AgentConnectFailed failed:
                    OpenFailed(Unreachable(failed.Message), failed.Message, backOff: true);
                    return;
                default:
                    throw new InvalidOperationException("Unexpected connect result.");
            }

            var started = _time.GetTimestamp();
            connection = new AgentConnection(Interlocked.Increment(ref _nextId), stream, started);
            var result = await connection.ExchangeAsync(new HandshakeRequest { AuthKey = key }, deadline.Token).ConfigureAwait(false);
            if (result.Value is AgentResponse response)
            {
                bool recovered;
                lock (_gate)
                {
                    _opening = false;
                    _opened++;
                    recovered = _connectFailures > 0;
                    _connectFailures = 0;
                    _nextOpenAt = _timeouts > 0 ? _nextOpenAt : null;
                    _lastFailure = null;
                    if (_disposed)
                    {
                        connection.Dispose();
                        return;
                    }

                    _busy.Add(connection);
                    CompletedLocked(connection, response, keepAlive: false, _time.GetElapsedTime(started));
                }

                if (recovered)
                {
                    _logger.LogInformation("Connected to the agent at {Endpoint} again", _transport.Description);
                }

                return;
            }

            connection.Dispose();
            var reason = result.Value is ConnectionLost lost ? lost.Message : ((BadReply)result.Value!).Message;
            OpenFailed(Unreachable(reason), reason, backOff: true);
        }
        catch (OperationCanceledException)
        {
            connection?.Dispose();
            var reason = $"no reply to the first handshake within {_options.RequestTimeout.TotalSeconds:0} s";
            OpenFailed(Unreachable(reason), reason, backOff: true);
        }
        catch (Exception e)
        {
            connection?.Dispose();
            _logger.LogError(e, "Opening a connection to the agent failed unexpectedly");
            OpenFailed(Unreachable(e.GetType().Name), e.GetType().Name, backOff: true);
        }
    }

    private void OpenFailed(PoolAcquireResult failure, string reason, bool backOff)
    {
        List<TaskCompletionSource<PoolAcquireResult>> failed = [];
        int streak;
        lock (_gate)
        {
            _opening = false;
            if (backOff)
            {
                _connectFailures++;
                BackOffLocked();
                _lastFailure = reason;
            }

            streak = _connectFailures;
            if (_idle.Count + _busy.Count == 0)
            {
                // Nothing else can serve them: answer now rather than at their deadlines.
                failed.AddRange(_waiters);
                _waiters.Clear();
            }

            RunDueWorkLocked();
        }

        foreach (var waiter in failed)
        {
            waiter.TrySetResult(failure);
        }

        if (backOff && streak == 1)
        {
            _logger.LogWarning("Can't connect to the agent at {Endpoint}: {Reason}. Retrying with back-off", _transport.Description, reason);
        }
        else
        {
            _logger.LogDebug("Can't connect to the agent at {Endpoint}: {Reason}", _transport.Description, reason);
        }
    }

    private async Task KeepAliveAsync(AgentConnection connection)
    {
        if (_keys.Read().Value is not AuthKey key)
        {
            // No key, no keep-alive: the connection would lapse anyway.
            lock (_gate)
            {
                _busy.Remove(connection);
                CloseLocked(connection);
                RunDueWorkLocked();
            }

            return;
        }

        using var deadline = new CancellationTokenSource(_options.RequestTimeout, _time);
        var started = _time.GetTimestamp();
        ConnectionExchangeResult result;
        try
        {
            result = await connection.ExchangeAsync(new HandshakeRequest { AuthKey = key }, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Discard(connection, timedOut: true);
            _logger.LogWarning("The agent didn't answer a keep-alive within {Timeout}; its connection was closed", _options.RequestTimeout);
            return;
        }

        if (result.Value is AgentResponse response)
        {
            lock (_gate)
            {
                CompletedLocked(connection, response, keepAlive: true, _time.GetElapsedTime(started));
            }
        }
        else
        {
            Discard(connection, timedOut: false);
        }
    }

    /// <summary>A reply arrived on a busy connection: update its bookkeeping and return it (or drop it at the failure limit).</summary>
    private void CompletedLocked(AgentConnection connection, AgentResponse response, bool keepAlive, TimeSpan duration)
    {
        var now = _time.GetTimestamp();
        _busy.Remove(connection);
        connection.LastReplyAt = now;
        if (IsFailure(response, everAuthorised: connection.LastAuthorisedAt is not null))
        {
            connection.Failures++;
        }

        if (ProvesAuthorisation(response))
        {
            connection.LastAuthorisedAt = now;
        }

        if (!keepAlive)
        {
            connection.LastUsedAt = now;
        }

        connection.KeepAliveDueAt = duration > _options.LongRequest ? now : now + Ticks(_options.KeepAliveAfterReply);
        if (connection.Failures >= _options.AgentMaxFailedRequests)
        {
            // The agent closes it after this reply (ConnectionSession, MaxFailedRequests).
            CloseLocked(connection);
            _closedAfterFailures++;
        }
        else
        {
            ReturnLocked(connection);
        }

        RunDueWorkLocked();
    }

    private void Discard(AgentConnection connection, bool timedOut)
    {
        lock (_gate)
        {
            _busy.Remove(connection);
            CloseLocked(connection);
            if (timedOut)
            {
                _discardedAfterTimeout++;
                _timeouts++;
                BackOffLocked();
            }

            RunDueWorkLocked();
        }
    }

    private void ReturnLocked(AgentConnection connection)
    {
        if (_disposed)
        {
            CloseLocked(connection);
            return;
        }

        if (_waiters.First is { } first)
        {
            _waiters.RemoveFirst();
            _busy.Add(connection);
            first.Value.TrySetResult(connection);
            return;
        }

        _idle.Add(connection);
    }

    private void CloseLocked(AgentConnection connection)
    {
        connection.Dispose();
        _closed++;
    }

    /// <summary>Delays the next open by the back-off for the current failure count (connects plus timeouts).</summary>
    private void BackOffLocked()
    {
        var factor = Math.Pow(2, Math.Min(_connectFailures + _timeouts - 1, 30));
        var delay = TimeSpan.FromTicks((long)Math.Min(_options.BackoffBase.Ticks * factor, _options.BackoffMax.Ticks));

        // Jitter: between half and all of the delay.
        var jittered = delay * (0.5 + (0.5 * _options.Random()));
        _nextOpenAt = _time.GetTimestamp() + Ticks(jittered);
    }

    private AgentTransportFailure BackoffFailureLocked(long now) => new(
        AgentTransportFailureKind.Unreachable,
        $"The agent at {_transport.Description} can't be reached ({_lastFailure ?? "requests timed out"}); next attempt in {BackoffRemainingLocked(now).TotalSeconds:0.#} s.");

    private TimeSpan BackoffRemainingLocked(long now) =>
        _nextOpenAt is { } at && at > now ? TimeSpan.FromTicks(ToTicks(at - now)) : TimeSpan.Zero;

    private bool IsAuthorisedLocked(AgentConnection connection, long now) =>
        connection.LastAuthorisedAt is { } at && _time.GetElapsedTime(at, now) < _options.AuthorisationLapse - _options.LapseMargin;

    /// <summary>Timestamp units for <paramref name="span"/>.</summary>
    private long Ticks(TimeSpan span) => (long)(span.Ticks * (_time.TimestampFrequency / (double)TimeSpan.TicksPerSecond));

    /// <summary>TimeSpan ticks for a timestamp difference.</summary>
    private long ToTicks(long timestampDelta) => (long)(timestampDelta * ((double)TimeSpan.TicksPerSecond / _time.TimestampFrequency));

    /// <summary>
    /// The reply shows the request passed the key check: a success reply, or an error only a handler gives (the
    /// authoriser's own answers are <c>notReady</c>, <c>poolRefused</c>, <c>vhdRootUnavailable</c>,
    /// <c>poolKeyUnavailable</c>, <c>internalError</c> and <c>unauthorized</c>; <c>RequestAuthoriser</c>). Ambiguous
    /// errors count as not authorised, which only makes the pool more cautious.
    /// </summary>
    internal static bool ProvesAuthorisation(AgentResponse response) => response.Value switch
    {
        HandshakeResponse or VolumeResponse or VolumeAttachedResponse or VolumeDetachedResponse or VolumeDeletedResponse
            or CapacityResponse or VolumeListResponse or VolumeInfoResponse => true,
            SharedVolumeResponse or SharedVolumeAttachedResponse or SharedVolumeFormatResponse or SharedVolumeInfoResponse
            or SharedVolumeSizeResponse or SharedNodeStatusResponse or SharedClusterRecordResponse or SharedRefusedResponse => true,
        ErrorResponse error => error.Code is ErrorCode.InvalidArgument or ErrorCode.NotFound or ErrorCode.AlreadyExists
            or ErrorCode.VolumeInUse or ErrorCode.QuotaExceeded or ErrorCode.NoFreeSlot or ErrorCode.HyperVError
            or ErrorCode.ControllerUnresolved or ErrorCode.InsufficientSpace or ErrorCode.InvalidToken
            or ErrorCode.InCheckpointChain or ErrorCode.VmHasCheckpoints or ErrorCode.LeaseConflict
            or ErrorCode.StorageIdMismatch or ErrorCode.ClusterConfigUnavailable or ErrorCode.PoolSuspended,
        _ => false,
    };

    /// <summary>The agent's failure count (<c>ConnectionSession.IsFailure</c>).</summary>
    internal static bool IsFailure(AgentResponse response, bool everAuthorised) =>
        response.Value is UnauthorizedResponse
        || (!everAuthorised && response.Value is ErrorResponse { Code: ErrorCode.PoolKeyUnavailable or ErrorCode.VhdRootUnavailable });

    internal static string NameOf(AgentRequest request) => request switch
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

    private static AgentTransportFailure Unreachable(string reason) => new(AgentTransportFailureKind.Unreachable, $"Can't connect to the agent: {reason}.");

    private AgentTransportFailure ShuttingDown() => new(AgentTransportFailureKind.Unreachable, "The agent client is shutting down.");
}
