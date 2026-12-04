using Grpc.Core;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Rules;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Staging;

/// <summary>A NodeExpandVolume request, split out of the protobuf message (never logged whole).</summary>
/// <param name="StagingPath">Optional (kubelet sends it for staged volumes); empty when absent.</param>
public sealed record ExpandRequest(
    string VolumeId, string VolumePath, string StagingPath, long RequiredBytes, long LimitBytes, global::Csi.V1.VolumeCapability? Capability);

/// <summary>The volume's device is now <paramref name="CapacityBytes"/> long and its filesystem fills it.</summary>
public sealed record VolumeExpanded(long CapacityBytes);

public union ExpandOutcome(VolumeExpanded, CsiStatus);

/// <summary>How long NodeExpand waits for the guest to see the grown disk.</summary>
/// <param name="SizeWait">From the first capacity rescan until the device must show the agent's size.</param>
/// <param name="RescanEvery">A capacity rescan this often while waiting.</param>
/// <param name="PollInterval">Time between size reads.</param>
public sealed record ExpandTimings(TimeSpan SizeWait, TimeSpan RescanEvery, TimeSpan PollInterval)
{
    public static ExpandTimings Default { get; } = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(500));
}

/// <summary>
/// NodeExpandVolume (design §5, M2; online and after stage). Validation (every <c>InvalidArgument</c> first, then a
/// malformed ID or a missing <c>volume_path</c> → <c>NotFound</c>, then the size rule) → under the per-volume operation
/// table and flock (key: target size + paths): the mount at <c>volume_path</c> (host view) → <c>getVolume</c> with
/// <c>expectedStorageId</c> (the volume must be attached to this VM directly) → the device at the agent's VMBus ID + LUN
/// must be the mount's device → <c>resizeVolume</c> (grow only; quota and space checked by the agent → <c>OutOfRange</c>)
/// when the agent's size is below the target → SCSI capacity rescan until the device shows the agent's size →
/// <c>xfs_growfs &lt;mount&gt;</c> / <c>resize2fs &lt;dev&gt;</c> through a read-write mount (staging path preferred).
/// Idempotent: a repeat finds the sizes equal and the grow is a no-op. Agent failures map through
/// <see cref="ErrorMapping"/>'s NodeExpand column.
/// </summary>
public sealed class NodeExpander(
    IAgentClient agent,
    IBlockDeviceLocator locator,
    IMounter mounter,
    IFilesystemGrower grower,
    VolumeOperations operations,
    ExpandTimings timings,
    TimeProvider time,
    ILogger<NodeExpander> logger,
    IExpansionRefusals? refusals = null)
{
    public const string Operation = "NodeExpand";

    public async Task<ExpandOutcome> ExpandAsync(ExpandRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.VolumeId))
        {
            return Status(StatusCode.InvalidArgument, "volume_id is missing");
        }

        if (string.IsNullOrEmpty(request.VolumePath))
        {
            return Status(StatusCode.InvalidArgument, "volume_path is missing");
        }

        if (request.StagingPath.Length > 0 && !Path.IsPathRooted(request.StagingPath))
        {
            return Status(StatusCode.InvalidArgument, "staging_target_path is not absolute");
        }

        if (request.Capability is not null && CapabilityRules.Check(request.Capability).Value is UnsupportedCapability unsupported)
        {
            return unsupported.ToStatus();
        }

        if (request.RequiredBytes < 0 || request.LimitBytes < 0)
        {
            return Status(StatusCode.InvalidArgument, "capacity_range has a negative value");
        }

        if (VolumeIds.Parse(request.VolumeId).Value is not ParsedVolumeId volume)
        {
            return Status(StatusCode.NotFound, $"volume {request.VolumeId} isn't a volume this driver could have created");
        }

        if (!Path.IsPathRooted(request.VolumePath) || !Directory.Exists(request.VolumePath))
        {
            return Status(StatusCode.NotFound, $"volume_path {request.VolumePath} doesn't exist");
        }

        long? target;
        switch (NodeExpandRules.ChooseSize(request.RequiredBytes, request.LimitBytes).Value)
        {
            case ExpandTo to:
                target = to.Bytes;
                break;
            case ExpandToDevice:
                target = null;
                break;
            case CsiStatus refused:
                return refused;
            default:
                throw new InvalidOperationException();
        }

        var key = new VolumeOperationKey(Operation, $"{target}|{request.VolumePath}|{request.StagingPath}");
        var result = await operations.RunAsync(request.VolumeId, key, () => RunAsync(volume, request, target), cancellationToken).ConfigureAwait(false);
        return result.Value switch
        {
            ExpandOutcomeBox box => box.Outcome,
            VolumeOperationAborted aborted => Status(StatusCode.Aborted, aborted.Reason),
            _ => throw new InvalidOperationException(),
        };
    }

    /// <summary>The operation table holds reference types; the union is a struct.</summary>
    private sealed record ExpandOutcomeBox(ExpandOutcome Outcome);

    private async Task<ExpandOutcomeBox> RunAsync(ParsedVolumeId volume, ExpandRequest request, long? target)
    {
        var outcome = await ExpandLockedAsync(volume, request, target).ConfigureAwait(false);
        switch (outcome.Value)
        {
            case VolumeExpanded expanded:
                logger.LogInformation("Expanded volume {VolumeId}: {Bytes} bytes", volume.VolumeId, expanded.CapacityBytes);
                break;
            case CsiStatus status:
                logger.LogWarning("NodeExpand {VolumeId} failed: {Code} {Message}", volume.VolumeId, status.Code, status.Message);
                break;
        }

        return new ExpandOutcomeBox(outcome);
    }

    private async Task<ExpandOutcome> ExpandLockedAsync(ParsedVolumeId volume, ExpandRequest request, long? target)
    {
        var ct = CancellationToken.None;

        // The volume as mounted at volume_path (host view).
        MountEntry mounted;
        switch ((await mounter.IsMountPointAsync(request.VolumePath, ct).ConfigureAwait(false)).Value)
        {
            case MountPoint { Top.Device: not null } point:
                mounted = point.Top;
                break;
            case MountPoint or NotAMountPoint:
                return Status(StatusCode.NotFound, $"volume {volume.VolumeId} isn't mounted at {request.VolumePath}");
            case MountTableUnavailable unavailable:
                return Status(StatusCode.Unavailable, $"the host mount table can't be read: {unavailable.Reason}");
            default:
                throw new InvalidOperationException();
        }

        // The agent's fresh view, guarded by the ID's storage ID.
        if (!ErrorMapping.TryGetReply(await agent.GetVolumeAsync(volume.Name, volume.StorageId, ct).ConfigureAwait(false), out var info, out var infoFailure))
        {
            return ErrorMapping.Map(CsiRpc.NodeExpand, infoFailure);
        }

        ExpandPlacement placement;
        switch (NodeExpandRules.CheckPlacement(info).Value)
        {
            case ExpandPlacement ok:
                placement = ok;
                break;
            case CsiStatus refused:
                return refused;
            default:
                throw new InvalidOperationException();
        }

        BlockDevice device;
        switch (locator.Locate(placement.VmbusId, placement.Lun).Value)
        {
            case BlockDevice found when found.Number == mounted.Device:
                device = found;
                break;
            case BlockDevice other:
                return Status(StatusCode.Aborted, $"{request.VolumePath} is mounted from device {mounted.Device}, but the volume is device {other.Number} ({other.DevicePath})");
            case DeviceNotLocated missing:
                return Status(StatusCode.Aborted, $"the volume's disk (VMBus {placement.VmbusId}, LUN {placement.Lun}) can't be found in this VM: {missing.Reason}");
            default:
                throw new InvalidOperationException();
        }

        // Grow the VHDX (grow only; the agent checks the pool's quota and the storage's free space on the increase).
        var size = info.VirtualSizeBytes ?? 0;
        if (target is { } wanted && wanted > size)
        {
            var resized = await agent.ResizeVolumeAsync(volume.Name, wanted, volume.StorageId, ct).ConfigureAwait(false);
            if (!ErrorMapping.TryGetReply(resized, out var reply, out var resizeFailure))
            {
                var mapped = ErrorMapping.Map(CsiRpc.NodeExpand, resizeFailure);
                if (mapped.Code == StatusCode.OutOfRange)
                {
                    mapped = mapped with { Message = NodeExpandRules.QuotaHint(mapped.Message, wanted) };
                }

                // kubelet keeps such a refusal in its own log only: tell the PVC why it stays at its size (best effort, queued).
                if (resizeFailure.Value is AgentError { Code: var code } && ErrorMapping.Classify(code) is FailureClass.QuotaOrSpace or FailureClass.PoolSuspended)
                {
                    refusals?.Refused(volume.VolumeId, volume.Name, ErrorMapping.WireName(code), wanted, mapped.Message);
                }

                return mapped;
            }

            logger.LogInformation(
                "Volume {VolumeId}: the agent grew the VHDX from {From} to {To} bytes (resized: {Resized})", volume.VolumeId, size, reply.SizeBytes, reply.Resized);
            size = reply.SizeBytes;
        }

        // The guest sees a grown SCSI disk only after a capacity rescan.
        if (await WaitForSizeAsync(device, size).ConfigureAwait(false) is { } sizeProblem)
        {
            return Status(StatusCode.Aborted, sizeProblem);
        }

        // Grow the filesystem through a read-write mount of the device (staging preferred: a read-only publish can't).
        List<DeviceMount> mounts;
        switch ((await mounter.MountsOfAsync(device.Number, ct).ConfigureAwait(false)).Value)
        {
            case DeviceMounts found:
                mounts = [.. found.Entries.Select(e => new DeviceMount(e.Target, e.Options))];
                break;
            case MountTableUnavailable unavailable:
                return Status(StatusCode.Unavailable, $"the host mount table can't be read: {unavailable.Reason}");
            default:
                throw new InvalidOperationException();
        }

        var preferred = new[] { request.StagingPath, request.VolumePath }.Where(p => p.Length > 0).Select(HostPaths.Resolve).ToList();
        DeviceMount through;
        switch (NodeExpandRules.ChooseMount(mounts, preferred).Value)
        {
            case GrowThrough ok:
                through = ok.Mount;
                break;
            case CsiStatus refused:
                return refused;
            default:
                throw new InvalidOperationException();
        }

        var fsType = mounted.FsType;
        if ((await grower.GrowAsync(fsType, device.DevicePath, through.Target, ct).ConfigureAwait(false)).Value is GrowFailed failed)
        {
            return Status(StatusCode.Internal, $"growing the {fsType} filesystem on {device.DevicePath} failed: {failed.Reason}");
        }

        return new VolumeExpanded(size);
    }

    /// <summary>Null once sysfs shows at least <paramref name="expected"/> bytes; rescans the capacity while it doesn't.</summary>
    private async Task<string?> WaitForSizeAsync(BlockDevice device, long expected)
    {
        var start = time.GetTimestamp();
        var lastRescan = TimeSpan.MinValue;
        while (true)
        {
            var size = locator.ReadSize(device).Value;
            if (size is DeviceSize { Bytes: var bytes } && bytes >= expected)
            {
                return null;
            }

            // Never give up before the first capacity rescan, even if a stall carried this look past SizeWait.
            var elapsed = time.GetElapsedTime(start);
            if (elapsed >= timings.SizeWait && lastRescan != TimeSpan.MinValue)
            {
                return size switch
                {
                    DeviceSize { Bytes: var b } => $"{device.DevicePath} still shows {b} bytes {timings.SizeWait.TotalSeconds:0} s after a capacity rescan; the volume is {expected} bytes (kubelet retries)",
                    DeviceUnreadable unreadable => $"the size of {device.DevicePath} can't be read: {unreadable.Reason}",
                    _ => "no size result",
                };
            }

            if (lastRescan == TimeSpan.MinValue || elapsed - lastRescan >= timings.RescanEvery)
            {
                if (lastRescan == TimeSpan.MinValue)
                {
                    logger.LogInformation("Volume device {Device} is smaller than {Expected} bytes; rescanning its capacity", device.DevicePath, expected);
                }

                lastRescan = elapsed;
                if (locator.RescanDevice(device).Value is RescanFailed rescanFailed)
                {
                    return $"the capacity rescan of {device.DevicePath} failed: {rescanFailed.Reason}";
                }

                continue;
            }

            await Task.Delay(timings.PollInterval, time).ConfigureAwait(false);
        }
    }

    private static CsiStatus Status(StatusCode code, string message) => new(code, message);
}

