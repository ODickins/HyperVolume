using Grpc.Core;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Ocfs2.Agent;
using HyperVolume.Csi.Ocfs2.Kubernetes;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Csi.Rules;
using HyperVolume.Csi.Staging;
using HyperVolume.Protocol;
using AccessMode = Csi.V1.VolumeCapability.Types.AccessMode.Types.Mode;

namespace HyperVolume.Csi.Ocfs2.Staging;

/// <summary>
/// NodeUnstageVolume for OCFS2 volumes (plan 07 D12): <c>getSharedVolume</c> (a failure → its error, nothing touched) →
/// <c>umount</c> (the kernel leaves the DLM domain itself) → locate (not found → one rescan → <c>Aborted</c>, never a blind
/// detach) → O_EXCL busy → <c>Aborted</c> → flush → <c>device/delete</c> → <c>detachSharedVolume</c>.
/// </summary>
public sealed class Ocfs2Unstager(
    ISharedAgentClient agent, IBlockDeviceLocator locator, IDeviceInspector inspector, IMounter mounter, VolumeOperations operations,
    INodeSizeReporter? sizes, TimeProvider time, ILogger<Ocfs2Unstager> logger)
{
    public const string Operation = "NodeUnstage";

    private static readonly DeviceWaitOptions AfterRescan = new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250));

    public async Task<CsiStatus> UnstageAsync(string volumeId, string stagingPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(volumeId))
        {
            return new CsiStatus(StatusCode.InvalidArgument, "volume_id is missing");
        }

        if (string.IsNullOrEmpty(stagingPath) || !Path.IsPathRooted(stagingPath))
        {
            return new CsiStatus(StatusCode.InvalidArgument, "staging_target_path is missing or not absolute");
        }

        if (Ocfs2VolumeIds.Parse(volumeId).Value is not Ocfs2VolumeId volume)
        {
            return new CsiStatus(StatusCode.NotFound, $"volume {volumeId} isn't a volume this driver could have created");
        }

        var result = await operations.RunAsync(volumeId, new VolumeOperationKey(Operation, stagingPath), () => RunAsync(volume, stagingPath), cancellationToken).ConfigureAwait(false);
        sizes?.InvalidateNodeStatus();
        if (result.Value is CsiStatus { IsOk: true })
        {
            sizes?.ForgetSize(volume.Name);
        }

        return result.Value switch
        {
            CsiStatus status => status,
            VolumeOperationAborted aborted => new CsiStatus(StatusCode.Aborted, aborted.Reason),
            _ => throw new InvalidOperationException(),
        };
    }

    private async Task<CsiStatus> RunAsync(Ocfs2VolumeId volume, string stagingPath)
    {
        var ct = CancellationToken.None;
        var reference = SharedVolumeRef.Data(volume.Name);
        var get = await agent.GetAsync(reference, volume.StorageId, ct).ConfigureAwait(false);
        if (!Ocfs2ErrorMapping.TryGet(get, out var info, out var failure))
        {
            var mapped = Ocfs2ErrorMapping.Map(Ocfs2Rpc.NodeUnstage, failure);
            if (mapped.IsOk && (await mounter.UnmountAsync(stagingPath, ct).ConfigureAwait(false)).Value is MountFailed goneUnmount)
            {
                // The volume is gone, but a staging mount of it must not stay behind.
                return new CsiStatus(StatusCode.Internal, $"unmounting {stagingPath} failed: {goneUnmount.Reason}");
            }

            logger.LogWarning("NodeUnstage {VolumeId}: getSharedVolume: {Code} {Message}", volume.VolumeId, mapped.Code, mapped.Message);
            return mapped;
        }

        if ((await mounter.UnmountAsync(stagingPath, ct).ConfigureAwait(false)).Value is MountFailed unmountFailed)
        {
            return new CsiStatus(StatusCode.Internal, $"unmounting {stagingPath} failed: {unmountFailed.Reason}");
        }

        if (info.AttachedToCaller && info.Placement is { ControllerVmbusId: { } vmbus } placement)
        {
            var located = locator.Locate(vmbus, placement.ControllerLocation);
            if (located.Value is not BlockDevice)
            {
                locator.Rescan(vmbus, placement.ControllerLocation);
                located = await locator.WaitForDeviceAsync(vmbus, placement.ControllerLocation, AfterRescan, time, ct).ConfigureAwait(false);
            }

            if (located.Value is not BlockDevice device)
            {
                return new CsiStatus(StatusCode.Aborted, $"the volume's disk (LUN {placement.ControllerLocation}) isn't found in this VM, also after a rescan: not detaching blind");
            }

            if (!inspector.CheckBusy(device.DevicePath).Passed())
            {
                return new CsiStatus(StatusCode.Aborted, $"device {device.DevicePath} is still in use after unmounting {stagingPath}");
            }

            if ((await inspector.FlushBuffersAsync(device.DevicePath, ct).ConfigureAwait(false)).Value is FlushFailed flushFailed)
            {
                return new CsiStatus(StatusCode.Aborted, $"flushing {device.DevicePath} failed: {flushFailed.Reason}");
            }

            if (locator.Delete(device).Value is not DeviceDeleted)
            {
                return new CsiStatus(StatusCode.Aborted, $"device {device.DevicePath} couldn't be removed from the guest before the detach");
            }
        }
        else if (info.AttachedToCaller)
        {
            return new CsiStatus(StatusCode.Aborted, "the agent lists the volume on this VM without a controller VMBus ID; retrying");
        }

        var detach = await agent.DetachAsync(reference, volume.StorageId, ct).ConfigureAwait(false);
        if (!Ocfs2ErrorMapping.TryGet(detach, out _, out var detachFailure))
        {
            return Ocfs2ErrorMapping.Map(Ocfs2Rpc.NodeUnstage, detachFailure);
        }

        logger.LogInformation("Unstaged OCFS2 volume {VolumeId} from {StagingPath}", volume.VolumeId, stagingPath);
        return CsiStatus.Ok;
    }
}

