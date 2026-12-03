using System.Diagnostics;
using HyperVolume.Csi.Hosting;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Agent;

/// <summary>
/// Typed calls to the agent (CLAUDE.md, Wire protocol). Every call except <see cref="PingAsync"/> carries the pool key,
/// read from the key file for that call. Results are unions: the expected reply, or the agent's error, its refusal of
/// the key, an unreadable key file, a transport failure or a timeout. Nothing throws except cancellation.
/// <c>expectedStorageId</c> (a UUID string, the first part of a CSI volume ID) makes the agent refuse with
/// <c>storageIdMismatch</c> when the volume's root isn't the one the caller expects; null skips that check.
/// </summary>
public interface IAgentClient
{
    Task<AgentResult<PongResponse>> PingAsync(CancellationToken cancellationToken = default);

    Task<HandshakeResult> HandshakeAsync(CancellationToken cancellationToken = default);

    Task<AgentResult<VolumeResponse>> CreateVolumeAsync(string name, long sizeBytes, string? expectedStorageId, CancellationToken cancellationToken = default);

    Task<AgentResult<VolumeAttachedResponse>> AttachVolumeAsync(string name, string? expectedStorageId, CancellationToken cancellationToken = default);

    Task<AgentResult<VolumeDetachedResponse>> DetachVolumeAsync(string name, string? expectedStorageId, CancellationToken cancellationToken = default);

    Task<AgentResult<VolumeResponse>> ResizeVolumeAsync(string name, long sizeBytes, string? expectedStorageId, CancellationToken cancellationToken = default);

    Task<AgentResult<VolumeDeletedResponse>> DeleteVolumeAsync(string name, string? expectedStorageId, CancellationToken cancellationToken = default);

    Task<AgentResult<VolumeInfoResponse>> GetVolumeAsync(string name, string? expectedStorageId, CancellationToken cancellationToken = default);

    Task<AgentResult<CapacityResponse>> CapacityAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// <see cref="IAgentClient"/> over <see cref="AgentConnectionPool"/>. Each request's latency and result go to
/// <see cref="CsiMetrics"/> (request type + result code: bounded labels, never the volume name).
/// </summary>
public sealed class AgentClient(AgentConnectionPool pool, AgentClientOptions options, CsiMetrics? metrics = null) : IAgentClient
{
    /// <summary>
    /// <c>ping</c> needs no key, but goes through the pool like everything else: a new connection's first request is
    /// always a keyed <c>handshake</c>, so with no open connection it needs a readable key file too.
    /// </summary>
    public Task<AgentResult<PongResponse>> PingAsync(CancellationToken cancellationToken = default) =>
        CallAsync<PongResponse>(_ => new PingRequest(), needsKey: false, options.RequestTimeout, cancellationToken);

    public async Task<HandshakeResult> HandshakeAsync(CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var result = await pool.ExchangeAsync(key => new HandshakeRequest { AuthKey = key }, needsKey: true, options.RequestTimeout, cancellationToken).ConfigureAwait(false);
        HandshakeResult answer = result switch
        {
            AgentResponse response => response.Value switch
            {
                HandshakeResponse handshake => handshake,
                HandshakeRefusedResponse refused => refused,
                ErrorResponse error => new AgentError(error.Code, error.Message),
                UnauthorizedResponse unauthorized => new AgentUnauthorized(unauthorized.Reason, unauthorized.Message),
                var other => Unexpected(other, HandshakeRequest.TypeName),
            },
            AgentKeyUnavailable unavailable => unavailable,
            AgentTransportFailure failure => failure,
            AgentTimeout timedOut => timedOut,
        };
        metrics?.RecordAgentRequest(HandshakeRequest.TypeName, answer.Value switch
        {
            HandshakeResponse => "ok",
            HandshakeRefusedResponse => "handshakeRefused",
            var other => ResultOf(other),
        }, Stopwatch.GetElapsedTime(started));
        return answer;
    }

    public Task<AgentResult<VolumeResponse>> CreateVolumeAsync(string name, long sizeBytes, string? expectedStorageId, CancellationToken cancellationToken = default) =>
        CallAsync<VolumeResponse>(
            key => new CreateVolumeRequest { AuthKey = key, Name = name, SizeBytes = sizeBytes, ExpectedStorageId = expectedStorageId },
            needsKey: true, options.VolumeOperationTimeout, cancellationToken);

    public Task<AgentResult<VolumeAttachedResponse>> AttachVolumeAsync(string name, string? expectedStorageId, CancellationToken cancellationToken = default) =>
        CallAsync<VolumeAttachedResponse>(
            key => new AttachVolumeRequest { AuthKey = key, Name = name, ExpectedStorageId = expectedStorageId },
            needsKey: true, options.VolumeOperationTimeout, cancellationToken);