/// <summary>Told when the agent refuses to grow a volume for a reason a human must clear (a pool limit or suspension).</summary>
public interface IExpansionRefusals
{
    /// <param name="volumeId">The CSI volume ID (dedup key with <paramref name="agentCode"/>).</param>
    /// <param name="persistentVolume">The PV's name (the volume ID's name part); the event goes to its PVC.</param>
    void Refused(string volumeId, string persistentVolume, string agentCode, long targetBytes, string message);
}

/// <summary>
/// <see cref="IExpansionRefusals"/> as a Warning <c>ExpansionRefused</c> event on the volume's PVC (design §12): queued
/// through <see cref="NodeEvents"/>, so the RPC never waits for the API server, and throttled per volume and agent code
/// (kubelet retries a refused expansion with back-off; one event per <see cref="NodeEventOptions.Throttle"/>).
/// </summary>
public sealed class ExpansionRefusalEvents(NodeEvents events) : IExpansionRefusals
{
    public void Refused(string volumeId, string persistentVolume, string agentCode, long targetBytes, string message) =>
        events.Report(NodeEventReasons.ExpansionRefused, $"{volumeId}|{agentCode}",
            $"HyperVolume: growing this volume to {targetBytes} bytes was refused; it keeps its current size and kubelet retries. {message}",
            persistentVolume);
}
