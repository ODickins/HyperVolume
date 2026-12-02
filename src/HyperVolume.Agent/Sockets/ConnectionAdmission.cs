using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;

namespace HyperVolume.Agent.Sockets;

/// <summary>The connection may be served through <see cref="Connection"/>; dispose that when it closes.</summary>
public sealed record ConnectionAdmitted(AdmittedConnection Connection);

/// <summary>The connection was refused: a limit is reached and no open connection may be evicted to make room.</summary>
public sealed record ConnectionRefused(string Reason);

public union ConnectionAdmissionResult(ConnectionAdmitted, ConnectionRefused);

/// <summary>
/// One admitted connection's slot. The session reports each request (<see cref="RequestStarted"/> /
/// <see cref="RequestEnded"/>: a connection with a request in flight is never evicted; the session ends an unauthorised
/// request before writing its reply, R5-001) and each request that passed the
/// key check (<see cref="MarkAuthorised"/>). <see cref="Evicted"/> is cancelled when <see cref="ConnectionAdmission"/>
/// closes it to make room. <see cref="Dispose"/> releases the slot; it is idempotent, and a no-op after an eviction (which
/// already released it), so a slot can't be released twice or leak.
/// </summary>
public sealed class AdmittedConnection : IDisposable
{
    private readonly ConnectionAdmission _owner;
    private readonly CancellationTokenSource _evicted = new();

    internal AdmittedConnection(ConnectionAdmission owner, Guid vmId, long sequence, long openedAt)
    {
        _owner = owner;
        VmId = vmId;
        Sequence = sequence;
        OpenedAt = openedAt;
    }

    public Guid VmId { get; }

    /// <summary>Admission order (lower = older).</summary>
    internal long Sequence { get; }

    /// <summary>Monotonic timestamp of admission (<see cref="ConnectionAdmission.EvictionGrace"/>).</summary>
    internal long OpenedAt { get; }

    /// <summary>
    /// The session has looked at the connection: it read a line (a request or a blank line) or found nothing to read.
    /// Ends the <see cref="ConnectionAdmission.EvictionGrace"/>. Written under the owner's lock.
    /// </summary>
    internal bool Seen { get; set; }

    /// <summary>
    /// The one timestamp the authorisation lapse is measured from, by admission and session alike (R5-005): set when a
    /// request passes the key check (<see cref="MarkAuthorised"/>) and again when it completes
    /// (<see cref="AuthorisedRequestCompleted"/>). Guarded by the owner's lock.
    /// </summary>
    internal long? LastAuthorisedAt { get; set; }

    internal int InFlight { get; set; }

    internal bool Released { get; set; }

    /// <summary>Cancelled when the connection is evicted to make room for a new one.</summary>
    public CancellationToken Evicted => _evicted.Token;

    /// <summary>Set (under the owner's lock) before <see cref="Evicted"/> is cancelled.</summary>
    public bool IsEvicted { get; internal set; }

    public void RequestStarted() => _owner.Update(this, c =>
    {
        c.InFlight++;
        c.Seen = true;
    });

    /// <summary>
    /// The session found nothing to read, or read a blank line: the connection has had its chance to send its first
    /// request, so its <see cref="ConnectionAdmission.EvictionGrace"/> ends (R5-002).
    /// </summary>
    public void NothingToRead()
    {
        if (!Seen)
        {
            _owner.Update(this, c => c.Seen = true);
        }
    }

    public void RequestEnded() => _owner.Update(this, c => c.InFlight--);

    /// <summary>
    /// A request on this connection passed the key check: it counts as authorised for
    /// <see cref="ConnectionLimits.AuthorisationLapse"/>. False if the slot was already released (evicted): the request
    /// must not run (R4-008).
    /// </summary>
    public bool MarkAuthorised() => _owner.MarkAuthorised(this);

    /// <summary>
    /// An authorised request has completed (its reply is ready): refreshes <see cref="LastAuthorisedAt"/>, so the
    /// session's lifetime and admission's lapse run from the same moment (R5-005: a slow attach used to count as lapsed
    /// in admission a handler's duration earlier than in the session).
    /// </summary>
    public void AuthorisedRequestCompleted() => _owner.AuthorisedRequestCompleted(this);

    /// <summary>
    /// How long the connection still counts as authorised (negative once lapsed), from <see cref="LastAuthorisedAt"/>:
    /// the session closes it then (R5-005). Null if no request on it has passed the key check.
    /// </summary>
    public TimeSpan? AuthorisationLeft() => _owner.AuthorisationLeft(this);

