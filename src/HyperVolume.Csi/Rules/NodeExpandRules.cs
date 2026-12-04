using Grpc.Core;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Rules;

/// <summary>The size the agent is asked to grow the volume to (a whole MiB, as the agent rounds).</summary>
public sealed record ExpandTo(long Bytes);

/// <summary>No size asked for: grow the filesystem to whatever the device is now.</summary>
public sealed record ExpandToDevice;

public union ExpandSizeDecision(ExpandTo, ExpandToDevice, CsiStatus);

/// <summary>Where the agent says the volume sits on this VM (fresh, from <c>getVolume</c>).</summary>
public sealed record ExpandPlacement(Guid VmbusId, int Lun);

public union ExpandPlacementDecision(ExpandPlacement, CsiStatus);

/// <summary>One host-namespace mount of the volume's device: its target and findmnt's OPTIONS (<c>rw,relatime,…</c>).</summary>
public sealed record DeviceMount(string Target, string Options);

/// <summary>A read-write mount of the device to grow the filesystem through.</summary>
public sealed record GrowThrough(DeviceMount Mount);

public union GrowMountDecision(GrowThrough, CsiStatus);

/// <summary>
/// NodeExpandVolume's pure decisions (design §5, M2): the target size, whether the agent's fresh placement allows an
/// expansion here, and which mount the filesystem is grown through. Table-tested in <c>NodeExpandRulesTests</c>.
/// </summary>
public static class NodeExpandRules
{
    /// <summary>
    /// CSI <c>capacity_range</c> → the agent's target. 0 = unset. <c>required_bytes</c> (else <c>limit_bytes</c>) rounded up
    /// to a whole MiB; then ≤ <c>limit_bytes</c> (when set) and ≤ 64 TiB, else <c>OutOfRange</c>. Negative values are
    /// <c>InvalidArgument</c>. Neither set → grow the filesystem to the device as it is.
    /// </summary>
    public static ExpandSizeDecision ChooseSize(long requiredBytes, long limitBytes)
    {
        if (requiredBytes < 0 || limitBytes < 0)
        {
            return new CsiStatus(StatusCode.InvalidArgument, "capacity_range has a negative value");
        }

        if (requiredBytes == 0 && limitBytes == 0)
        {
            return new ExpandToDevice();
        }

        if (limitBytes > 0 && requiredBytes > limitBytes)
        {
            return new CsiStatus(StatusCode.OutOfRange, $"required_bytes ({requiredBytes}) is larger than limit_bytes ({limitBytes})");
        }

        var wanted = requiredBytes > 0 ? requiredBytes : limitBytes;
        if (wanted > Sizes.AgentMaximumBytes)
        {
            return new CsiStatus(StatusCode.OutOfRange, $"the largest volume is {Sizes.AgentMaximumBytes} bytes (64 TiB); {wanted} bytes were requested");
        }

        var size = (wanted + Sizes.MiB - 1) / Sizes.MiB * Sizes.MiB;
        if (limitBytes > 0 && size > limitBytes)
        {
            return new CsiStatus(StatusCode.OutOfRange, $"limit_bytes ({limitBytes}) is below {size} bytes (sizes are whole MiB)");
        }

        return new ExpandTo(size);
    }

    /// <summary>
    /// The agent's fresh view must show the volume attached to this VM directly, at a known controller and LUN. A chained
    /// volume (checkpoint) is <c>Unavailable</c> (the agent refuses to resize it; kubelet retries until the checkpoint is
    /// merged, where FailedPrecondition would stop it until the pod restarts); not attached here →
    /// <c>FailedPrecondition</c> (kubelet expands only staged volumes); no placement → <c>Aborted</c> (retry).
    /// </summary>
    public static ExpandPlacementDecision CheckPlacement(VolumeInfoResponse info)
    {
        if (info.InCheckpointChain || info.AttachedThroughChain)
        {
            return new CsiStatus(StatusCode.Unavailable,
                $"agent: inCheckpointChain: volume {info.Name} is in a checkpoint chain; it can't be resized until the checkpoint is merged (runbook: checkpoints)");
        }

        if (!info.AttachedToCaller)
        {
            return new CsiStatus(StatusCode.FailedPrecondition, $"volume {info.Name} isn't attached to this VM (expansion runs on the node that has it staged)");
        }

        return info is { ControllerVmbusId: { } vmbus, ControllerLocation: { } lun }
            ? new ExpandPlacement(vmbus, lun)
            : new CsiStatus(StatusCode.Aborted, $"the agent didn't report where volume {info.Name} is attached on this VM");
    }

    /// <summary>
    /// The mount to grow through: a read-write mount of the device, preferring <paramref name="preferredTargets"/> in order
    /// (the staging path, then the volume path), else any. <c>xfs_growfs</c> needs a writable mount (a read-only publish is
    /// a read-only bind of the same filesystem). Only read-only mounts → <c>FailedPrecondition</c> (a filesystem the kernel
    /// remounted read-only after errors can't grow); none at all → <c>NotFound</c>.
    /// </summary>
    public static GrowMountDecision ChooseMount(IReadOnlyList<DeviceMount> deviceMounts, IReadOnlyList<string> preferredTargets)
    {
        if (deviceMounts.Count == 0)
        {
            return new CsiStatus(StatusCode.NotFound, "the volume's device isn't mounted anywhere on this node");
        }

        var writable = deviceMounts.Where(IsReadWrite).ToList();
        if (writable.Count == 0)
        {
            return new CsiStatus(StatusCode.FailedPrecondition,
                "every mount of the volume is read-only (the filesystem may have been remounted read-only after errors); it can't be grown");
        }

        foreach (var target in preferredTargets)
        {
            if (writable.LastOrDefault(m => m.Target == target) is { } preferred)
            {
                return new GrowThrough(preferred);
            }
        }

        return new GrowThrough(writable[0]);
    }

    /// <summary>A mount's options start with <c>rw</c> or <c>ro</c> (findmnt's OPTIONS column).</summary>
    public static bool IsReadWrite(DeviceMount mount) => mount.Options.Split(',').Contains("rw", StringComparer.Ordinal);

    /// <summary>The message for a quota or space refusal: what happened and what to do (the PVC stays FileSystemResizePending).</summary>
    public static string QuotaHint(string agentMessage, long targetBytes) =>
        $"{agentMessage} (growing to {targetBytes} bytes isn't allowed by the pool's quota or per-volume cap, or the storage's free space; "
        + "the PVC stays FileSystemResizePending and kubelet retries: raise the limit or free space, see the runbook's 'Expansion')";
}
