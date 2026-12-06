using HyperVolume.Agent.Handlers;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Shared;

/// <summary>
/// The shared-volume (OCFS2, VHD Set) requests (plan 07). <see cref="RequestDispatcher"/> calls it only after the
/// request passed <see cref="Auth.RequestAuthoriser"/>, exactly like the other volume requests. Not implemented yet:
/// every request answers <see cref="ErrorCode.InternalError"/> and touches nothing.
/// </summary>
public sealed class SharedVolumeRequestHandler
{
    /// <summary>The message every shared request gets until the feature is implemented.</summary>
    internal const string NotImplementedMessage = "shared volumes are not implemented yet";

    public Task<AgentResponse> CreateAsync(CreateSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken) => NotImplemented();

    public Task<AgentResponse> AttachAsync(AttachSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken) => NotImplemented();

    public Task<AgentResponse> FormatAsync(FormatSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken) => NotImplemented();

    public Task<AgentResponse> DetachAsync(DetachSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken) => NotImplemented();

    public Task<AgentResponse> ResizeAsync(ResizeSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken) => NotImplemented();

    public Task<AgentResponse> DeleteAsync(DeleteSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken) => NotImplemented();

    public Task<AgentResponse> GetAsync(GetSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken) => NotImplemented();

    public Task<AgentResponse> GetSizeAsync(GetSharedVolumeSizeRequest request, CallerContext caller, CancellationToken cancellationToken) => NotImplemented();

    public Task<AgentResponse> GetNodeStatusAsync(GetSharedNodeStatusRequest request, CallerContext caller, CancellationToken cancellationToken) => NotImplemented();

    public Task<AgentResponse> GetClusterRecordAsync(GetSharedClusterRecordRequest request, CallerContext caller, CancellationToken cancellationToken) => NotImplemented();

    public Task<AgentResponse> PutClusterRecordAsync(PutSharedClusterRecordRequest request, CallerContext caller, CancellationToken cancellationToken) => NotImplemented();

    private static Task<AgentResponse> NotImplemented() =>
        Task.FromResult(new AgentResponse(new ErrorResponse { Code = ErrorCode.InternalError, Message = NotImplementedMessage }));
}
