using System.Collections.Frozen;
using Grpc.Core;

namespace HyperVolume.Csi.Rules;

/// <summary>NodeStage refused before <c>attachVolume</c> was sent: nothing can be attached because of this call.</summary>
public enum PreAttachFailure
{
    /// <summary>§5: <c>NotFound</c> (the agent never accepted such a name).</summary>
    MalformedVolumeId,

    /// <summary>Volume ID, staging path or capability missing: <c>InvalidArgument</c>.</summary>
    MissingField,

    /// <summary><see cref="CapabilityRules"/> refused the capability: <c>InvalidArgument</c>.</summary>
    UnsupportedCapability,

    /// <summary>Another operation holds the volume's lock (flock or the in-process operation table): <c>Aborted</c>.</summary>
    VolumeBusy,

    /// <summary>The host mount table (<c>findmnt --task 1</c>) couldn't be read, so the staging path can't be looked at: <c>Unavailable</c>.</summary>
    MountTableUnavailable,

    /// <summary>
    /// The staging path isn't under the driver's <c>--kubelet-dir</c> (<see cref="KubeletPathRules"/>: the DaemonSet's
    /// kubeletDir doesn't match kubelet's root directory): <c>FailedPrecondition</c>, before anything is attached.
    /// </summary>
    KubeletDirMismatch,
}

/// <summary>Where NodeStage stopped after <c>attachVolume</c> succeeded (<c>alreadyAttached</c> true or false).</summary>
public enum StageExitPoint
{
    /// <summary>Step 3: the staging path was mounted, and its device isn't the one the attach reply places.</summary>
    StagingMountMismatch,

    /// <summary>Step 4: the guest device wasn't found (VMBus ID + LUN, after polling and one scan).</summary>
    LookupFailed,

    /// <summary>Step 5: the device size isn't <c>virtualSizeBytes</c> (after one rescan when <c>alreadyAttached</c>).</summary>
    SizeMismatch,

    /// <summary>
    /// Step 5b: the disk identity check refused (<see cref="DiskIdentityRules"/>: a positive mismatch, or with
    /// <c>--disk-identity strict</c> no identity to compare). Possibly not our disk: never detach.
    /// </summary>
    IdentityRefused,

    /// <summary>Step 6: <c>open(O_RDONLY|O_EXCL)</c> failed: mounted somewhere or held.</summary>
    Busy,

    /// <summary>Format checks: the device couldn't be read (<see cref="FormatRefusal.DeviceUnreadable"/>).</summary>
    DeviceUnreadable,

    /// <summary><see cref="FormatRefusal.BlkidFailed"/>.</summary>
    BlkidFailed,

    /// <summary><see cref="FormatRefusal.WipefsFailed"/>.</summary>
    WipefsFailed,

    /// <summary><see cref="FormatRefusal.UnknownData"/>: not blank, not ours (interrupted mkfs, partition table, …).</summary>
    UnknownData,

    /// <summary><see cref="FormatRefusal.WrongFsType"/>.</summary>
    WrongFsType,

    /// <summary><see cref="FormatRefusal.ShuttingDown"/>: blank, but SIGTERM came first.</summary>
    ShuttingDown,

    /// <summary>mkfs failed.</summary>
    MkfsFailed,

    /// <summary>The mount failed.</summary>
    MountFailed,
}

/// <summary>NodeStage stopped before sending <c>attachVolume</c>.</summary>
public sealed record StageRejectedBeforeAttach(PreAttachFailure Failure, string Reason);

/// <summary><c>attachVolume</c> didn't return a placement.</summary>
public sealed record StageAttachFailed(AgentFailure Failure);

/// <summary>
/// NodeStage failed after a successful <c>attachVolume</c>.
/// </summary>
/// <param name="StagingMounted">Whether the staging path is mounted now (re-checked before any detach).</param>
public sealed record StageFailedAfterAttach(StageExitPoint ExitPoint, bool StagingMounted, string Reason);

public union StageFailure(StageRejectedBeforeAttach, StageAttachFailed, StageFailedAfterAttach);

/// <summary>
/// What a failed NodeStage does: whether to try the best-effort detach (unstage teardown: flush, <c>device/delete</c>,
/// <c>detachVolume</c>) first, and what to answer depending on whether it succeeded.
/// </summary>
public sealed record StageFailurePlan(bool AttemptDetach, CsiStatus IfDetached, CsiStatus Otherwise)
{
    public CsiStatus Answer(bool detachSucceeded) => AttemptDetach && detachSucceeded ? IfDetached : Otherwise;
}

