using Grpc.Core;
using HyperVolume.Csi.Agent;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Rules;

/// <summary>A block device's <c>major:minor</c>.</summary>
public readonly record struct DeviceNumber(uint Major, uint Minor)
{
    public override string ToString() => $"{Major}:{Minor}";
}

/// <summary>The staging path as observed before anything was unmounted.</summary>
/// <param name="Device">The mounted device, when mounted and known.</param>
public sealed record StagingObservation(bool Mounted, DeviceNumber? Device = null)
{
    public static StagingObservation NotMounted { get; } = new(false);
}

/// <summary>The guest device for the agent's VMBus ID + LUN was found.</summary>
public sealed record DeviceFound(DeviceNumber Device);

/// <summary>No guest device for the agent's VMBus ID + LUN.</summary>
public sealed record DeviceNotFound;

public union DeviceLocation(DeviceFound, DeviceNotFound);

public enum UnstageObservation
{
    /// <summary>Call <c>getVolume</c> (with <c>expectedStorageId</c>) and record it in <see cref="UnstageFacts.Volume"/>.</summary>
    GetVolume,

    /// <summary>Is the staging path mounted, and on which device? → <see cref="UnstageFacts.Staging"/>.</summary>
    StagingMount,

    /// <summary>Locate the device from <c>getVolume</c>'s VMBus ID + LUN → <see cref="UnstageFacts.WithLocation"/>.</summary>
    LocateDevice,

    /// <summary><c>open(O_RDONLY|O_EXCL)</c> → <see cref="UnstageFacts.BusyCheckPassed"/>.</summary>
    BusyCheck,
}

public enum UnstageAction
{
    /// <summary>Unmount the staging path.</summary>
    UnmountStaging,

    /// <summary>Targeted rescan (<c>echo "0 0 &lt;lun&gt;" &gt; /sys/class/scsi_host/hostN/scan</c>).</summary>
    Rescan,

    /// <summary><c>blockdev --flushbufs</c>, re-check the <c>N:0:0:&lt;lun&gt;</c> device's major:minor, write <c>delete</c>.</summary>
    FlushAndDeleteDevice,

    /// <summary><c>detachVolume</c> (with <c>expectedStorageId</c>) → <see cref="UnstageFacts.Detach"/>.</summary>
    Detach,
}

public sealed record UnstageObserve(UnstageObservation What);

public sealed record UnstagePerform(UnstageAction Action);

public sealed record UnstageFinish(CsiStatus Status);

/// <summary>NodeUnstage's next step: look at something, do something, or answer.</summary>
public union UnstageStep(UnstageObserve, UnstagePerform, UnstageFinish);

/// <summary>An action failed (unmount, rescan write, flush or <c>device/delete</c>).</summary>
public sealed record UnstageActionFailure(UnstageAction Action, string Reason);

/// <summary>
/// What NodeUnstage knows so far. Starts with <see cref="IdMalformed"/> only; the caller records each observation and
/// each completed action, then asks <see cref="NodeUnstageRules.Next"/> again.
/// </summary>
public sealed record UnstageFacts
{
    public bool IdMalformed { get; init; }

    public AgentResult<VolumeInfoResponse>? Volume { get; init; }

    public StagingObservation? Staging { get; init; }

    public bool StagingUnmounted { get; init; }

    public DeviceLocation? Located { get; init; }

    public bool Rescanned { get; init; }

    public DeviceLocation? LocatedAfterRescan { get; init; }

    public bool? BusyCheckPassed { get; init; }

    public bool DeviceDeleted { get; init; }

    public AgentResult<VolumeDetachedResponse>? Detach { get; init; }

    public UnstageActionFailure? ActionFailed { get; init; }

    /// <summary>Records a device lookup: the first one, or the one after the rescan.</summary>
    public UnstageFacts WithLocation(DeviceLocation location) =>
        Rescanned ? this with { LocatedAfterRescan = location } : this with { Located = location };
}

/// <summary>What <c>getVolume</c> says about the caller (this VM).</summary>
public enum VolumePlacement
{
    /// <summary>Attached to this VM directly, with VMBus ID and LUN.</summary>
    AttachedDirectly,

    /// <summary>Attached to this VM through a checkpoint <c>.avhdx</c>.</summary>
    AttachedThroughChain,

    /// <summary>Attached to this VM, but the agent couldn't resolve the controller's VMBus ID or the LUN.</summary>
    AttachedUnplaced,

    /// <summary>Not attached to this VM (maybe to another).</summary>
    NotAttached,

    /// <summary><c>notFound</c>: no such volume, so not attached to this VM.</summary>
    NotFound,

    /// <summary>Anything else: an error, a timeout, <c>notReady</c>, <c>storageIdMismatch</c>, …</summary>
    Failed,
}

