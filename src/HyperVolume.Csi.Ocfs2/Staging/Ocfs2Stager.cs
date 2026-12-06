using Grpc.Core;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Ocfs2.Agent;
using HyperVolume.Csi.Ocfs2.Kubernetes;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Csi.Rules;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.Staging;

/// <summary>A NodeStageVolume request, split out of the protobuf message (never logged whole).</summary>
public sealed record Ocfs2StageRequest(string VolumeId, string StagingPath, global::Csi.V1.VolumeCapability? Capability);

/// <summary>
/// NodeStageVolume for OCFS2 volumes (plan 07 D12): validation → o2cb ready (<c>Unavailable</c>) → the per-volume
/// operation table + flock → <c>attachSharedVolume</c> (final-code rule: only <c>notFound</c>/<c>volumeInUse</c> may be
/// final; <c>noFreeSlot</c> → <c>ResourceExhausted</c>) → lookup, size (smaller → one rescan → <c>Aborted</c>) →
/// identity (D17) → fast path (staging mounted from that device) → <c>formatted:true</c>: superblock size ≤ device size,
/// recorded UUID, then <c>Mount</c>; else the D7 claim (format under our claim, never mount while unformatted) → host-view
/// check → post-mount size check (<c>getSharedVolumeSize</c>; smaller → rescan → unmount + <c>Aborted</c>). Slot
/// exhaustion → event, best-effort detach → <c>FailedPrecondition</c>. <see cref="IMounter.MountAsync"/> is never called.
/// </summary>
public sealed class Ocfs2Stager(
    ISharedAgentClient agent,
    O2cbState o2cb,
    INodeSizeReporter? sizes,
    IBlockDeviceLocator locator,
    IDeviceInspector inspector,
    IMounter mounter,
    IOcfs2Operations operations,
    ClaimedFormat claimedFormat,
    IDiskIdentityProbe identityProbe,
    VolumeOperations volumeOperations,
    DiskIdentityPolicy identityPolicy,
    DeviceWaitOptions deviceWait,
    TimeProvider time,
    IOcfs2Events events,
    ILogger<Ocfs2Stager> logger,
    string kubeletDir = Configuration.Ocfs2Options.DefaultKubeletDir)
{
    public const string Operation = "NodeStage";

    // Resolved like the mount table's targets (a symlinked kubelet dir shows under its real path there).
    private readonly string _podsDir = HostPaths.Resolve(Path.Combine(kubeletDir, "pods"));

    public async Task<CsiStatus> StageAsync(Ocfs2StageRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.VolumeId))
        {
            return Invalid("volume_id is missing");
        }

        if (string.IsNullOrEmpty(request.StagingPath) || !Path.IsPathRooted(request.StagingPath))
        {
            return Invalid("staging_target_path is missing or not absolute");
        }

        Ocfs2Capability capability;
        switch (Ocfs2CapabilityRules.Check(request.Capability).Value)
        {
            case Ocfs2Capability ok:
                capability = ok;
                break;
            case CsiStatus status:
                return status;
            default:
                throw new InvalidOperationException();
        }

        Ocfs2VolumeId volume;
        switch (Ocfs2VolumeIds.Parse(request.VolumeId).Value)
        {
            case Ocfs2VolumeId parsed:
                volume = parsed;
                break;
            case MalformedVolumeId malformed:
                return new CsiStatus(StatusCode.NotFound, $"volume {request.VolumeId} isn't a volume this driver could have created: {malformed.Reason}");
            default:
                throw new InvalidOperationException();
        }

        if (!o2cb.IsReady)
        {
            return new CsiStatus(StatusCode.Unavailable, "OCFS2 isn't ready on this node: " + o2cb.Reason);
        }

        var key = new VolumeOperationKey(Operation, $"{request.StagingPath}|{capability.Mode}|{string.Join(',', capability.MountFlags)}");
        var result = await volumeOperations.RunAsync(request.VolumeId, key, () => RunAsync(volume, request.StagingPath, capability), cancellationToken).ConfigureAwait(false);
        sizes?.InvalidateNodeStatus();
        return result.Value switch
        {
            CsiStatus status => status,
            VolumeOperationAborted aborted => new CsiStatus(StatusCode.Aborted, aborted.Reason),
            _ => throw new InvalidOperationException(),
        };
    }

    private async Task<CsiStatus> RunAsync(Ocfs2VolumeId volume, string stagingPath, Ocfs2Capability capability)
    {
        var ct = CancellationToken.None;
        var reference = SharedVolumeRef.Data(volume.Name);
        var volumeId = volume.VolumeId;

        StagingObservation staging;
        switch ((await mounter.ObserveStagingAsync(stagingPath, ct).ConfigureAwait(false)).Value)
        {
            case StagingObservation observed:
                staging = observed;
                break;
            case MountTableUnavailable unavailable:
                return new CsiStatus(StatusCode.Unavailable, $"the host mount table can't be read: {unavailable.Reason}");
            default:
                throw new InvalidOperationException();
        }

        var attach = await agent.AttachAsync(reference, volume.StorageId, ct).ConfigureAwait(false);
        if (!Ocfs2ErrorMapping.TryGet(attach, out var attached, out var attachFailure))
        {
            if (Ocfs2ErrorMapping.Is(attachFailure, ErrorCode.NoFreeSlot))
            {
                events.Report(Ocfs2EventReasons.NoFreeSlots, "HyperVolume OCFS2: a volume couldn't be attached: no free SCSI slots on this VM (OCFS2 and xfs/ext4 disks share them).");
            }

            var answer = Ocfs2ErrorMapping.Map(Ocfs2Rpc.NodeStage, attachFailure);
            logger.LogWarning("NodeStage {VolumeId}: attachSharedVolume failed: {Code} {Message}", volumeId, answer.Code, answer.Message);
            return answer;
        }

        logger.LogInformation(
            "OCFS2 volume {VolumeId} attached at VMBus {VmbusId} LUN {Lun} ({Size} bytes, formatted {Formatted}, already attached {Already})",
            volumeId, attached.ControllerVmbusId, attached.ControllerLocation, attached.VirtualSizeBytes, attached.Formatted, attached.AlreadyAttached);

        var device = await locator.WaitForDeviceAsync(attached.ControllerVmbusId, attached.ControllerLocation, deviceWait, time, ct).ConfigureAwait(false);
        if (device.Value is not BlockDevice found)
        {
            return await FailAsync(volume, stagingPath, StageExit.LookupFailed, null,
                $"the volume's disk (VMBus {attached.ControllerVmbusId}, LUN {attached.ControllerLocation}) wasn't found: {(device.Value as DeviceNotLocated)?.Reason}").ConfigureAwait(false);
        }

        if (staging.Mounted)
        {
            if (staging.Device == found.Number)
            {
                // Same size check as after a mount: an earlier call may have failed it and been unable to unmount.
                if (await PostMountSizeCheckAsync(volume, stagingPath, found, fastPath: true, ct).ConfigureAwait(false) is { } sizeProblem)
                {
                    return sizeProblem;
                }

                logger.LogInformation("OCFS2 volume {VolumeId} is already staged at {StagingPath}", volumeId, stagingPath);
                return CsiStatus.Ok;
            }

            return await FailAsync(volume, stagingPath, StageExit.StagingMountMismatch, found,
                $"{stagingPath} is mounted from device {staging.Device?.ToString() ?? "?"}, but the volume is device {found.Number}").ConfigureAwait(false);
        }

        // Size: never smaller than the agent's (a node attached before an expand sees the old size until a rescan).
        if (EnsureSize(found, attached.VirtualSizeBytes) is not { } deviceSize)
        {
            return await FailAsync(volume, stagingPath, StageExit.DeviceShort, found,
                $"device {found.DevicePath} is smaller than the volume's {attached.VirtualSizeBytes} bytes, also after a rescan").ConfigureAwait(false);
        }

        if (CheckIdentity(volumeId, found, attached) is { } identityProblem)
        {
            return await FailAsync(volume, stagingPath, StageExit.IdentityRefused, found, identityProblem).ConfigureAwait(false);
        }

        switch (Ocfs2StageRules.Claim(attached).Value)
        {
            case MountFormatted formatted:
                if (await CheckFormattedAsync(found, deviceSize, formatted.FsUuid).ConfigureAwait(false) is { } problem)
                {
                    return await FailAsync(volume, stagingPath, problem.Exit, found, problem.Reason).ConfigureAwait(false);
                }

                break;
            case ClaimNotOurs notOurs:
                return await FailAsync(volume, stagingPath, StageExit.ClaimNotOurs, found, notOurs.Reason).ConfigureAwait(false);
            case FormatUnderClaim claim:
                var clusterName = o2cb.Record?.ClusterName ?? throw new InvalidOperationException("o2cb is ready without a record");
                switch ((await claimedFormat.RunAsync(reference, volume.StorageId, claim.Claim, found.DevicePath, deviceSize, attached.Slots, clusterName, ct).ConfigureAwait(false)).Value)
                {
                    case FormatStageFailed failed:
                        if (failed.Exit == StageExit.ForeignData)
                        {
                            events.Report(Ocfs2EventReasons.Format, $"OCFS2 volume {volume.Name}: {failed.Reason}");
                        }

                        return await FailAsync(volume, stagingPath, failed.Exit, found, failed.Reason).ConfigureAwait(false);
                }

                break;
        }

        // Mount (ocfs2 with the pinned options), then the host-view check.
        if ((await operations.MountAsync(found.DevicePath, stagingPath, capability.MountFlags, ct).ConfigureAwait(false)).Value is OpFailed mountFailed)
        {
            if (await SlotsExhaustedAsync(found).ConfigureAwait(false) is { } slots)
            {
                events.Report(Ocfs2EventReasons.SlotsExhausted, $"OCFS2 volume {volume.Name}: {Ocfs2StageRules.SlotsExhaustedMessage(slots)}");
                return await FailAsync(volume, stagingPath, StageExit.SlotsExhausted, found, Ocfs2StageRules.SlotsExhaustedMessage(slots)).ConfigureAwait(false);
            }

            return await FailAsync(volume, stagingPath, StageExit.MountFailed, found, $"mounting {found.DevicePath} at {stagingPath} failed: {mountFailed.Reason}").ConfigureAwait(false);
        }

        if ((await mounter.ObserveStagingAsync(stagingPath, ct).ConfigureAwait(false)).Value is not StagingObservation { Mounted: true } after || after.Device != found.Number)
        {
            return await FailAsync(volume, stagingPath, StageExit.MountFailed, found,
                $"{found.DevicePath} was mounted at {stagingPath}, but the host mount table doesn't show it there (is the kubelet dir mounted with mountPropagation: Bidirectional?)").ConfigureAwait(false);
        }

        // Post-mount size check: a resize recorded before this mount must be visible here too (Grow waits only for slotmap nodes).
        if (await PostMountSizeCheckAsync(volume, stagingPath, found, fastPath: false, ct).ConfigureAwait(false) is { } postMount)
        {
            return postMount;
        }

        logger.LogInformation("Staged OCFS2 volume {VolumeId} at {StagingPath} from {Device}", volumeId, stagingPath, found.DevicePath);
        return CsiStatus.Ok;
    }

    /// <summary>
    /// The device must be at least the size <c>getSharedVolumeSize</c> records. Null = fine.
    /// <list type="bullet">
    /// <item>Right after this call's own mount: a failed read counts as too small (never "probably fine"); too small →
    /// unmount and <c>Aborted</c>; an unmount that fails too → <c>Internal</c> (the next call's fast path checks again).</item>
    /// <item>On the fast path (staged earlier, maybe in use): a failed read → <c>Unavailable</c>/<c>Aborted</c>, never an
    /// unmount; definitely too small → unmount only when no publish target under <c>&lt;kubeletDir&gt;/pods</c> is
    /// mounted from the device, else <c>Aborted</c> with the mount left alone.</item>
    /// </list>
    /// </summary>
    private async Task<CsiStatus?> PostMountSizeCheckAsync(Ocfs2VolumeId volume, string stagingPath, BlockDevice found, bool fastPath, CancellationToken ct)
    {
        var recorded = await agent.GetSizeAsync(volume.Name, volume.StorageId, ct).ConfigureAwait(false);
        string reason;
        if (!Ocfs2ErrorMapping.TryGet(recorded, out var size, out var sizeFailure))
        {
            reason = $"the volume's recorded size can't be read after mounting ({Ocfs2ErrorMapping.Describe(sizeFailure)})";
            if (fastPath)
            {
                var mapped = Ocfs2ErrorMapping.Map(Ocfs2Rpc.NodeStage, sizeFailure);
                var code = mapped.Code == StatusCode.Unavailable ? StatusCode.Unavailable : StatusCode.Aborted;
                logger.LogWarning("NodeStage {VolumeId}: {Reason}; the staged volume stays mounted", volume.VolumeId, reason);
                return new CsiStatus(code, $"the volume's recorded size can't be read ({Ocfs2ErrorMapping.Describe(sizeFailure)}): {stagingPath} stays mounted; retrying");
            }
        }
        else if (EnsureSize(found, size.SizeBytes) is null)
        {
            reason = $"the volume was resized to {size.SizeBytes} bytes and this node still sees a smaller device";
        }
        else
        {
            return null;
        }

        if (fastPath)
        {
            var mounts = await mounter.MountsOfAsync(found.Number, ct).ConfigureAwait(false);
            if (mounts.Value is not DeviceMounts all)
            {
                return new CsiStatus(StatusCode.Aborted, $"{reason}; the device's mounts can't be read, so {stagingPath} stays mounted; retrying");
            }

            if (all.Entries.FirstOrDefault(m => m.Target.StartsWith(_podsDir + "/", StringComparison.Ordinal)) is { } published)
            {
                return new CsiStatus(StatusCode.Aborted, $"{reason}; it is published to {published.Target}, so {stagingPath} stays mounted; retrying after a rescan or the expand");
            }
        }

        if ((await mounter.UnmountAsync(stagingPath, ct).ConfigureAwait(false)).Value is MountFailed unmount)
        {
            logger.LogError("NodeStage {VolumeId}: {Reason}, and unmounting {StagingPath} failed: {Unmount}", volume.VolumeId, reason, stagingPath, unmount.Reason);
            return new CsiStatus(StatusCode.Internal, $"{reason}, and unmounting {stagingPath} failed ({unmount.Reason}): it stays mounted; retrying");
        }

        return await FailAsync(volume, stagingPath, StageExit.PostMountShort, found, reason + ": unmounted; retrying").ConfigureAwait(false);
    }

    /// <summary>The device's size once it is at least <paramref name="expected"/> (one capacity rescan), else null.</summary>
    private long? EnsureSize(BlockDevice device, long expected)
    {
        if (locator.ReadSize(device).Value is DeviceSize size && size.Bytes >= expected)
        {
            return size.Bytes;
        }

        logger.LogInformation("Device {Device} is smaller than {Expected} bytes; rescanning its capacity once", device.DevicePath, expected);
        locator.RescanDevice(device);
        return locator.ReadSize(device).Value is DeviceSize again && again.Bytes >= expected ? again.Bytes : null;
    }

    private string? CheckIdentity(string volumeId, BlockDevice device, SharedVolumeAttachedResponse attached)
    {
        if (identityPolicy == DiskIdentityPolicy.Off)
        {
            return null;
        }

        // D17: Hyper-V may report no disk ID for a VHD Set: warn semantics, and the recorded fsUuid decides at mount.
        var policy = attached.VirtualDiskId is null ? DiskIdentityPolicy.Warn : identityPolicy;
        var comparison = DiskIdentityRules.Compare(attached.VirtualDiskId, identityProbe.Read(device), [attached.ControllerVmbusId]);
        switch (DiskIdentityRules.Decide(policy, comparison).Value)
        {
            case IdentityAccepted { Warning: { } warning }:
                logger.LogDebug("NodeStage {VolumeId} on {Device}: {Warning}", volumeId, device.DevicePath, warning);
                return null;
            case IdentityAccepted:
                return null;
            case IdentityRefused refused:
                return refused.Reason;
            default:
                throw new InvalidOperationException();
        }
    }

    private sealed record FormattedProblem(StageExit Exit, string Reason);

    /// <summary>A formatted volume: the recorded UUID must be the device's, and the device at least the superblock's size.</summary>
    private async Task<FormattedProblem?> CheckFormattedAsync(BlockDevice device, long deviceSize, string? recordedUuid)
    {
        if (recordedUuid is not null)
        {
            var uuid = await operations.FsUuidAsync(device.DevicePath, CancellationToken.None).ConfigureAwait(false);
            if (uuid is null)
            {
                return new FormattedProblem(StageExit.DeviceUnreadable, $"the filesystem UUID on {device.DevicePath} can't be read");
            }

            if (!ClaimUuids.Same(uuid, recordedUuid))
            {
                return new FormattedProblem(StageExit.FsUuidMismatch, $"device {device.DevicePath} holds filesystem {uuid}, but the volume's recorded UUID is {recordedUuid}: not mounting it");
            }
        }

        var fsSize = await operations.FilesystemSizeAsync(device.DevicePath, CancellationToken.None).ConfigureAwait(false);
        if (fsSize is null)
        {
            return new FormattedProblem(StageExit.DeviceUnreadable, $"the OCFS2 superblock on {device.DevicePath} can't be read (debugfs.ocfs2 -R stats)");
        }

        if (fsSize > deviceSize && EnsureSize(device, fsSize.Value) is null)
        {
            return new FormattedProblem(StageExit.DeviceShort,
                $"the filesystem is {fsSize} bytes but device {device.DevicePath} is smaller, also after a rescan (attached before an expand): not mounting a grown filesystem on a short device");
        }

        return null;
    }

    /// <summary>After a failed mount: every slot taken by other nodes → the slot count, else null.</summary>
    private async Task<int?> SlotsExhaustedAsync(BlockDevice device)
    {
        var max = await operations.MaxSlotsAsync(device.DevicePath, CancellationToken.None).ConfigureAwait(false);
        var used = await operations.SlotmapAsync(device.DevicePath, CancellationToken.None).ConfigureAwait(false);
        var me = o2cb.Me?.Number;
        return max is { } slots && used is { } nodes && nodes.Count >= slots && (me is null || !nodes.Contains(me.Value)) ? slots : null;
    }

    private async Task<CsiStatus> FailAsync(Ocfs2VolumeId volume, string stagingPath, StageExit exit, BlockDevice? device, string reason)
    {
        var stagingMounted = (await mounter.ObserveStagingAsync(stagingPath, CancellationToken.None).ConfigureAwait(false)).Value is not StagingObservation { Mounted: false };
        var plan = Ocfs2StageRules.Plan(exit, stagingMounted, reason);
        var detached = false;
        if (plan.AttemptDetach && device is not null)
        {
            detached = await TryDetachAsync(volume, stagingPath, device).ConfigureAwait(false);
        }

        var answer = plan.Answer(detached);
        logger.LogWarning("NodeStage {VolumeId} failed at {Exit}: {Reason}; answering {Code}{Detached}",
            volume.VolumeId, exit, reason, answer.Code, plan.AttemptDetach ? (detached ? " (detached)" : " (detach failed; the disk stays attached)") : "");
        return answer;
    }

    private async Task<bool> TryDetachAsync(Ocfs2VolumeId volume, string stagingPath, BlockDevice device)
    {
        var stillMounted = (await mounter.ObserveStagingAsync(stagingPath, CancellationToken.None).ConfigureAwait(false)).Value is not StagingObservation { Mounted: false };
        if (stillMounted || !inspector.CheckBusy(device.DevicePath).Passed())
        {
            return false;
        }

        if ((await inspector.FlushBuffersAsync(device.DevicePath, CancellationToken.None).ConfigureAwait(false)).Value is FlushFailed
            || locator.Delete(device).Value is not DeviceDeleted)
        {
            return false;
        }

        var detach = await agent.DetachAsync(SharedVolumeRef.Data(volume.Name), volume.StorageId, CancellationToken.None).ConfigureAwait(false);
        return Ocfs2ErrorMapping.TryGet(detach, out _, out _);
    }

    private static CsiStatus Invalid(string message) => new(StatusCode.InvalidArgument, message);
}
