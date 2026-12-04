namespace HyperVolume.Csi.Rules;

/// <summary>What the orphan check knows about one volume the agent says is attached to this VM.</summary>
/// <param name="DeviceMounted">Its guest device is mounted somewhere in the host namespace; null = can't tell.</param>
/// <param name="LockHeld">Its per-volume flock is held, or an operation on it runs in this process (a stage in flight).</param>
/// <param name="InVolumesInUse">The Node's <c>status.volumesInUse</c> lists it (kubelet still tracks it); null = can't tell.</param>
public sealed record OrphanFacts(bool? DeviceMounted, bool LockHeld, bool? InVolumesInUse);

/// <summary>
/// Design §7 "forgotten uncertain stages" / §12 orphan report: a volume attached to this VM per the agent, with no
/// staging mount (its device isn't mounted anywhere), no held flock, and absent from the Node's
/// <c>status.volumesInUse</c>. Report only (owner decision): never an automatic unstage. Anything unknown is not an
/// orphan: the report must not cry wolf.
/// </summary>
public static class OrphanRules
{
    /// <summary>kubelet's unique volume name for a CSI volume, as it appears in <c>status.volumesInUse</c>.</summary>
    public static string VolumesInUseName(string driverName, string volumeId) => $"kubernetes.io/csi/{driverName}^{volumeId}";

    public static bool IsOrphan(OrphanFacts facts) =>
        facts is { DeviceMounted: false, LockHeld: false, InVolumesInUse: false };
}