/// <summary>A NodePublishVolume request.</summary>
public sealed record Ocfs2PublishRequest(string VolumeId, string StagingPath, string TargetPath, global::Csi.V1.VolumeCapability? Capability, bool Readonly);

/// <summary>NodePublish/Unpublish for OCFS2 volumes: a bind mount of the staging path on the unchanged <see cref="IMounter"/>.</summary>
public sealed class Ocfs2Publisher(IMounter mounter, ILogger<Ocfs2Publisher> logger)
{
    public async Task<CsiStatus> PublishAsync(Ocfs2PublishRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.VolumeId) || string.IsNullOrEmpty(request.StagingPath) || string.IsNullOrEmpty(request.TargetPath))
        {
            return new CsiStatus(StatusCode.InvalidArgument, "volume_id, staging_target_path and target_path are required");
        }

        if (!Path.IsPathRooted(request.StagingPath) || !Path.IsPathRooted(request.TargetPath))
        {
            return new CsiStatus(StatusCode.InvalidArgument, "staging_target_path and target_path must be absolute");
        }

        if (Ocfs2CapabilityRules.Check(request.Capability).Value is CsiStatus refused)
        {
            return refused;
        }

        if (Ocfs2VolumeIds.Parse(request.VolumeId).Value is MalformedVolumeId malformed)
        {
            return new CsiStatus(StatusCode.NotFound, $"volume {request.VolumeId} isn't a volume this driver could have created: {malformed.Reason}");
        }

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

        var readOnly = request.Readonly;
        switch ((await mounter.IsMountPointAsync(request.TargetPath, cancellationToken).ConfigureAwait(false)).Value)
        {
            case MountPoint existing when existing.Top.Device == staging.Device && IsReadOnly(existing.Top) == readOnly:
                return CsiStatus.Ok;
            case MountPoint existing:
                return new CsiStatus(StatusCode.AlreadyExists, $"{request.TargetPath} is already a mount point (device {existing.Top.Device}), incompatible with this publish");
            case MountTableUnavailable unavailable:
                return new CsiStatus(StatusCode.Unavailable, $"the host mount table can't be read: {unavailable.Reason}");
        }

        try
        {
            Directory.CreateDirectory(request.TargetPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new CsiStatus(StatusCode.Internal, $"{request.TargetPath} can't be created: {e.Message}");
        }

        if ((await mounter.BindMountAsync(request.StagingPath, request.TargetPath, readOnly, cancellationToken).ConfigureAwait(false)).Value is MountFailed failed)
        {
            return new CsiStatus(StatusCode.Internal, $"bind mount of the staging path onto {request.TargetPath} failed: {failed.Reason}");
        }

        if ((await mounter.IsMountPointAsync(request.TargetPath, CancellationToken.None).ConfigureAwait(false)).Value is MountPoint published && published.Top.Device == staging.Device)
        {
            logger.LogInformation("Published OCFS2 volume {VolumeId} at {TargetPath} ({Mode})", request.VolumeId, request.TargetPath, readOnly ? "ro" : "rw");
            return CsiStatus.Ok;
        }

        await mounter.UnmountAsync(request.TargetPath, CancellationToken.None).ConfigureAwait(false);
        return new CsiStatus(StatusCode.Internal, $"the bind mount at {request.TargetPath} isn't visible in the host mount namespace (mountPropagation: Bidirectional?); it was undone");
    }

    public async Task<CsiStatus> UnpublishAsync(string volumeId, string targetPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(volumeId) || string.IsNullOrEmpty(targetPath) || !Path.IsPathRooted(targetPath))
        {
            return new CsiStatus(StatusCode.InvalidArgument, "volume_id and an absolute target_path are required");
        }

        if ((await mounter.UnmountAsync(targetPath, cancellationToken).ConfigureAwait(false)).Value is MountFailed failed)
        {
            return new CsiStatus(StatusCode.Internal, $"unmounting {targetPath} failed: {failed.Reason}");
        }

        try
        {
            if (Directory.Exists(targetPath) && !Directory.EnumerateFileSystemEntries(targetPath).Any())
            {
                Directory.Delete(targetPath);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new CsiStatus(StatusCode.Internal, $"{targetPath} can't be removed: {e.Message}");
        }

        return CsiStatus.Ok;
    }

    private static bool IsReadOnly(MountEntry entry) => entry.Options.Split(',').Contains("ro", StringComparer.Ordinal);
}

