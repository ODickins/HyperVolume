using HyperVolume.Protocol;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Agent;

/// <summary>A successful handshake and when it arrived.</summary>
public sealed record CachedHandshake(HandshakeResponse Handshake, DateTimeOffset ReceivedAtUtc)
{
    public Guid? StorageId => Handshake.StorageId;

    public Guid VmId => Handshake.CallerVmId;

    public bool InventoryReady => Handshake.InventoryReady;

    public int? MaxManagedVolumes => Handshake.MaxManagedVolumes;

    public int? ManagedAttachedCount => Handshake.ManagedAttachedCount;

    public IReadOnlyList<AttachedDisk> AttachedDisks => Handshake.AttachedDisks;

    public IReadOnlyList<HandshakeWarning> Warnings => Handshake.Warnings;
}

/// <summary>
/// The node's storage ID is no longer the one it had when the driver first saw one (design §12: a real change, non-null to
/// different; null/unavailable is only "not ready"). Kept until the storage ID returns to <see cref="Original"/> or the
/// driver restarts (the runbook deletes the plugin pod after relabelling the node).
/// </summary>
public sealed record StorageIdChange(Guid Original, Guid Current, DateTimeOffset SeenAtUtc);

/// <summary>Whether the node plugin can serve volume calls now, and why not.</summary>
public sealed record AgentReadiness(bool IsReady, string Reason, DateTimeOffset CheckedAtUtc);

/// <summary>
/// The latest handshake, owned by <see cref="AgentReadinessLoop"/> (design §10: nothing else depends on a recent
/// handshake existing). Read by NodeGetInfo, <c>/readyz</c>, topology checks and the orphan report in later stages.
/// </summary>
public sealed class AgentHandshakeCache
{
    private readonly Lock _gate = new();
    private CachedHandshake? _current;
    private Rules.AgentFailure? _lastFailure;
    private AgentReadiness _readiness = new(false, "No handshake with the agent yet.", DateTimeOffset.MinValue);
    private Guid? _originalStorageId;
    private StorageIdChange? _storageIdChange;

    /// <summary>The first storage ID a handshake reported in this process (the node's topology label was registered with it).</summary>
    public Guid? OriginalStorageId
    {
        get
        {
            lock (_gate)
            {
                return _originalStorageId;
            }
        }
    }

    /// <summary>Non-null while the storage ID differs from <see cref="OriginalStorageId"/> (design §12).</summary>
    public StorageIdChange? StorageIdChange
    {
        get
        {
            lock (_gate)
            {
                return _storageIdChange;
            }
        }
    }

    /// <summary>The last successful handshake (it may be older than the last attempt: see <see cref="Readiness"/>).</summary>
    public CachedHandshake? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public AgentReadiness Readiness
    {
        get
        {
            lock (_gate)
            {
                return _readiness;
            }
        }
    }

    public bool IsReady => Readiness.IsReady;

    /// <summary>
    /// The last attempt's failure (null when it returned a handshake, ready or not), for NodeGetInfo's error code
    /// (<see cref="Rules.ErrorMapping"/>, NodeGetInfo column).
    /// </summary>
    public Rules.AgentFailure? LastFailure
    {
        get
        {
            lock (_gate)
            {
                return _lastFailure;
            }
        }
    }

    /// <summary>Raised (outside the lock) after every recorded attempt; NodeGetInfo waits on it.</summary>
    public event Action? Recorded;

    /// <summary>Records one handshake attempt's outcome; returns the readiness it implies.</summary>
    public AgentReadiness Record(HandshakeResult result, DateTimeOffset now)
    {
        var readiness = RecordLocked(result, now);
        Recorded?.Invoke();
        return readiness;
    }

    private AgentReadiness RecordLocked(HandshakeResult result, DateTimeOffset now)
    {
        lock (_gate)
        {
            _lastFailure = Rules.ErrorMapping.TryGetHandshake(result, out _, out var lastFailure) ? (Rules.AgentFailure?)null : lastFailure;
            switch (result.Value)
            {
                case HandshakeResponse handshake:
                    _current = new CachedHandshake(handshake, now);
                    if (handshake.StorageId is { } storageId)
                    {
                        _originalStorageId ??= storageId;
                        _storageIdChange = storageId == _originalStorageId
                            ? null
                            : _storageIdChange is { } known && known.Current == storageId ? known : new StorageIdChange(_originalStorageId.Value, storageId, now);
                    }

                    _readiness = handshake switch
                    {
                        { InventoryReady: false } => new(false, "The agent's inventory doesn't include this VM yet.", now),
                        { StorageId: null } => new(false, "The agent's VHDX root is unavailable (no storage ID).", now),
                        _ => new(true, "Ready.", now),
                    };
                    break;
                case HandshakeRefusedResponse refused:
                    _readiness = new(false, $"The agent refused this VM: {refused.Reason}.", now);
                    break;
                case AgentError error:
                    _readiness = new(false, $"The agent answered {error.Code}: {error.Message}", now);
                    break;
                case AgentUnauthorized unauthorized:
                    _readiness = new(false, $"The agent refused the key ({unauthorized.Reason}); check the hypervolume-auth Secret.", now);
                    break;
                case AgentKeyUnavailable unavailable:
                    _readiness = new(false, unavailable.Message, now);
                    break;
                case AgentTransportFailure failure:
                    _readiness = new(false, failure.Message, now);
                    break;
                case AgentTimeout timeout:
                    _readiness = new(false, $"The agent didn't answer a handshake within {timeout.Timeout.TotalSeconds:0} s.", now);
                    break;
            }

            return _readiness;
        }
    }
}

/// <summary>
/// Node mode only: a <c>handshake</c> through the pool every <see cref="AgentClientOptions.ReadinessInterval"/> (30 s),
/// feeding <see cref="AgentHandshakeCache"/>. Logs readiness changes (Information when ready, Warning when not; the
/// reason of each further failed attempt at Debug).
/// </summary>
public sealed class AgentReadinessLoop(
    IAgentClient client, AgentHandshakeCache cache, AgentClientOptions options, TimeProvider timeProvider, ILogger<AgentReadinessLoop> logger)
    : BackgroundService
{
    /// <summary>Completed handshake attempts (tests).</summary>
    public long Attempts => Interlocked.Read(ref _attempts);

    private long _attempts;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        bool? wasReady = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            HandshakeResult result;
            try
            {
                result = await client.HandshakeAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            var readiness = cache.Record(result, timeProvider.GetUtcNow());

            // The next attempt's timer exists before this one counts as done (tests advance the clock on the count).
            var next = Task.Delay(options.ReadinessInterval, timeProvider, stoppingToken);
            Interlocked.Increment(ref _attempts);
            if (readiness.IsReady == wasReady)
            {
                if (!readiness.IsReady)
                {
                    logger.LogDebug("The agent is still not ready: {Reason}", readiness.Reason);
                }
            }
            else
            {
                if (readiness.IsReady)
                {
                    var current = cache.Current!;
                    logger.LogInformation(
                        "The agent is ready: VM {VmId}, storage {StorageId}, {Attached} managed disk(s) attached",
                        current.VmId, current.StorageId, current.ManagedAttachedCount);
                }
                else
                {
                    logger.LogWarning("The agent isn't ready: {Reason}", readiness.Reason);
                }
            }

            wasReady = readiness.IsReady;
            try
            {
                await next.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
