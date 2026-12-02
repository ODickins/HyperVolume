using HyperVolume.Agent.Volumes;
using Microsoft.Management.Infrastructure;

namespace HyperVolume.Agent.HyperV;

/// <summary>
/// <see cref="IHyperVHost"/> over the Hyper-V WMI provider (<c>root\virtualization\v2</c>) using
/// Microsoft.Management.Infrastructure (CIM) against the local machine.
/// </summary>
public sealed partial class CimHyperVHost(ILogger<CimHyperVHost> logger) : IHyperVHost
{
    private const string Namespace = @"root\virtualization\v2";
    private const string Wql = "WQL";
    private const string RealizedSystemType = "Microsoft:Hyper-V:System:Realized";
    private const string ScsiControllerSubType = "Microsoft:Hyper-V:Synthetic SCSI Controller";
    private const string DiskDriveSubType = "Microsoft:Hyper-V:Synthetic Disk Drive";
    private const string VirtualHardDiskSubType = "Microsoft:Hyper-V:Virtual Hard Disk";
    private const uint ReturnCompleted = 0;
    private const uint ReturnJobStarted = 4096;
    private const ushort JobCompleted = 7;
    private static readonly TimeSpan JobTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan JobPollInterval = TimeSpan.FromMilliseconds(250);

    public Task<VirtualMachineQueryResult> GetVirtualMachinesAsync(CancellationToken cancellationToken) =>
        Task.Run<VirtualMachineQueryResult>(() =>
        {
            try
            {
                using var session = CimSession.Create(null);
                return new VirtualMachineList(QueryMachines(session));
            }
            catch (CimException ex)
            {
                return new HyperVError($"Hyper-V WMI query failed: {ex.Message} (native error {ex.NativeErrorCode})");
            }
        }, cancellationToken);

    public Task<DiskRemovalResult> RemoveDiskAsync(Guid vmId, AttachedVirtualDisk disk, CancellationToken cancellationToken) =>
        Task.Run<DiskRemovalResult>(() =>
        {
            try
            {
                using var session = CimSession.Create(null);
                var service = QuerySingle(session, "SELECT * FROM Msvm_VirtualSystemManagementService");
                if (service is null)
                {
                    return new HyperVError("Msvm_VirtualSystemManagementService not found; is the Hyper-V role installed?");
                }

                // Remove the disk first, then the now-empty synthetic drive that held it.
                var diskSetting = QuerySingle(session,
                    $"SELECT * FROM Msvm_StorageAllocationSettingData WHERE InstanceID = '{EscapeWql(disk.Reference.DiskSettingInstanceId)}'");
                if (diskSetting is not null && OwningVmId(diskSetting) == vmId)
                {
                    if (RemoveResourceSettings(session, service, diskSetting, cancellationToken) is { } diskError)
                    {
                        return new HyperVError($"Removing disk {disk.Path}: {diskError}");
                    }
                }

                var driveSetting = QuerySingle(session,
                    $"SELECT * FROM Msvm_ResourceAllocationSettingData WHERE InstanceID = '{EscapeWql(disk.Reference.DriveSettingInstanceId)}'");
                if (driveSetting is not null && OwningVmId(driveSetting) == vmId)
                {
                    if (RemoveResourceSettings(session, service, driveSetting, cancellationToken) is { } driveError)
                    {
                        return new HyperVError($"Disk removed, but removing its drive at SCSI {disk.ControllerNumber}:{disk.ControllerLocation} failed: {driveError}");
                    }
                }

                logger.LogDebug("Removed {Path} and its drive from VM {VmId}", disk.Path, vmId);
                return new DiskRemoved();
            }
            catch (CimException ex)
            {
                return new HyperVError($"Hyper-V WMI call failed: {ex.Message} (native error {ex.NativeErrorCode})");
            }
        }, cancellationToken);