/// <summary>NodeGetVolumeStats and NodeGetVolumeHealth for OCFS2 volumes, on the unchanged statvfs probe.</summary>
public sealed class Ocfs2Stats(IMounter mounter, IVolumeHealthProbe probe)
{
    public async Task<VolumeStatsOutcome> GetStatsAsync(string volumeId, string volumePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(volumeId) || string.IsNullOrEmpty(volumePath))
        {
            return new CsiStatus(StatusCode.InvalidArgument, "volume_id and volume_path are required");
        }

        if (Ocfs2VolumeIds.Parse(volumeId).Value is not Ocfs2VolumeId)
        {
            return new CsiStatus(StatusCode.NotFound, $"volume {volumeId} isn't a volume this driver could have created");
        }

        if (!Path.IsPathRooted(volumePath) || !Directory.Exists(volumePath))
        {
            return new CsiStatus(StatusCode.NotFound, $"volume_path {volumePath} doesn't exist");
        }

        switch ((await mounter.IsMountPointAsync(volumePath, cancellationToken).ConfigureAwait(false)).Value)
        {
            case NotAMountPoint:
                return new CsiStatus(StatusCode.NotFound, $"volume {volumeId} isn't mounted at {volumePath}");
            case MountTableUnavailable unavailable:
                return new CsiStatus(StatusCode.Unavailable, $"the host mount table can't be read: {unavailable.Reason}");
        }

