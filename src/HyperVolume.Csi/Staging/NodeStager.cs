using Grpc.Core;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Rules;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Staging;

/// <summary>A NodeStageVolume request, already split out of the protobuf message (never logged whole).</summary>
public sealed record StageRequest(string VolumeId, string StagingPath, global::Csi.V1.VolumeCapability? Capability);

/// <summary>How NodeStage waits for a hot-added disk and how long the whole operation may take.</summary>
/// <param name="Budget">
/// The whole stage, attach included: kubelet's NodeStage call times out after about 2 minutes. The device wait gets
/// what is left of this, at most <see cref="DeviceWait"/>'s budget and at least <see cref="MinimumDeviceWait"/>.
/// </param>
public sealed record StageTimings(TimeSpan Budget, DeviceWaitOptions DeviceWait, TimeSpan MinimumDeviceWait)
{
    public static StageTimings Default { get; } = new(TimeSpan.FromSeconds(110), DeviceWaitOptions.Default, TimeSpan.FromSeconds(10));
}

/// <summary>
/// NodeStageVolume (design §7). Validation, then the per-volume operation table + flock (a retry with the same
/// arguments joins; anything else → <c>Aborted</c>), detached from the gRPC call's cancellation, then:
/// fast OK path (staging mounted from the device the cached handshake places) → <c>attachVolume</c> with
/// <c>expectedStorageId</c> → (staging mounted: its device must be the reply's) → device lookup (poll, one scan) →
/// size check (one <c>device/rescan</c> when smaller and <c>alreadyAttached</c>) → disk identity check → busy check
/// + format checks on one <c>O_EXCL</c> fd → format (never once stopping) or mount existing → mount with the pinned
/// and allowed options. Every failure goes through <see cref="NodeStageRules.Plan"/>; a best-effort detach (the unstage
/// teardown) only where the plan allows it, after re-checking that staging isn't mounted and the device isn't busy.
/// </summary>
public sealed class NodeStager(
    IAgentClient agent,
    AgentHandshakeCache handshakes,
    IBlockDeviceLocator locator,
    IDeviceInspector inspector,
    IFormatter formatter,
    IMounter mounter,
    IDiskIdentityProbe identityProbe,
    DeviceTeardown teardown,
    VolumeOperations operations,
    DiskIdentityPolicy identityPolicy,
    StageTimings timings,
    TimeProvider time,
    ILogger<NodeStager> logger,
    NodeEvents? events = null,
    KubeletPathGuard? kubeletPaths = null)
{
    public const string Operation = "NodeStage";

    public async Task<CsiStatus> StageAsync(StageRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.VolumeId))
        {
            return Refuse(PreAttachFailure.MissingField, "volume_id is missing");
        }

        if (string.IsNullOrEmpty(request.StagingPath) || !Path.IsPathRooted(request.StagingPath))
        {
            return Refuse(PreAttachFailure.MissingField, "staging_target_path is missing or not absolute");
        }

        if (kubeletPaths?.Check("staging_target_path", request.StagingPath) is { } outside)
        {
            return Refuse(PreAttachFailure.KubeletDirMismatch, outside);
        }

        SupportedCapability capability;
        switch (CapabilityRules.Check(request.Capability).Value)
        {
            case SupportedCapability supported:
                capability = supported;
                break;
            case UnsupportedCapability unsupported:
                return Refuse(PreAttachFailure.UnsupportedCapability, unsupported.Reason);
            default:
                throw new InvalidOperationException();
        }

        MountFlagsAccepted flags;
        switch (MountFlagRules.Check(capability.FsType, request.Capability!.Mount.MountFlags).Value)
        {
            case MountFlagsAccepted accepted:
                flags = accepted;
                break;
            case MountFlagsRefused refused:
                return Refuse(PreAttachFailure.UnsupportedCapability, refused.Reason);
            default:
                throw new InvalidOperationException();
        }

        // After every InvalidArgument check (CSI: a request missing a required field is INVALID_ARGUMENT whatever its ID).
        ParsedVolumeId volume;
        switch (VolumeIds.Parse(request.VolumeId).Value)
        {
            case ParsedVolumeId parsed:
                volume = parsed;
                break;
            case MalformedVolumeId malformed:
                return Refuse(PreAttachFailure.MalformedVolumeId, $"volume {request.VolumeId} isn't a volume this driver could have created: {malformed.Reason}");
            default:
                throw new InvalidOperationException();
        }

        var job = new StageJob(volume, request.StagingPath, capability, flags);
        var key = new VolumeOperationKey(Operation, $"{request.StagingPath}|{capability.FsType}|{capability.Mode}|{flags.Canonical}");
        var result = await operations.RunAsync(request.VolumeId, key, () => RunAsync(job), cancellationToken).ConfigureAwait(false);
        return result.Value switch
        {
            CsiStatus status => status,
            VolumeOperationAborted aborted => Refuse(PreAttachFailure.VolumeBusy, aborted.Reason),
            _ => throw new InvalidOperationException(),
        };
    }

    private sealed record StageJob(ParsedVolumeId Volume, string StagingPath, SupportedCapability Capability, MountFlagsAccepted Flags)
    {
        public string VolumeId => Volume.VolumeId;
    }

    /// <summary>The stage itself: under the flock, detached from any caller (the agent calls carry their own timeouts).</summary>
    private async Task<CsiStatus> RunAsync(StageJob job)
    {
        var started = time.GetTimestamp();
        var ct = CancellationToken.None;

        // 1–2. The staging path as it is now, and the fast OK path from the cached handshake.
        StagingObservation staging;
        switch ((await mounter.ObserveStagingAsync(job.StagingPath, ct).ConfigureAwait(false)).Value)
        {
            case StagingObservation observed:
                staging = observed;
                break;
            case MountTableUnavailable unavailable:
                return Refuse(PreAttachFailure.MountTableUnavailable, $"the host mount table can't be read: {unavailable.Reason}");
            default:
                throw new InvalidOperationException();
        }

        if (staging.Mounted && FastPathDevice(job) is { } cached && cached == staging.Device)
        {
            logger.LogInformation("Volume {VolumeId} is already staged at {StagingPath} (device {Device})", job.VolumeId, job.StagingPath, cached);
            return CsiStatus.Ok;
        }

        // 3. attachVolume, guarded by the volume ID's storage ID.
        var attachResult = await agent.AttachVolumeAsync(job.Volume.Name, job.Volume.StorageId, ct).ConfigureAwait(false);
        if (!ErrorMapping.TryGetReply(attachResult, out var attached, out var attachFailure))
        {
            var answer = NodeStageRules.Plan(new StageAttachFailed(attachFailure)).Answer(detachSucceeded: false);
            if (attachFailure.Value is AgentError { Code: ErrorCode.NoFreeSlot })
            {
                events?.Report(NodeEventReasons.NoFreeScsiSlots, "",
                    "HyperVolume: a volume couldn't be attached: no free SCSI slots on this VM. Add a SCSI controller to the VM, or move workloads.");
            }

            logger.LogWarning("NodeStage {VolumeId}: attachVolume failed: {Code} {Message}", job.VolumeId, answer.Code, answer.Message);
            return answer;
        }

        logger.LogInformation(
            "Volume {VolumeId} attached at VMBus {VmbusId} LUN {Lun} ({Size} bytes, already attached: {AlreadyAttached})",
            job.VolumeId, attached.ControllerVmbusId, attached.ControllerLocation, attached.VirtualSizeBytes, attached.AlreadyAttached);

        if (staging.Mounted)
        {
            // Step 2 fell through: the staging path is mounted from something; the fresh placement decides.
            var now = locator.Locate(attached.ControllerVmbusId, attached.ControllerLocation);
            if (now.Value is BlockDevice same && same.Number == staging.Device)
            {
                logger.LogInformation("Volume {VolumeId} is already staged at {StagingPath} (device {Device})", job.VolumeId, job.StagingPath, same.Number);
                return CsiStatus.Ok;
            }

            return await FailAsync(job, StageExitPoint.StagingMountMismatch, null, now.Value is BlockDevice other
                ? $"{job.StagingPath} is mounted from device {staging.Device?.ToString() ?? "?"}, but the volume is device {other.Number}"
                : $"{job.StagingPath} is mounted from device {staging.Device?.ToString() ?? "?"}, and the volume's device can't be found").ConfigureAwait(false);
        }

        // 4. Guest disk lookup.
        var wait = DeviceWaitFor(time.GetElapsedTime(started));
        BlockDevice device;
        switch ((await locator.WaitForDeviceAsync(attached.ControllerVmbusId, attached.ControllerLocation, wait, time, ct).ConfigureAwait(false)).Value)
        {
            case BlockDevice found:
                device = found;
                break;
            case DeviceNotLocated missing:
                return await FailAsync(job, StageExitPoint.LookupFailed, null,
                    $"the volume's disk (VMBus {attached.ControllerVmbusId}, LUN {attached.ControllerLocation}) wasn't found in this VM within {wait.Budget.TotalSeconds:0} s: {missing.Reason}").ConfigureAwait(false);
            default:
                throw new InvalidOperationException();
        }

        // 5. Size, from sysfs (one capacity rescan when smaller and already attached: an expand the guest hasn't seen).
        if (CheckSize(device, attached) is { } sizeProblem)
        {
            return await FailAsync(job, StageExitPoint.SizeMismatch, device, sizeProblem).ConfigureAwait(false);
        }

        // 5b. Disk identity.
        if (CheckIdentity(job, device, attached) is { } identityProblem)
        {
            return await FailAsync(job, StageExitPoint.IdentityRefused, device, identityProblem).ConfigureAwait(false);
        }

        // 6–7. Busy check and format checks on one O_EXCL fd.
        FormatDecision decision;
        IDisposable hold;
        switch ((await inspector.InspectAsync(device.DevicePath, attached.VirtualSizeBytes, job.Capability.FsType, ct).ConfigureAwait(false)).Value)
        {
            case DeviceBusy:
                return await FailAsync(job, StageExitPoint.Busy, device, await BusyReasonAsync(device).ConfigureAwait(false)).ConfigureAwait(false);
            case DeviceInspected inspected:
                hold = inspected;
                decision = FormatRules.Decide(inspected.Inputs);
                break;
            default:
                throw new InvalidOperationException();
        }

        switch (decision.Value)
        {
            case RefuseDevice refused:
                hold.Dispose();
                return await FailAsync(job, NodeStageRules.ExitPointFor(refused.Kind), device, refused.Reason).ConfigureAwait(false);

            case FormatNew format:
                hold.Dispose();
                logger.LogInformation("Volume {VolumeId}: device {Device} is blank; making {FsType}", job.VolumeId, device.DevicePath, format.FsType);
                switch ((await formatter.FormatAsync(device.DevicePath, format.FsType, ct).ConfigureAwait(false)).Value)
                {
                    case FormatRefusedShuttingDown:
                        return await FailAsync(job, StageExitPoint.ShuttingDown, device, "the driver is shutting down; mkfs wasn't started").ConfigureAwait(false);
                    case FormatFailed failed:
                        return await FailAsync(job, StageExitPoint.MkfsFailed, device,
                            $"mkfs.{format.FsType} failed: {failed.Reason} (the volume may need the interrupted-mkfs runbook)").ConfigureAwait(false);
                }

                break;

            case MountExisting:
                hold.Dispose();
                break;
        }

        // Mount with the pinned options plus the allowed StorageClass mount options; then check it in the host's view.
        if ((await mounter.MountAsync(device.DevicePath, job.StagingPath, job.Capability.FsType, job.Flags.Options, ct).ConfigureAwait(false)).Value is MountFailed mountFailed)
        {
            return await FailAsync(job, StageExitPoint.MountFailed, device, $"mounting {device.DevicePath} at {job.StagingPath} failed: {mountFailed.Reason}").ConfigureAwait(false);
        }

        if ((await mounter.ObserveStagingAsync(job.StagingPath, ct).ConfigureAwait(false)).Value is not StagingObservation { Mounted: true } after
            || after.Device != device.Number)
        {
            return await FailAsync(job, StageExitPoint.MountFailed, device,
                $"{device.DevicePath} was mounted at {job.StagingPath}, but the host mount table doesn't show it there (is the kubelet dir mounted with mountPropagation: Bidirectional?)").ConfigureAwait(false);
        }

        logger.LogInformation("Staged volume {VolumeId} at {StagingPath} from {Device} ({FsType})", job.VolumeId, job.StagingPath, device.DevicePath, job.Capability.FsType);
        return CsiStatus.Ok;
    }

    /// <summary>The device the cached handshake places this volume on, if it lists it directly attached here.</summary>
    private DeviceNumber? FastPathDevice(StageJob job)
    {
        if (handshakes.Current is not { StorageId: { } storageId } current
            || !string.Equals(storageId.ToString("D"), job.Volume.StorageId, StringComparison.Ordinal)
            || current.AttachedDisks.FirstOrDefault(d => d.Name == job.Volume.Name) is not { InCheckpointChain: false, ControllerVmbusId: { } vmbus } disk)
        {
            return null;
        }

        return locator.Locate(vmbus, disk.ControllerLocation).Value is BlockDevice device ? device.Number : null;
    }

    private DeviceWaitOptions DeviceWaitFor(TimeSpan elapsed)
    {
        var configured = timings.DeviceWait;
        var left = timings.Budget - elapsed;
        var budget = left < timings.MinimumDeviceWait ? timings.MinimumDeviceWait : left > configured.Budget ? configured.Budget : left;
        var scanAfter = configured.ScanAfter < budget ? configured.ScanAfter : budget / 2;
        return configured with { Budget = budget, ScanAfter = scanAfter };
    }

    private string? CheckSize(BlockDevice device, VolumeAttachedResponse attached)
    {
        var size = locator.ReadSize(device).Value;
        if (size is DeviceSize { Bytes: var bytes } && bytes < attached.VirtualSizeBytes && attached.AlreadyAttached)
        {
            logger.LogInformation(
                "Volume {Device} is {Bytes} bytes, smaller than the volume's {Expected}; rescanning its capacity once", device.DevicePath, bytes, attached.VirtualSizeBytes);
            locator.RescanDevice(device);
            size = locator.ReadSize(device).Value;
        }

        return size switch
        {
            DeviceSize { Bytes: var b } when b == attached.VirtualSizeBytes => null,
            DeviceSize { Bytes: var b } => $"device {device.DevicePath} is {b} bytes, but the volume is {attached.VirtualSizeBytes} bytes: not (or not yet) the attached disk; not using it",
            DeviceUnreadable unreadable => $"the size of {device.DevicePath} can't be read: {unreadable.Reason}",
            _ => "no size result",
        };
    }

    private string? CheckIdentity(StageJob job, BlockDevice device, VolumeAttachedResponse attached)
    {
        if (identityPolicy == DiskIdentityPolicy.Off)
        {
            return null;
        }

        var sources = identityProbe.Read(device);
        var comparison = DiskIdentityRules.Compare(attached.VirtualDiskId, sources, [attached.ControllerVmbusId]);
        switch (DiskIdentityRules.Decide(identityPolicy, comparison).Value)
        {
            case IdentityAccepted { Warning: { } warning }:
                logger.LogWarning("NodeStage {VolumeId} on {Device}: {Warning}", job.VolumeId, device.DevicePath, warning);
                return null;
            case IdentityAccepted:
                if (comparison.Value is IdentityMatched matched)
                {
                    logger.LogInformation(
                        "Volume {VolumeId}: disk identity {DiskId} confirmed on {Device} via {Source} ({Encoding})",
                        job.VolumeId, attached.VirtualDiskId, device.DevicePath, matched.Source, matched.Encoding);
                }

                return null;
            case IdentityRefused refused:
                return refused.Reason;
            default:
                throw new InvalidOperationException();
        }
    }

    private async Task<string> BusyReasonAsync(BlockDevice device)
    {
        // findmnt only for the message (§7 step 6): the O_EXCL open is the check.
        var mounts = (await mounter.MountsOfAsync(device.Number, CancellationToken.None).ConfigureAwait(false)).Value is DeviceMounts { Entries.Count: > 0 } found
            ? $"; mounted at {string.Join(", ", found.Entries.Select(e => e.Target))}"
            : "; not mounted in the host namespace (holders, another namespace, or an LVM/multipath claim?)";
        return $"device {device.DevicePath} is in use{mounts}";
    }

    /// <summary>A failure after a successful attach: the final-code rule, with the best-effort detach where it allows one.</summary>
    private async Task<CsiStatus> FailAsync(StageJob job, StageExitPoint exit, BlockDevice? device, string reason)
    {
        var stagingMounted = (await mounter.ObserveStagingAsync(job.StagingPath, CancellationToken.None).ConfigureAwait(false)).Value is not StagingObservation { Mounted: false };
        var plan = NodeStageRules.Plan(new StageFailedAfterAttach(exit, stagingMounted, reason));
        var detached = false;
        if (plan.AttemptDetach && device is not null)
        {
            detached = await TryDetachAsync(job, device).ConfigureAwait(false);
        }

        var answer = plan.Answer(detached);
        logger.LogWarning(
            "NodeStage {VolumeId} failed at {ExitPoint}: {Reason}; answering {Code}{Detached}",
            job.VolumeId, exit, reason, answer.Code, plan.AttemptDetach ? (detached ? " (detached)" : " (detach failed; the disk stays attached)") : "");
        return answer;
    }

    /// <summary>The unstage teardown, only if nothing mounts or holds the device right now.</summary>
    private async Task<bool> TryDetachAsync(StageJob job, BlockDevice device)
    {
        var stillMounted = (await mounter.ObserveStagingAsync(job.StagingPath, CancellationToken.None).ConfigureAwait(false)).Value is not StagingObservation { Mounted: false };
        if (stillMounted || !inspector.CheckBusy(device.DevicePath).Passed())
        {
            logger.LogWarning("NodeStage {VolumeId}: not detaching: the staging path is mounted or {Device} is busy", job.VolumeId, device.DevicePath);
            return false;
        }

        if (await teardown.FlushAndDeleteAsync(device, CancellationToken.None).ConfigureAwait(false) is { } problem)
        {
            logger.LogWarning("NodeStage {VolumeId}: best-effort detach stopped: {Problem}", job.VolumeId, problem);
            return false;
        }

        var detach = await agent.DetachVolumeAsync(job.Volume.Name, job.Volume.StorageId, CancellationToken.None).ConfigureAwait(false);
        if (!ErrorMapping.TryGetReply(detach, out _, out var failure))
        {
            logger.LogWarning("NodeStage {VolumeId}: best-effort detachVolume failed: {Failure}", job.VolumeId, ErrorMapping.Describe(failure));
            return false;
        }

        return true;
    }

    private static CsiStatus Refuse(PreAttachFailure failure, string reason) =>
        NodeStageRules.Plan(new StageRejectedBeforeAttach(failure, reason)).Answer(detachSucceeded: false);
}
