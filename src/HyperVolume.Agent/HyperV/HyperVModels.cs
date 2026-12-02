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

/// <summary>A virtual hard disk attached to a VM's SCSI controller.</summary>
public sealed record AttachedVirtualDisk(string Path, int ControllerNumber, int ControllerLocation, DiskWmiReference Reference);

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

/// <summary>All Hyper-V access goes through here, and only ever for VMs on this host.</summary>
public interface IHyperVHost
{
    /// <summary>Every realized VM on this host (planned VMs from an incoming live migration are excluded), with SCSI disks.</summary>
    Task<VirtualMachineQueryResult> GetVirtualMachinesAsync(CancellationToken cancellationToken);

    /// <summary>Removes the disk and its synthetic drive from the VM. Never deletes the VHDX file.</summary>
    Task<DiskRemovalResult> RemoveDiskAsync(Guid vmId, AttachedVirtualDisk disk, CancellationToken cancellationToken);

    /// <summary>Virtual size of a VHDX file (works whether or not it is attached). Read-only.</summary>
    Task<VirtualDiskSizeResult> GetVirtualDiskSizeAsync(string path, CancellationToken cancellationToken);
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
