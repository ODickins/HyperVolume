using System.Globalization;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Shared;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;
using Microsoft.Management.Infrastructure;

namespace HyperVolume.Agent.HyperV;

/// <summary>
/// <see cref="ISharedDiskHost"/> over the Hyper-V WMI provider (<c>root\virtualization\v2</c>, CIM). Kept thin and apart
/// from <see cref="CimHyperVHost"/> (plan 07 D2: the CIM code it needs is duplicated here, never moved, so the existing
/// host is untouched). Every call runs on its own <see cref="CimCalls"/> (operation timeout <c>Agent:HyperVTimeoutSeconds</c>,
/// job waits max(2 min, timeout)); in the service it sits behind <see cref="GuardedSharedDiskHost"/>.
/// </summary>
/// <remarks>
/// <b>Verify on a host</b> (plan 07 real-host test 1): <c>CreateVirtualHardDisk</c> with Format 4 makes the
/// <c>.vhds</c> and its member; <c>GetVHDSetInformation</c>'s parameter and <c>AllPaths</c> property;
/// <c>ValidatePersistentReservationSupport</c> with a folder argument; <c>ResizeVirtualHardDisk</c> online on a
/// <c>.vhds</c>; the SASD's <c>PersistentReservationsSupported</c> and whether <c>HostResource</c> reads back as the
/// <c>.vhds</c> or the member; <c>AutomaticCriticalErrorAction</c> values (0 None, 1 Pause).
/// </remarks>
public sealed class CimSharedDiskHost(ILogger<CimSharedDiskHost> logger, ScsiControllerResolver controllerResolver, IVhdRootState root, AgentOptions? agent = null) : ISharedDiskHost
{
    private const string Namespace = @"root\virtualization\v2";
    private const string Wql = "WQL";
    private const string RealizedSystemType = "Microsoft:Hyper-V:System:Realized";
    private const string ScsiControllerSubType = "Microsoft:Hyper-V:Synthetic SCSI Controller";
    private const string DiskDriveSubType = "Microsoft:Hyper-V:Synthetic Disk Drive";
    private const string VirtualHardDiskSubType = "Microsoft:Hyper-V:Virtual Hard Disk";
    private const string RasdClass = "Msvm_ResourceAllocationSettingData";
    private const string SasdClass = "Msvm_StorageAllocationSettingData";
    private const uint ReturnCompleted = 0;
    private const uint ReturnJobStarted = 4096;
    private const ushort JobCompleted = 7;
    private const ushort VhdTypeDynamic = 3;
    private const ushort VhdFormatVhdSet = 4;
    private const uint LogicalSectorSizeBytes = 512;
    private const uint PhysicalSectorSizeBytes = 4096;

    /// <summary><c>GetVHDSetInformation</c>'s <c>AdditionalInformation</c> value asking for the paths (<b>verify on a host</b>).</summary>
    private const ushort VhdSetInformationPaths = 1;

    private static readonly TimeSpan JobPollInterval = TimeSpan.FromMilliseconds(250);
    private readonly TimeSpan _timeout = agent?.HyperVTimeout ?? TimeSpan.FromSeconds(AgentOptions.DefaultHyperVTimeoutSeconds);