    private static List<VirtualMachine> QueryMachines(CimSession session)
    {
        // Exact class match excludes Msvm_PlannedComputerSystem (incoming live migration). The host itself is also
        // an Msvm_ComputerSystem, but its Name is the host name rather than a GUID.
        var machines = session.QueryInstances(Namespace, Wql, "SELECT * FROM Msvm_ComputerSystem")
            .Where(vm => vm.CimSystemProperties.ClassName == "Msvm_ComputerSystem")
            .Select(vm => (Instance: vm, Id: Guid.TryParse(GetString(vm, "Name"), out var id) ? id : Guid.Empty))
            .Where(vm => vm.Id != Guid.Empty)
            .ToList();

        // The realized (current, not checkpoint) settings of each VM, which also carry its Notes.
        var realizedNotes = new Dictionary<Guid, string?>();
        foreach (var settings in session.QueryInstances(Namespace, Wql,
                     $"SELECT VirtualSystemIdentifier, Notes FROM Msvm_VirtualSystemSettingData WHERE VirtualSystemType = '{RealizedSystemType}'"))
        {
            if (Guid.TryParse(GetString(settings, "VirtualSystemIdentifier"), out var id))
            {
                realizedNotes[id] = ReadNotes(settings);
            }
        }

        var controllers = QueryAllocations(session, "Msvm_ResourceAllocationSettingData", ScsiControllerSubType);
        var drives = QueryAllocations(session, "Msvm_ResourceAllocationSettingData", DiskDriveSubType)
            .ToDictionary(d => GetString(d, "InstanceID") ?? "", StringComparer.OrdinalIgnoreCase);
        var disks = QueryAllocations(session, "Msvm_StorageAllocationSettingData", VirtualHardDiskSubType);

        // Settings for checkpoints share these classes; their InstanceIDs start with the checkpoint's ID, not a VM's,
        // so grouping by VM ID drops them.
        var controllerNumbers = controllers
            .Select(c => (VmId: OwningVmId(c), InstanceId: GetString(c, "InstanceID") ?? "", Address: GetString(c, "Address")))
            .Where(c => c.VmId != Guid.Empty)
            .GroupBy(c => c.VmId)
            .SelectMany(group => group
                .OrderBy(c => int.TryParse(c.Address, out var address) ? address : int.MaxValue)
                .ThenBy(c => c.InstanceId, StringComparer.OrdinalIgnoreCase)
                .Select((c, index) => (c.InstanceId, Number: index)))
            .ToDictionary(c => c.InstanceId, c => c.Number, StringComparer.OrdinalIgnoreCase);

        var disksByVm = new Dictionary<Guid, List<AttachedVirtualDisk>>();
        foreach (var disk in disks)
        {
            var vmId = OwningVmId(disk);
            var path = GetStringArray(disk, "HostResource")?.FirstOrDefault();
            var driveId = ParentInstanceId(disk);
            if (vmId == Guid.Empty || path is null || driveId is null || !drives.TryGetValue(driveId, out var drive))
            {
                continue;
            }

            var controllerId = ParentInstanceId(drive);
            if (controllerId is null || !controllerNumbers.TryGetValue(controllerId, out var controllerNumber)
                || !int.TryParse(GetString(drive, "AddressOnParent"), out var location))
            {
                continue; // Not on a SCSI controller (e.g. IDE on Gen 1), so not ours to manage.
            }

            var reference = new DiskWmiReference(GetString(disk, "InstanceID") ?? "", driveId);
            if (!disksByVm.TryGetValue(vmId, out var list))
            {
                disksByVm[vmId] = list = [];
            }

            list.Add(new AttachedVirtualDisk(VolumeFiles.NormalisePath(path) ?? path, controllerNumber, location, reference));
        }

        return machines
            .Where(vm => realizedNotes.ContainsKey(vm.Id))
            .Select(vm =>
            {
                var enabledState = vm.Instance.CimInstanceProperties["EnabledState"]?.Value is ushort state ? state : (ushort)0;
                return new VirtualMachine(
                    vm.Id,
                    GetString(vm.Instance, "ElementName") ?? vm.Id.ToString(),
                    VmStateMapper.FromEnabledState(enabledState),
                    enabledState,
                    disksByVm.TryGetValue(vm.Id, out var vmDisks) ? vmDisks : [],
                    realizedNotes[vm.Id]);
            })
            .ToList();
    }

