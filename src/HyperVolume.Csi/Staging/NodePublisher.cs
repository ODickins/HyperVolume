using Grpc.Core;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Rules;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Staging;

/// <summary>A NodePublishVolume request, already split out of the protobuf message (never logged whole).</summary>
public sealed record PublishRequest(string VolumeId, string StagingPath, string TargetPath, global::Csi.V1.VolumeCapability? Capability, bool Readonly);

/// <summary>
/// NodePublishVolume / NodeUnpublishVolume (design §5): a bind mount of the staging path onto the target, <c>ro</c> when
/// <c>readonly</c> or the access mode is read-only, idempotent, checked afterwards in the <b>host</b> mount namespace.
/// No per-volume lock: kubelet serialises calls per target, and publishes of one volume to two targets may overlap.
/// <c>SINGLE_NODE_SINGLE_WRITER</c> publishes at one target under <c>&lt;kubeletDir&gt;/pods</c> at a time
/// (<see cref="NodePublishRules"/>).
/// </summary>
public sealed class NodePublisher(IMounter mounter, string kubeletDir, ILogger<NodePublisher> logger, KubeletPathGuard? kubeletPaths = null)
{
    public async Task<CsiStatus> PublishAsync(PublishRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.VolumeId))
        {
            return Invalid("volume_id is missing");
        }

        if (string.IsNullOrEmpty(request.StagingPath))
        {
            return Invalid("staging_target_path is missing (this driver stages volumes)");
        }

        if (string.IsNullOrEmpty(request.TargetPath))
        {
            return Invalid("target_path is missing");
        }

        if (!Path.IsPathRooted(request.StagingPath) || !Path.IsPathRooted(request.TargetPath))
        {
            return Invalid("staging_target_path and target_path must be absolute");
        }

        if ((kubeletPaths?.Check("staging_target_path", request.StagingPath) ?? kubeletPaths?.Check("target_path", request.TargetPath)) is { } outside)
        {
            return new CsiStatus(StatusCode.FailedPrecondition, outside);
        }

        SupportedCapability capability;
        switch (CapabilityRules.Check(request.Capability).Value)
        {
            case SupportedCapability supported:
                capability = supported;
                break;
            case UnsupportedCapability unsupported:
                return unsupported.ToStatus();
            default:
                throw new InvalidOperationException();
        }

        if (MountFlagRules.Check(capability.FsType, request.Capability!.Mount.MountFlags).Value is MountFlagsRefused refusedFlags)
        {
            return refusedFlags.ToStatus();
        }

        // After every InvalidArgument check (CSI: a request missing a required field is INVALID_ARGUMENT whatever its ID).
        if (VolumeIds.Parse(request.VolumeId).Value is MalformedVolumeId malformed)
        {
            return new CsiStatus(StatusCode.NotFound, $"volume {request.VolumeId} isn't a volume this driver could have created: {malformed.Reason}");
        }

        var readOnly = request.Readonly || capability.IsReadOnlyMode;

        // The staging path must be mounted (in the host's view): NodeStage first.
        MountEntry staging;
        switch ((await mounter.IsMountPointAsync(request.StagingPath, cancellationToken).ConfigureAwait(false)).Value)
        {
            case MountPoint mounted:
                staging = mounted.Top;
                break;
            case NotAMountPoint:
                return new CsiStatus(StatusCode.FailedPrecondition, $"the volume isn't staged: {request.StagingPath} isn't a mount point");
            case MountTableUnavailable unavailable:
                return new CsiStatus(StatusCode.Unavailable, $"the host mount table can't be read: {unavailable.Reason}");
            default:
                throw new InvalidOperationException();
        }

        // Idempotent: already published here from the same device, with the same read-only-ness → OK.
        switch ((await mounter.IsMountPointAsync(request.TargetPath, cancellationToken).ConfigureAwait(false)).Value)
        {
            case MountPoint existing when existing.Top.Device == staging.Device && IsReadOnly(existing.Top) == readOnly:
                return CsiStatus.Ok;
            case MountPoint existing:
                return new CsiStatus(
                    StatusCode.AlreadyExists,
                    $"{request.TargetPath} is already a mount point (device {existing.Top.Device}, {(IsReadOnly(existing.Top) ? "ro" : "rw")}), incompatible with this publish (device {staging.Device}, {(readOnly ? "ro" : "rw")})");
            case MountTableUnavailable unavailable:
                return new CsiStatus(StatusCode.Unavailable, $"the host mount table can't be read: {unavailable.Reason}");
        }

        // SINGLE_NODE_SINGLE_WRITER (ReadWriteOncePod): no second target while another one has it.
        if (capability.Mode == global::Csi.V1.VolumeCapability.Types.AccessMode.Types.Mode.SingleNodeSingleWriter && staging.Device is { } device)
        {
            switch ((await mounter.MountsOfAsync(device, cancellationToken).ConfigureAwait(false)).Value)
            {
                case DeviceMounts mounts:
                    var targets = mounts.Entries.Select(e => e.Target); // findmnt prints canonical paths; never stat other mounts
                    if (NodePublishRules.Check(capability.Mode, HostPaths.Resolve(request.TargetPath), HostPaths.Resolve(Path.Combine(kubeletDir, "pods")), targets).Value
                        is PublishedElsewhere elsewhere)
                    {
                        return new CsiStatus(
                            StatusCode.FailedPrecondition,
                            $"the volume's access mode is SINGLE_NODE_SINGLE_WRITER and it is already published at {elsewhere.OtherTarget}");
                    }

                    break;
                case MountTableUnavailable unavailable:
                    return new CsiStatus(StatusCode.Unavailable, $"the host mount table can't be read: {unavailable.Reason}");
            }
        }

        // CSI: creating target_path is the SP's job (kubelet usually has already).
        try
        {
            Directory.CreateDirectory(request.TargetPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CsiStatus(StatusCode.Internal, $"{request.TargetPath} can't be created: {ex.Message}");
        }

        if ((await mounter.BindMountAsync(request.StagingPath, request.TargetPath, readOnly, cancellationToken).ConfigureAwait(false)).Value is MountFailed failed)
        {
            return new CsiStatus(StatusCode.Internal, $"bind mount of the staging path onto {request.TargetPath} failed: {failed.Reason}");
        }

        // Post-publish check in the host namespace: a mount that didn't propagate (no Bidirectional propagation on the
        // kubelet dir) is invisible to the pod. Undo it and fail: a configuration error, not a race (Internal).
        switch ((await mounter.IsMountPointAsync(request.TargetPath, CancellationToken.None).ConfigureAwait(false)).Value)
        {
            case MountPoint published when published.Top.Device == staging.Device:
                logger.LogInformation("Published volume {VolumeId} at {TargetPath} ({Mode})", request.VolumeId, request.TargetPath, readOnly ? "ro" : "rw");
                return CsiStatus.Ok;
            default:
                var undone = await mounter.UnmountAsync(request.TargetPath, CancellationToken.None).ConfigureAwait(false);
                logger.LogError(
                    "Publish of volume {VolumeId} at {TargetPath}: the bind mount isn't visible in the host mount namespace (check mountPropagation: Bidirectional on the kubelet dir); undone: {Undone}",
                    request.VolumeId, request.TargetPath, undone.Value is MountDone);
                return new CsiStatus(
                    StatusCode.Internal,
                    $"the bind mount at {request.TargetPath} isn't visible in the host mount namespace (is the kubelet dir mounted with mountPropagation: Bidirectional?); it was undone");
        }
    }

    /// <summary>
    /// NodeUnpublishVolume: ignores the volume ID beyond "present" (a malformed one is fine: teardown never fails on it);
    /// unmounts the target if it is a mount point, then removes the target directory (CSI: the SP deletes what it created
    /// at target_path). Absent target → OK.
    /// </summary>
    public async Task<CsiStatus> UnpublishAsync(string volumeId, string targetPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(volumeId))
        {
            return Invalid("volume_id is missing");
        }

        if (string.IsNullOrEmpty(targetPath) || !Path.IsPathRooted(targetPath))
        {
            return Invalid("target_path is missing or not absolute");
        }

        if ((await mounter.UnmountAsync(targetPath, cancellationToken).ConfigureAwait(false)).Value is MountFailed failed)
        {
            return new CsiStatus(StatusCode.Internal, $"unmounting {targetPath} failed: {failed.Reason}");
        }

        try
        {
            if (Directory.Exists(targetPath))
            {
                if (Directory.EnumerateFileSystemEntries(targetPath).Any())
                {
                    // Data written into the bare directory (never ours): leave it for a human; the unpublish itself is done.
                    logger.LogWarning("Unpublished volume {VolumeId}, but {TargetPath} isn't empty after unmounting; left in place", volumeId, targetPath);
                    return CsiStatus.Ok;
                }

                Directory.Delete(targetPath);
            }
            else if (File.Exists(targetPath))
            {
                File.Delete(targetPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CsiStatus(StatusCode.Internal, $"{targetPath} can't be removed: {ex.Message}");
        }

        logger.LogInformation("Unpublished volume {VolumeId} from {TargetPath}", volumeId, targetPath);
        return CsiStatus.Ok;
    }

    private static bool IsReadOnly(MountEntry entry) => entry.Options.Split(',').Contains("ro", StringComparer.Ordinal);

    private static CsiStatus Invalid(string message) => new(StatusCode.InvalidArgument, message);
}
