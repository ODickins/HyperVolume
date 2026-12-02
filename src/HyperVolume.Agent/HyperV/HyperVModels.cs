namespace HyperVolume.Agent.HyperV;

/// <summary>VM state mapped from <c>Msvm_ComputerSystem.EnabledState</c>. Only <see cref="Off"/> counts as off.</summary>
public enum VmState
{
    Unknown,
    Running,
    Off,
    Paused,
    Saved,
    Transitioning,
}

/// <summary>WMI identities needed to remove a disk: the disk's and its drive's <c>InstanceID</c>.</summary>
public sealed record DiskWmiReference(string DiskSettingInstanceId, string DriveSettingInstanceId);

/// <summary>A virtual hard disk attached to a VM's SCSI controller. In the guest, LUN = <see cref="ControllerLocation"/>.</summary>
/// <param name="ControllerVmbusId">
/// The controller's VMBus device ID as the guest sees it (see <see cref="ScsiControllerResolver"/>); null if Hyper-V
/// didn't report a usable one.
/// </param>
public sealed record AttachedVirtualDisk(string Path, int ControllerNumber, int ControllerLocation, DiskWmiReference Reference, Guid? ControllerVmbusId = null);

/// <param name="Notes">The VM's Notes (<c>Msvm_VirtualSystemSettingData.Notes</c>, lines joined with <c>\n</c>), or null.</param>
public sealed record VirtualMachine(Guid Id, string Name, VmState State, ushort EnabledState, IReadOnlyList<AttachedVirtualDisk> Disks, string? Notes = null)
{
    public bool IsOff => State == VmState.Off;
}

public sealed record VirtualMachineList(IReadOnlyList<VirtualMachine> Machines);

public sealed record DiskRemoved;

/// <summary>A VHDX's virtual (maximum) size, as the guest sees it.</summary>
public sealed record VirtualDiskSize(long VirtualSizeBytes);

public sealed record HyperVError(string Message);

public union VirtualMachineQueryResult(VirtualMachineList, HyperVError);

public union DiskRemovalResult(DiskRemoved, HyperVError);

public union VirtualDiskSizeResult(VirtualDiskSize, HyperVError);

public sealed record VirtualDiskCreated(string Path, long VirtualSizeBytes);

public union DiskCreateResult(VirtualDiskCreated, HyperVError);

/// <summary>Every location (0..63) on every SCSI controller of the VM is taken (disks, DVD drives, empty drives).</summary>
public sealed record NoFreeScsiSlot(int ControllerCount);

public union DiskAttachResult(AttachedVirtualDisk, NoFreeScsiSlot, HyperVError);

public sealed record VirtualDiskResized(string Path, long VirtualSizeBytes);

public union DiskResizeResult(VirtualDiskResized, HyperVError);

/// <summary>All Hyper-V access goes through here, and only ever for VMs on this host.</summary>
public interface IHyperVHost
{
    /// <summary>Every realized VM on this host (planned VMs from an incoming live migration are excluded), with SCSI disks.</summary>
    Task<VirtualMachineQueryResult> GetVirtualMachinesAsync(CancellationToken cancellationToken);

    /// <summary>Removes the disk and its synthetic drive from the VM. Never deletes the VHDX file.</summary>
    Task<DiskRemovalResult> RemoveDiskAsync(Guid vmId, AttachedVirtualDisk disk, CancellationToken cancellationToken);

    /// <summary>Virtual size of a VHDX file (works whether or not it is attached). Read-only.</summary>
    Task<VirtualDiskSizeResult> GetVirtualDiskSizeAsync(string path, CancellationToken cancellationToken);

    /// <summary>Creates a new dynamic VHDX (1 MiB blocks, 512/4096 sectors). Fails if the file exists.</summary>
    Task<DiskCreateResult> CreateVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken);

    /// <summary>
    /// Adds a synthetic disk drive at the lowest free SCSI location of the VM (controllers in order) and inserts the VHDX.
    /// Callers serialise attaches per VM so two never pick the same slot.
    /// </summary>
    Task<DiskAttachResult> AttachDiskAsync(Guid vmId, string path, CancellationToken cancellationToken);

    /// <summary>Expands a VHDX to <paramref name="sizeBytes"/> (works online on SCSI).</summary>
    Task<DiskResizeResult> ResizeVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken);
}

public static class VmStateMapper
{
    /// <summary>
    /// CIM_EnabledLogicalElement.EnabledState plus the Hyper-V extensions (32768+).
    /// Anything unexpected is <see cref="VmState.Unknown"/>, which the reconciler skips.
    /// </summary>
    public static VmState FromEnabledState(ushort enabledState) => enabledState switch
    {
        2 => VmState.Running,
        3 => VmState.Off,
        6 or 32769 => VmState.Saved,
        9 or 32768 => VmState.Paused,
        4 or 10 or 32770 or 32771 or 32773 or 32774 or 32776 or 32777 => VmState.Transitioning,
        _ => VmState.Unknown,
    };
}
