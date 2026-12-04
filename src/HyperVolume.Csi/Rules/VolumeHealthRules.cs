namespace HyperVolume.Csi.Rules;

/// <summary>CSI <c>VolumeHealthErrorType</c>, as the rules use it.</summary>
public enum VolumeHealthStatus
{
    /// <summary>Usable, but not as it should be (read-only after errors, storage-ID change, checkpoint chain).</summary>
    Degraded,

    /// <summary>Not accessible from this node (device gone, filesystem shut down).</summary>
    Inaccessible,
}

/// <summary>One adverse condition: CSI <c>VolumeHealthEntry</c> (reason CamelCase, unique per volume).</summary>
public sealed record VolumeHealthEntry(VolumeHealthStatus Status, string Reason, string Message);

/// <summary>What the node knows about a volume, for <see cref="VolumeHealthRules"/>. Null = unknown (never adverse).</summary>
/// <param name="DeviceExists">The volume's block device still exists in the kernel (null: no device known, e.g. not staged here).</param>
/// <param name="FilesystemIoError"><c>statvfs</c> on a mount of it failed with <c>EIO</c> (an xfs shutdown).</param>
/// <param name="AllMountsReadOnly">Every host mount of the device is read-only (the kernel remounted it after errors; a
/// read-only publish is a bind of the read-write staging mount, so it never makes this true on its own).</param>
/// <param name="InCheckpointChain">The cached handshake lists the volume attached through a checkpoint chain.</param>
/// <param name="VolumeStorageId">The storage ID in the volume ID.</param>
/// <param name="NodeStorageId">The node's storage ID from the cached handshake (null while unknown).</param>
public sealed record VolumeHealthFacts(
    bool? DeviceExists,
    bool FilesystemIoError,
    bool? AllMountsReadOnly,
    bool InCheckpointChain,
    string VolumeStorageId,
    string? NodeStorageId);

/// <summary>
/// Design §5/§12 (the M2 "VolumeCondition"; CSI v1.14 replaced <c>VolumeCondition</c> with <c>NodeGetVolumeHealth</c>):
/// a volume is inaccessible when its device is gone or its filesystem has shut down, and degraded when it was remounted
/// read-only after errors, the node's storage ID is no longer the volume's (a storage-ID change: unstage stays
/// <c>Aborted</c>), or a checkpoint has chained it. Only cached and local facts: never a fresh agent call.
/// </summary>
public static class VolumeHealthRules
{
    public static IReadOnlyList<VolumeHealthEntry> Evaluate(VolumeHealthFacts facts)
    {
        var entries = new List<VolumeHealthEntry>();
        if (facts.DeviceExists == false)
        {
            entries.Add(new(VolumeHealthStatus.Inaccessible, "DeviceMissing",
                "the volume's block device no longer exists on this node (detached or removed underneath the mount)"));
        }

        if (facts.FilesystemIoError)
        {
            entries.Add(new(VolumeHealthStatus.Inaccessible, "FilesystemIoError",
                "the filesystem returns I/O errors (shut down after errors?); check the node's kernel log"));
        }
        else if (facts.AllMountsReadOnly == true)
        {
            entries.Add(new(VolumeHealthStatus.Degraded, "FilesystemReadOnly",
                "the filesystem is mounted read-only everywhere (remounted read-only after errors?); check the node's kernel log"));
        }

        if (facts.NodeStorageId is { } node && !string.Equals(node, facts.VolumeStorageId, StringComparison.OrdinalIgnoreCase))
        {
            entries.Add(new(VolumeHealthStatus.Degraded, "StorageIdChanged",
                $"this node's storage ID is now {node}, the volume is on {facts.VolumeStorageId} (storage-ID change: see the runbook)"));
        }

        if (facts.InCheckpointChain)
        {
            entries.Add(new(VolumeHealthStatus.Degraded, "InCheckpointChain",
                "a Hyper-V checkpoint has chained the volume's disk; it can't be detached or resized until the checkpoint is merged (runbook: checkpoints)"));
        }

        return entries;
    }
}
