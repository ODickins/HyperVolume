using System.Diagnostics;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Ocfs2.Hosting;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.Agent;

/// <summary>A typed shared-volume call: the expected reply, or why there isn't one (adds the agent's <c>sharedRefused</c>).</summary>
public union SharedResult<T>(T, AgentError, AgentUnauthorized, AgentKeyUnavailable, AgentTransportFailure, AgentTimeout, SharedRefusedResponse)
    where T : class;

/// <summary>Which shared volume a request addresses: a data volume by name, or the pool's heartbeat volume.</summary>
public sealed record SharedVolumeRef(string? Name, SharedVolumeKind Kind)
{
    public static SharedVolumeRef Heartbeat { get; } = new(null, SharedVolumeKind.O2hb);

    public static SharedVolumeRef Data(string name) => new(name, SharedVolumeKind.Ocfs2);

    public bool IsHeartbeat => Kind == SharedVolumeKind.O2hb;

    /// <summary>For logs and events: the name, or <c>_o2hb</c>.</summary>
    public string Display => Name ?? "_o2hb";

    /// <summary>The wire <c>kind</c>: absent for a data volume.</summary>
    internal SharedVolumeKind? WireKind => IsHeartbeat ? SharedVolumeKind.O2hb : null;
}

/// <summary>
/// The OCFS2 driver's calls to the agent's shared-volume requests (plan 07 D6), over the existing
/// <see cref="AgentConnectionPool"/> (its public <see cref="AgentConnectionPool.ExchangeAsync"/>): same key handling,
/// timeouts and connection rules as the existing driver. Every request carries <c>expectedStorageId</c>. Nothing throws
/// except cancellation.
/// </summary>
public interface ISharedAgentClient
{
    Task<SharedResult<SharedVolumeResponse>> CreateAsync(SharedVolumeRef volume, long sizeBytes, int slots, string storageId, CancellationToken cancellationToken);

    Task<SharedResult<SharedVolumeAttachedResponse>> AttachAsync(SharedVolumeRef volume, string storageId, CancellationToken cancellationToken);

    Task<SharedResult<SharedVolumeFormatResponse>> FormatAsync(
        SharedVolumeRef volume, long generation, SharedFormatAction action, string? uuid, bool afterFailedMkfs, string storageId, CancellationToken cancellationToken);

    Task<SharedResult<VolumeDetachedResponse>> DetachAsync(SharedVolumeRef volume, string storageId, CancellationToken cancellationToken);

    Task<SharedResult<SharedVolumeResponse>> ResizeAsync(string name, long sizeBytes, string storageId, CancellationToken cancellationToken);

    Task<SharedResult<VolumeDeletedResponse>> DeleteAsync(string name, string storageId, CancellationToken cancellationToken);

    Task<SharedResult<SharedVolumeInfoResponse>> GetAsync(SharedVolumeRef volume, string storageId, CancellationToken cancellationToken);

    Task<SharedResult<SharedVolumeSizeResponse>> GetSizeAsync(string name, string storageId, CancellationToken cancellationToken);

    Task<SharedResult<SharedNodeStatusResponse>> GetNodeStatusAsync(string storageId, CancellationToken cancellationToken);

    Task<SharedResult<SharedClusterRecordResponse>> GetClusterRecordAsync(string storageId, CancellationToken cancellationToken);

    Task<SharedResult<SharedClusterRecordResponse>> PutClusterRecordAsync(SharedClusterRecord record, long expectedGeneration, string storageId, CancellationToken cancellationToken);
}

/// <summary><see cref="ISharedAgentClient"/> over the pool; latency and result per request type into <see cref="Ocfs2Metrics"/>.</summary>
public sealed class SharedAgentClient(AgentConnectionPool pool, AgentClientOptions options, Ocfs2Metrics? metrics = null) : ISharedAgentClient
{
    public Task<SharedResult<SharedVolumeResponse>> CreateAsync(SharedVolumeRef volume, long sizeBytes, int slots, string storageId, CancellationToken cancellationToken) =>
        CallAsync<SharedVolumeResponse>(CreateSharedVolumeRequest.TypeName, key => new CreateSharedVolumeRequest
        {
            AuthKey = key, Name = volume.Name, Kind = volume.WireKind, SizeBytes = sizeBytes, Slots = slots, ExpectedStorageId = storageId,
        }, options.VolumeOperationTimeout, cancellationToken);

    public Task<SharedResult<SharedVolumeAttachedResponse>> AttachAsync(SharedVolumeRef volume, string storageId, CancellationToken cancellationToken) =>
        CallAsync<SharedVolumeAttachedResponse>(AttachSharedVolumeRequest.TypeName, key => new AttachSharedVolumeRequest
        {
            AuthKey = key, Name = volume.Name, Kind = volume.WireKind, ExpectedStorageId = storageId,
        }, options.VolumeOperationTimeout, cancellationToken);

    public Task<SharedResult<SharedVolumeFormatResponse>> FormatAsync(
        SharedVolumeRef volume, long generation, SharedFormatAction action, string? uuid, bool afterFailedMkfs, string storageId, CancellationToken cancellationToken) =>
        CallAsync<SharedVolumeFormatResponse>(FormatSharedVolumeRequest.TypeName, key => new FormatSharedVolumeRequest
        {
            AuthKey = key, Name = volume.Name, Kind = volume.WireKind, Generation = generation, Action = action, Uuid = uuid,
            AfterFailedMkfs = afterFailedMkfs, ExpectedStorageId = storageId,
        }, options.RequestTimeout, cancellationToken);

