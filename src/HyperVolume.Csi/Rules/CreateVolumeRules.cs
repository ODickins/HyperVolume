using Csi.V1;
using Grpc.Core;

namespace HyperVolume.Csi.Rules;

/// <summary>Create the volume on this node's storage (the only place distributed provisioning can create it).</summary>
public sealed record CreateLocally;

/// <summary>
/// The accessibility requirement names only other storage: <c>ResourceExhausted</c> (design §5, owner decision): the
/// provisioner treats it as "this node can't provision it" and reschedules the pod, unlike a final
/// <c>FailedPrecondition</c>. Quota and space stay <c>OutOfRange</c> (final, no reschedule).
/// </summary>
public sealed record TopologyRefused(string Reason)
{
    public CsiStatus ToStatus() => new(StatusCode.ResourceExhausted, Reason);
}

public union TopologyDecision(CreateLocally, TopologyRefused);

/// <summary>The size to send to the agent: a whole number of MiB, within the request's range.</summary>
public sealed record ChosenSize(long Bytes);

/// <summary>No size satisfies the request's range and the driver's limits: <c>OutOfRange</c>.</summary>
public sealed record SizeOutOfRange(string Reason)
{
    public CsiStatus ToStatus() => new(StatusCode.OutOfRange, Reason);
}

public union SizeDecision(ChosenSize, SizeOutOfRange);

/// <summary>Design §5, CreateVolume: topology and capacity.</summary>
public static class CreateVolumeRules
{
    /// <summary>The topology key NodeGetInfo reports, with the node's storage ID as its value.</summary>
    public const string TopologyKey = "csi.hypervolume.io/storage";

    /// <summary>
    /// The size when the request leaves the choice to the plugin (<c>required_bytes</c> and <c>limit_bytes</c> both 0):
    /// 1 GiB, or <c>limit_bytes</c> if that is smaller; never under the filesystem minimum.
    /// </summary>
    public const long DefaultSizeBytes = Sizes.GiB;

    /// <summary>
    /// No requirement (or one with no segments) → create locally. Otherwise every segment of <c>requisite</c> and
    /// <c>preferred</c> together is considered: one that has <see cref="TopologyKey"/> = this node's storage ID (UUIDs
    /// compared case-insensitively) → create locally; none → refused. A segment without our key doesn't match (we can't
    /// satisfy a constraint on a key our nodes don't report). <c>preferred</c> counts too: with distributed provisioning
    /// the volume can only be created here, so creating it where the CO prefers another segment is refused as well.
    /// </summary>
    public static TopologyDecision CheckTopology(TopologyRequirement? requirement, string storageId)
    {
        if (requirement is null || (requirement.Requisite.Count == 0 && requirement.Preferred.Count == 0))
        {
            return new CreateLocally();
        }

        var matches = requirement.Requisite.Concat(requirement.Preferred).Any(topology =>
            topology.Segments.TryGetValue(TopologyKey, out var value)
            && string.Equals(value, storageId, StringComparison.OrdinalIgnoreCase));

        return matches
            ? new CreateLocally()
            : new TopologyRefused($"the accessibility requirement doesn't include this node's storage ({TopologyKey}={storageId})");
    }

    /// <summary>
    /// CSI <c>CapacityRange</c> → the size to create. 0 means "unset" for both fields. Negative values or
    /// <c>limit &lt; required</c> → out of range. The size is <c>required</c> (or the default), raised to the filesystem's
    /// minimum, rounded up to a whole MiB (as the agent would), and must then be ≤ <c>limit</c> (when set) and ≤ 64 TiB.
    /// </summary>
    public static SizeDecision ChooseSize(long requiredBytes, long limitBytes, string fsType)
    {
        if (requiredBytes < 0 || limitBytes < 0)
        {
            return new SizeOutOfRange("capacity_range has a negative value");
        }

        if (limitBytes > 0 && requiredBytes > limitBytes)
        {
            return new SizeOutOfRange($"required_bytes ({requiredBytes}) is larger than limit_bytes ({limitBytes})");
        }

        var size = requiredBytes > 0 ? requiredBytes : DefaultSizeBytes;
        if (requiredBytes == 0 && limitBytes > 0 && size > limitBytes)
        {
            size = limitBytes;
        }

        var minimum = FileSystems.MinimumSizeBytes(fsType);
        size = Math.Max(size, minimum);
        if (size > Sizes.AgentMaximumBytes)
        {
            return new SizeOutOfRange($"the largest volume is {Sizes.AgentMaximumBytes} bytes (64 TiB); {size} bytes were requested");
        }

        size = RoundUpToMiB(size);
        if (limitBytes > 0 && size > limitBytes)
        {
            return new SizeOutOfRange(
                $"limit_bytes ({limitBytes}) is below the smallest possible size ({size} bytes: {fsType} needs at least {minimum} bytes, rounded up to a whole MiB)");
        }

        return new ChosenSize(size);
    }

    private static long RoundUpToMiB(long bytes) => (bytes + Sizes.MiB - 1) / Sizes.MiB * Sizes.MiB;
}
