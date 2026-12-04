using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Volumes;
using Microsoft.Management.Infrastructure;

namespace HyperVolume.Agent.HyperV;

/// <summary>
/// <see cref="IHyperVHost"/> over the Hyper-V WMI provider (<c>root\virtualization\v2</c>) using
/// Microsoft.Management.Infrastructure (CIM) against the local machine.
/// </summary>
/// <remarks>
/// Every call runs on its own <see cref="CimCalls"/>: each CIM operation carries <c>CimOperationOptions</c> with
/// <paramref name="agent"/>'s <c>HyperVTimeoutSeconds</c> and a token cancelled at that deadline, and a call that runs
/// out of time is a <see cref="HyperVError"/> with <see cref="HyperVError.TimedOut"/>, never an exception. In the
/// service (and the CLI) it sits behind <see cref="GuardedHyperVHost"/>, which also abandons a call that ignores the
/// timeout. <b>Verify on a host</b> (a suspended <c>vmms</c>) that a query, <c>GetInstance</c> and <c>InvokeMethod</c>
/// each return within the timeout.
/// </remarks>
public sealed partial class CimHyperVHost(ILogger<CimHyperVHost> logger, ScsiControllerResolver controllerResolver, AgentOptions? agent = null) : IHyperVHost
{
    private readonly TimeSpan _timeout = agent?.HyperVTimeout ?? TimeSpan.FromSeconds(AgentOptions.DefaultHyperVTimeoutSeconds);

    private const string Namespace = @"root\virtualization\v2";
    private const string Wql = "WQL";
    private const string RealizedSystemType = "Microsoft:Hyper-V:System:Realized";
    private const string SnapshotSystemTypePrefix = "Microsoft:Hyper-V:Snapshot:";
    private const string ScsiControllerSubType = "Microsoft:Hyper-V:Synthetic SCSI Controller";
    private const string DiskDriveSubType = "Microsoft:Hyper-V:Synthetic Disk Drive";
    private const string VirtualHardDiskSubType = "Microsoft:Hyper-V:Virtual Hard Disk";
    private const uint ReturnCompleted = 0;
    private const uint ReturnJobStarted = 4096;
    private const ushort JobCompleted = 7;
    private static readonly TimeSpan JobPollInterval = TimeSpan.FromMilliseconds(250);

    public Task<VirtualMachineQueryResult> GetVirtualMachinesAsync(CancellationToken cancellationToken) =>
        RunAsync<VirtualMachineQueryResult>("Hyper-V WMI query", cancellationToken, session => new VirtualMachineList(QueryMachines(session)), error => error);

