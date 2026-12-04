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

/// <summary>
/// SCSI occupancy of a VM: <paramref name="UsedSlots"/> counts every device on its SCSI controllers (disks with or
/// without media, DVD drives, anything), so <see cref="FreeSlots"/> is what attach can still use.
/// </summary>
public sealed record ScsiSlotUsage(int ControllerCount, int UsedSlots)
{
    public const int LocationsPerController = 64;

    public int FreeSlots => Math.Max(0, (ControllerCount * LocationsPerController) - UsedSlots);
}

/// <summary>The VM's configured checkpoint type (<c>Msvm_VirtualSystemSettingData.UserSnapshotType</c>).</summary>
public enum CheckpointType
{
    Unknown,
    Disabled,
    Production,
    ProductionOnly,
    Standard,
}

/// <summary>
/// <paramref name="Count"/> = checkpoints the VM has right now, of any kind (standard, production, and the recovery
/// checkpoints backup software takes). <paramref name="Type"/> = what new checkpoints would be.
/// </summary>
public sealed record VmCheckpoints(int Count, CheckpointType Type)
{
    public static readonly VmCheckpoints None = new(0, CheckpointType.Disabled);
}

/// <summary>
/// What Hyper-V does with the VM when the host shuts down (<c>Msvm_VirtualSystemSettingData.AutomaticShutdownAction</c>
/// of the realized settings: 2 Turn off, 3 Save, 4 Shut down). Node VMs should shut down: a saved VM keeps its volumes'
/// state in memory, and a turned-off one loses unwritten data.
/// </summary>
public enum VmAutomaticStopAction
{
    Unknown,
    TurnOff,
    Save,
    ShutDown,
}

/// <param name="Notes">The VM's Notes (<c>Msvm_VirtualSystemSettingData.Notes</c>, lines joined with <c>\n</c>), or null.</param>
/// <param name="Scsi">SCSI slot usage; null if unknown.</param>
/// <param name="Checkpoints">Checkpoint count and configured type; null if unknown.</param>
/// <param name="StopAction">The automatic stop action (what a host shutdown does to the VM).</param>
public sealed record VirtualMachine(
    Guid Id,
    string Name,
    VmState State,
    ushort EnabledState,
    IReadOnlyList<AttachedVirtualDisk> Disks,
    string? Notes = null,
    ScsiSlotUsage? Scsi = null,
    VmCheckpoints? Checkpoints = null,
    VmAutomaticStopAction StopAction = VmAutomaticStopAction.Unknown)
{
    public bool IsOff => State == VmState.Off;
}

public sealed record VirtualMachineList(IReadOnlyList<VirtualMachine> Machines);

public sealed record DiskRemoved;

/// <summary>A VHDX's virtual (maximum) size, as the guest sees it.</summary>
public sealed record VirtualDiskSize(long VirtualSizeBytes);

/// <summary>
/// A failed Hyper-V call. <see cref="Message"/> is for the agent log: it can quote paths and raw WMI text. A reply to a VM
/// carries only a generic description and <see cref="WmiCode"/> (e.g. <c>job error 32768</c>, <c>returned 4096</c>,
/// <c>native error 5</c>), which names no file.
/// </summary>
/// <param name="TimedOut">
/// Hyper-V didn't answer within <c>Agent:HyperVTimeoutSeconds</c> (or the call was refused at once because earlier calls
/// are stuck: see <see cref="GuardedHyperVHost"/>). Requests answer it with the retryable <c>notReady</c>, never a
/// definite failure: the operation may still complete.
/// </param>
public sealed record HyperVError(string Message, string? WmiCode = null, bool TimedOut = false)
{
    /// <summary>The <see cref="WmiCode"/> of a timed-out call.</summary>
    public const string TimedOutCode = "timed out";

    public static HyperVError Timeout(string message) => new(message, TimedOutCode, TimedOut: true);
}

public union VirtualMachineQueryResult(VirtualMachineList, HyperVError);

public union DiskRemovalResult(DiskRemoved, HyperVError);

public union VirtualDiskSizeResult(VirtualDiskSize, HyperVError);

/// <summary><c>Msvm_VirtualHardDiskSettingData.Type</c>: 2 fixed, 3 dynamic, 4 differencing.</summary>
public enum VirtualDiskType
{
    Unknown,
    Fixed,
    Dynamic,
    Differencing,
}