/// <summary>
/// Design §7, NodeUnstage steps 1–6, as a step function:
/// 1. malformed ID → unmount staging if mounted, OK;
/// 2. <c>getVolume</c>; any non-positive result → the §11 error before touching anything;
/// 3. unmount staging if mounted (its device recorded first, as a cross-check only);
/// 4. attached through a checkpoint chain → <c>inCheckpointChain</c>, device untouched;
/// 5. attached directly → locate (one targeted rescan if missing; still missing → Aborted), staging/located device
///    mismatch → Aborted, busy → Aborted, else flush + <c>device/delete</c>; not attached / <c>notFound</c> → step 6;
/// 6. <c>detachVolume</c>: success → OK; failure → §11.
/// </summary>
public static class NodeUnstageRules
{
    public static VolumePlacement Classify(AgentResult<VolumeInfoResponse> result)
    {
        if (!ErrorMapping.TryGetReply(result, out var info, out var failure))
        {
            return ErrorMapping.Classify(failure) == FailureClass.NotFound ? VolumePlacement.NotFound : VolumePlacement.Failed;
        }

        return info switch
        {
            { AttachedToCaller: false } => VolumePlacement.NotAttached,
            { AttachedThroughChain: true } => VolumePlacement.AttachedThroughChain,
            { ControllerVmbusId: null } or { ControllerLocation: null } => VolumePlacement.AttachedUnplaced,
            _ => VolumePlacement.AttachedDirectly,
        };
    }

    public static UnstageStep Next(UnstageFacts facts)
    {
        if (facts.ActionFailed is { } failed)
        {
            var code = failed.Action == UnstageAction.UnmountStaging ? StatusCode.Internal : StatusCode.Aborted;
            return Finish(code, failed.Reason);
        }

        // 1. Malformed: the agent never accepted such a name, so nothing was attached. Teardown never fails on it.
        if (facts.IdMalformed)
        {
            return StagingStep(facts) ?? new UnstageFinish(CsiStatus.Ok);
        }

        // 2. getVolume first; a failure is answered before anything else is touched.
        if (facts.Volume is not { } volume)
        {
            return Observe(UnstageObservation.GetVolume);
        }

        var placement = Classify(volume);
        if (placement == VolumePlacement.Failed)
        {
            ErrorMapping.TryGetReply(volume, out _, out var failure);
            var status = ErrorMapping.Map(CsiRpc.NodeUnstage, failure);
            return new UnstageFinish(status.IsOk ? new CsiStatus(StatusCode.Aborted, ErrorMapping.Describe(failure)) : status);
        }

        // 3. Unmount staging (after noting its device).
        if (StagingStep(facts) is { } staging)
        {
            return staging;
        }

        switch (placement)
        {
            // 4. Through a checkpoint chain: detach would refuse; leave the guest device alone.
            case VolumePlacement.AttachedThroughChain:
                return Finish(
                    StatusCode.FailedPrecondition,
                    "agent: inCheckpointChain: the volume is attached to this VM through a checkpoint; it stays attached until the checkpoint is merged or deleted");

            case VolumePlacement.AttachedUnplaced:
                return Finish(StatusCode.Aborted, "the agent couldn't say where the volume is attached (no VMBus ID or LUN); not detaching blindly");

            // 5. Attached directly: find it, check it, delete the guest device.
            case VolumePlacement.AttachedDirectly:
                if (DeviceStep(facts) is { } deviceStep)
                {
                    return deviceStep;
                }

                break;
        }

        // 6. Detach.
        if (facts.Detach is not { } detach)
        {
            return Perform(UnstageAction.Detach);
        }

        return ErrorMapping.TryGetReply(detach, out _, out var detachFailure)
            ? new UnstageFinish(CsiStatus.Ok)
            : new UnstageFinish(ErrorMapping.Map(CsiRpc.NodeUnstage, detachFailure));
    }

    private static UnstageStep? StagingStep(UnstageFacts facts)
    {
        if (facts.Staging is null)
        {
            return Observe(UnstageObservation.StagingMount);
        }

        return facts.Staging.Mounted && !facts.StagingUnmounted ? Perform(UnstageAction.UnmountStaging) : (UnstageStep?)null;
    }

    private static UnstageStep? DeviceStep(UnstageFacts facts)
    {
        if (facts.Located is not { } first)
        {
            return Observe(UnstageObservation.LocateDevice);
        }

        var location = first;
        if (first.Value is DeviceNotFound)
        {
            // Recovers a retry after an earlier attempt deleted the guest device and then failed to detach.
            if (!facts.Rescanned)
            {
                return Perform(UnstageAction.Rescan);
            }

            if (facts.LocatedAfterRescan is not { } second)
            {
                return Observe(UnstageObservation.LocateDevice);
            }

            location = second;
        }

        if (location.Value is not DeviceFound found)
        {
            return Finish(StatusCode.Aborted, "the volume is attached to this VM but its device can't be found, even after a rescan; not detaching blindly");
        }

        if (facts.Staging?.Device is { } stagingDevice && stagingDevice != found.Device)
        {
            return Finish(
                StatusCode.Aborted,
                $"the staging path was mounted from device {stagingDevice}, but the volume is device {found.Device}");
        }

        if (facts.BusyCheckPassed is not { } busyCheckPassed)
        {
            return Observe(UnstageObservation.BusyCheck);
        }

        if (!busyCheckPassed)
        {
            return Finish(StatusCode.Aborted, $"device {found.Device} is still in use (mounted somewhere or held); not detaching");
        }

        return facts.DeviceDeleted ? (UnstageStep?)null : Perform(UnstageAction.FlushAndDeleteDevice);
    }

    private static UnstageStep Observe(UnstageObservation what) => new UnstageObserve(what);

    private static UnstageStep Perform(UnstageAction action) => new UnstagePerform(action);

    private static UnstageStep Finish(StatusCode code, string message) => new UnstageFinish(new CsiStatus(code, message));
}
