namespace HyperVolume.Csi.Agent;

/// <summary>
/// Connection pool and request settings (design §10). The defaults follow the agent's connection rules
/// (<c>ConnectionLimits</c>, <c>ConnectionAdmission</c>): 30 s idle close measured from the previous reply, 60 s
/// authorisation lapse, 3 failed requests per connection, 16 connections per VM of which at most 4 not authorised.
/// </summary>
public sealed record AgentClientOptions
{
    public const int MaxPoolSize = 3;

    /// <summary>Pooled connections (1 to <see cref="MaxPoolSize"/>). Opened on demand, one at a time.</summary>
    public int MaxConnections { get; init; } = 2;

    /// <summary>Timeout for createVolume, attachVolume, detachVolume, resizeVolume and deleteVolume, from enqueue.</summary>
    public TimeSpan VolumeOperationTimeout { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>Timeout for every other request (ping, handshake, getVolume, capacity, keep-alives), from enqueue.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A keep-alive <c>handshake</c> is sent on an idle connection this long after its previous reply arrived: clearly
    /// under the agent's 30 s idle close, which runs from about when it sent that reply (R5-006).
    /// </summary>
    public TimeSpan KeepAliveAfterReply { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>A request that took longer than this is followed at once by a keep-alive on its connection.</summary>
    public TimeSpan LongRequest { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>A connection without a request (keep-alives don't count) for this long is closed.</summary>
    public TimeSpan RetireUnusedAfter { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long the agent counts a connection as authorised after its last authorised request (its
    /// <c>ConnectionLimits.AuthorisationLapse</c>). The pool treats it as lapsed <see cref="LapseMargin"/> earlier.
    /// </summary>
    public TimeSpan AuthorisationLapse { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan LapseMargin { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Failed requests after which the agent closes a connection (<c>ConnectionLimits.MaxFailedRequests</c>).</summary>
    public int AgentMaxFailedRequests { get; init; } = 3;

    /// <summary>First back-off after a failed connect or a timed-out request; doubles per further failure.</summary>
    public TimeSpan BackoffBase { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan BackoffMax { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Upper bound of the random pause before a reconnect-and-resend after a lost connection.</summary>
    public TimeSpan ResendJitter { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Minimum time between two re-read-and-retry attempts after <c>invalidKey</c>, per process.</summary>
    public TimeSpan InvalidKeyRetryInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Interval of the readiness loop's handshake (node mode).</summary>
    public TimeSpan ReadinessInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>A uniform random number in [0, 1) for jitter. Tests make it deterministic.</summary>
    public Func<double> Random { get; init; } = System.Random.Shared.NextDouble;
}