    public Task<VhdSetCreateResult> CreateVhdSetAsync(string path, long sizeBytes, CancellationToken cancellationToken) =>
        RunAsync<VhdSetCreateResult>($"Hyper-V WMI call creating VHD Set {path}", cancellationToken, session =>
        {
            if (ImageService(session) is not { } service)
            {
                return new HyperVError("Msvm_ImageManagementService not found; is the Hyper-V role installed?");
            }

            using var settings = new CimInstance("Msvm_VirtualHardDiskSettingData", Namespace);
            settings.CimInstanceProperties.Add(CimProperty.Create("Type", VhdTypeDynamic, CimType.UInt16, CimFlags.None));
            settings.CimInstanceProperties.Add(CimProperty.Create("Format", VhdFormatVhdSet, CimType.UInt16, CimFlags.None));
            settings.CimInstanceProperties.Add(CimProperty.Create("Path", path, CimType.String, CimFlags.None));
            settings.CimInstanceProperties.Add(CimProperty.Create("MaxInternalSize", (ulong)sizeBytes, CimType.UInt64, CimFlags.None));
            settings.CimInstanceProperties.Add(CimProperty.Create("BlockSize", CimHyperVHost.DynamicBlockSizeBytes, CimType.UInt32, CimFlags.None));
            settings.CimInstanceProperties.Add(CimProperty.Create("LogicalSectorSize", LogicalSectorSizeBytes, CimType.UInt32, CimFlags.None));
            settings.CimInstanceProperties.Add(CimProperty.Create("PhysicalSectorSize", PhysicalSectorSizeBytes, CimType.UInt32, CimFlags.None));
            using var parameters = new CimMethodParametersCollection
            {
                CimMethodParameter.Create("VirtualDiskSettingData", CimHyperVHost.ToEmbeddedString(settings), CimType.String, CimFlags.In),
            };

            var (result, error) = InvokeAndWait(session, service, "CreateVirtualHardDisk", parameters);
            using (result)
            {
                return error is null ? new VhdSetCreated(path, sizeBytes) : new HyperVError($"Creating VHD Set {path}: {error}", error.Code);
            }
        });

    public Task<VhdSetMembersResult> GetVhdSetMembersAsync(string path, CancellationToken cancellationToken) =>
        RunAsync<VhdSetMembersResult>($"Hyper-V WMI call reading VHD Set {path}", cancellationToken, session =>
        {
            if (ImageService(session) is not { } service)
            {
                return new HyperVError("Msvm_ImageManagementService not found; is the Hyper-V role installed?");
            }

            using var parameters = new CimMethodParametersCollection
            {
                CimMethodParameter.Create("VHDSetPath", path, CimType.String, CimFlags.In),
                CimMethodParameter.Create("AdditionalInformation", new[] { VhdSetInformationPaths }, CimType.UInt16Array, CimFlags.In),
            };

            var (result, error) = InvokeAndWait(session, service, "GetVHDSetInformation", parameters);
            using (result)
            {
                if (error is not null)
                {
                    return new HyperVError($"GetVHDSetInformation for {path}: {error}", error.Code);
                }

                var paths = result.OutParameters["Information"]?.Value switch
                {
                    string embedded => ParseAllPaths(embedded),
                    CimInstance instance => instance.CimInstanceProperties["AllPaths"]?.Value as string[],
                    _ => null,
                };
                return paths is null
                    ? new HyperVError($"GetVHDSetInformation for {path} returned no AllPaths")
                    : new VhdSetMembers([.. paths.Select(p => VolumeFiles.NormalisePath(p) ?? p)]);
            }
        });

    public Task<SharedStorageResult> ValidateSharedStorageAsync(string path, CancellationToken cancellationToken) =>
        RunAsync<SharedStorageResult>($"Hyper-V WMI call validating persistent reservations for {path}", cancellationToken, session =>
        {
            if (ImageService(session) is not { } service)
            {
                return new HyperVError("Msvm_ImageManagementService not found; is the Hyper-V role installed?");
            }

            using var parameters = new CimMethodParametersCollection
            {
                CimMethodParameter.Create("Path", path, CimType.String, CimFlags.In),
            };

            var (result, error) = InvokeAndWait(session, service, "ValidatePersistentReservationSupport", parameters);
            using (result)
            {
                // Only a job error whose text clearly says "not supported" means unsupported storage; any other job
                // error or failed call is a HyperVError (retryable; verify on a host which texts Hyper-V gives).
                return error switch
                {
                    null => new SharedStorageSupported(),
                    _ when SaysNotSupported(error) => new SharedStorageUnsupported(error.Description),
                    _ => new HyperVError($"ValidatePersistentReservationSupport for {path}: {error}", error.Code),
                };
            }
        });

