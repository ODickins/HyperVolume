using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Reconciliation;

public enum LeaseStatus
{
    /// <summary>No lease file.</summary>
    None,

    /// <summary>Valid and not expired.</summary>
    Held,

    /// <summary>Valid but past its expiry.</summary>
    Expired,

    /// <summary>Unreadable; treated as held until last write + TTL.</summary>
    Corrupt,

    /// <summary>Could not be read this cycle (contention or root unavailable).</summary>
    Unknown,
}

/// <param name="Pinned">The lease is pinned (its VM is Saved, or was being saved at a host shutdown): it never expires on its own.</param>
public sealed record LeaseSnapshot(LeaseStatus Status, Guid? OwnerVmId, string? OwnerVmName, string? HostName, DateTimeOffset? ExpiresUtc, long? Generation, bool Pinned = false)
{
    public static LeaseSnapshot From(LeaseReadResult result, DateTimeOffset now) => result switch
    {
        LeaseFound found => new(
            found.Lease.IsExpired(now) ? LeaseStatus.Expired : LeaseStatus.Held,
            found.Lease.OwnerVmId,
            found.Lease.OwnerVmName,
            found.Lease.HostName,
            found.Lease.ExpiresUtc,
            found.Lease.Generation,
            found.Lease.IsPinned),
        NoLease => new(LeaseStatus.None, null, null, null, null, null),
        LeaseCorrupt corrupt => new(LeaseStatus.Corrupt, null, null, null, corrupt.HeldUntilUtc, null),
        _ => new(LeaseStatus.Unknown, null, null, null, null, null),
    };
}

/// <summary>
/// A managed disk attached to a VM on this host. <see cref="Path"/> is the file Hyper-V has attached: the volume's <c>.vhdx</c>,
/// or a checkpoint <c>.avhdx</c> when <see cref="Chain"/> is set (attached file first, the volume's <c>.vhdx</c> last).
/// </summary>
public sealed record VolumeAttachment(Guid VmId, string VmName, VmState VmState, string Path, int ControllerNumber, int ControllerLocation, Guid? ControllerVmbusId, IReadOnlyList<string>? Chain = null)
{
    public bool InCheckpointChain => Chain is not null;
}

/// <param name="FileSizeBytes">Actual size of the VHDX file; null if there is no file.</param>
/// <param name="VirtualSizeBytes">Virtual (maximum) size; null if there is no file or it couldn't be read.</param>
public sealed record VolumeSnapshot(
    string Pool,
    string Name,
    string Path,
    bool DiskFileExists,
    long? FileSizeBytes,
    long? VirtualSizeBytes,
    IReadOnlyList<VolumeAttachment> Attachments,
    LeaseSnapshot Lease,
    IReadOnlyList<string>? CheckpointChildren = null)
{
    public VolumeKey Key => new(Pool, Name);

    /// <summary>Checkpoint <c>.avhdx</c> files in the pool folder that descend from this volume.</summary>
    public IReadOnlyList<string> Children => CheckpointChildren ?? [];

    /// <summary>Attached through a checkpoint chain, or has checkpoint children: refuse anything that would break the chain.</summary>
    public bool InCheckpointChain => Children.Count > 0 || Attachments.Any(a => a.InCheckpointChain);
}

/// <summary>Totals for one pool folder. <see cref="UnknownVirtualSizes"/> counts disks whose virtual size couldn't be read.</summary>
public sealed record PoolUsage(string Pool, int VolumeCount, long VirtualBytes, long FileBytes, int UnknownVirtualSizes)
{
    public static PoolUsage Empty(string pool) => new(pool, 0, 0, 0, 0);
}

/// <summary>A VM on this host and the pool it was assigned to this cycle.</summary>
/// <param name="Scsi">SCSI slot usage from the same listing; null if Hyper-V didn't report it.</param>
/// <param name="Checkpoints">Checkpoint count and configured type; null if Hyper-V didn't report them.</param>
/// <param name="StopAction">The VM's automatic stop action (a Save action gets the <c>vmAutomaticStopSaves</c> handshake warning).</param>
public sealed record VmSnapshot(
    Guid VmId, string VmName, VmState State, PoolAssignment Assignment, ScsiSlotUsage? Scsi = null, VmCheckpoints? Checkpoints = null,
    VmAutomaticStopAction StopAction = VmAutomaticStopAction.Unknown);

/// <summary>What the reconciler found at the end of one cycle. Immutable.</summary>
/// <param name="HyperVUnavailableSince">
/// Set while this host can't list its VMs: the snapshot then carries the last good listing's VM data, republished by
/// each hold-only cycle (the handshake reports <c>hyperVUnavailable</c>).
/// </param>
public sealed record VolumeInventorySnapshot(
    DateTimeOffset TakenUtc,
    string VhdRoot,
    IReadOnlyList<VolumeSnapshot> Volumes,
    IReadOnlyDictionary<string, PoolUsage> Pools,
    IReadOnlyDictionary<Guid, VmSnapshot> Vms,
    DateTimeOffset? HyperVUnavailableSince = null)
{
    public IEnumerable<(VolumeSnapshot Volume, VolumeAttachment Attachment)> AttachedTo(Guid vmId) =>
        Volumes.SelectMany(v => v.Attachments.Where(a => a.VmId == vmId).Select(a => (v, a)));
}

public interface IVolumeInventory
{
    /// <summary>Latest snapshot, or null before the first successful reconcile cycle.</summary>
    VolumeInventorySnapshot? Current { get; }
}

public sealed class VolumeInventory : IVolumeInventory
{
    private volatile VolumeInventorySnapshot? _current;

    public VolumeInventorySnapshot? Current => _current;

    public void Publish(VolumeInventorySnapshot snapshot) => _current = snapshot;
}
