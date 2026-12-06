using HyperVolume.Protocol;

namespace HyperVolume.Agent.HyperV;

/// <summary>A new VHD Set (<c>disk.vhds</c>; Hyper-V creates its member <c>disk_&lt;GUID&gt;.avhdx</c> beside it).</summary>
public sealed record VhdSetCreated(string Path, long SizeBytes);

public union VhdSetCreateResult(VhdSetCreated, HyperVError);

/// <summary>Every file of a VHD Set as Hyper-V reports it (<c>GetVHDSetInformation</c>, <c>AllPaths</c>).</summary>
public sealed record VhdSetMembers(IReadOnlyList<string> Paths);

public union VhdSetMembersResult(VhdSetMembers, HyperVError);

/// <summary>The storage supports persistent reservations (shared VHD Sets work here).</summary>
public sealed record SharedStorageSupported;

/// <summary>The storage doesn't support persistent reservations: a VHD Set can't be shared here.</summary>
public sealed record SharedStorageUnsupported(string Reason);

public union SharedStorageResult(SharedStorageSupported, SharedStorageUnsupported, HyperVError);

/// <summary>A VM's realized <c>AutomaticCriticalErrorAction</c>.</summary>
public sealed record CriticalErrorActionRead(VmCriticalErrorAction Action);

public union CriticalErrorActionResult(CriticalErrorActionRead, HyperVError);

/// <summary>
/// The VHD Set calls of plan 07 (D2), kept apart from <see cref="IHyperVHost"/> so the exclusive volumes' Hyper-V access
/// is untouched. Only ever for VMs on this host and only for files under <c>VhdRoot\_shared\</c>. In the service it sits
/// behind <see cref="GuardedSharedDiskHost"/> (its own breaker and the path guards); the CIM implementation is
/// <see cref="CimSharedDiskHost"/>.
/// </summary>
public interface ISharedDiskHost
{
    /// <summary>Creates a VHD Set (Format 4, Type 3 dynamic, 1 MiB blocks, 512/4096 sectors). Fails if the file exists.</summary>
    Task<VhdSetCreateResult> CreateVhdSetAsync(string path, long sizeBytes, CancellationToken cancellationToken);

    /// <summary>Every file of the set (<c>GetVHDSetInformation</c> → <c>AllPaths</c>). May fail on a CSV while the set is in use.</summary>
    Task<VhdSetMembersResult> GetVhdSetMembersAsync(string path, CancellationToken cancellationToken);

    /// <summary>
    /// <c>ValidatePersistentReservationSupport</c> for <paramref name="path"/> (the volume folder, or the new
    /// <c>disk.vhds</c> when Hyper-V refuses a folder argument: <b>verify on a host</b>).
    /// </summary>
    Task<SharedStorageResult> ValidateSharedStorageAsync(string path, CancellationToken cancellationToken);

    /// <summary>
    /// Attaches <c>disk.vhds</c> to the VM at the lowest free SCSI location (the exclusive attach's slot rules), with
    /// <c>PersistentReservationsSupported = true</c> and an empty <c>SnapshotId</c>. Callers hold the per-VM lock.
    /// </summary>
    Task<DiskAttachResult> AttachSharedDiskAsync(Guid vmId, string path, CancellationToken cancellationToken);

    /// <summary>
    /// Removes a shared disk (and its drive) from the VM. Never deletes a file. A VHD Set member path is removed only when
    /// its file name is in <paramref name="recordedMembers"/> (the volume's <c>volume.json</c>); any other <c>.avhdx</c> is refused.
    /// </summary>
    Task<DiskRemovalResult> RemoveSharedDiskAsync(Guid vmId, AttachedVirtualDisk disk, IReadOnlyCollection<string> recordedMembers, CancellationToken cancellationToken);

    /// <summary><c>ResizeVirtualHardDisk</c> on the <c>.vhds</c> (online; <b>verify on a host</b>).</summary>
    Task<DiskResizeResult> ResizeVhdSetAsync(string path, long sizeBytes, CancellationToken cancellationToken);

    /// <summary>
    /// Virtual size and disk ID of the <c>.vhds</c> (<c>GetVirtualHardDiskSettingData</c>). Hyper-V may refuse it for a set
    /// in use by another host; callers then fall back to the size in <c>volume.json</c>.
    /// </summary>
    Task<VirtualDiskInfoResult> GetVhdSetInfoAsync(string path, CancellationToken cancellationToken);

    /// <summary>The VM's realized <c>Msvm_VirtualSystemSettingData.AutomaticCriticalErrorAction</c> (0 None, 1 Pause).</summary>
    Task<CriticalErrorActionResult> GetCriticalErrorActionAsync(Guid vmId, CancellationToken cancellationToken);
}
