namespace HyperVolume.Csi.Rules;

/// <summary>What the orphan check knows about one volume the agent says is attached to this VM.</summary>
/// <param name="DeviceMounted">Its guest device is mounted somewhere in the host namespace; null = can't tell.</param>
/// <param name="LockHeld">Its per-volume flock is held, or an operation on it runs in this process (a stage in flight).</param>
/// <param name="StillAttached">
/// A handshake taken <b>after</b> the mount and lock were looked at still lists it as attached to this VM; null = no such
/// handshake yet. The cached handshake can be up to 30 s old: a volume unstaged and detached since then is no longer
/// mounted or locked, yet still listed (a false orphan on a real cluster, 2026-12-16).
/// </param>
public sealed record OrphanFacts(bool? DeviceMounted, bool LockHeld, bool? StillAttached);

/// <summary>
/// Design §7 "forgotten uncertain stages" / §12 orphan report: a volume attached to this VM per the agent, with no
/// staging mount (its device isn't mounted anywhere) and no held flock, confirmed still attached by a handshake taken
/// after those were looked at. Report only (owner decision): never an automatic unstage. Anything unknown is not an
/// orphan: the report must not cry wolf.
/// </summary>
/// <remarks>
/// The Node's <c>status.volumesInUse</c> isn't used: kubelet lists only attachable volumes there, and this driver's
/// CSIDriver has <c>attachRequired: false</c>, so it is always empty (seen on MicroK8s 1.37, 2026-12-16).
/// </remarks>
public static class OrphanRules
{
    /// <summary>Worth confirming with a fresh handshake: not mounted and not locked.</summary>
    public static bool IsCandidate(OrphanFacts facts) =>
        facts is { DeviceMounted: false, LockHeld: false };

    public static bool IsOrphan(OrphanFacts facts) =>
        facts is { DeviceMounted: false, LockHeld: false, StillAttached: true };
}
