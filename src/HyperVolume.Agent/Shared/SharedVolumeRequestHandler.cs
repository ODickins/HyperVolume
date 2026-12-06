using HyperVolume.Agent.Handlers;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Shared;

/// <summary>
/// The shared-volume (OCFS2, VHD Set) requests (plan 07). <see cref="RequestDispatcher"/> calls it only after the
/// request passed <see cref="Auth.RequestAuthoriser"/>, exactly like the other volume requests; the work is
/// <see cref="SharedVolumeService"/>'s. The parameterless form (a dispatcher built without the shared services, as some
/// tests build it) answers every shared request <see cref="ErrorCode.InternalError"/> and touches nothing.
/// </summary>
public sealed class SharedVolumeRequestHandler
{
    /// <summary>What every shared request gets from an agent built without the shared services.</summary>
    internal const string NotWiredMessage = "shared volumes are not available in this agent";

    private readonly SharedVolumeService? _service;

    public SharedVolumeRequestHandler()
    {
    }

    public SharedVolumeRequestHandler(SharedVolumeService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    public Task<AgentResponse> CreateAsync(CreateSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken) =>
        _service?.CreateAsync(request, caller, cancellationToken) ?? NotWired();

    public Task<AgentResponse> AttachAsync(AttachSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken) =>
        _service?.AttachAsync(request, caller, cancellationToken) ?? NotWired();

    public Task<AgentResponse> FormatAsync(FormatSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken) =>
        _service?.FormatAsync(request, caller, cancellationToken) ?? NotWired();

    public Task<AgentResponse> DetachAsync(DetachSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken) =>
        _service?.DetachAsync(request, caller, cancellationToken) ?? NotWired();

    public Task<AgentResponse> ResizeAsync(ResizeSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken) =>
        _service?.ResizeAsync(request, caller, cancellationToken) ?? NotWired();

    public Task<AgentResponse> DeleteAsync(DeleteSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken) =>
        _service?.DeleteAsync(request, caller, cancellationToken) ?? NotWired();

    public Task<AgentResponse> GetAsync(GetSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken) =>
        _service?.GetAsync(request, caller, cancellationToken) ?? NotWired();

    public Task<AgentResponse> GetSizeAsync(GetSharedVolumeSizeRequest request, CallerContext caller, CancellationToken cancellationToken) =>
        _service?.GetSizeAsync(request, caller, cancellationToken) ?? NotWired();

    public Task<AgentResponse> GetNodeStatusAsync(GetSharedNodeStatusRequest request, CallerContext caller, CancellationToken cancellationToken) =>
        _service?.GetNodeStatusAsync(request, caller, cancellationToken) ?? NotWired();

    public Task<AgentResponse> GetClusterRecordAsync(GetSharedClusterRecordRequest request, CallerContext caller, CancellationToken cancellationToken) =>
        _service?.GetClusterRecordAsync(request, caller, cancellationToken) ?? NotWired();

    public Task<AgentResponse> PutClusterRecordAsync(PutSharedClusterRecordRequest request, CallerContext caller, CancellationToken cancellationToken) =>
        _service?.PutClusterRecordAsync(request, caller, cancellationToken) ?? NotWired();

    private static Task<AgentResponse> NotWired() =>
        Task.FromResult(new AgentResponse(new ErrorResponse { Code = ErrorCode.InternalError, Message = NotWiredMessage }));
}