    public Task<AgentResult<VolumeDetachedResponse>> DetachVolumeAsync(string name, string? expectedStorageId, CancellationToken cancellationToken = default) =>
        CallAsync<VolumeDetachedResponse>(
            key => new DetachVolumeRequest { AuthKey = key, Name = name, ExpectedStorageId = expectedStorageId },
            needsKey: true, options.VolumeOperationTimeout, cancellationToken);

    public Task<AgentResult<VolumeResponse>> ResizeVolumeAsync(string name, long sizeBytes, string? expectedStorageId, CancellationToken cancellationToken = default) =>
        CallAsync<VolumeResponse>(
            key => new ResizeVolumeRequest { AuthKey = key, Name = name, SizeBytes = sizeBytes, ExpectedStorageId = expectedStorageId },
            needsKey: true, options.VolumeOperationTimeout, cancellationToken);

    public Task<AgentResult<VolumeDeletedResponse>> DeleteVolumeAsync(string name, string? expectedStorageId, CancellationToken cancellationToken = default) =>
        CallAsync<VolumeDeletedResponse>(
            key => new DeleteVolumeRequest { AuthKey = key, Name = name, ExpectedStorageId = expectedStorageId },
            needsKey: true, options.VolumeOperationTimeout, cancellationToken);

    public Task<AgentResult<VolumeInfoResponse>> GetVolumeAsync(string name, string? expectedStorageId, CancellationToken cancellationToken = default) =>
        CallAsync<VolumeInfoResponse>(
            key => new GetVolumeRequest { AuthKey = key, Name = name, ExpectedStorageId = expectedStorageId },
            needsKey: true, options.RequestTimeout, cancellationToken);

    public Task<AgentResult<CapacityResponse>> CapacityAsync(CancellationToken cancellationToken = default) =>
        CallAsync<CapacityResponse>(key => new CapacityRequest { AuthKey = key }, needsKey: true, options.RequestTimeout, cancellationToken);

    private async Task<AgentResult<T>> CallAsync<T>(Func<AuthKey?, AgentRequest> build, bool needsKey, TimeSpan timeout, CancellationToken cancellationToken)
        where T : class
    {
        var started = Stopwatch.GetTimestamp();
        var result = await pool.ExchangeAsync(build, needsKey, timeout, cancellationToken).ConfigureAwait(false);
        AgentResult<T> typed = result switch
        {
            AgentResponse response => response.Value switch
            {
                T expected => expected,
                ErrorResponse error => new AgentError(error.Code, error.Message),
                UnauthorizedResponse unauthorized => new AgentUnauthorized(unauthorized.Reason, unauthorized.Message),
                var other => Unexpected(other, AgentConnectionPool.NameOf(build(null))),
            },
            AgentKeyUnavailable unavailable => unavailable,
            AgentTransportFailure failure => failure,
            AgentTimeout timedOut => timedOut,
        };
        if (metrics is not null)
        {
            metrics.RecordAgentRequest(AgentConnectionPool.NameOf(build(null)), typed.Value is T ? "ok" : ResultOf(typed.Value), Stopwatch.GetElapsedTime(started));
        }

        return typed;
    }

    /// <summary>The metric's result label for anything but the expected reply: a bounded set of codes.</summary>
    private static string ResultOf(object? value) => value switch
    {
        AgentError error => Rules.ErrorMapping.WireName(error.Code),
        AgentUnauthorized => "unauthorized",
        AgentKeyUnavailable => "keyUnavailable",
        AgentTransportFailure failure => Rules.ErrorMapping.WireName(failure.Kind),
        AgentTimeout => "timeout",
        _ => "other",
    };

    private static AgentTransportFailure Unexpected(object? reply, string requestType) =>
        new(AgentTransportFailureKind.BadReply, $"The agent answered a '{requestType}' request with an unexpected '{TypeNameOf(reply)}' reply.");

    /// <summary>A reply's wire <c>type</c> (a switch, not reflection: the driver is Native AOT compiled).</summary>
    private static string TypeNameOf(object? reply) => reply switch
    {
        HandshakeResponse => HandshakeResponse.TypeName,
        HandshakeRefusedResponse => HandshakeRefusedResponse.TypeName,
        VolumeResponse => VolumeResponse.TypeName,
        VolumeAttachedResponse => VolumeAttachedResponse.TypeName,
        VolumeDetachedResponse => VolumeDetachedResponse.TypeName,
        VolumeDeletedResponse => VolumeDeletedResponse.TypeName,
        CapacityResponse => CapacityResponse.TypeName,
        VolumeListResponse => VolumeListResponse.TypeName,
        VolumeInfoResponse => VolumeInfoResponse.TypeName,
        PongResponse => PongResponse.TypeName,
        UnauthorizedResponse => UnauthorizedResponse.TypeName,
        ErrorResponse => ErrorResponse.TypeName,
        _ => "unknown",
    };
}