/// <param name="ParentPath">The parent of a differencing disk; null otherwise.</param>
/// <param name="VirtualDiskId">
/// <c>Msvm_VirtualHardDiskSettingData.VirtualDiskId</c> as Hyper-V reports it (null if absent). Reported to the CSI on
/// <c>volumeAttached</c> / <c>volumeInfo</c> for its disk identity check. <b>Verify on a real host</b> what it holds
/// (expected: the VHDX's disk identifier GUID, <c>Get-VHD</c>'s <c>DiskIdentifier</c>) and that it is stable.
/// </param>
public sealed record VirtualDiskInfo(string Path, VirtualDiskType Type, string? ParentPath, long VirtualSizeBytes, string? VirtualDiskId = null)
{
    public bool IsDifferencing => Type == VirtualDiskType.Differencing && !string.IsNullOrWhiteSpace(ParentPath);
}

public union VirtualDiskInfoResult(VirtualDiskInfo, HyperVError);

public sealed record VirtualDiskCreated(string Path, long VirtualSizeBytes);

public union DiskCreateResult(VirtualDiskCreated, HyperVError);

/// <summary>
/// Every location (0..63) on every SCSI controller of the VM is taken (disks, DVD drives, empty drives).
/// <paramref name="AttachedCount"/> is the number of devices on those controllers. The agent never adds a controller.
/// </summary>
public sealed record NoFreeScsiSlot(int ControllerCount, int AttachedCount);

public union DiskAttachResult(AttachedVirtualDisk, NoFreeScsiSlot, HyperVError);

public sealed record VirtualDiskResized(string Path, long VirtualSizeBytes);

public union DiskResizeResult(VirtualDiskResized, HyperVError);

/// <summary>All Hyper-V access goes through here, and only ever for VMs on this host.</summary>
public interface IHyperVHost
{
    /// <summary>Every realized VM on this host (planned VMs from an incoming live migration are excluded), with SCSI disks.</summary>
    Task<VirtualMachineQueryResult> GetVirtualMachinesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Removes the disk and its synthetic drive from the VM. Never deletes the VHDX file. Refuses a checkpoint
    /// differencing disk (<c>.avhdx</c>/<c>.avhd</c>): removing it would lose the data written since the checkpoint.
    /// </summary>
    Task<DiskRemovalResult> RemoveDiskAsync(Guid vmId, AttachedVirtualDisk disk, CancellationToken cancellationToken);

    /// <summary>Virtual size of a VHDX file (works whether or not it is attached). Read-only.</summary>
    Task<VirtualDiskSizeResult> GetVirtualDiskSizeAsync(string path, CancellationToken cancellationToken);

    /// <summary>Type, parent (differencing disks), virtual size and virtual disk ID of a VHD/VHDX/AVHDX file. Read-only.</summary>
    Task<VirtualDiskInfoResult> GetVirtualDiskInfoAsync(string path, CancellationToken cancellationToken);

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
    /// Anything unexpected is <see cref="VmState.Unknown"/>, which the reconciler treats like a transitional state (it
    /// keeps renewing its own lease, and changes nothing else). 32779 FastSaved is Saved (its lease is pinned);
    /// 32780 FastSaving, like 32773 Saving, is transitional. <b>Verify on a host</b> whether <c>vmwp</c> keeps the disk
    /// open in FastSaved.
    /// </summary>
    public static VmState FromEnabledState(ushort enabledState) => enabledState switch
    {
        2 => VmState.Running,
        3 => VmState.Off,
        6 or 32769 or 32779 => VmState.Saved,
        9 or 32768 => VmState.Paused,
        4 or 10 or 32770 or 32771 or 32773 or 32774 or 32776 or 32777 or 32780 => VmState.Transitioning,
        _ => VmState.Unknown,
    };

    /// <summary><c>AutomaticShutdownAction</c>: 2 Turn off, 3 Save, 4 Shut down.</summary>
    public static VmAutomaticStopAction StopActionFrom(object? value) =>
        (value is null ? null : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)) switch
        {
            "2" => VmAutomaticStopAction.TurnOff,
            "3" => VmAutomaticStopAction.Save,
            "4" => VmAutomaticStopAction.ShutDown,
            _ => VmAutomaticStopAction.Unknown,
        };
}
