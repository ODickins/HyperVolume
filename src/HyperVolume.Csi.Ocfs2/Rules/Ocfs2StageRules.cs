using System.Collections.Frozen;
using Grpc.Core;
using HyperVolume.Csi.Rules;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.Rules;

/// <summary>The volume is formatted: mount it (never format).</summary>
public sealed record MountFormatted(string? FsUuid);

/// <summary>Not formatted and the claim is ours: the blank checks, then format under it.</summary>
public sealed record FormatUnderClaim(SharedFormatClaim Claim)
{
    public long Generation => Claim.Generation;
}

/// <summary>Not formatted and another VM's claim (or none returned): <c>Aborted</c>, kubelet retries.</summary>
public sealed record ClaimNotOurs(string Reason);

public union ClaimDecision(MountFormatted, FormatUnderClaim, ClaimNotOurs);

/// <summary>Blank device: <c>mkfs</c> under the claim.</summary>
public sealed record FormatBlank;

/// <summary>An OCFS2 signature from our own claim (current, or the immediately previous one): <c>wipefs -a</c>, then mkfs.</summary>
public sealed record WipeOwnAndFormat(string Reason);

/// <summary>A signature or data that isn't ours: <c>abandon</c> the claim and refuse (runbook).</summary>
public sealed record AbandonForeign(string Reason, StageExit Exit);

/// <summary>Couldn't tell (unreadable, a tool failed, shutting down): <c>Aborted</c>, the claim kept.</summary>
public sealed record RetryLater(string Reason, StageExit Exit);

public union SignatureDecision(FormatBlank, WipeOwnAndFormat, AbandonForeign, RetryLater);

/// <summary>Where a NodeStage of an OCFS2 volume failed after a successful attach (plan 07 D12).</summary>
public enum StageExit
{
    StagingMountMismatch,
    LookupFailed,
    DeviceShort,
    IdentityRefused,
    FsUuidMismatch,
    Busy,
    DeviceUnreadable,
    ClaimNotOurs,
    ForeignData,
    ShuttingDown,
    MkfsFailed,
    FlushFailed,
    ClaimLost,
    MountFailed,
    SlotsExhausted,
    PostMountShort,
}

/// <summary>
/// NodeStage's decisions for OCFS2 volumes (plan 07 D7, D12), pure and table-tested:
/// <list type="bullet">
/// <item><see cref="Claim"/>: <c>formatted:true</c> → mount; else our claim → format; else <c>Aborted</c>. A volume is
/// never mounted while <c>formatted:false</c> (never the <c>MountExisting</c> outcome under a claim).</item>
/// <item><see cref="Signature"/>: blank → mkfs; an OCFS2 signature whose UUID is our current claim's or the previous
/// claim's → wipe and mkfs (only after the O_EXCL blank-check open: no other process holds the device); every other
/// signature or data → abandon + refuse; can't tell → <c>Aborted</c>.</item>
/// <item><see cref="Plan"/>: the final-code rule after attach: only foreign data, a failed mkfs, a failed mount and slot
/// exhaustion try the best-effort detach (never while staging is mounted); everything else is <c>Aborted</c>.</item>
/// </list>
/// </summary>
public static class Ocfs2StageRules
{
    private static readonly FrozenDictionary<StageExit, (bool MayDetach, StatusCode IfDetached)> AfterAttach =
        new Dictionary<StageExit, (bool, StatusCode)>
        {
            //                                detach?  code after a successful detach
            [StageExit.StagingMountMismatch] = (false, StatusCode.Aborted),
            [StageExit.LookupFailed] =         (false, StatusCode.Aborted),             // never a blind detach
            [StageExit.DeviceShort] =          (false, StatusCode.Aborted),             // a node attached before an expand: retry
            [StageExit.IdentityRefused] =      (false, StatusCode.Aborted),             // maybe not our disk
            [StageExit.FsUuidMismatch] =       (false, StatusCode.Aborted),             // maybe not our disk
            [StageExit.Busy] =                 (false, StatusCode.Aborted),
            [StageExit.DeviceUnreadable] =     (false, StatusCode.Aborted),
            [StageExit.ClaimNotOurs] =         (false, StatusCode.Aborted),             // another node formats it: retry
            [StageExit.ForeignData] =          (true, StatusCode.FailedPrecondition),   // needs the runbook (claim abandoned)
            [StageExit.ShuttingDown] =         (false, StatusCode.Aborted),
            [StageExit.MkfsFailed] =           (true, StatusCode.Internal),
            [StageExit.FlushFailed] =          (false, StatusCode.Aborted),             // the claim expires; recovery wipes our own UUID
            [StageExit.ClaimLost] =            (false, StatusCode.Aborted),
            [StageExit.MountFailed] =          (true, StatusCode.Internal),
            [StageExit.SlotsExhausted] =       (true, StatusCode.FailedPrecondition),   // "all N node slots … are in use"
            [StageExit.PostMountShort] =       (false, StatusCode.Aborted),             // unmounted again; retry after the expand
        }.ToFrozenDictionary();