    /// <summary>Called by the owner outside its lock, once the slot has been released.</summary>
    internal void SignalEvicted() => _evicted.Cancel();

    public void Dispose() => _owner.Release(this);
}

/// <summary>
/// Open-connection limits, so neither one VM nor keyless pods can take every slot and deny service to others (R2-001,
/// R3-001). A connection counts as <b>authorised</b> only while its last request that passed the key check is less
/// than <see cref="ConnectionLimits.AuthorisationLapse"/> old (<c>ping</c> doesn't count; R4-003: a revoked key or a
/// ping-only connection stops being protected). Budgets: <see cref="MaxConcurrentConnections"/> per host,
/// <see cref="AgentOptions.MaxConnectionsPerVm"/> per caller VM, of which at most <see cref="MaxUnauthorisedPerVm"/>
/// not authorised. A full budget <b>evicts</b> rather than refuses: an idle (no request in flight, R4-001) connection
/// that isn't authorised and is past its <see cref="EvictionGrace"/>, never-authorised ones before lapsed ones; the
/// caller VM's own first, and at the host limit from the VM holding the most such connections; oldest first. If none
/// can be evicted the new connection is refused.
/// Evictions and refusals are each logged at Warning at most once a minute per VM, with a suppressed count. Thread-safe.
/// </summary>
public sealed class ConnectionAdmission(AgentOptions options, ConnectionLimits limits, TimeProvider timeProvider, ILogger<ConnectionAdmission> logger)
{
    public const int MaxConcurrentConnections = 128;

    public const int MaxUnauthorisedPerVm = 4;

    /// <summary>
    /// R5-002: a new connection isn't evicted until its session has looked at it (read a line, or found nothing to read:
    /// <see cref="AdmittedConnection.NothingToRead"/>), and at most this long after admission. Otherwise a few quick
    /// connects evicted the CSI's connection before its first request (already sent) was read. Ending the grace when
    /// the session finds nothing to read, not only after this time, means a keyless pod can't keep its slots protected
    /// by reconnecting continuously: a silent connection is protected only until its session first runs.
    /// </summary>
    public static readonly TimeSpan EvictionGrace = TimeSpan.FromSeconds(2);

    private readonly Dictionary<Guid, List<AdmittedConnection>> _open = [];
    private readonly VmLogThrottle _refusalLog = new(timeProvider);
    private readonly VmLogThrottle _evictionLog = new(timeProvider);
    private readonly Lock _lock = new();
    private int _total;
    private long _sequence;

    public ConnectionAdmissionResult TryAdmit(Guid vmId)
    {
        AdmittedConnection? victim;
        AdmittedConnection? admitted = null;
        string reason;
        lock (_lock)
        {
            var now = timeProvider.GetTimestamp();
            var mine = _open.GetValueOrDefault(vmId) ?? [];
            var unauthorised = mine.Count(c => !IsAuthorised(c, now));
            if (mine.Count >= options.MaxConnectionsPerVm || unauthorised >= MaxUnauthorisedPerVm)
            {
                reason = mine.Count >= options.MaxConnectionsPerVm
                    ? $"{mine.Count} connections from this VM already open (limit {options.MaxConnectionsPerVm} per VM)"
                    : $"{unauthorised} connections from this VM without a recent authorised request (limit {MaxUnauthorisedPerVm} per VM)";
                victim = VictimLocked(mine, now);
            }
            else if (_total >= MaxConcurrentConnections)
            {
                reason = $"{MaxConcurrentConnections} connections already open on this host";
                victim = VictimLocked(_open.Values.SelectMany(c => c), now);
            }
            else
            {
                return new ConnectionAdmitted(AddLocked(vmId));
            }

            if (victim is not null)
            {
                // The victim's slot is released here, under the lock; its own Dispose is then a no-op.
                RemoveLocked(victim);
                victim.IsEvicted = true;
                admitted = AddLocked(vmId);
            }
        }

        if (victim is not null && admitted is not null)
        {
            // Outside the lock: cancelling runs the session's callbacks synchronously.
            if (_evictionLog.ShouldLog(victim.VmId, out var evictions))
            {
                logger.LogWarning(
                    "Closed an idle connection from VM {VmId} without a recent authorised request, to admit a new one from VM {AdmittedVmId} ({Reason}). {Suppressed} similar eviction(s) for this VM were not logged.",
                    victim.VmId, vmId, reason, evictions);
            }

            victim.SignalEvicted();
            return new ConnectionAdmitted(admitted);
        }

        if (_refusalLog.ShouldLog(vmId, out var suppressed))
        {
            logger.LogWarning(
                "Refused a connection from VM {VmId}: {Reason}, and none of them can be closed to make room (each is authorised, has a request in flight, or has just opened and not been read yet). {Suppressed} similar refusal(s) for this VM were not logged.",
                vmId, reason, suppressed);
        }

        return new ConnectionRefused(reason);
    }

