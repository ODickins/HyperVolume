using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;

namespace HyperVolume.Agent.Sockets;

/// <summary>The connection may be served through <see cref="Connection"/>; dispose that when it closes.</summary>
public sealed record ConnectionAdmitted(AdmittedConnection Connection);

/// <summary>
/// The connection was refused: the host-wide or the caller VM's connection limit is reached and every connection that
/// could make room has already sent an authorised request.
/// </summary>
public sealed record ConnectionRefused(string Reason);

public union ConnectionAdmissionResult(ConnectionAdmitted, ConnectionRefused);

/// <summary>
/// One admitted connection's slot. <see cref="MarkAuthorised"/> once a request on it has passed authorisation: from
/// then on it is never evicted. <see cref="Evicted"/> is cancelled when <see cref="ConnectionAdmission"/> closes it to
/// make room (it had never been authorised). <see cref="Dispose"/> releases the slot; it is idempotent, and a no-op
/// after an eviction (which already released it), so a slot can't be released twice or leak.
/// </summary>
public sealed class AdmittedConnection : IDisposable
{
    private readonly ConnectionAdmission _owner;
    private readonly CancellationTokenSource _evicted = new();

    internal AdmittedConnection(ConnectionAdmission owner, Guid vmId, long sequence)
    {
        _owner = owner;
        VmId = vmId;
        Sequence = sequence;
    }

    public Guid VmId { get; }

    /// <summary>Admission order (lower = older).</summary>
    internal long Sequence { get; }

    /// <summary>Guarded by the owner's lock.</summary>
    internal bool Authorised { get; set; }

    /// <summary>Guarded by the owner's lock: no longer counted (closed or evicted).</summary>
    internal bool Released { get; set; }

    /// <summary>Cancelled when the connection is evicted to make room for a new one.</summary>
    public CancellationToken Evicted => _evicted.Token;

    public bool IsEvicted => _evicted.IsCancellationRequested;

    /// <summary>A request on this connection passed authorisation: it is never evicted from now on.</summary>
    public void MarkAuthorised() => _owner.MarkAuthorised(this);

    /// <summary>Called by the owner outside its lock, once the slot has been released.</summary>
    internal void SignalEvicted() => _evicted.Cancel();

    public void Dispose() => _owner.Release(this);
}

/// <summary>
/// Open-connection limits: <see cref="MaxConcurrentConnections"/> for the host, and
/// <see cref="AgentOptions.MaxConnectionsPerVm"/> per caller VM ID, so one VM can't take every slot and deny service to
/// the other VMs and pools on the host (R2-001).
/// <para>
/// A full limit <b>evicts</b> rather than refuses (R3-001): the VM ID is shared by every process on the node VM, so a
/// keyless pod holding idle connections must not lock the node's own CSI pods out. When the caller VM's limit is
/// reached, that VM's oldest connection that has never sent an authorised request is closed and the new one admitted;
/// when the host-wide limit is reached, the oldest never-authorised connection of the VM holding the most of them is.
/// A connection that has passed authorisation is never evicted; if every slot that could make room is authorised, the
/// new connection is refused. Evictions and refusals are each logged at Warning at most once a minute per VM, with a
/// count of the ones suppressed. Thread-safe.
/// </para>
/// </summary>
public sealed class ConnectionAdmission(AgentOptions options, TimeProvider timeProvider, ILogger<ConnectionAdmission> logger)
{
    public const int MaxConcurrentConnections = 128;

    /// <summary>One VM's open connections: the never-authorised ones in admission order, and a count of the rest.</summary>
    private sealed class VmConnections
    {
        public LinkedList<AdmittedConnection> Unauthorised { get; } = new();

        public int AuthorisedCount { get; set; }

        public int Total => Unauthorised.Count + AuthorisedCount;
    }

    private readonly Dictionary<Guid, VmConnections> _open = [];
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
            var perVm = _open.GetValueOrDefault(vmId)?.Total ?? 0;
            if (perVm >= options.MaxConnectionsPerVm)
            {
                reason = $"{perVm} connections from this VM already open (limit {options.MaxConnectionsPerVm} per VM)";
                victim = _open[vmId].Unauthorised.First?.Value;
            }
            else if (_total >= MaxConcurrentConnections)
            {
                reason = $"{MaxConcurrentConnections} connections already open on this host";
                victim = OldestUnauthorisedOfBusiestVm();
            }
            else
            {
                return new ConnectionAdmitted(AddLocked(vmId));
            }

            if (victim is not null)
            {
                // The victim's slot is released here, under the lock; its own Dispose is then a no-op.
                RemoveLocked(victim);
                admitted = AddLocked(vmId);
            }
        }

        if (victim is not null && admitted is not null)
        {
            // Outside the lock: cancelling runs the session's callbacks synchronously.
            LogEviction(victim, vmId, reason);
            victim.SignalEvicted();
            return new ConnectionAdmitted(admitted);
        }

        if (_refusalLog.ShouldLog(vmId, out var suppressed))
        {
            logger.LogWarning(
                "Refused a connection from VM {VmId}: {Reason}, and every one of them has sent an authorised request. {Suppressed} similar refusal(s) for this VM were not logged.",
                vmId, reason, suppressed);
        }

        return new ConnectionRefused(reason);
    }

    /// <summary>Connections currently open (counted) for <paramref name="vmId"/>.</summary>
    public int OpenFor(Guid vmId)
    {
        lock (_lock)
        {
            return _open.GetValueOrDefault(vmId)?.Total ?? 0;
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

    internal void MarkAuthorised(AdmittedConnection connection)
    {
        lock (_lock)
        {
            if (connection.Released || connection.Authorised)
            {
                return;
            }

            var vm = _open[connection.VmId];
            vm.Unauthorised.Remove(connection);
            vm.AuthorisedCount++;
            connection.Authorised = true;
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

    private AdmittedConnection AddLocked(Guid vmId)
    {
        if (!_open.TryGetValue(vmId, out var vm))
        {
            _open[vmId] = vm = new VmConnections();
        }

        var connection = new AdmittedConnection(this, vmId, ++_sequence);
        vm.Unauthorised.AddLast(connection);
        _total++;
        return connection;
    }

    private void RemoveLocked(AdmittedConnection connection)
    {
        var vm = _open[connection.VmId];
        if (connection.Authorised)
        {
            vm.AuthorisedCount--;
        }
        else
        {
            vm.Unauthorised.Remove(connection);
        }

        connection.Released = true;
        _total--;
        if (vm.Total == 0)
        {
            _open.Remove(connection.VmId);
        }
    }

    /// <summary>The VM with the most never-authorised connections (ties: the one whose oldest is oldest), its oldest one.</summary>
    private AdmittedConnection? OldestUnauthorisedOfBusiestVm()
    {
        AdmittedConnection? best = null;
        var bestCount = 0;
        foreach (var vm in _open.Values)
        {
            if (vm.Unauthorised.First?.Value is not { } oldest)
            {
                continue;
            }

            var count = vm.Unauthorised.Count;
            if (count > bestCount || (count == bestCount && oldest.Sequence < best!.Sequence))
            {
                best = oldest;
                bestCount = count;
            }
        }

        return best;
    }

    private void LogEviction(AdmittedConnection victim, Guid admitted, string reason)
    {
        if (_evictionLog.ShouldLog(victim.VmId, out var suppressed))
        {
            logger.LogWarning(
                "Closed the oldest connection from VM {VmId} that never sent an authorised request, to admit a new one from VM {AdmittedVmId} ({Reason}). {Suppressed} similar eviction(s) for this VM were not logged.",
                victim.VmId, admitted, reason, suppressed);
        }
    }
}