    public static ClaimDecision Claim(SharedVolumeAttachedResponse attached)
    {
        if (attached.Formatted)
        {
            return new MountFormatted(attached.FsUuid);
        }

        return attached.Claim switch
        {
            { Ours: true } claim => new FormatUnderClaim(claim),
            { } claim => new ClaimNotOurs($"another node holds the first-format claim (generation {claim.Generation}, until {claim.ExpiresUtc:u}); retrying"),
            null => new ClaimNotOurs("the volume isn't formatted and the agent returned no claim; retrying"),
        };
    }

    /// <param name="decision">FormatRules over the O_EXCL inspection, with fs type ocfs2.</param>
    /// <param name="foundUuid">blkid's UUID when it found an OCFS2 signature.</param>
    /// <param name="currentClaimUuid">This claim's UUID (the recorded one, else the one it will record).</param>
    /// <param name="previousClaimUuid">The agent's <c>previousUuid</c> (only when the previous claim expired or was abandoned after a failed mkfs).</param>
    public static SignatureDecision Signature(FormatDecision decision, string? foundUuid, string currentClaimUuid, string? previousClaimUuid) => decision.Value switch
    {
        FormatNew => new FormatBlank(),
        MountExisting when ClaimUuids.Same(foundUuid, currentClaimUuid) =>
            new WipeOwnAndFormat($"an OCFS2 signature with this claim's own UUID {foundUuid} (an interrupted or unreported mkfs): wiping and formatting again"),
        MountExisting when previousClaimUuid is not null && ClaimUuids.Same(foundUuid, previousClaimUuid) =>
            new WipeOwnAndFormat($"an OCFS2 signature with the previous claim's UUID {foundUuid} (that claim expired or was abandoned after a failed mkfs): wiping and formatting again"),
        MountExisting => new AbandonForeign(
            $"the unformatted volume holds an OCFS2 filesystem (UUID {foundUuid ?? "?"}) that no claim of this volume made: claim abandoned; see the runbook (§OCFS2, half-made format)", StageExit.ForeignData),
        RefuseDevice { Kind: FormatRefusal.UnknownData or FormatRefusal.WrongFsType } refused =>
            new AbandonForeign($"{refused.Reason}: claim abandoned; see the runbook (§OCFS2, half-made format)", StageExit.ForeignData),
        RefuseDevice { Kind: FormatRefusal.ShuttingDown } refused => new RetryLater(refused.Reason, StageExit.ShuttingDown),
        RefuseDevice refused => new RetryLater(refused.Reason, StageExit.DeviceUnreadable),
        _ => new RetryLater("no decision", StageExit.DeviceUnreadable),
    };

    public static StageFailurePlan Plan(StageExit exit, bool stagingMounted, string reason)
    {
        var (mayDetach, ifDetached) = AfterAttach[exit];
        var aborted = new CsiStatus(StatusCode.Aborted, reason);
        return mayDetach && !stagingMounted
            ? new StageFailurePlan(true, new CsiStatus(ifDetached, reason), aborted)
            : new StageFailurePlan(false, aborted, aborted);
    }

    /// <summary>The message for slot exhaustion (plan 07 D12).</summary>
    public static string SlotsExhaustedMessage(int slots) =>
        $"all {slots} node slots of the OCFS2 volume are in use: no more nodes can mount it (create the volume with a larger {Ocfs2Driver.SlotsParameter})";
}