    public Task<DiskAttachResult> AttachSharedDiskAsync(Guid vmId, string path, CancellationToken cancellationToken)
    {
        // Last line of defence (the guard refuses first): only a shared volume's disk.vhds.
        if (root.Path is not { } rootPath || SharedVolumeFiles.ParseDisk(rootPath, path) is not { IsMember: false })
        {
            return Task.FromResult<DiskAttachResult>(new HyperVError($"Refusing to attach {path} with persistent reservations: not a shared volume's disk.vhds."));
        }

        return RunAsync<DiskAttachResult>($"Hyper-V WMI call attaching shared disk {path}", cancellationToken, session => Attach(session, vmId, path));
    }

    public Task<DiskRemovalResult> RemoveSharedDiskAsync(Guid vmId, AttachedVirtualDisk disk, IReadOnlyCollection<string> recordedMembers, CancellationToken cancellationToken)
    {
        // Last line of defence (the guard refuses first): the .vhds, or a member volume.json records; never another .avhdx.
        if (root.Path is not { } rootPath || !SharedVolumeFiles.IsRemovable(rootPath, disk.Path, recordedMembers))
        {
            return Task.FromResult<DiskRemovalResult>(new HyperVError($"Refusing to remove {disk.Path} from VM {vmId}: not a shared volume's disk.vhds or recorded member."));
        }

        return RunAsync<DiskRemovalResult>($"Hyper-V WMI call removing shared disk {disk.Path} from VM {vmId}", cancellationToken, session =>
        {
            var service = QuerySingle(session, "SELECT * FROM Msvm_VirtualSystemManagementService");
            if (service is null)
            {
                return new HyperVError("Msvm_VirtualSystemManagementService not found; is the Hyper-V role installed?");
            }

            var diskSetting = QuerySingle(session, $"SELECT * FROM {SasdClass} WHERE InstanceID = '{CimHyperVHost.EscapeWql(disk.Reference.DiskSettingInstanceId)}'");
            if (diskSetting is not null && OwningVmId(diskSetting) == vmId && RemoveResourceSettings(session, service, diskSetting) is { } diskError)
            {
                return new HyperVError($"Removing shared disk {disk.Path}: {diskError}", diskError.Code);
            }

            var driveSetting = QuerySingle(session, $"SELECT * FROM {RasdClass} WHERE InstanceID = '{CimHyperVHost.EscapeWql(disk.Reference.DriveSettingInstanceId)}'");
            if (driveSetting is not null && OwningVmId(driveSetting) == vmId && RemoveResourceSettings(session, service, driveSetting) is { } driveError)
            {
                return new HyperVError($"Shared disk removed, but removing its drive at SCSI {disk.ControllerNumber}:{disk.ControllerLocation} failed: {driveError}", driveError.Code);
            }

            return new DiskRemoved();
        });
    }

    public Task<DiskResizeResult> ResizeVhdSetAsync(string path, long sizeBytes, CancellationToken cancellationToken) =>
        RunAsync<DiskResizeResult>($"Hyper-V WMI call resizing VHD Set {path}", cancellationToken, session =>
        {
            if (ImageService(session) is not { } service)
            {
                return new HyperVError("Msvm_ImageManagementService not found; is the Hyper-V role installed?");
            }

            // Defence in depth: read MaxInternalSize first and never shrink (a VHD Set can't be shrunk safely under OCFS2).
            switch (ReadInfo(session, service, path).Value)
            {
                case VirtualDiskInfo info when sizeBytes < info.VirtualSizeBytes:
                    return new HyperVError($"Refusing to shrink VHD Set {path} from {info.VirtualSizeBytes} to {sizeBytes} bytes");
                case HyperVError readError:
                    return new HyperVError($"Not resizing VHD Set {path}: its size can't be read first ({readError.Message})", readError.WmiCode, readError.TimedOut);
            }

            using var parameters = new CimMethodParametersCollection
            {
                CimMethodParameter.Create("Path", path, CimType.String, CimFlags.In),
                CimMethodParameter.Create("MaxInternalSize", (ulong)sizeBytes, CimType.UInt64, CimFlags.In),
            };

            var (result, error) = InvokeAndWait(session, service, "ResizeVirtualHardDisk", parameters);
            using (result)
            {
                return error is null ? new VirtualDiskResized(path, sizeBytes) : new HyperVError($"Resizing VHD Set {path}: {error}", error.Code);
            }
        });

