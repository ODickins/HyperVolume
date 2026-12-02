using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;

namespace HyperVolume.Agent.Sockets;

/// <summary>The connection may be served; call <see cref="ConnectionAdmission.Release"/> when it closes.</summary>
public sealed record ConnectionAdmitted;

/// <summary>The connection was refused: the host-wide or the caller VM's connection limit is reached.</summary>
public sealed record ConnectionRefused(string Reason);

public union ConnectionAdmissionResult(ConnectionAdmitted, ConnectionRefused);

/// <summary>
/// Open-connection limits: <see cref="MaxConcurrentConnections"/> for the host, and
/// <see cref="AgentOptions.MaxConnectionsPerVm"/> per caller VM ID, so one VM (any pod on it, with or without a key)
/// can't take every slot and deny service to the other VMs and pools on the host. Refusals are logged at Warning at
/// most once a minute per VM, with a count of the ones suppressed. Thread-safe.
/// </summary>
public sealed class ConnectionAdmission(AgentOptions options, TimeProvider timeProvider, ILogger<ConnectionAdmission> logger)
{
    public const int MaxConcurrentConnections = 128;

    private readonly Dictionary<Guid, int> _open = [];
    private readonly VmLogThrottle _refusalLog = new(timeProvider);
    private readonly Lock _lock = new();
    private int _total;

    public ConnectionAdmissionResult TryAdmit(Guid vmId)
    {
        int perVm;
        string reason;
        lock (_lock)
        {
            perVm = _open.GetValueOrDefault(vmId);
            if (_total >= MaxConcurrentConnections)
            {
                reason = $"{MaxConcurrentConnections} connections already open on this host";
            }
            else if (perVm >= options.MaxConnectionsPerVm)
            {
                reason = $"{perVm} connections from this VM already open (limit {options.MaxConnectionsPerVm} per VM)";
            }
            else
            {
                _open[vmId] = perVm + 1;
                _total++;
                return new ConnectionAdmitted();
            }
        }

        if (_refusalLog.ShouldLog(vmId, out var suppressed))
        {
            logger.LogWarning(
                "Refused a connection from VM {VmId}: {Reason}. {Suppressed} similar refusal(s) for this VM were not logged.",
                vmId, reason, suppressed);
        }

        return new ConnectionRefused(reason);
    }

    /// <summary>A connection admitted for <paramref name="vmId"/> has closed.</summary>
    public void Release(Guid vmId)
    {
        lock (_lock)
        {
            if (!_open.TryGetValue(vmId, out var count))
            {
                return;
            }

            _total--;
            if (count <= 1)
            {
                _open.Remove(vmId);
            }
            else
            {
                _open[vmId] = count - 1;
            }
        }
    }

    /// <summary>Connections currently open for <paramref name="vmId"/>.</summary>
    public int OpenFor(Guid vmId)
    {
        lock (_lock)
        {
            return _open.GetValueOrDefault(vmId);
        }
    }
}