    /// <summary><c>Notes</c> is <c>string[]</c> in the v2 namespace (one entry per line); tolerate a plain string too.</summary>
    private static string? ReadNotes(CimInstance settings) => settings.CimInstanceProperties["Notes"]?.Value switch
    {
        string[] lines => string.Join('\n', lines),
        string text => text,
        _ => null,
    };

    public Task<VirtualDiskSizeResult> GetVirtualDiskSizeAsync(string path, CancellationToken cancellationToken) =>
        Task.Run<VirtualDiskSizeResult>(() =>
        {
            try
            {
                using var session = CimSession.Create(null);
                var service = QuerySingle(session, "SELECT * FROM Msvm_ImageManagementService");
                if (service is null)
                {
                    return new HyperVError("Msvm_ImageManagementService not found; is the Hyper-V role installed?");
                }

                using var parameters = new CimMethodParametersCollection
                {
                    CimMethodParameter.Create("Path", path, CimType.String, CimFlags.In),
                };

                using var result = session.InvokeMethod(Namespace, service, "GetVirtualHardDiskSettingData", parameters);
                var returnValue = Convert.ToUInt32(result.ReturnValue.Value, System.Globalization.CultureInfo.InvariantCulture);
                if (returnValue == ReturnJobStarted && result.OutParameters["Job"]?.Value is CimInstance job
                    && WaitForJob(session, job, cancellationToken) is { } jobError)
                {
                    return new HyperVError($"GetVirtualHardDiskSettingData for {path}: {jobError}");
                }

                if (returnValue is not (ReturnCompleted or ReturnJobStarted))
                {
                    return new HyperVError($"GetVirtualHardDiskSettingData for {path} returned {returnValue}");
                }

                long? size = result.OutParameters["SettingData"]?.Value switch
                {
                    string embedded => ParseMaxInternalSize(embedded),
                    CimInstance instance => instance.CimInstanceProperties["MaxInternalSize"]?.Value is { } value
                        ? Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)
                        : null,
                    _ => null,
                };

                return size is { } bytes
                    ? new VirtualDiskSize(bytes)
                    : new HyperVError($"GetVirtualHardDiskSettingData for {path} returned no MaxInternalSize");
            }
            catch (CimException ex)
            {
                return new HyperVError($"Hyper-V WMI call failed for {path}: {ex.Message} (native error {ex.NativeErrorCode})");
            }
        }, cancellationToken);

    /// <summary>
    /// <c>SettingData</c> is an embedded <c>Msvm_VirtualHardDiskSettingData</c> instance in CIM-XML, e.g.
    /// <c>&lt;INSTANCE&gt;&lt;PROPERTY NAME="MaxInternalSize" TYPE="uint64"&gt;&lt;VALUE&gt;10737418240&lt;/VALUE&gt;...</c>.
    /// </summary>
    internal static long? ParseMaxInternalSize(string embeddedInstance)
    {
        try
        {
            var value = System.Xml.Linq.XDocument.Parse(embeddedInstance)
                .Descendants()
                .Where(e => e.Name.LocalName == "PROPERTY" && (string?)e.Attribute("NAME") == "MaxInternalSize")
                .Select(e => e.Elements().FirstOrDefault(v => v.Name.LocalName == "VALUE")?.Value)
                .FirstOrDefault();
            return ulong.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bytes) && bytes <= long.MaxValue
                ? (long)bytes
                : null;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static List<CimInstance> QueryAllocations(CimSession session, string className, string subType) =>
        session.QueryInstances(Namespace, Wql, $"SELECT * FROM {className} WHERE ResourceSubType = '{subType}'").ToList();

    /// <summary>Runs RemoveResourceSettings and waits for its job. Returns null on success or the error text.</summary>
    private static string? RemoveResourceSettings(CimSession session, CimInstance service, CimInstance setting, CancellationToken cancellationToken)
    {
        using var parameters = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("ResourceSettings", new[] { setting }, CimType.ReferenceArray, CimFlags.In),
        };

        using var result = session.InvokeMethod(Namespace, service, "RemoveResourceSettings", parameters);
        var returnValue = Convert.ToUInt32(result.ReturnValue.Value, System.Globalization.CultureInfo.InvariantCulture);
        return returnValue switch
        {
            ReturnCompleted => null,
            ReturnJobStarted when result.OutParameters["Job"]?.Value is CimInstance job => WaitForJob(session, job, cancellationToken),
            ReturnJobStarted => "WMI reported a job but returned no job reference",
            _ => $"RemoveResourceSettings returned {returnValue}",
        };
    }

    private static string? WaitForJob(CimSession session, CimInstance job, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + JobTimeout;
        while (true)
        {
            var current = session.GetInstance(Namespace, job);
            var state = Convert.ToUInt16(current.CimInstanceProperties["JobState"]?.Value ?? 0, System.Globalization.CultureInfo.InvariantCulture);
            if (state == JobCompleted)
            {
                return null;
            }

            // 2 New, 3 Starting, 4 Running, 5 Suspended, 6 Shutting down are still in progress; 8+ are failures.
            if (state is not (2 or 3 or 4 or 5 or 6))
            {
                var description = GetString(current, "ErrorDescription");
                var code = current.CimInstanceProperties["ErrorCode"]?.Value;
                return $"job ended in state {state}, error {code}: {description}";
            }

            if (DateTime.UtcNow > deadline)
            {
                return $"job did not finish within {JobTimeout.TotalSeconds:0} s (state {state})";
            }

            cancellationToken.WaitHandle.WaitOne(JobPollInterval);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static CimInstance? QuerySingle(CimSession session, string query) =>
        session.QueryInstances(Namespace, Wql, query).FirstOrDefault();

    /// <summary>RASD/SASD InstanceIDs look like <c>Microsoft:{vm or checkpoint guid}\{device}\...</c>.</summary>
    private static Guid OwningVmId(CimInstance setting)
    {
        var instanceId = GetString(setting, "InstanceID");
        const string prefix = "Microsoft:";
        if (instanceId is null || !instanceId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return Guid.Empty;
        }

        var rest = instanceId.AsSpan(prefix.Length);
        var end = rest.IndexOf('\\');
        return Guid.TryParse(end < 0 ? rest : rest[..end], out var id) ? id : Guid.Empty;
    }

    /// <summary>
    /// <c>Parent</c> is a WMI object path such as
    /// <c>\\HOST\root\virtualization\v2:Msvm_ResourceAllocationSettingData.InstanceID="Microsoft:...\\..."</c>.
    /// </summary>
    internal static string? ParentInstanceId(CimInstance setting) => InstanceIdFromObjectPath(GetString(setting, "Parent"));

    internal static string? InstanceIdFromObjectPath(string? objectPath)
    {
        const string marker = "InstanceID=\"";
        if (objectPath is null)
        {
            return null;
        }

        var start = objectPath.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        start += marker.Length;
        var end = objectPath.LastIndexOf('"');
        return end <= start ? null : objectPath[start..end].Replace(@"\\", @"\", StringComparison.Ordinal).Replace("\\\"", "\"", StringComparison.Ordinal);
    }

    internal static string EscapeWql(string value) =>
        value.Replace(@"\", @"\\", StringComparison.Ordinal).Replace("'", @"\'", StringComparison.Ordinal);

    private static string? GetString(CimInstance instance, string property) =>
        instance.CimInstanceProperties[property]?.Value as string;

    private static string[]? GetStringArray(CimInstance instance, string property) =>
        instance.CimInstanceProperties[property]?.Value as string[];
}