/// <summary>
/// Design §7's final-code rule. kubelet treats a final code as "not staged" and then never calls NodeUnstage, so:
/// final codes only for pre-attach validation, for the attach answers <c>notFound</c> / <c>volumeInUse</c> (and
/// <c>noFreeSlot</c>, which is <c>ResourceExhausted</c>: non-final anyway), or after a <c>detachVolume</c> succeeded in
/// this same call. Everything else is <c>Aborted</c> / <c>Unavailable</c> / <c>DeadlineExceeded</c>. A best-effort detach
/// only when the device was located, the busy check passed and nothing is mounted.
/// </summary>
public static class NodeStageRules
{
    /// <summary>After-attach exit points: (device located and busy check passed, so a detach may be tried; the code it allows).</summary>
    private static readonly FrozenDictionary<StageExitPoint, (bool MayDetach, StatusCode IfDetached)> AfterAttach =
        new Dictionary<StageExitPoint, (bool, StatusCode)>
        {
            //                                     detach?  code after a successful detach
            [StageExitPoint.StagingMountMismatch] = (false, StatusCode.Aborted),            // something is mounted
            [StageExitPoint.LookupFailed] =         (false, StatusCode.Aborted),            // never a blind detach
            [StageExitPoint.SizeMismatch] =         (false, StatusCode.Aborted),            // §7: never detach on a size mismatch
            [StageExitPoint.IdentityRefused] =      (false, StatusCode.Aborted),            // maybe not our disk: never detach
            [StageExitPoint.Busy] =                 (false, StatusCode.Aborted),            // busy check failed
            [StageExitPoint.DeviceUnreadable] =     (false, StatusCode.Aborted),            // likely transient: retry as is
            [StageExitPoint.BlkidFailed] =          (false, StatusCode.Aborted),            // §7: any other blkid result → Aborted
            [StageExitPoint.WipefsFailed] =         (false, StatusCode.Aborted),            // likely transient
            [StageExitPoint.UnknownData] =          (true, StatusCode.FailedPrecondition),  // needs the runbook
            [StageExitPoint.WrongFsType] =          (true, StatusCode.FailedPrecondition),  // §7: FailedPrecondition on detach success
            [StageExitPoint.ShuttingDown] =         (false, StatusCode.Aborted),            // §7: just Aborted; the next pod retries
            [StageExitPoint.MkfsFailed] =           (true, StatusCode.Internal),
            [StageExitPoint.MountFailed] =          (true, StatusCode.Internal),
        }.ToFrozenDictionary();

    public static StageFailurePlan Plan(StageFailure failure)
    {
        switch (failure.Value)
        {
            case StageRejectedBeforeAttach rejected:
                return Fixed(new CsiStatus(CodeFor(rejected.Failure), rejected.Reason));

            case StageAttachFailed attachFailed:
            {
                var status = ErrorMapping.Map(CsiRpc.NodeStage, attachFailed.Failure);
                var positive = ErrorMapping.Classify(attachFailed.Failure) is FailureClass.NotFound or FailureClass.VolumeInUse
                    or FailureClass.NoFreeSlot;
                if (status.IsOk || (CsiStatus.IsFinalInKubelet(status.Code) && !positive))
                {
                    // Guard: the table never does this, but no attach answer other than the positive ones may be final.
                    status = new CsiStatus(StatusCode.Aborted, ErrorMapping.Describe(attachFailed.Failure));
                }

                return Fixed(status);
            }

            case StageFailedAfterAttach after:
            {
                var (mayDetach, ifDetached) = AfterAttach[after.ExitPoint];
                var otherwise = new CsiStatus(StatusCode.Aborted, after.Reason);
                return mayDetach && !after.StagingMounted
                    ? new StageFailurePlan(true, new CsiStatus(ifDetached, after.Reason + " (the volume was detached)"), otherwise)
                    : Fixed(otherwise);
            }

            default:
                throw new InvalidOperationException("A stage failure with no value.");
        }
    }

    /// <summary>The exit point for a refused format decision.</summary>
    public static StageExitPoint ExitPointFor(FormatRefusal refusal) => refusal switch
    {
        FormatRefusal.DeviceUnreadable => StageExitPoint.DeviceUnreadable,
        FormatRefusal.SizeMismatch => StageExitPoint.SizeMismatch,
        FormatRefusal.WrongFsType => StageExitPoint.WrongFsType,
        FormatRefusal.UnknownData => StageExitPoint.UnknownData,
        FormatRefusal.BlkidFailed => StageExitPoint.BlkidFailed,
        FormatRefusal.WipefsFailed => StageExitPoint.WipefsFailed,
        FormatRefusal.ShuttingDown => StageExitPoint.ShuttingDown,
        _ => throw new ArgumentOutOfRangeException(nameof(refusal), refusal, null),
    };

    private static StatusCode CodeFor(PreAttachFailure failure) => failure switch
    {
        PreAttachFailure.MalformedVolumeId => StatusCode.NotFound,
        PreAttachFailure.MissingField => StatusCode.InvalidArgument,
        PreAttachFailure.UnsupportedCapability => StatusCode.InvalidArgument,
        PreAttachFailure.VolumeBusy => StatusCode.Aborted,
        PreAttachFailure.MountTableUnavailable => StatusCode.Unavailable,
        PreAttachFailure.KubeletDirMismatch => StatusCode.FailedPrecondition,
        _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null),
    };

    private static StageFailurePlan Fixed(CsiStatus status) => new(false, status, status);
}