        return probe.Stat(volumePath).Value switch
        {
            FilesystemUsage usage => usage,
            FilesystemStatFailed { IsIoError: true } => new CsiStatus(StatusCode.Internal, $"the filesystem at {volumePath} returns I/O errors (a fenced or read-only OCFS2 volume? see the node's kernel log)"),
            FilesystemStatFailed failed => new CsiStatus(StatusCode.Internal, $"statvfs({volumePath}) failed: {failed.Reason}"),
            _ => throw new InvalidOperationException(),
        };
    }

    public async Task<VolumeHealthOutcome> GetHealthAsync(string volumeId, string publishPath, string stagingPath, CancellationToken cancellationToken)
    {
        if (Ocfs2VolumeIds.Parse(volumeId).Value is not Ocfs2VolumeId volume)
        {
            return new CsiStatus(StatusCode.NotFound, $"volume {volumeId} isn't a volume this driver could have created");
        }

        if ((await mounter.ReadHostMountsAsync(cancellationToken).ConfigureAwait(false)).Value is not MountTable table)
        {
            return new CsiStatus(StatusCode.Unavailable, "the host mount table can't be read");
        }

        var paths = new[] { publishPath, stagingPath }.Where(p => !string.IsNullOrEmpty(p) && Path.IsPathRooted(p)).ToList();
        var mount = paths.Select(p => (Path: p, Mount: table.TopAt(HostPaths.Resolve(p)))).FirstOrDefault(m => m.Mount is { Device: not null });
        var facts = new VolumeHealthFacts(
            DeviceExists: mount.Mount?.Device is { } device ? probe.DeviceExists(device) : null,
            FilesystemIoError: paths.Any(p => probe.Stat(p).Value is FilesystemStatFailed { IsIoError: true }),
            AllMountsReadOnly: mount.Mount is { } m ? m.Options.Split(',').Contains("ro", StringComparer.Ordinal) : null,
            InCheckpointChain: false,
            VolumeStorageId: volume.StorageId,
            NodeStorageId: null);
        return new VolumeHealthReport(VolumeHealthRules.Evaluate(facts));
    }
}

/// <summary>A NodeExpandVolume request.</summary>
public sealed record Ocfs2ExpandRequest(string VolumeId, string VolumePath, string? StagingPath, long RequiredBytes, long LimitBytes);

/// <summary>How long Grow waits for every mounting node, and how it polls.</summary>
public sealed record GrowTimings(TimeSpan Wait, TimeSpan Poll, TimeSpan DeviceWait)
{
    public static GrowTimings Default { get; } = new(TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30));
}