    public Task<SharedResult<VolumeDetachedResponse>> DetachAsync(SharedVolumeRef volume, string storageId, CancellationToken cancellationToken) =>
        CallAsync<VolumeDetachedResponse>(DetachSharedVolumeRequest.TypeName, key => new DetachSharedVolumeRequest
        {
            AuthKey = key, Name = volume.Name, Kind = volume.WireKind, ExpectedStorageId = storageId,
        }, options.VolumeOperationTimeout, cancellationToken);

    public Task<SharedResult<SharedVolumeResponse>> ResizeAsync(string name, long sizeBytes, string storageId, CancellationToken cancellationToken) =>
        CallAsync<SharedVolumeResponse>(ResizeSharedVolumeRequest.TypeName, key => new ResizeSharedVolumeRequest
        {
            AuthKey = key, Name = name, SizeBytes = sizeBytes, ExpectedStorageId = storageId,
        }, options.VolumeOperationTimeout, cancellationToken);

    public Task<SharedResult<VolumeDeletedResponse>> DeleteAsync(string name, string storageId, CancellationToken cancellationToken) =>
        CallAsync<VolumeDeletedResponse>(DeleteSharedVolumeRequest.TypeName, key => new DeleteSharedVolumeRequest
        {
            AuthKey = key, Name = name, ExpectedStorageId = storageId,
        }, options.VolumeOperationTimeout, cancellationToken);

    public Task<SharedResult<SharedVolumeInfoResponse>> GetAsync(SharedVolumeRef volume, string storageId, CancellationToken cancellationToken) =>
        CallAsync<SharedVolumeInfoResponse>(GetSharedVolumeRequest.TypeName, key => new GetSharedVolumeRequest
        {
            AuthKey = key, Name = volume.Name, Kind = volume.WireKind, ExpectedStorageId = storageId,
        }, options.RequestTimeout, cancellationToken);

    public Task<SharedResult<SharedVolumeSizeResponse>> GetSizeAsync(string name, string storageId, CancellationToken cancellationToken) =>
        CallAsync<SharedVolumeSizeResponse>(GetSharedVolumeSizeRequest.TypeName, key => new GetSharedVolumeSizeRequest
        {
            AuthKey = key, Name = name, ExpectedStorageId = storageId,
        }, options.RequestTimeout, cancellationToken);

    public Task<SharedResult<SharedNodeStatusResponse>> GetNodeStatusAsync(string storageId, CancellationToken cancellationToken) =>
        CallAsync<SharedNodeStatusResponse>(GetSharedNodeStatusRequest.TypeName, key => new GetSharedNodeStatusRequest
        {
            AuthKey = key, ExpectedStorageId = storageId,
        }, options.RequestTimeout, cancellationToken);

    public Task<SharedResult<SharedClusterRecordResponse>> GetClusterRecordAsync(string storageId, CancellationToken cancellationToken) =>
        CallAsync<SharedClusterRecordResponse>(GetSharedClusterRecordRequest.TypeName, key => new GetSharedClusterRecordRequest
        {
            AuthKey = key, ExpectedStorageId = storageId,
        }, options.RequestTimeout, cancellationToken);

    public Task<SharedResult<SharedClusterRecordResponse>> PutClusterRecordAsync(
        SharedClusterRecord record, long expectedGeneration, string storageId, CancellationToken cancellationToken) =>
        CallAsync<SharedClusterRecordResponse>(PutSharedClusterRecordRequest.TypeName, key => new PutSharedClusterRecordRequest
        {
            AuthKey = key, Record = record, ExpectedGeneration = expectedGeneration, ExpectedStorageId = storageId,
        }, options.RequestTimeout, cancellationToken);

    private async Task<SharedResult<T>> CallAsync<T>(string type, Func<AuthKey?, AgentRequest> build, TimeSpan timeout, CancellationToken cancellationToken)
        where T : class
    {
        var started = Stopwatch.GetTimestamp();
        var result = await pool.ExchangeAsync(build, needsKey: true, timeout, cancellationToken).ConfigureAwait(false);
        SharedResult<T> typed = result.Value switch
        {
            AgentResponse response => response.Value switch
            {
                T expected => expected,
                SharedRefusedResponse refused => refused,
                ErrorResponse error => new AgentError(error.Code, error.Message),
                UnauthorizedResponse unauthorized => new AgentUnauthorized(unauthorized.Reason, unauthorized.Message),
                _ => new AgentTransportFailure(AgentTransportFailureKind.BadReply, $"The agent answered a '{type}' request with an unexpected reply."),
            },
            AgentKeyUnavailable unavailable => unavailable,
            AgentTransportFailure failure => failure,
            AgentTimeout timedOut => timedOut,
            _ => new AgentTransportFailure(AgentTransportFailureKind.BadReply, "no result"),
        };
        metrics?.RecordAgentRequest(type, typed.Value is T ? "ok" : Ocfs2ErrorMapping.ResultLabel(typed), Stopwatch.GetElapsedTime(started));
        return typed;
    }
}
