using System.Text.Json;
using System.Text.Json.Serialization;

namespace HyperVolume.Agent.Support.View;

/// <summary>What this host observed about a file: <see cref="Stat"/> is <c>yes</c>, <c>no</c> or <c>?</c> (can't tell).</summary>
public static class ViewStat
{
    public const string Yes = "yes";
    public const string No = "no";
    public const string Unknown = "?";
}

/// <summary>A lease as this host read it: <see cref="ViewLease.State"/>.</summary>
public static class ViewLeaseState
{
    public const string Live = "live";
    public const string Expired = "expired";
    public const string Corrupt = "corrupt";
    public const string None = "none";
    public const string Locked = "locked";
    public const string Unknown = "unknown";
}

/// <summary>A volume's <c>.vhdx</c>: the stat, and what Hyper-V says about it (virtual size, disk ID, type).</summary>
public sealed record ViewDiskFile(
    string Stat,
    long? SizeBytes = null,
    DateTimeOffset? LastWriteUtc = null,
    int? Win32Error = null,
    string? Problem = null,
    long? VirtualSizeBytes = null,
    string? VirtualDiskId = null,
    string? Type = null,
    string? InfoProblem = null);

/// <summary>A volume's lease file as this host read it (<c>LeaseStore.Inspect</c>: read-only, sharing read/write/delete).</summary>
public sealed record ViewLease(
    string Stat,
    string State,
    Guid? OwnerVmId = null,
    string? OwnerVmName = null,
    string? HostName = null,
    DateTimeOffset? AcquiredUtc = null,
    DateTimeOffset? RenewedUtc = null,
    DateTimeOffset? ExpiresUtc = null,
    long? Generation = null,
    string? CorruptReason = null,
    DateTimeOffset? HeldUntilUtc = null,
    bool OwnerOnThisHost = false,
    long? SizeBytes = null,
    DateTimeOffset? LastWriteUtc = null,
    bool Pinned = false,
    DateTimeOffset? PinnedUtc = null,
    string? PinnedReason = null);

/// <summary>A VM on this host that has the volume attached (file name only, never the full path).</summary>
public sealed record ViewAttachment(
    Guid VmId, string VmName, string VmState, int Controller, int Location, Guid? VmbusId, string FileName, bool ThroughChain, IReadOnlyList<string> Chain);

/// <summary>Checkpoint files (file names) that descend from the volume, and whether a VM here has it through one.</summary>
public sealed record ViewChain(IReadOnlyList<string> Children, bool AttachedThrough);

/// <summary>
/// One volume as this host saw it. <see cref="Attachments"/> is null when this host's VMs couldn't be listed.
/// <see cref="Verdict"/> is <c>VolumeVerdicts.Decide</c>'s code (the same rules as <c>volume show</c>);
/// <see cref="Advice"/> is <c>VolumeCommand.Advise</c>'s lines.
/// </summary>
public sealed record ViewVolume(
    string Pool,
    string Name,
    ViewDiskFile Vhdx,
    ViewLease Lease,
    IReadOnlyList<ViewAttachment>? Attachments,
    ViewChain Chain,
    string Verdict,
    string VerdictText,
    IReadOnlyList<string> Advice,
    string? RowProblem = null);

/// <summary>A checkpoint file in a pool folder; <see cref="Volume"/> is the volume it descends from, when traced.</summary>
public sealed record ViewCheckpointFile(string Pool, string FileName, long? SizeBytes, DateTimeOffset? LastWriteUtc, string? Volume, bool Confirmed);

/// <summary><c>view\volumes.json</c>. <see cref="Complete"/> is false when the collector ran out of time (rows so far are kept).</summary>
public sealed record VolumesDocument(
    int FormatVersion,
    string Host,
    DateTimeOffset ObservedAtUtc,
    DateTimeOffset? ListedAtUtc,
    string? ListingProblem,
    bool Complete,
    IReadOnlyList<ViewVolume> Volumes,
    IReadOnlyList<ViewCheckpointFile> CheckpointFiles,
    bool RootUnlisted = false,
    IReadOnlyList<string>? UnlistedPools = null)
{
    public const string FileName = "volumes.json";

    /// <summary>
    /// True when this host's view can say a volume <em>isn't</em> in <paramref name="pool"/> (the root and the pool folder
    /// were listed; C2). Otherwise a volume it has no row for is unknown (<c>?</c>), not absent.
    /// </summary>
    public bool CouldSeeAbsence(string pool) => !RootUnlisted && !(UnlistedPools ?? []).Contains(pool, StringComparer.Ordinal);
}

/// <summary>A lease this host maintains (its host name, or its owner VM is on this host) and its renewal status.</summary>
/// <param name="VmState">The VM's state here; null when the VM isn't on this host.</param>
/// <param name="DiskAttached">The SCSI <c>controller:location</c> when the VM has the disk attached, else null.</param>
public sealed record HeldLease(
    string Pool,
    string Name,
    Guid? VmId,
    string? VmName,
    string? VmState,
    string? LeaseHost,
    DateTimeOffset? RenewedUtc,
    DateTimeOffset? ExpiresUtc,
    long? AgeSeconds,
    long? Generation,
    string Status,
    string? DiskAttached,
    bool ThroughChain,
    string? Hint);

/// <summary>A managed disk a VM on this host has attached, and the lease that should cover it.</summary>
public sealed record HeldDisk(
    Guid VmId, string VmName, string VmState, int Controller, int Location, string Pool, string Name, string FileName, bool ThroughChain, string Lease, bool Problem);

/// <summary><c>view\held-by-this-host.json</c>.</summary>
public sealed record HeldByDocument(
    int FormatVersion,
    string Host,
    DateTimeOffset ObservedAtUtc,
    string? ServiceState,
    int LeaseProblems,
    int DiskProblems,
    IReadOnlyList<HeldLease> Leases,
    IReadOnlyList<HeldDisk> Disks,
    string? ListingProblem,
    DateTimeOffset? HyperVUnavailableSinceUtc = null)
{
    public const string FileName = "held-by-this-host.json";
}

/// <summary>One SCSI disk of a VM: file name only; <see cref="Pool"/>/<see cref="Volume"/> when it is a managed volume.</summary>
public sealed record VmDiskView(
    string FileName, int Controller, int Location, Guid? VmbusId, string? Pool, string? Volume, bool ThroughChain, bool UnderVhdRoot, bool OtherPool);

/// <summary>A VM on this host and its disks (dedicated DTO: never the Hyper-V model, which carries Notes and full paths).</summary>
public sealed record VmView(
    Guid Id,
    string Name,
    string State,
    string? Pool,
    string? PoolSource,
    string? PoolProblem,
    int? ScsiControllers,
    int? ScsiUsedSlots,
    int? Checkpoints,
    string? CheckpointType,
    IReadOnlyList<VmDiskView> Disks,
    string? AutomaticStopAction = null);

/// <summary><c>view\attachments.json</c>: every in-scope VM here and its disks; <see cref="OtherVms"/> counts the rest.</summary>
public sealed record AttachmentsDocument(
    int FormatVersion, string Host, DateTimeOffset ObservedAtUtc, DateTimeOffset? ListedAtUtc, string? ListingProblem, IReadOnlyList<VmView> Vms, int OtherVms)
{
    public const string FileName = "attachments.json";
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(VolumesDocument))]
[JsonSerializable(typeof(HeldByDocument))]
[JsonSerializable(typeof(AttachmentsDocument))]
internal sealed partial class SupportViewJsonContext : JsonSerializerContext;