/// <summary>
/// NodeExpandVolume for OCFS2 volumes (plan 07 D12, D11 <c>Grow</c>): <c>resizeSharedVolume</c> (idempotent; ≤ 16 TiB
/// checked first) → rescan here until the device shows the size → publish it in this node's Lease → <c>Grow</c>: wait ≤ 90
/// s until every node in the volume's slotmap reports the size, then <c>tunefs.ocfs2 -S</c> (skipped when the
/// filesystem already fills the device); a stalled mounted peer → <c>Aborted</c>.
/// </summary>
public sealed class Ocfs2Expander(
    ISharedAgentClient agent, O2cbState o2cb, IBlockDeviceLocator locator, IOcfs2Operations operations, INodeLeases leases, INodeSizeReporter? sizes,
    VolumeOperations volumeOperations, GrowTimings timings, TimeProvider time, ILogger<Ocfs2Expander> logger)
{
    public const string Operation = "NodeExpand";

    public async Task<ExpandOutcome> ExpandAsync(Ocfs2ExpandRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.VolumeId) || string.IsNullOrEmpty(request.VolumePath))
        {
            return new CsiStatus(StatusCode.InvalidArgument, "volume_id and volume_path are required");
        }

        if (Ocfs2VolumeIds.Parse(request.VolumeId).Value is not Ocfs2VolumeId volume)
        {
            return new CsiStatus(StatusCode.NotFound, $"volume {request.VolumeId} isn't a volume this driver could have created");
        }

        long target;
        switch (Ocfs2CreateRules.ChooseExpandSize(request.RequiredBytes, request.LimitBytes).Value)
        {
            case SizeChosen chosen:
                target = chosen.Bytes;
                break;
            case CsiStatus status:
                return status;
            default:
                throw new InvalidOperationException();
        }

        if (!o2cb.IsReady)
        {
            return new CsiStatus(StatusCode.Unavailable, "OCFS2 isn't ready on this node: " + o2cb.Reason);
        }

        var key = new VolumeOperationKey(Operation, target.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var result = await volumeOperations.RunAsync(request.VolumeId, key, () => RunAsync(volume, target), cancellationToken).ConfigureAwait(false);
        return result.Value switch
        {
            ExpandBox box => box.Outcome,
            VolumeOperationAborted aborted => new CsiStatus(StatusCode.Aborted, aborted.Reason),
            _ => throw new InvalidOperationException(),
        };
    }

    private sealed record ExpandBox(ExpandOutcome Outcome);

    private async Task<ExpandBox> RunAsync(Ocfs2VolumeId volume, long target) => new(await ExpandNowAsync(volume, target).ConfigureAwait(false));

    private async Task<ExpandOutcome> ExpandNowAsync(Ocfs2VolumeId volume, long target)
    {
        var ct = CancellationToken.None;
        var resize = await agent.ResizeAsync(volume.Name, target, volume.StorageId, ct).ConfigureAwait(false);
        if (!Ocfs2ErrorMapping.TryGet(resize, out var resized, out var resizeFailure))
        {
            return Ocfs2ErrorMapping.Map(Ocfs2Rpc.NodeExpand, resizeFailure);
        }

        var newSize = Math.Max(target, resized.SizeBytes);
        var get = await agent.GetAsync(SharedVolumeRef.Data(volume.Name), volume.StorageId, ct).ConfigureAwait(false);
        if (!Ocfs2ErrorMapping.TryGet(get, out var info, out var getFailure))
        {
            return Ocfs2ErrorMapping.Map(Ocfs2Rpc.NodeExpand, getFailure);
        }

        if (!info.AttachedToCaller || info.Placement is not { ControllerVmbusId: { } vmbus } placement)
        {
            return new CsiStatus(StatusCode.FailedPrecondition, "the volume isn't attached to this node (NodeExpand runs where it is staged)");
        }

        if (locator.Locate(vmbus, placement.ControllerLocation).Value is not BlockDevice device)
        {
            return new CsiStatus(StatusCode.Aborted, "the volume's disk isn't found in this VM");
        }

        // Rescan here until the device shows the new size.
        var started = time.GetTimestamp();
        while (locator.ReadSize(device).Value is not DeviceSize { Bytes: var bytes } || bytes < newSize)
        {
            if (time.GetElapsedTime(started) > timings.DeviceWait)
            {
                return new CsiStatus(StatusCode.Aborted, $"device {device.DevicePath} doesn't show the new size {newSize} after rescans; retrying");
            }

            locator.RescanDevice(device);
            await Task.Delay(TimeSpan.FromSeconds(1), time, ct).ConfigureAwait(false);
        }

        if (sizes is not null)
        {
            await sizes.ReportSizeAsync(volume.Name, newSize, ct).ConfigureAwait(false);
        }

        if (await GrowAsync(volume.Name, device, newSize, ct).ConfigureAwait(false) is { } problem)
        {
            return problem;
        }

        logger.LogInformation("Expanded OCFS2 volume {VolumeId} to {Bytes} bytes", volume.VolumeId, newSize);
        return new VolumeExpanded(newSize);
    }

    /// <summary>
    /// <c>Grow</c>: every slotmap node must see the size first; then tunefs.ocfs2 -S. Idempotent. tunefs grows to this
    /// node's <em>current</em> device size, which can be larger than <paramref name="newSize"/> (a later expand already
    /// rescanned here), so the target every slotmap node must report is the larger of the two, re-read on every round and
    /// once more right before tunefs (a larger device then means another round under the same budget).
    /// </summary>
    internal async Task<CsiStatus?> GrowAsync(string name, BlockDevice device, long newSize, CancellationToken ct)
    {
        var devicePath = device.DevicePath;
        if (await operations.FilesystemSizeAsync(devicePath, ct).ConfigureAwait(false) is { } fsSize && fsSize >= newSize)
        {
            return null;
        }

        var started = time.GetTimestamp();
        var reported = newSize;
        IReadOnlyList<string> waiting = [];
        while (time.GetElapsedTime(started) <= timings.Wait)
        {
            var target = DeviceTarget(device, newSize);
            if (target > reported && sizes is not null)
            {
                await sizes.ReportSizeAsync(name, target, ct).ConfigureAwait(false); // this node's own entry, at the size tunefs would use
                reported = target;
            }

            var slotmap = await operations.SlotmapAsync(devicePath, ct).ConfigureAwait(false);
            if (slotmap is not null && o2cb.Record is { } record && (await leases.ListAsync(ct).ConfigureAwait(false)).Value is LeasesRead read)
            {
                switch (GrowRules.Decide(slotmap, record, read.ByNodeName, name, target).Value)
                {
                    case GrowReady when DeviceTarget(device, newSize) > target:
                        waiting = [$"this node's device grew past {target} bytes meanwhile"];
                        continue; // decide again for the larger size, no delay
                    case GrowReady:
                        // Exactly the verified target: a rescan between here and tunefs can't make it grow further.
                        return (await operations.TunefsGrowAsync(devicePath, target - (target % Ocfs2Commands.DataBlockSize), ct).ConfigureAwait(false)).Value is OpFailed failed
                            ? new CsiStatus(StatusCode.Internal, $"tunefs.ocfs2 -S {devicePath} failed: {failed.Reason}")
                            : null;
                    case GrowWaiting w:
                        waiting = w.Waiting;
                        break;
                }
            }

            await Task.Delay(timings.Poll, time, ct).ConfigureAwait(false);
        }

        return new CsiStatus(StatusCode.Aborted,
            $"not every node mounting the volume reports the new size after {timings.Wait.TotalSeconds:0} s (waiting for {string.Join(", ", waiting)}); the filesystem wasn't grown yet: retrying");
    }

    /// <summary>The size tunefs.ocfs2 -S would grow to: this node's device size now, never below <paramref name="newSize"/>.</summary>
    private long DeviceTarget(BlockDevice device, long newSize) =>
        locator.ReadSize(device).Value is DeviceSize { Bytes: var bytes } && bytes > newSize ? bytes : newSize;
}