    /// <summary>Connections currently open (counted) for <paramref name="vmId"/>.</summary>
    public int OpenFor(Guid vmId)
    {
        lock (_lock)
        {
            return _open.GetValueOrDefault(vmId)?.Count ?? 0;
        }
    }

    /// <summary>Connections of <paramref name="vmId"/> still in their <see cref="EvictionGrace"/> (tests).</summary>
    internal int InGraceFor(Guid vmId)
    {
        lock (_lock)
        {
            var now = timeProvider.GetTimestamp();
            return _open.GetValueOrDefault(vmId)?.Count(c => InGrace(c, now)) ?? 0;
        }
    }

    /// <summary>Connections currently open (counted) on the host.</summary>
    public int OpenTotal
    {
        get
        {
            lock (_lock)
            {
                return _total;
            }
        }
    }

    internal bool MarkAuthorised(AdmittedConnection connection)
    {
        lock (_lock)
        {
            if (connection.Released)
            {
                return false;
            }

            connection.LastAuthorisedAt = timeProvider.GetTimestamp();
            return true;
        }
    }

    internal void AuthorisedRequestCompleted(AdmittedConnection connection)
    {
        lock (_lock)
        {
            connection.LastAuthorisedAt = timeProvider.GetTimestamp();
        }
    }

    internal TimeSpan? AuthorisationLeft(AdmittedConnection connection)
    {
        lock (_lock)
        {
            return connection.LastAuthorisedAt is { } at ? limits.AuthorisationLapse - timeProvider.GetElapsedTime(at) : null;
        }
    }

    internal void Update(AdmittedConnection connection, Action<AdmittedConnection> change)
    {
        lock (_lock)
        {
            change(connection);
        }
    }

    internal void Release(AdmittedConnection connection)
    {
        lock (_lock)
        {
            if (!connection.Released)
            {
                RemoveLocked(connection);
            }
        }
    }

    private bool IsAuthorised(AdmittedConnection connection, long now) =>
        connection.LastAuthorisedAt is { } at && timeProvider.GetElapsedTime(at, now) < limits.AuthorisationLapse;

    private bool InGrace(AdmittedConnection connection, long now) =>
        !connection.Seen && timeProvider.GetElapsedTime(connection.OpenedAt, now) < EvictionGrace;

    /// <summary>
    /// The connection to evict among <paramref name="candidates"/>: idle, not authorised and not in its grace; never-authorised before
    /// lapsed; then from the VM holding the most never-authorised (for lapsed ones: the most) connections; then oldest.
    /// </summary>
    private AdmittedConnection? VictimLocked(IEnumerable<AdmittedConnection> candidates, long now) =>
        candidates
            .Where(c => c.InFlight == 0 && !IsAuthorised(c, now) && !InGrace(c, now))
            .OrderBy(c => c.LastAuthorisedAt is null ? 0 : 1)
            .ThenByDescending(c => c.LastAuthorisedAt is null ? _open[c.VmId].Count(o => o.LastAuthorisedAt is null) : _open[c.VmId].Count)
            .ThenBy(c => c.Sequence)
            .FirstOrDefault();

    private AdmittedConnection AddLocked(Guid vmId)
    {
        if (!_open.TryGetValue(vmId, out var vm))
        {
            _open[vmId] = vm = [];
        }

        var connection = new AdmittedConnection(this, vmId, ++_sequence, timeProvider.GetTimestamp());
        vm.Add(connection);
        _total++;
        return connection;
    }

    private void RemoveLocked(AdmittedConnection connection)
    {
        var vm = _open[connection.VmId];
        vm.Remove(connection);
        connection.Released = true;
        _total--;
        if (vm.Count == 0)
        {
            _open.Remove(connection.VmId);
        }
    }
}