    /// <summary>
    /// Runs one Hyper-V call on the thread pool with its own <see cref="CimCalls"/>. A CIM error or a cancellation
    /// after the call's time is up is <see cref="HyperVError.Timeout"/>; any other CIM error is a plain
    /// <see cref="HyperVError"/> (<paramref name="what"/>, Hyper-V's text and the native error code).
    /// </summary>
    private Task<TResult> RunAsync<TResult>(string what, CancellationToken cancellationToken, Func<CimCalls, TResult> body, Func<HyperVError, TResult> fail) =>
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
                return fail(HyperVError.Timeout($"{what}: Hyper-V didn't answer in time ({ex.Message}; operations {_timeout.TotalSeconds:0} s, job waits {GuardedHyperVHost.JobWaitFor(_timeout).TotalSeconds:0} s)"));
            }
            catch (CimException ex)
            {
                return fail(new HyperVError($"{what} failed: {ex.Message} (native error {ex.NativeErrorCode})", NativeCode(ex)));
            }
            finally
            {
                session?.Dispose();
            }
        }, cancellationToken);

    public Task<DiskRemovalResult> RemoveDiskAsync(Guid vmId, AttachedVirtualDisk disk, CancellationToken cancellationToken)
    {
        if (CheckpointFiles.IsCheckpointDiskPath(disk.Path))
        {
            // Last line of defence: callers already refuse. The data written since the checkpoint lives in this file.
            return Task.FromResult<DiskRemovalResult>(new HyperVError($"Refusing to remove {disk.Path} from VM {vmId}: it is a checkpoint differencing disk; removing it would lose data."));
        }

        return RunAsync<DiskRemovalResult>($"Hyper-V WMI call removing {disk.Path} from VM {vmId}", cancellationToken, session =>
            {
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
                    if (RemoveResourceSettings(session, service, diskSetting, session.Token) is { } diskError)
                    {
                        return new HyperVError($"Removing disk {disk.Path}: {diskError}", diskError.Code);
                    }
                }

                var driveSetting = QuerySingle(session,
                    $"SELECT * FROM Msvm_ResourceAllocationSettingData WHERE InstanceID = '{EscapeWql(disk.Reference.DriveSettingInstanceId)}'");
                if (driveSetting is not null && OwningVmId(driveSetting) == vmId)
                {
                    if (RemoveResourceSettings(session, service, driveSetting, session.Token) is { } driveError)
                    {
                        return new HyperVError($"Disk removed, but removing its drive at SCSI {disk.ControllerNumber}:{disk.ControllerLocation} failed: {driveError}", driveError.Code);
                    }
                }

                logger.LogDebug("Removed {Path} and its drive from VM {VmId}", disk.Path, vmId);
                return new DiskRemoved();
            }, error => error);
    }

    /// <summary>Every VM's SCSI controllers, numbered and with their VMBus IDs, via the shared resolver.</summary>
    private ScsiControllerIndex QueryControllers(CimCalls session) =>
        controllerResolver.Index(QueryAllocations(session, "Msvm_ResourceAllocationSettingData", ScsiControllerSubType)
            .Select(c => new ScsiControllerSetting(GetString(c, "InstanceID") ?? "", GetString(c, "Address"), GetStringArray(c, "VirtualSystemIdentifiers"))));

    /// <summary>
    /// Every SCSI location in use on this host: any RASD (disk drive with or without media, DVD drive, anything) whose
    /// controller resolves to a SCSI controller. IDE and other parents are ignored. Disks themselves (SASDs) sit in a
    /// drive, not a location, so they aren't counted twice.
    /// </summary>
    private static List<(ScsiController Controller, int Location)> QueryOccupancy(CimCalls session, ScsiControllerIndex controllers, string? instanceIdLike = null) =>
        session.QueryInstances(Namespace, Wql,
                "SELECT InstanceID, Parent, AddressOnParent FROM Msvm_ResourceAllocationSettingData"
                + (instanceIdLike is null ? "" : $" WHERE InstanceID LIKE '{EscapeWql(instanceIdLike)}'"))
            .Select(r => (InstanceId: GetString(r, "InstanceID"), Parent: ParentInstanceId(r), Address: GetString(r, "AddressOnParent")))
            .Where(r => r.InstanceId is not null && r.Address is not null)
            .Select(r => (Controller: controllers.Resolve(r.InstanceId!, r.Parent), Location: int.TryParse(r.Address, out var l) ? l : -1))
            .Where(r => r.Controller is not null && r.Location is >= 0 and < ScsiLocationsPerController)
            .Select(r => (r.Controller!, r.Location))
            .ToList();

    /// <summary>Slot usage of one VM from the host-wide occupancy (distinct locations on its own controllers).</summary>
    internal static ScsiSlotUsage SlotUsage(IReadOnlyList<ScsiController> vmControllers, IEnumerable<(ScsiController Controller, int Location)> occupancy)
    {
        var mine = vmControllers.Select(c => c.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var used = occupancy
            .Where(o => mine.Contains(o.Controller.InstanceId))
            .Select(o => (Controller: o.Controller.InstanceId.ToUpperInvariant(), o.Location))
            .Distinct()
            .Count();
        return new ScsiSlotUsage(vmControllers.Count, used);
    }

    private List<VirtualMachine> QueryMachines(CimCalls session)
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
        var checkpointTypes = new Dictionary<Guid, CheckpointType>();
        var stopActions = new Dictionary<Guid, VmAutomaticStopAction>();
        foreach (var settings in session.QueryInstances(Namespace, Wql,
                     $"SELECT VirtualSystemIdentifier, Notes, UserSnapshotType, AutomaticShutdownAction FROM Msvm_VirtualSystemSettingData WHERE VirtualSystemType = '{RealizedSystemType}'"))
        {
            if (Guid.TryParse(GetString(settings, "VirtualSystemIdentifier"), out var id))
            {
                realizedNotes[id] = ReadNotes(settings);
                checkpointTypes[id] = CheckpointTypeFrom(settings.CimInstanceProperties["UserSnapshotType"]?.Value);
                stopActions[id] = VmStateMapper.StopActionFrom(settings.CimInstanceProperties["AutomaticShutdownAction"]?.Value);
            }
        }

        // Every checkpoint is its own settings object (VirtualSystemType Microsoft:Hyper-V:Snapshot:Realized for
        // standard/production checkpoints, ...:Snapshot:Recovery for the ones backup software takes), whose
        // VirtualSystemIdentifier is the VM's ID.
        var checkpointCounts = session.QueryInstances(Namespace, Wql,
                $"SELECT VirtualSystemIdentifier, VirtualSystemType FROM Msvm_VirtualSystemSettingData WHERE VirtualSystemType LIKE '{SnapshotSystemTypePrefix}%'")
            .Select(s => Guid.TryParse(GetString(s, "VirtualSystemIdentifier"), out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .GroupBy(id => id)
            .ToDictionary(g => g.Key, g => g.Count());

        // Settings for checkpoints share these classes; their InstanceIDs start with the checkpoint's ID, not a VM's,
        // so grouping by VM ID (in the index) drops them.
        var controllers = QueryControllers(session);
        var drives = QueryAllocations(session, "Msvm_ResourceAllocationSettingData", DiskDriveSubType)
            .ToDictionary(d => GetString(d, "InstanceID") ?? "", StringComparer.OrdinalIgnoreCase);
        var disks = QueryAllocations(session, "Msvm_StorageAllocationSettingData", VirtualHardDiskSubType);
        var occupancy = QueryOccupancy(session, controllers);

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

            var controller = controllers.Resolve(driveId, ParentInstanceId(drive));
            if (controller is null || !int.TryParse(GetString(drive, "AddressOnParent"), out var location))
            {
                continue; // Not on a SCSI controller (e.g. IDE on Gen 1), so not ours to manage.
            }

            var reference = new DiskWmiReference(GetString(disk, "InstanceID") ?? "", driveId);
            if (!disksByVm.TryGetValue(vmId, out var list))
            {
                disksByVm[vmId] = list = [];
            }

            // A null VMBus ID was already logged (once) by the resolver; the disk is still reported.
            list.Add(new AttachedVirtualDisk(VolumeFiles.NormalisePath(path) ?? path, controller.Number, location, reference, controller.VmbusId));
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
                    realizedNotes[vm.Id],
                    SlotUsage(controllers.ForVm(vm.Id), occupancy),
                    new VmCheckpoints(checkpointCounts.GetValueOrDefault(vm.Id), checkpointTypes.GetValueOrDefault(vm.Id)),
                    stopActions.GetValueOrDefault(vm.Id));
            })
            .ToList();
    }

    /// <summary><c>UserSnapshotType</c>: 2 Disabled, 3 Production, 4 ProductionOnly, 5 Standard.</summary>
    internal static CheckpointType CheckpointTypeFrom(object? value) =>
        (value is null ? null : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)) switch
        {
            "2" => CheckpointType.Disabled,
            "3" => CheckpointType.Production,
            "4" => CheckpointType.ProductionOnly,
            "5" => CheckpointType.Standard,
            _ => CheckpointType.Unknown,
        };

    /// <summary><c>Notes</c> is <c>string[]</c> in the v2 namespace (one entry per line); tolerate a plain string too.</summary>
    private static string? ReadNotes(CimInstance settings) => settings.CimInstanceProperties["Notes"]?.Value switch
    {
        string[] lines => string.Join('\n', lines),
        string text => text,
        _ => null,
    };

    public async Task<VirtualDiskSizeResult> GetVirtualDiskSizeAsync(string path, CancellationToken cancellationToken) =>
        (await GetVirtualDiskInfoAsync(path, cancellationToken).ConfigureAwait(false)).Value switch
        {
            VirtualDiskInfo info => new VirtualDiskSize(info.VirtualSizeBytes),
            HyperVError error => error,
            _ => new HyperVError($"No result reading {path}"),
        };

    /// <summary>
    /// <c>Msvm_ImageManagementService.GetVirtualHardDiskSettingData(Path)</c> → embedded
    /// <c>Msvm_VirtualHardDiskSettingData</c>: <c>Type</c> (2 fixed, 3 dynamic, 4 differencing), <c>ParentPath</c>,
    /// <c>MaxInternalSize</c>, <c>VirtualDiskId</c>. Read-only; works on attached and in-use files.
    /// </summary>
    public Task<VirtualDiskInfoResult> GetVirtualDiskInfoAsync(string path, CancellationToken cancellationToken) =>
        RunAsync<VirtualDiskInfoResult>($"Hyper-V WMI call for {path}", cancellationToken, session =>
            {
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
                    && WaitForJob(session, job, session.Token) is { } jobError)
                {
                    return new HyperVError($"GetVirtualHardDiskSettingData for {path}: {jobError}", jobError.Code);
                }

                if (returnValue is not (ReturnCompleted or ReturnJobStarted))
                {
                    return new HyperVError($"GetVirtualHardDiskSettingData for {path} returned {returnValue}", $"returned {returnValue}");
                }

                var info = result.OutParameters["SettingData"]?.Value switch
                {
                    string embedded => ParseDiskInfo(path, embedded),
                    CimInstance instance => DiskInfo(
                        path,
                        instance.CimInstanceProperties["Type"]?.Value?.ToString(),
                        instance.CimInstanceProperties["ParentPath"]?.Value as string,
                        instance.CimInstanceProperties["MaxInternalSize"]?.Value?.ToString(),
                        instance.CimInstanceProperties["VirtualDiskId"]?.Value as string),
                    _ => null,
                };

                return info is not null
                    ? info
                    : new HyperVError($"GetVirtualHardDiskSettingData for {path} returned no MaxInternalSize");
            }, error => error);

    /// <summary>
    /// <c>SettingData</c> is an embedded <c>Msvm_VirtualHardDiskSettingData</c> instance in CIM-XML, e.g.
    /// <c>&lt;INSTANCE&gt;&lt;PROPERTY NAME="MaxInternalSize" TYPE="uint64"&gt;&lt;VALUE&gt;10737418240&lt;/VALUE&gt;...</c>.
    /// </summary>
    internal static long? ParseMaxInternalSize(string embeddedInstance) => ParseDiskInfo("", embeddedInstance)?.VirtualSizeBytes;

    /// <summary>Type, ParentPath, MaxInternalSize and VirtualDiskId from the embedded instance; null without a readable size.</summary>
    internal static VirtualDiskInfo? ParseDiskInfo(string path, string embeddedInstance)
    {
        try
        {
            var properties = System.Xml.Linq.XDocument.Parse(embeddedInstance)
                .Descendants()
                .Where(e => e.Name.LocalName == "PROPERTY" && e.Attribute("NAME") is not null)
                .GroupBy(e => (string)e.Attribute("NAME")!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g.First().Elements().FirstOrDefault(v => v.Name.LocalName == "VALUE")?.Value,
                    StringComparer.OrdinalIgnoreCase);
            return DiskInfo(
                path,
                properties.GetValueOrDefault("Type"),
                properties.GetValueOrDefault("ParentPath"),
                properties.GetValueOrDefault("MaxInternalSize"),
                properties.GetValueOrDefault("VirtualDiskId"));
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static VirtualDiskInfo? DiskInfo(string path, string? type, string? parentPath, string? maxInternalSize, string? virtualDiskId)
    {
        if (!ulong.TryParse(maxInternalSize, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bytes) || bytes > long.MaxValue)
        {
            return null;
        }

        var diskType = type switch
        {
            "2" => VirtualDiskType.Fixed,
            "3" => VirtualDiskType.Dynamic,
            "4" => VirtualDiskType.Differencing,
            _ => VirtualDiskType.Unknown,
        };
        return new VirtualDiskInfo(
            path, diskType, string.IsNullOrWhiteSpace(parentPath) ? null : parentPath, (long)bytes,
            string.IsNullOrWhiteSpace(virtualDiskId) ? null : virtualDiskId.Trim());
    }

    private static List<CimInstance> QueryAllocations(CimCalls session, string className, string subType) =>
        session.QueryInstances(Namespace, Wql, $"SELECT * FROM {className} WHERE ResourceSubType = '{subType}'").ToList();

    /// <summary>Runs RemoveResourceSettings and waits for its job. Returns null on success or the failure.</summary>
    private static WmiFailure? RemoveResourceSettings(CimCalls session, CimInstance service, CimInstance setting, CancellationToken cancellationToken)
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
            ReturnJobStarted => new WmiFailure("WMI reported a job but returned no job reference", "no job reference"),
            _ => new WmiFailure($"RemoveResourceSettings returned {returnValue}", $"returned {returnValue}"),
        };
    }

    private static string NativeCode(CimException ex) => $"native error {ex.NativeErrorCode}";

    private static WmiFailure? WaitForJob(CimCalls session, CimInstance job, CancellationToken cancellationToken)
    {
        // D2: a job has its own cap, max(2 min, Agent:HyperVTimeoutSeconds); each poll is one bounded operation.
        var deadline = DateTime.UtcNow + session.JobWait;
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
                return new WmiFailure($"job ended in state {state}, error {code}: {description}", $"job error {code}");
            }

            if (DateTime.UtcNow > deadline)
            {
                // The job may still complete: a timeout (retryable, an attach keeps its lease), never a definite failure.
                session.JobTimedOut();
                throw new OperationCanceledException($"the Hyper-V job did not finish within {session.JobWait.TotalSeconds:0} s (state {state})");
            }

            cancellationToken.WaitHandle.WaitOne(JobPollInterval);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static CimInstance? QuerySingle(CimCalls session, string query) =>
        session.QueryInstances(Namespace, Wql, query).FirstOrDefault();

    /// <summary>RASD/SASD InstanceIDs look like <c>Microsoft:{vm or checkpoint guid}\{device}\...</c>.</summary>
    private static Guid OwningVmId(CimInstance setting) => ScsiControllerResolver.OwningVmId(GetString(setting, "InstanceID"));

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