/// <summary>
/// NodeGetInfo (plan 07 D10): waits up to 60 s, then <c>Unavailable</c> until the pre-flight and the o2cb bring-up have
/// succeeded once in this process; node ID = VM ID; the two topology keys; <c>max_volumes_per_node</c> per
/// <see cref="Ocfs2NodeInfoRules"/>.
/// </summary>
public sealed class Ocfs2NodeInfo(O2cbState o2cb, Csi.Agent.AgentHandshakeCache handshakes, int maxVolumes, IOcfs2Events events, TimeSpan? wait = null)
{
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(60);

    public sealed record Answer(string NodeId, string StorageId, long MaxVolumesPerNode);

    public async Task<(Answer? Info, CsiStatus Status)> GetAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(wait ?? DefaultWait);
        while (!o2cb.EverReady)
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged() => changed.TrySetResult();
            o2cb.Changed += OnChanged;
            try
            {
                if (o2cb.EverReady)
                {
                    break;
                }

                await changed.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return (null, new CsiStatus(StatusCode.Unavailable, "OCFS2 isn't ready on this node yet: " + o2cb.Reason));
            }
            finally
            {
                o2cb.Changed -= OnChanged;
            }
        }

        if (handshakes.Current is not { StorageId: { } storageId } current)
        {
            return (null, new CsiStatus(StatusCode.Unavailable, "the agent isn't ready: " + handshakes.Readiness.Reason));
        }

        var max = Ocfs2NodeInfoRules.MaxVolumes(maxVolumes, current.Handshake.ScsiFreeSlots, o2cb.HeartbeatAttached, out var noFreeSlots);
        if (noFreeSlots)
        {
            events.Report(Ocfs2EventReasons.NoFreeSlots, "HyperVolume OCFS2: no free SCSI slots for OCFS2 volumes on this VM; reporting max_volumes_per_node 1. Add a SCSI controller.");
        }

        return (new Answer(current.VmId.ToString("D"), storageId.ToString("D"), max), CsiStatus.Ok);
    }
}
