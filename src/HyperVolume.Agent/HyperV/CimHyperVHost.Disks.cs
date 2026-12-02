using System.Globalization;
using System.Text;
using HyperVolume.Agent.Volumes;
using Microsoft.Management.Infrastructure;
using Microsoft.Management.Infrastructure.Serialization;

namespace HyperVolume.Agent.HyperV;

/// <summary>Create, attach and resize. Removal is <see cref="RemoveDiskAsync"/>. Nothing here ever deletes a file.</summary>
public sealed partial class CimHyperVHost
{
    /// <summary>Locations per synthetic SCSI controller.</summary>
    public const int ScsiLocationsPerController = 64;

    /// <summary>Block size for dynamic VHDX; Microsoft's recommendation for Linux guests.</summary>
    public const uint DynamicBlockSizeBytes = 1024 * 1024;

    private const string RasdClass = "Msvm_ResourceAllocationSettingData";
    private const string SasdClass = "Msvm_StorageAllocationSettingData";
    private const ushort VhdTypeDynamic = 3;
    private const ushort VhdFormatVhdx = 3;
    private const uint LogicalSectorSizeBytes = 512;
    private const uint PhysicalSectorSizeBytes = 4096;

    public Task<DiskCreateResult> CreateVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken) =>
        Task.Run<DiskCreateResult>(() =>
        {
            try
            {
                using var session = CimSession.Create(null);
                var service = QuerySingle(session, "SELECT * FROM Msvm_ImageManagementService");
                if (service is null)
                {
                    return new HyperVError("Msvm_ImageManagementService not found; is the Hyper-V role installed?");
                }

                using var settings = new CimInstance("Msvm_VirtualHardDiskSettingData", Namespace);
                settings.CimInstanceProperties.Add(CimProperty.Create("Type", VhdTypeDynamic, CimType.UInt16, CimFlags.None));
                settings.CimInstanceProperties.Add(CimProperty.Create("Format", VhdFormatVhdx, CimType.UInt16, CimFlags.None));
                settings.CimInstanceProperties.Add(CimProperty.Create("Path", path, CimType.String, CimFlags.None));
                settings.CimInstanceProperties.Add(CimProperty.Create("MaxInternalSize", (ulong)sizeBytes, CimType.UInt64, CimFlags.None));
                settings.CimInstanceProperties.Add(CimProperty.Create("BlockSize", DynamicBlockSizeBytes, CimType.UInt32, CimFlags.None));
                settings.CimInstanceProperties.Add(CimProperty.Create("LogicalSectorSize", LogicalSectorSizeBytes, CimType.UInt32, CimFlags.None));
                settings.CimInstanceProperties.Add(CimProperty.Create("PhysicalSectorSize", PhysicalSectorSizeBytes, CimType.UInt32, CimFlags.None));

                using var parameters = new CimMethodParametersCollection
                {
                    CimMethodParameter.Create("VirtualDiskSettingData", ToEmbeddedString(settings), CimType.String, CimFlags.In),
                };

                var (result, error) = InvokeAndWait(session, service, "CreateVirtualHardDisk", parameters, cancellationToken);
                using (result)
                {
                    if (error is not null)
                    {
                        return new HyperVError($"Creating {path}: {error}");
                    }
                }

                logger.LogDebug("Created {Path} ({SizeBytes} bytes, dynamic VHDX)", path, sizeBytes);
                return new VirtualDiskCreated(path, sizeBytes);
            }
            catch (CimException ex)
            {
                return new HyperVError($"Hyper-V WMI call failed creating {path}: {ex.Message} (native error {ex.NativeErrorCode})");
            }
        }, cancellationToken);

    public Task<DiskResizeResult> ResizeVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken) =>
        Task.Run<DiskResizeResult>(() =>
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
                    CimMethodParameter.Create("MaxInternalSize", (ulong)sizeBytes, CimType.UInt64, CimFlags.In),
                };

                var (result, error) = InvokeAndWait(session, service, "ResizeVirtualHardDisk", parameters, cancellationToken);
                using (result)
                {
                    if (error is not null)
                    {
                        return new HyperVError($"Resizing {path}: {error}");
                    }
                }

                logger.LogDebug("Resized {Path} to {SizeBytes} bytes", path, sizeBytes);
                return new VirtualDiskResized(path, sizeBytes);
            }
            catch (CimException ex)
            {
                return new HyperVError($"Hyper-V WMI call failed resizing {path}: {ex.Message} (native error {ex.NativeErrorCode})");
            }
        }, cancellationToken);

    public Task<DiskAttachResult> AttachDiskAsync(Guid vmId, string path, CancellationToken cancellationToken) =>
        Task.Run<DiskAttachResult>(() =>
        {
            try
            {
                using var session = CimSession.Create(null);
                return Attach(session, vmId, path, cancellationToken);
            }
            catch (CimException ex)
            {
                return new HyperVError($"Hyper-V WMI call failed attaching {path}: {ex.Message} (native error {ex.NativeErrorCode})");
            }
        }, cancellationToken);

    private DiskAttachResult Attach(CimSession session, Guid vmId, string path, CancellationToken cancellationToken)
    {
        var service = QuerySingle(session, "SELECT * FROM Msvm_VirtualSystemManagementService");
        if (service is null)
        {
            return new HyperVError("Msvm_VirtualSystemManagementService not found; is the Hyper-V role installed?");
        }

        var systemSettings = QuerySingle(session,
            $"SELECT * FROM Msvm_VirtualSystemSettingData WHERE VirtualSystemIdentifier = '{vmId}' AND VirtualSystemType = '{RealizedSystemType}'");
        if (systemSettings is null)
        {
            return new HyperVError($"VM {vmId} not found on this host");
        }

        // Same controller order as QueryMachines, so controller numbers match the inventory.
        var controllers = QueryAllocations(session, RasdClass, ScsiControllerSubType)
            .Where(c => OwningVmId(c) == vmId)
            .OrderBy(c => int.TryParse(GetString(c, "Address"), out var address) ? address : int.MaxValue)
            .ThenBy(c => GetString(c, "InstanceID"), StringComparer.OrdinalIgnoreCase)
            .Select(c => GetString(c, "InstanceID") ?? "")
            .ToList();

        // Everything that takes a slot: disk drives (with or without media), DVD drives, anything else on the controller.
        var occupied = session.QueryInstances(Namespace, Wql, $"SELECT * FROM {RasdClass} WHERE InstanceID LIKE 'Microsoft:{vmId}%'")
            .Where(r => OwningVmId(r) == vmId && ParentInstanceId(r) is not null)
            .Select(r => (Controller: ParentInstanceId(r)!, Location: int.TryParse(GetString(r, "AddressOnParent"), out var l) ? l : -1))
            .ToList();

        if (ChooseSlot(controllers, occupied) is not { } slot)
        {
            return new NoFreeScsiSlot(controllers.Count);
        }

        var controllerId = controllers[slot.ControllerNumber];
        var driveDefault = DefaultSetting(session, RasdClass, DiskDriveSubType);
        var diskDefault = DefaultSetting(session, SasdClass, VirtualHardDiskSubType);
        if (driveDefault is null || diskDefault is null)
        {
            return new HyperVError("Hyper-V default disk drive / virtual hard disk settings not found");
        }

        using var drive = new CimInstance(driveDefault);
        drive.CimInstanceProperties["Parent"].Value = ObjectPath(RasdClass, controllerId);
        drive.CimInstanceProperties["AddressOnParent"].Value = slot.Location.ToString(CultureInfo.InvariantCulture);
        var (driveId, driveError) = AddResourceSetting(session, service, systemSettings, drive, cancellationToken);
        driveId ??= driveError is null ? FindChildInstanceId(session, RasdClass, vmId, controllerId, slot.Location) : null;
        if (driveError is not null || driveId is null)
        {
            return new HyperVError($"Adding a disk drive at SCSI {slot.ControllerNumber}:{slot.Location}: {driveError ?? "the new drive could not be found"}");
        }

        using var disk = new CimInstance(diskDefault);
        disk.CimInstanceProperties["Parent"].Value = ObjectPath(RasdClass, driveId);
        disk.CimInstanceProperties["HostResource"].Value = new[] { path };
        var (diskId, diskError) = AddResourceSetting(session, service, systemSettings, disk, cancellationToken);
        diskId ??= diskError is null ? FindChildInstanceId(session, SasdClass, vmId, driveId, location: null) : null;
        if (diskError is not null || diskId is null)
        {
            // Don't leave an empty drive behind.
            var cleanup = QuerySingle(session, $"SELECT * FROM {RasdClass} WHERE InstanceID = '{EscapeWql(driveId)}'") is { } emptyDrive
                ? RemoveResourceSettings(session, service, emptyDrive, cancellationToken)
                : null;
            return new HyperVError($"Inserting {path} at SCSI {slot.ControllerNumber}:{slot.Location}: {diskError ?? "the new disk could not be found"}"
                + (cleanup is null ? "" : $"; removing the empty drive also failed: {cleanup}"));
        }

        logger.LogDebug("Attached {Path} to VM {VmId} at SCSI {Controller}:{Location}", path, vmId, slot.ControllerNumber, slot.Location);
        return new AttachedVirtualDisk(VolumeFiles.NormalisePath(path) ?? path, slot.ControllerNumber, slot.Location, new DiskWmiReference(diskId, driveId));
    }

    /// <summary>Lowest free location on the first controller that has one. <paramref name="controllers"/> are InstanceIDs in controller order.</summary>
    internal static (int ControllerNumber, int Location)? ChooseSlot(IReadOnlyList<string> controllers, IEnumerable<(string Controller, int Location)> occupied)
    {
        var taken = occupied.ToLookup(o => o.Controller, o => o.Location, StringComparer.OrdinalIgnoreCase);
        for (var number = 0; number < controllers.Count; number++)
        {
            var used = taken[controllers[number]].ToHashSet();
            for (var location = 0; location < ScsiLocationsPerController; location++)
            {
                if (!used.Contains(location))
                {
                    return (number, location);
                }
            }
        }

        return null;
    }

    /// <summary>WMI object path, the format Hyper-V uses for <c>Parent</c>.</summary>
    internal static string ObjectPath(string className, string instanceId) =>
        $@"\\{Environment.MachineName}\{Namespace}:{className}.InstanceID=""{instanceId.Replace(@"\", @"\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}""";

    /// <summary>An instance as an embedded-instance string (DMTF CIM-XML), as Hyper-V methods expect.</summary>
    internal static string ToEmbeddedString(CimInstance instance)
    {
        using var serializer = CimSerializer.Create();
        return Encoding.Unicode.GetString(serializer.Serialize(instance, InstanceSerializationOptions.None));
    }

    /// <summary>The template setting (<c>Microsoft:Definition\...\Default</c>) for a resource subtype.</summary>
    private static CimInstance? DefaultSetting(CimSession session, string className, string subType) =>
        QueryAllocations(session, className, subType).FirstOrDefault(s =>
            GetString(s, "InstanceID") is { } id
            && id.StartsWith("Microsoft:Definition", StringComparison.OrdinalIgnoreCase)
            && id.EndsWith(@"\Default", StringComparison.OrdinalIgnoreCase));

    private static string? FindChildInstanceId(CimSession session, string className, Guid vmId, string parentInstanceId, int? location) =>
        session.QueryInstances(Namespace, Wql, $"SELECT * FROM {className} WHERE InstanceID LIKE 'Microsoft:{vmId}%'")
            .Where(s => string.Equals(ParentInstanceId(s), parentInstanceId, StringComparison.OrdinalIgnoreCase))
            .Where(s => location is null || GetString(s, "AddressOnParent") == location.Value.ToString(CultureInfo.InvariantCulture))
            .Select(s => GetString(s, "InstanceID"))
            .FirstOrDefault();

    /// <summary>AddResourceSettings for one setting. Returns the new setting's InstanceID (when WMI reports it) or an error.</summary>
    private static (string? InstanceId, string? Error) AddResourceSetting(
        CimSession session, CimInstance service, CimInstance systemSettings, CimInstance setting, CancellationToken cancellationToken)
    {
        using var parameters = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("AffectedConfiguration", systemSettings, CimType.Reference, CimFlags.In),
            CimMethodParameter.Create("ResourceSettings", new[] { ToEmbeddedString(setting) }, CimType.StringArray, CimFlags.In),
        };

        var (result, error) = InvokeAndWait(session, service, "AddResourceSettings", parameters, cancellationToken);
        using (result)
        {
            if (error is not null)
            {
                return (null, error);
            }

            var resulting = result.OutParameters["ResultingResourceSettings"]?.Value as CimInstance[];
            return (resulting is { Length: > 0 } ? GetString(resulting[0], "InstanceID") : null, null);
        }
    }

    /// <summary>Invokes a method and waits for its job. The caller disposes the result.</summary>
    private static (CimMethodResult Result, string? Error) InvokeAndWait(
        CimSession session, CimInstance target, string method, CimMethodParametersCollection parameters, CancellationToken cancellationToken)
    {
        var result = session.InvokeMethod(Namespace, target, method, parameters);
        var returnValue = Convert.ToUInt32(result.ReturnValue.Value, CultureInfo.InvariantCulture);
        var error = returnValue switch
        {
            ReturnCompleted => null,
            ReturnJobStarted when result.OutParameters["Job"]?.Value is CimInstance job => WaitForJob(session, job, cancellationToken),
            ReturnJobStarted => "WMI reported a job but returned no job reference",
            _ => $"{method} returned {returnValue}",
        };
        return (result, error);
    }
}