    public Task<VirtualDiskInfoResult> GetVhdSetInfoAsync(string path, CancellationToken cancellationToken) =>
        RunAsync<VirtualDiskInfoResult>($"Hyper-V WMI call reading VHD Set {path}", cancellationToken, session =>
            ImageService(session) is { } service
                ? ReadInfo(session, service, path)
                : new HyperVError("Msvm_ImageManagementService not found; is the Hyper-V role installed?"));

    /// <summary><c>GetVirtualHardDiskSettingData</c> on the <c>.vhds</c>: size and disk ID.</summary>
    private static VirtualDiskInfoResult ReadInfo(CimCalls session, CimInstance service, string path)
    {
        using var parameters = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("Path", path, CimType.String, CimFlags.In),
        };

        var (result, error) = InvokeAndWait(session, service, "GetVirtualHardDiskSettingData", parameters);
        using (result)
        {
            if (error is not null)
            {
                return new HyperVError($"GetVirtualHardDiskSettingData for {path}: {error}", error.Code);
            }

            var info = result.OutParameters["SettingData"]?.Value is string embedded ? CimHyperVHost.ParseDiskInfo(path, embedded) : null;
            return info is null ? new HyperVError($"GetVirtualHardDiskSettingData for {path} returned no MaxInternalSize") : info;
        }
    }

    public Task<CriticalErrorActionResult> GetCriticalErrorActionAsync(Guid vmId, CancellationToken cancellationToken) =>
        RunAsync<CriticalErrorActionResult>($"Hyper-V WMI call reading the critical error action of VM {vmId}", cancellationToken, session =>
        {
            var settings = QuerySingle(session,
                $"SELECT AutomaticCriticalErrorAction FROM Msvm_VirtualSystemSettingData WHERE VirtualSystemIdentifier = '{vmId}' AND VirtualSystemType = '{RealizedSystemType}'");
            if (settings is null)
            {
                return new HyperVError($"VM {vmId} not found on this host");
            }

            return new CriticalErrorActionRead(CriticalErrorActionFrom(settings.CimInstanceProperties["AutomaticCriticalErrorAction"]?.Value));
        });

    /// <summary>
    /// Only a job that clearly says the storage doesn't support persistent reservations is "unsupported" (the create is
    /// then rolled back); any other failure is a <see cref="HyperVError"/> and the <c>creating</c> record stays for a retry.
    /// <b>Verify on a host</b> the job's error code and text for unsupported storage; until then the match is on the text.
    /// </summary>
    internal static bool SaysNotSupported(WmiFailure error) =>
        error.Code.StartsWith("job error", StringComparison.Ordinal)
        && (error.Description.Contains("not supported", StringComparison.OrdinalIgnoreCase)
            || error.Description.Contains("does not support", StringComparison.OrdinalIgnoreCase)
            || error.Description.Contains("doesn't support", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The default SASD can carry a shared VHD Set (it has <c>PersistentReservationsSupported</c>), checked before a drive is
    /// added so a host that can't share never gets an empty drive. Null = fine; otherwise why not.
    /// </summary>
    internal static string? SasdProblem(IEnumerable<string> propertyNames) =>
        propertyNames.Contains("PersistentReservationsSupported", StringComparer.OrdinalIgnoreCase)
            ? null
            : "the default virtual hard disk settings have no PersistentReservationsSupported property (this host can't attach shared VHD Sets)";

    /// <summary><c>AutomaticCriticalErrorAction</c>: 0 None, 1 Pause (<b>verify on a host</b>).</summary>
    internal static VmCriticalErrorAction CriticalErrorActionFrom(object? value) =>
        (value is null ? null : Convert.ToString(value, CultureInfo.InvariantCulture)) switch
        {
            "0" => VmCriticalErrorAction.None,
            "1" => VmCriticalErrorAction.Pause,
            _ => VmCriticalErrorAction.Unknown,
        };

    /// <summary><c>AllPaths</c> from the embedded <c>Msvm_VHDSetInformation</c> (CIM-XML: <c>PROPERTY.ARRAY</c> of <c>VALUE</c>s).</summary>
    internal static string[]? ParseAllPaths(string embeddedInstance)
    {
        try
        {
            var property = System.Xml.Linq.XDocument.Parse(embeddedInstance)
                .Descendants()
                .FirstOrDefault(e => e.Attribute("NAME") is { } name && string.Equals(name.Value, "AllPaths", StringComparison.OrdinalIgnoreCase));
            return property?.Descendants().Where(v => v.Name.LocalName == "VALUE").Select(v => v.Value).ToArray();
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private DiskAttachResult Attach(CimCalls session, Guid vmId, string path)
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

        var driveDefault = DefaultSetting(session, RasdClass, DiskDriveSubType);
        var diskDefault = DefaultSetting(session, SasdClass, VirtualHardDiskSubType);
        if (driveDefault is null || diskDefault is null)
        {
            return new HyperVError("Hyper-V default disk drive / virtual hard disk settings not found");
        }

        if (SasdProblem(diskDefault.CimInstanceProperties.Select(p => p.Name)) is { } sasdProblem)
        {
            return new HyperVError($"Not attaching shared disk {path}: {sasdProblem}");
        }

        // The exclusive attach's slot rules (existing SCSI controllers only, lowest free location, one retry when
        // something outside the agent took the slot), with the same resolver and occupancy rule.
        IReadOnlyList<ScsiController> vmControllers = [];
        (int ControllerNumber, int Location) slot = default;
        string? driveId = null;
        WmiFailure? driveError = null;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var index = QueryControllers(session);
            vmControllers = index.ForVm(vmId);
            var occupancy = QueryOccupancy(session, index, $"Microsoft:{vmId}%");
            if (CimHyperVHost.ChooseSlot([.. vmControllers.Select(c => c.InstanceId)], occupancy.Select(o => (o.Controller.InstanceId, o.Location))) is not { } chosen)
            {
                return new NoFreeScsiSlot(vmControllers.Count, CimHyperVHost.SlotUsage(vmControllers, occupancy).UsedSlots);
            }

            slot = chosen;
            var controllerId = vmControllers[slot.ControllerNumber].InstanceId;
            using var drive = new CimInstance(driveDefault);
            drive.CimInstanceProperties["Parent"].Value = CimHyperVHost.ObjectPath(RasdClass, controllerId);
            drive.CimInstanceProperties["AddressOnParent"].Value = slot.Location.ToString(CultureInfo.InvariantCulture);
            (driveId, driveError) = AddResourceSetting(session, service, systemSettings, drive);
            driveId ??= driveError is null ? FindChildInstanceId(session, RasdClass, vmId, controllerId, slot.Location) : null;
            if (driveError is null)
            {
                break;
            }

            logger.LogWarning("Adding a disk drive for a shared disk to VM {VmId} at SCSI {Controller}:{Location} failed (attempt {Attempt}): {Error}",
                vmId, slot.ControllerNumber, slot.Location, attempt, driveError);
        }

        if (driveError is not null || driveId is null)
        {
            return new HyperVError($"Adding a disk drive at SCSI {slot.ControllerNumber}:{slot.Location}: {driveError?.Description ?? "the new drive could not be found"}", driveError?.Code);
        }

        string? diskId;
        WmiFailure? diskError;
        try
        {
            using var disk = new CimInstance(diskDefault);
            disk.CimInstanceProperties["Parent"].Value = CimHyperVHost.ObjectPath(RasdClass, driveId);
            disk.CimInstanceProperties["HostResource"].Value = new[] { path };
            // Shared VHD Set: persistent reservations on, no snapshot (plan 07 D2).
            disk.CimInstanceProperties["PersistentReservationsSupported"].Value = true;
            if (disk.CimInstanceProperties["SnapshotId"] is { } snapshot)
            {
                snapshot.Value = "";
            }

            (diskId, diskError) = AddResourceSetting(session, service, systemSettings, disk);
            diskId ??= diskError is null ? FindChildInstanceId(session, SasdClass, vmId, driveId, location: null) : null;
        }
        catch
        {
            // Never leave an empty drive behind, whatever failed after it was added (best effort; the original error wins).
            try
            {
                if (QuerySingle(session, $"SELECT * FROM {RasdClass} WHERE InstanceID = '{CimHyperVHost.EscapeWql(driveId)}'") is { } emptyDrive)
                {
                    RemoveResourceSettings(session, service, emptyDrive);
                }
            }
            catch (Exception cleanupError) when (cleanupError is CimException or OperationCanceledException)
            {
                logger.LogWarning("Removing the empty drive left by a failed shared attach to VM {VmId} failed: {Error}", vmId, cleanupError.Message);
            }

            throw;
        }

        if (diskError is not null || diskId is null)
        {
            var cleanup = QuerySingle(session, $"SELECT * FROM {RasdClass} WHERE InstanceID = '{CimHyperVHost.EscapeWql(driveId)}'") is { } emptyDrive
                ? RemoveResourceSettings(session, service, emptyDrive)
                : null;
            return new HyperVError($"Inserting shared disk {path} at SCSI {slot.ControllerNumber}:{slot.Location}: {diskError?.Description ?? "the new disk could not be found"}"
                + (cleanup is null ? "" : $"; removing the empty drive also failed: {cleanup}"), diskError?.Code);
        }

        return new AttachedVirtualDisk(VolumeFiles.NormalisePath(path) ?? path, slot.ControllerNumber, slot.Location,
            new DiskWmiReference(diskId, driveId), vmControllers[slot.ControllerNumber].VmbusId);
    }

    private Task<TResult> RunAsync<TResult>(string what, CancellationToken cancellationToken, Func<CimCalls, TResult> body)
        where TResult : notnull =>
        Task.Run(() =>
        {
            CimCalls? session = null;
            try
            {
                session = new CimCalls(_timeout, cancellationToken);
                return body(session);
            }
            catch (Exception ex) when (session is { TimedOut: true } && ex is CimException or OperationCanceledException)
            {
                return Fail<TResult>(HyperVError.Timeout($"{what}: Hyper-V didn't answer in time ({ex.Message})"));
            }
            catch (CimException ex)
            {
                return Fail<TResult>(new HyperVError($"{what} failed: {ex.Message} (native error {ex.NativeErrorCode})", $"native error {ex.NativeErrorCode}"));
            }
            finally
            {
                session?.Dispose();
            }
        }, cancellationToken);

    /// <summary>Every result union here has a <see cref="HyperVError"/> case with an implicit conversion.</summary>
    private static TResult Fail<TResult>(HyperVError error) => (TResult)(typeof(TResult) switch
    {
        var t when t == typeof(VhdSetCreateResult) => (object)(VhdSetCreateResult)error,
        var t when t == typeof(VhdSetMembersResult) => (VhdSetMembersResult)error,
        var t when t == typeof(SharedStorageResult) => (SharedStorageResult)error,
        var t when t == typeof(DiskAttachResult) => (DiskAttachResult)error,
        var t when t == typeof(DiskRemovalResult) => (DiskRemovalResult)error,
        var t when t == typeof(DiskResizeResult) => (DiskResizeResult)error,
        var t when t == typeof(VirtualDiskInfoResult) => (VirtualDiskInfoResult)error,
        var t when t == typeof(CriticalErrorActionResult) => (CriticalErrorActionResult)error,
        _ => throw new InvalidOperationException($"No HyperVError case on {typeof(TResult).Name}"),
    });

    private static CimInstance? ImageService(CimCalls session) => QuerySingle(session, "SELECT * FROM Msvm_ImageManagementService");

    private ScsiControllerIndex QueryControllers(CimCalls session) =>
        controllerResolver.Index(QueryAllocations(session, RasdClass, ScsiControllerSubType)
            .Select(c => new ScsiControllerSetting(GetString(c, "InstanceID") ?? "", GetString(c, "Address"), c.CimInstanceProperties["VirtualSystemIdentifiers"]?.Value as string[])));

    private static List<(ScsiController Controller, int Location)> QueryOccupancy(CimCalls session, ScsiControllerIndex controllers, string instanceIdLike) =>
        session.QueryInstances(Namespace, Wql,
                $"SELECT InstanceID, Parent, AddressOnParent FROM {RasdClass} WHERE InstanceID LIKE '{CimHyperVHost.EscapeWql(instanceIdLike)}'")
            .Select(r => (InstanceId: GetString(r, "InstanceID"), Parent: CimHyperVHost.ParentInstanceId(r), Address: GetString(r, "AddressOnParent")))
            .Where(r => r.InstanceId is not null && r.Address is not null)
            .Select(r => (Controller: controllers.Resolve(r.InstanceId!, r.Parent), Location: int.TryParse(r.Address, out var l) ? l : -1))
            .Where(r => r.Controller is not null && r.Location is >= 0 and < CimHyperVHost.ScsiLocationsPerController)
            .Select(r => (r.Controller!, r.Location))
            .ToList();

    private static List<CimInstance> QueryAllocations(CimCalls session, string className, string subType) =>
        session.QueryInstances(Namespace, Wql, $"SELECT * FROM {className} WHERE ResourceSubType = '{subType}'").ToList();

    private static CimInstance? DefaultSetting(CimCalls session, string className, string subType) =>
        QueryAllocations(session, className, subType).FirstOrDefault(s =>
            GetString(s, "InstanceID") is { } id
            && id.StartsWith("Microsoft:Definition", StringComparison.OrdinalIgnoreCase)
            && id.EndsWith(@"\Default", StringComparison.OrdinalIgnoreCase));

    private static string? FindChildInstanceId(CimCalls session, string className, Guid vmId, string parentInstanceId, int? location) =>
        session.QueryInstances(Namespace, Wql, $"SELECT * FROM {className} WHERE InstanceID LIKE 'Microsoft:{vmId}%'")
            .Where(s => string.Equals(CimHyperVHost.ParentInstanceId(s), parentInstanceId, StringComparison.OrdinalIgnoreCase))
            .Where(s => location is null || GetString(s, "AddressOnParent") == location.Value.ToString(CultureInfo.InvariantCulture))
            .Select(s => GetString(s, "InstanceID"))
            .FirstOrDefault();

    private static (string? InstanceId, WmiFailure? Error) AddResourceSetting(CimCalls session, CimInstance service, CimInstance systemSettings, CimInstance setting)
    {
        using var parameters = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("AffectedConfiguration", systemSettings, CimType.Reference, CimFlags.In),
            CimMethodParameter.Create("ResourceSettings", new[] { CimHyperVHost.ToEmbeddedString(setting) }, CimType.StringArray, CimFlags.In),
        };

        // Only the attach adds resource settings here: a call that fails without an answer may still have added them.
        var (result, error) = InvokeAndWait(session, service, "AddResourceSettings", parameters, ambiguousOnFailure: true);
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

    private static WmiFailure? RemoveResourceSettings(CimCalls session, CimInstance service, CimInstance setting)
    {
        using var parameters = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("ResourceSettings", new[] { setting }, CimType.ReferenceArray, CimFlags.In),
        };

        var (result, error) = InvokeAndWait(session, service, "RemoveResourceSettings", parameters);
        result.Dispose();
        return error;
    }

    private static (CimMethodResult Result, WmiFailure? Error) InvokeAndWait(CimCalls session, CimInstance target, string method, CimMethodParametersCollection parameters, bool ambiguousOnFailure = false)
    {
        var result = ambiguousOnFailure
            ? Ambiguous(() => session.InvokeMethod(Namespace, target, method, parameters), session.JobTimedOut)
            : session.InvokeMethod(Namespace, target, method, parameters);
        var returnValue = Convert.ToUInt32(result.ReturnValue.Value, CultureInfo.InvariantCulture);
        var error = returnValue switch
        {
            ReturnCompleted => null,
            ReturnJobStarted when result.OutParameters["Job"]?.Value is CimInstance job => WaitForJob(session, job),
            ReturnJobStarted => new WmiFailure("WMI reported a job but returned no job reference", "no job reference"),
            _ => new WmiFailure($"{method} returned {returnValue}", $"returned {returnValue}"),
        };
        return (result, error);
    }

    private static WmiFailure? WaitForJob(CimCalls session, CimInstance job) =>
        WaitForJob(
            () =>
            {
                var current = session.GetInstance(Namespace, job);
                return new JobPoll(
                    Convert.ToUInt16(current.CimInstanceProperties["JobState"]?.Value ?? 0, CultureInfo.InvariantCulture),
                    Convert.ToString(current.CimInstanceProperties["ErrorCode"]?.Value, CultureInfo.InvariantCulture),
                    GetString(current, "ErrorDescription"));
            },
            session.JobTimedOut, session.JobWait, session.Token, () => DateTime.UtcNow, JobPollInterval);

    /// <summary>
    /// Polls a submitted job until a final state: completed means null; another final state gives its failure. Once the job
    /// is submitted it may still complete, so anything that isn't a final state is a <b>timeout</b>, never a definite
    /// answer: a poll that fails (any exception), the job wait running past its cap, or a cancellation each mark the session
    /// timed out (<paramref name="markTimedOut"/>) and throw an <see cref="OperationCanceledException"/>, which the host maps
    /// to <see cref="HyperVError.Timeout"/>.
    /// </summary>
    internal static WmiFailure? WaitForJob(Func<JobPoll> poll, Action markTimedOut, TimeSpan jobWait, CancellationToken token, Func<DateTime> utcNow, TimeSpan interval)
    {
        var deadline = utcNow() + jobWait;
        while (true)
        {
            JobPoll current;
            try
            {
                current = poll();
            }
            catch (Exception ex)
            {
                markTimedOut();
                throw new OperationCanceledException($"the Hyper-V job's state can't be read ({ex.Message}); it may still complete", ex);
            }

            if (current.State == JobCompleted)
            {
                return null;
            }

            // Only Terminated (8), Killed (9) and Exception (10) are definite failures; running states and anything else
            // (a missing state reads as 0, 11 Service, unknown values) keep polling, and at the cap are a timeout.
            if (current.State is 8 or 9 or 10)
            {
                return new WmiFailure($"job ended in state {current.State}, error {current.ErrorCode}: {current.ErrorDescription}", $"job error {current.ErrorCode}");
            }

            if (utcNow() > deadline)
            {
                markTimedOut();
                throw new OperationCanceledException($"the Hyper-V job did not finish within {jobWait.TotalSeconds:0} s (state {current.State})");
            }

            token.WaitHandle.WaitOne(interval);
            if (token.IsCancellationRequested)
            {
                markTimedOut();
                throw new OperationCanceledException("cancelled while the Hyper-V job was still running; it may still complete", token);
            }
        }
    }

    /// <summary>
    /// A mutating call (the attach's <c>AddResourceSettings</c>) that fails without an answer, with any exception (a
    /// <c>CimException</c> that isn't a timeout included), may still have taken effect: the session is marked timed out and
    /// an <see cref="OperationCanceledException"/> thrown, which the host maps to <see cref="HyperVError.Timeout"/>.
    /// </summary>
    internal static T Ambiguous<T>(Func<T> call, Action markTimedOut)
    {
        try
        {
            return call();
        }
        catch (Exception ex)
        {
            markTimedOut();
            if (ex is OperationCanceledException)
            {
                throw;
            }

            throw new OperationCanceledException($"the Hyper-V call failed without an answer ({ex.Message}); it may still have taken effect", ex);
        }
    }

    private static CimInstance? QuerySingle(CimCalls session, string query) => session.QueryInstances(Namespace, Wql, query).FirstOrDefault();

    private static Guid OwningVmId(CimInstance setting) => ScsiControllerResolver.OwningVmId(GetString(setting, "InstanceID"));

    private static string? GetString(CimInstance instance, string property) => instance.CimInstanceProperties[property]?.Value as string;
}

/// <summary>One look at a Hyper-V job: <c>JobState</c>, <c>ErrorCode</c>, <c>ErrorDescription</c>.</summary>
internal readonly record struct JobPoll(ushort State, string? ErrorCode, string? ErrorDescription);
