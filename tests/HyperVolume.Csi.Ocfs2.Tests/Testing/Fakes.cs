using System.Collections.Concurrent;
using System.Net;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Hosting;
using HyperVolume.Csi.Ocfs2.Agent;
using HyperVolume.Csi.Ocfs2.Kubernetes;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Csi.Rules;
using HyperVolume.Protocol;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperVolume.Csi.Ocfs2.Tests.Testing;

/// <summary>Common identities for the tests.</summary>
public static class TestIds
{
    public const string Pool = "p";
    public const string Key = "pool-key";
    public static readonly Guid Vm1 = Guid.Parse("11111111-1111-4111-8111-111111111111");
    public static readonly Guid Vm2 = Guid.Parse("22222222-2222-4222-8222-222222222222");
    public static readonly Guid Vm3 = Guid.Parse("33333333-3333-4333-8333-333333333333");
    public static string StorageId => "5d0c4a5e-0f4b-4c7a-9b1e-2f6a8e3d7c11";

    public static FakeAgentModel Model(TimeProvider? time = null)
    {
        var model = new FakeAgentModel(time ?? TimeProvider.System);
        model.AddPool(Pool, Key);
        model.AddVm(Vm1, "node1", Pool);
        model.AddVm(Vm2, "node2", Pool);
        model.AddVm(Vm3, "node3", Pool);
        return model;
    }
}

/// <summary>
/// <see cref="ISharedAgentClient"/> straight onto <see cref="FakeAgentModel.Handle"/> for one caller VM (no socket): the
/// fake agent's real request handling, the same reply typing as <see cref="SharedAgentClient"/>.
/// </summary>
public sealed class ModelSharedAgent(FakeAgentModel model, Guid vmId, string key = TestIds.Key) : ISharedAgentClient
{
    public ConcurrentQueue<AgentRequest> Sent { get; } = new();

    /// <summary>Overrides a reply by request type (fault injection).</summary>
    public Func<AgentRequest, AgentResponse?>? Override { get; set; }

    public IEnumerable<FormatSharedVolumeRequest> Formats => Sent.Select(r => r.Value).OfType<FormatSharedVolumeRequest>();

    public Task<SharedResult<SharedVolumeResponse>> CreateAsync(SharedVolumeRef volume, long sizeBytes, int slots, string storageId, CancellationToken cancellationToken) =>
        Call<SharedVolumeResponse>(new CreateSharedVolumeRequest { AuthKey = Key, Name = volume.Name, Kind = volume.IsHeartbeat ? SharedVolumeKind.O2hb : null, SizeBytes = sizeBytes, Slots = slots, ExpectedStorageId = storageId });

    public Task<SharedResult<SharedVolumeAttachedResponse>> AttachAsync(SharedVolumeRef volume, string storageId, CancellationToken cancellationToken) =>
        Call<SharedVolumeAttachedResponse>(new AttachSharedVolumeRequest { AuthKey = Key, Name = volume.Name, Kind = volume.IsHeartbeat ? SharedVolumeKind.O2hb : null, ExpectedStorageId = storageId });

    public Task<SharedResult<SharedVolumeFormatResponse>> FormatAsync(
        SharedVolumeRef volume, long generation, SharedFormatAction action, string? uuid, bool afterFailedMkfs, string storageId, CancellationToken cancellationToken) =>
        Call<SharedVolumeFormatResponse>(new FormatSharedVolumeRequest
        {
            AuthKey = Key, Name = volume.Name, Kind = volume.IsHeartbeat ? SharedVolumeKind.O2hb : null, Generation = generation, Action = action, Uuid = uuid,
            AfterFailedMkfs = afterFailedMkfs, ExpectedStorageId = storageId,
        });

    public Task<SharedResult<VolumeDetachedResponse>> DetachAsync(SharedVolumeRef volume, string storageId, CancellationToken cancellationToken) =>
        Call<VolumeDetachedResponse>(new DetachSharedVolumeRequest { AuthKey = Key, Name = volume.Name, Kind = volume.IsHeartbeat ? SharedVolumeKind.O2hb : null, ExpectedStorageId = storageId });

    public Task<SharedResult<SharedVolumeResponse>> ResizeAsync(string name, long sizeBytes, string storageId, CancellationToken cancellationToken) =>
        Call<SharedVolumeResponse>(new ResizeSharedVolumeRequest { AuthKey = Key, Name = name, SizeBytes = sizeBytes, ExpectedStorageId = storageId });

    public Task<SharedResult<VolumeDeletedResponse>> DeleteAsync(string name, string storageId, CancellationToken cancellationToken) =>
        Call<VolumeDeletedResponse>(new DeleteSharedVolumeRequest { AuthKey = Key, Name = name, ExpectedStorageId = storageId });

    public Task<SharedResult<SharedVolumeInfoResponse>> GetAsync(SharedVolumeRef volume, string storageId, CancellationToken cancellationToken) =>
        Call<SharedVolumeInfoResponse>(new GetSharedVolumeRequest { AuthKey = Key, Name = volume.Name, Kind = volume.IsHeartbeat ? SharedVolumeKind.O2hb : null, ExpectedStorageId = storageId });

    public Task<SharedResult<SharedVolumeSizeResponse>> GetSizeAsync(string name, string storageId, CancellationToken cancellationToken) =>
        Call<SharedVolumeSizeResponse>(new GetSharedVolumeSizeRequest { AuthKey = Key, Name = name, ExpectedStorageId = storageId });

    public Task<SharedResult<SharedNodeStatusResponse>> GetNodeStatusAsync(string storageId, CancellationToken cancellationToken) =>
        Call<SharedNodeStatusResponse>(new GetSharedNodeStatusRequest { AuthKey = Key, ExpectedStorageId = storageId });

    public Task<SharedResult<SharedClusterRecordResponse>> GetClusterRecordAsync(string storageId, CancellationToken cancellationToken) =>
        Call<SharedClusterRecordResponse>(new GetSharedClusterRecordRequest { AuthKey = Key, ExpectedStorageId = storageId });

    public Task<SharedResult<SharedClusterRecordResponse>> PutClusterRecordAsync(SharedClusterRecord record, long expectedGeneration, string storageId, CancellationToken cancellationToken) =>
        Call<SharedClusterRecordResponse>(new PutSharedClusterRecordRequest { AuthKey = Key, Record = record, ExpectedGeneration = expectedGeneration, ExpectedStorageId = storageId });

    private AuthKey Key => new(key);

    private Task<SharedResult<T>> Call<T>(AgentRequest request)
        where T : class
    {
        Sent.Enqueue(request);
        var response = Override?.Invoke(request) ?? model.Handle(request, vmId).Response;
        SharedResult<T> typed = response.Value switch
        {
            T expected => expected,
            SharedRefusedResponse refused => refused,
            ErrorResponse error => new AgentError(error.Code, error.Message),
            UnauthorizedResponse unauthorized => new AgentUnauthorized(unauthorized.Reason, unauthorized.Message),
            _ => new AgentTransportFailure(AgentTransportFailureKind.BadReply, "unexpected reply"),
        };
        return Task.FromResult(typed);
    }
}

/// <summary>A disk the fake locator knows: where it is and how big the guest sees it.</summary>
public sealed class FakeDisk(Guid vmbus, int lun, string name, long size)
{
    public Guid VmbusId { get; } = vmbus;

    public int Lun { get; } = lun;

    public BlockDevice Device { get; } = new(name, "/dev/" + name, new DeviceNumber(8, (uint)(lun * 16)), 0, lun);

    public long Size { get; set; } = size;

    /// <summary>The size a capacity rescan reveals (an expand the guest hasn't seen yet).</summary>
    public long? SizeAfterRescan { get; set; }

    public int Rescans { get; set; }
}

/// <summary>Disks appear as soon as the agent attached them (by VMBus + LUN); sizes from the model unless overridden.</summary>
public sealed class FakeLocator(FakeAgentModel model, Guid vmId) : IBlockDeviceLocator
{
    private readonly Dictionary<(Guid, int), FakeDisk> _disks = [];

    public bool Missing { get; set; }

    public List<BlockDevice> Deleted { get; } = [];

    public FakeDisk DiskAt(Guid vmbus, int lun)
    {
        lock (_disks)
        {
            if (!_disks.TryGetValue((vmbus, lun), out var disk))
            {
                var size = model.SharedVolumes.Values.FirstOrDefault(v => v.AttachedTo.TryGetValue(vmId, out var at) && at.Location == lun)?.SizeBytes ?? 1024L * 1024 * 1024;
                disk = new FakeDisk(vmbus, lun, "sd" + (char)('a' + lun), size);
                _disks[(vmbus, lun)] = disk;
            }

            return disk;
        }
    }

    public FakeDisk? ForVolume(string name)
    {
        var volume = model.SharedVolumes.Values.FirstOrDefault(v => v.Name == name && v.AttachedTo.ContainsKey(vmId));
        if (volume is null)
        {
            return null;
        }

        var at = volume.AttachedTo[vmId];
        return DiskAt(model.Vms[vmId].ControllerVmbusId(at.Controller), at.Location);
    }

    public FakeDisk? ByPath(string devicePath)
    {
        lock (_disks)
        {
            return _disks.Values.FirstOrDefault(d => d.Device.DevicePath == devicePath);
        }
    }

    public LocateResult Locate(Guid vmbusId, int lun) => Missing ? new DeviceNotLocated(LocateFailureKind.LunAbsent, "missing") : DiskAt(vmbusId, lun).Device;

    public RescanResult Rescan(Guid vmbusId, int lun) => new Rescanned(0);

    public DeviceDeleteResult Delete(BlockDevice device)
    {
        Deleted.Add(device);
        return new DeviceDeleted();
    }

    public DeviceSizeResult ReadSize(BlockDevice device) => new DeviceSize(Find(device).Size);

    public RescanResult RescanDevice(BlockDevice device)
    {
        var disk = Find(device);
        disk.Rescans++;
        if (disk.SizeAfterRescan is { } bigger)
        {
            disk.Size = bigger;
        }

        return new Rescanned(0);
    }

    private FakeDisk Find(BlockDevice device)
    {
        lock (_disks)
        {
            return _disks.Values.First(d => d.Device.Name == device.Name);
        }
    }
}

/// <summary>The O_EXCL inspection: blank by default; set <see cref="Blkid"/> to report a signature.</summary>
public sealed class FakeInspector : IDeviceInspector
{
    public ToolOutput Blkid { get; set; } = new(2, "");

    public ToolOutput Wipefs { get; set; } = new(0, "{\"signatures\": []}");

    public EdgeCheck Edges { get; set; } = EdgeCheck.Zero;

    public bool Busy { get; set; }

    public bool FlushFails { get; set; }

    public int Flushes { get; private set; }

    public Task<InspectResult> InspectAsync(string devicePath, long expectedSizeBytes, string fsType, CancellationToken cancellationToken) =>
        Task.FromResult<InspectResult>(Busy
            ? new DeviceBusy()
            : new DeviceInspected(new FormatInputs(new DeviceSize(expectedSizeBytes), expectedSizeBytes, Edges, Blkid, Wipefs, fsType, false), new Hold()));

    public BusyCheckResult CheckBusy(string devicePath) => Busy ? new DeviceBusy() : new DeviceNotBusy();

    public Task<FlushResult> FlushBuffersAsync(string devicePath, CancellationToken cancellationToken)
    {
        Flushes++;
        return Task.FromResult<FlushResult>(FlushFails ? new FlushFailed("flush failed") : new Flushed());
    }

    public void SignatureOcfs2(string uuid) => Blkid = new ToolOutput(0, $"DEVNAME=/dev/sdb\nUUID={uuid}\nTYPE=ocfs2\n");

    private sealed class Hold : IDisposable
    {
        public void Dispose()
        {
        }
    }
}

/// <summary>Host mount views for staging paths; <see cref="IMounter.MountAsync"/> fails the test (never used for ocfs2).</summary>
public sealed class FakeMounter : IMounter
{
    private readonly ConcurrentDictionary<string, MountEntry> _mounts = new(StringComparer.Ordinal);

    public int MountAsyncCalls { get; private set; }

    public List<string> Unmounted { get; } = [];

    public void Mount(string target, DeviceNumber device, string fsType = "ocfs2", string options = "rw") =>
        _mounts[target] = new MountEntry(target, "/dev/x", device, fsType, options, "shared");

    public bool IsMounted(string target) => _mounts.ContainsKey(target);

    public Task<MountTableResult> ReadHostMountsAsync(CancellationToken cancellationToken) => Task.FromResult<MountTableResult>(new MountTable([.. _mounts.Values]));

    public Task<MountResult> MountAsync(string devicePath, string target, string fsType, IReadOnlyList<string> extraOptions, CancellationToken cancellationToken)
    {
        MountAsyncCalls++;
        throw new InvalidOperationException("IMounter.MountAsync must never be called by the OCFS2 driver");
    }

    public Task<MountResult> BindMountAsync(string source, string target, bool readOnly, CancellationToken cancellationToken)
    {
        if (_mounts.TryGetValue(source, out var entry))
        {
            _mounts[target] = entry with { Target = target, Options = readOnly ? "ro" : "rw" };
        }

        return Task.FromResult<MountResult>(new MountDone());
    }

    /// <summary>Every unmount fails (EBUSY) and leaves the mount.</summary>
    public bool UnmountFails { get; set; }

    public Task<MountResult> UnmountAsync(string target, CancellationToken cancellationToken)
    {
        if (UnmountFails && _mounts.ContainsKey(target))
        {
            return Task.FromResult<MountResult>(new MountFailed($"umount {target}: target is busy"));
        }

        if (_mounts.TryRemove(target, out _))
        {
            Unmounted.Add(target);
        }

        return Task.FromResult<MountResult>(new MountDone());
    }

    public Task<MountPointResult> IsMountPointAsync(string target, CancellationToken cancellationToken) =>
        Task.FromResult<MountPointResult>(_mounts.TryGetValue(target, out var entry) ? new MountPoint(entry) : new NotAMountPoint());

    public Task<DeviceMountsResult> MountsOfAsync(DeviceNumber device, CancellationToken cancellationToken) =>
        Task.FromResult<DeviceMountsResult>(new DeviceMounts([.. _mounts.Values.Where(m => m.Device == device)]));

    public Task<StagingObservationResult> ObserveStagingAsync(string stagingPath, CancellationToken cancellationToken) =>
        Task.FromResult<StagingObservationResult>(_mounts.TryGetValue(stagingPath, out var entry) ? new StagingObservation(true, entry.Device) : new StagingObservation(false));
}

/// <summary>Records every o2cb operation; mount registers the mount in the <see cref="FakeMounter"/>.</summary>
public sealed class FakeOperations(FakeMounter mounter, FakeLocator? locator = null) : IOcfs2Operations
{
    public List<string> Calls { get; } = [];

    public bool MkfsFails { get; set; }

    public bool MountFails { get; set; }

    public bool ShuttingDown { get; set; }

    public long? FsSize { get; set; }

    public int? MaxSlots { get; set; }

    public IReadOnlyList<int>? Slotmap { get; set; } = [];

    public string? FsUuid { get; set; }

    /// <summary>Successive heartbeat samples (the last one repeats).</summary>
    public Queue<HeartbeatSample> Heartbeats { get; } = new();

    private HeartbeatSample _lastHeartbeat = new(new Dictionary<int, ulong>());

    public Task<OpResult> FormatAsync(string device, bool heartbeat, int slots, string clusterName, string uuid, string label, CancellationToken cancellationToken)
    {
        Calls.Add($"mkfs {device} {(heartbeat ? "hb" : "data")} slots={slots} uuid={uuid}");
        if (ShuttingDown)
        {
            return Task.FromResult<OpResult>(new OpFailed("shutting down", true));
        }

        if (!MkfsFails)
        {
            FsUuid = uuid;
        }

        return Task.FromResult<OpResult>(MkfsFails ? new OpFailed("mkfs.ocfs2 exited with 1") : new OpDone());
    }

    public Task<OpResult> WipeAsync(string device, CancellationToken cancellationToken)
    {
        Calls.Add($"wipefs {device}");
        return Task.FromResult<OpResult>(new OpDone());
    }

    public Task<OpResult> MountAsync(string device, string target, IReadOnlyList<string> flags, CancellationToken cancellationToken)
    {
        Calls.Add($"mount {device} {target} {Ocfs2CapabilityRules.MountOptionString(flags)}");
        if (MountFails)
        {
            return Task.FromResult<OpResult>(new OpFailed("mount.ocfs2: Invalid argument"));
        }

        mounter.Mount(target, locator?.ByPath(device)?.Device.Number ?? new DeviceNumber(8, 0));
        return Task.FromResult<OpResult>(new OpDone());
    }

    public Task<OpResult> TunefsGrowAsync(string device, long sizeBytes, CancellationToken cancellationToken)
    {
        Calls.Add($"tunefs -S {device} {sizeBytes}");
        return Task.FromResult<OpResult>(new OpDone());
    }

    public Task<long?> FilesystemSizeAsync(string device, CancellationToken cancellationToken) => Task.FromResult(FsSize);

    public Task<int?> MaxSlotsAsync(string device, CancellationToken cancellationToken) => Task.FromResult(MaxSlots);

    public Task<IReadOnlyList<int>?> SlotmapAsync(string device, CancellationToken cancellationToken) => Task.FromResult(Slotmap);

    public Task<HeartbeatSample?> HeartbeatAsync(string device, CancellationToken cancellationToken)
    {
        if (Heartbeats.Count > 0)
        {
            _lastHeartbeat = Heartbeats.Dequeue();
        }

        return Task.FromResult<HeartbeatSample?>(_lastHeartbeat);
    }

    public Task<string?> FsUuidAsync(string device, CancellationToken cancellationToken) => Task.FromResult(FsUuid);
}

public sealed class FakeIdentityProbe : IDiskIdentityProbe
{
    public IReadOnlyList<IdentitySource> Read(BlockDevice device) => [];
}

public sealed class FakeEvents : IOcfs2Events
{
    public ConcurrentQueue<(string Reason, string Message)> Reported { get; } = new();

    public void Report(string reason, string message, bool warning = true) => Reported.Enqueue((reason, message));

    public bool Has(string reason) => Reported.Any(r => r.Reason == reason);
}

public sealed class FakeLeases : INodeLeases
{
    public ConcurrentDictionary<string, PeerLease> ByNodeName { get; } = new(StringComparer.Ordinal);

    public List<NodeLeaseState> Published { get; } = [];

    public bool Fail { get; set; }

    public Task<LeaseListResult> ListAsync(CancellationToken cancellationToken) =>
        Task.FromResult<LeaseListResult>(Fail ? new LeaseApiFailure("down") : new LeasesRead(new Dictionary<string, PeerLease>(ByNodeName)));

    /// <summary>Each publish takes this long (to see overlapping publishes).</summary>
    public TimeSpan PublishDelay { get; set; }

    /// <summary>The most publishes seen in flight at once.</summary>
    public int MaxConcurrentPublishes { get; private set; }

    private int _publishing;

    public async Task<LeasePublishResult> PublishAsync(NodeLeaseState state, CancellationToken cancellationToken)
    {
        var inFlight = Interlocked.Increment(ref _publishing);
        try
        {
            lock (Published)
            {
                MaxConcurrentPublishes = Math.Max(MaxConcurrentPublishes, inFlight);
            }

            if (PublishDelay > TimeSpan.Zero)
            {
                await Task.Delay(PublishDelay, cancellationToken);
            }

            lock (Published)
            {
                Published.Add(state);
            }

            ByNodeName[state.NodeName] = new PeerLease(state.NodeName, state.VmId, state.AppliedGeneration, state.Ready, state.Sizes, DateTimeOffset.UtcNow);
            return new LeasePublished();
        }
        finally
        {
            Interlocked.Decrement(ref _publishing);
        }
    }
}

/// <summary>An in-memory configfs: directories and attribute values; <see cref="BusyOn"/> makes an rmdir answer EBUSY.</summary>
public sealed class FakeConfigfs : IConfigfs
{
    public SortedSet<string> Dirs { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

    public List<string> Removed { get; } = [];

    public HashSet<string> BusyOn { get; } = new(StringComparer.Ordinal);

    /// <summary>Writes to these paths fail (EIO).</summary>
    public HashSet<string> FailWrites { get; } = new(StringComparer.Ordinal);

    /// <summary>Every successful write, in order.</summary>
    public List<string> Writes { get; } = [];

    /// <summary>Node dirs whose attributes can't be read.</summary>
    public HashSet<string> UnreadableNodes { get; } = new(StringComparer.Ordinal);

    public void AddCluster(string name, IEnumerable<ConfigfsNode> nodes, string? region, bool active, (int Idle, int Keepalive, int Reconnect, int Dead)? timeouts = null)
    {
        Dirs.Add($"cluster/{name}");
        Dirs.Add($"cluster/{name}/node");
        Dirs.Add($"cluster/{name}/heartbeat");
        foreach (var node in nodes)
        {
            var dir = $"cluster/{name}/node/{node.Name}";
            Dirs.Add(dir);
            Values[$"{dir}/num"] = node.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Values[$"{dir}/ipv4_address"] = node.Ip;
            Values[$"{dir}/ipv4_port"] = node.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Values[$"{dir}/local"] = node.Local ? "1" : "0";
        }

        if (region is not null)
        {
            Dirs.Add($"cluster/{name}/heartbeat/{region}");
            Values[$"cluster/{name}/heartbeat/{region}/pid"] = active ? "1234" : "0";
        }

        if (timeouts is { } t)
        {
            Values[$"cluster/{name}/idle_timeout_ms"] = t.Idle.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Values[$"cluster/{name}/keepalive_delay_ms"] = t.Keepalive.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Values[$"cluster/{name}/reconnect_delay_ms"] = t.Reconnect.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Values[$"cluster/{name}/heartbeat/dead_threshold"] = t.Dead.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    public ConfigfsSnapshot Read()
    {
        var clusters = new List<ConfigfsCluster>();
        foreach (var cluster in Dirs.Where(d => d.Count(c => c == '/') == 1 && d.StartsWith("cluster/", StringComparison.Ordinal)))
        {
            var name = cluster["cluster/".Length..];
            var nodes = Dirs.Where(d => d.StartsWith(cluster + "/node/", StringComparison.Ordinal) && d.Count(c => c == '/') == 3)
                .Select(d => new ConfigfsNode(
                    d[(cluster + "/node/").Length..],
                    // The kernel's zeroed defaults for unset attributes (o2nm): num 0, address 0.0.0.0, port 0.
                    int.Parse(Values.GetValueOrDefault(d + "/num", "0"), System.Globalization.CultureInfo.InvariantCulture),
                    Values.GetValueOrDefault(d + "/ipv4_address", "0.0.0.0"),
                    int.Parse(Values.GetValueOrDefault(d + "/ipv4_port", "0"), System.Globalization.CultureInfo.InvariantCulture),
                    Values.GetValueOrDefault(d + "/local") == "1",
                    UnreadableNodes.Contains(d)))
                .ToList();
            var regions = Dirs.Where(d => d.StartsWith(cluster + "/heartbeat/", StringComparison.Ordinal) && d.Count(c => c == '/') == 3)
                .Select(d => new ConfigfsRegion(d[(cluster + "/heartbeat/").Length..], Values.GetValueOrDefault(d + "/pid", "0") != "0"))
                .ToList();
            ConfigfsTimeouts? timeouts = Values.TryGetValue(cluster + "/idle_timeout_ms", out var idle)
                ? new ConfigfsTimeouts(int.Parse(idle), int.Parse(Values[cluster + "/keepalive_delay_ms"]), int.Parse(Values[cluster + "/reconnect_delay_ms"]), int.Parse(Values[cluster + "/heartbeat/dead_threshold"]))
                : null;
            clusters.Add(new ConfigfsCluster(name, nodes, regions, timeouts));
        }

        return new ConfigfsSnapshot(clusters);
    }

    public ConfigfsResult Mkdir(string relative)
    {
        Dirs.Add(relative);
        return new ConfigfsDone();
    }

    public ConfigfsResult Rmdir(string relative)
    {
        if (BusyOn.Contains(relative))
        {
            return new ConfigfsFailed(16, $"rmdir {relative}: Device or resource busy");
        }

        Dirs.Remove(relative);
        Dirs.RemoveWhere(d => d.StartsWith(relative + "/", StringComparison.Ordinal)); // configfs's default groups (node/, heartbeat/) go with it
        Removed.Add(relative);
        foreach (var key in Values.Keys.Where(k => k.StartsWith(relative + "/", StringComparison.Ordinal)).ToList())
        {
            Values.Remove(key);
        }

        return new ConfigfsDone();
    }

    /// <summary>
    /// As o2nm and o2net check them: a node's <c>num</c> needs its <c>ipv4_address</c> and <c>ipv4_port</c> first
    /// (EINVAL otherwise), each of <c>ipv4_port</c>, <c>ipv4_address</c> and <c>num</c> can be written only once (EBUSY on a
    /// second write: o2nm's attribute stores refuse a set attribute), and the idle timeout must stay above the keepalive
    /// delay (EINVAL otherwise).
    /// </summary>
    public ConfigfsResult Write(string relative, string value)
    {
        if (FailWrites.Contains(relative))
        {
            return new ConfigfsFailed(5, $"write {relative}: Input/output error");
        }

        var slash = relative.LastIndexOf('/');
        var dir = relative[..slash];
        var name = relative[(slash + 1)..];
        if (name is "ipv4_port" or "ipv4_address" or "num" && dir.Contains("/node/", StringComparison.Ordinal) && Values.ContainsKey(relative))
        {
            return new ConfigfsFailed(16, $"write {relative}: Device or resource busy (already set)");
        }

        if (name == "num" && (!Values.ContainsKey(dir + "/ipv4_address") || !Values.ContainsKey(dir + "/ipv4_port")))
        {
            return new ConfigfsFailed(22, $"write {relative}: Invalid argument (address and port first)");
        }

        if (name == "idle_timeout_ms" && Values.TryGetValue(dir + "/keepalive_delay_ms", out var keepalive) && int.Parse(value) <= int.Parse(keepalive))
        {
            return new ConfigfsFailed(22, $"write {relative}: Invalid argument (idle timeout {value} <= keepalive {keepalive})");
        }

        if (name == "keepalive_delay_ms" && Values.TryGetValue(dir + "/idle_timeout_ms", out var idle) && int.Parse(value) >= int.Parse(idle))
        {
            return new ConfigfsFailed(22, $"write {relative}: Invalid argument (keepalive {value} >= idle timeout {idle})");
        }

        Values[relative] = value;
        Writes.Add(relative);
        return new ConfigfsDone();
    }
}

public sealed class FakeNodeHost(string hostname, params string[] addresses) : INodeHost
{
    public List<string> Calls { get; } = [];

    public string? ModulesFail { get; set; }

    public bool Stopping { get; set; }

    public string? ClusterConf { get; private set; }

    public string Hostname { get; set; } = hostname;

    /// <summary>What <c>o2cb register-cluster</c> / <c>start-heartbeat</c> do to the (fake) kernel.</summary>
    public Action<string>? OnRegister { get; set; }

    public Action<string>? OnStart { get; set; }

    public IReadOnlyCollection<IPAddress> Addresses() => [.. addresses.Select(IPAddress.Parse)];

    public Task<HostStepResult> EnsureModulesAsync(CancellationToken cancellationToken) =>
        Done(ModulesFail is null ? "modules" : null, ModulesFail);

    public Task<HostStepResult> EnsureFilesystemsAsync(CancellationToken cancellationToken) => Done("filesystems");

    public Task<HostStepResult> RegisterClusterAsync(string clusterName, string clusterConf, CancellationToken cancellationToken)
    {
        ClusterConf = clusterConf;
        OnRegister?.Invoke(clusterName);
        return Done("register-cluster " + clusterName);
    }

    public Task<HostStepResult> WriteClusterConfAsync(string clusterConf, CancellationToken cancellationToken)
    {
        ClusterConf = clusterConf;
        return Done("write cluster.conf");
    }

    public Task<HostStepResult> StartHeartbeatAsync(string clusterName, CancellationToken cancellationToken)
    {
        OnStart?.Invoke(clusterName);
        return Done("start-heartbeat " + clusterName);
    }

    public string? UnitCluster { get; private set; }

    public Task<HostStepResult> InstallShutdownUnitAsync(string clusterName, CancellationToken cancellationToken)
    {
        UnitCluster = clusterName;
        return Done("install unit");
    }

    public Task<HostStepResult> RemoveShutdownUnitAsync(CancellationToken cancellationToken) => Done("remove unit");

    public Task<bool> IsSystemStoppingAsync(CancellationToken cancellationToken) => Task.FromResult(Stopping);

    private Task<HostStepResult> Done(string? call, string? failure = null)
    {
        if (call is not null)
        {
            Calls.Add(call);
        }

        return Task.FromResult<HostStepResult>(failure is null ? new HostStepDone() : new HostStepFailed(failure));
    }
}

public sealed class FakeScanner(params Ocfs2Mount[] mounts) : IMountScanner
{
    public MountScan Result { get; set; } = new(mounts, true);

    public MountScan Scan() => Result;
}

/// <summary>A stopped application lifetime (never stopping).</summary>
public sealed class TestLifetime : IHostApplicationLifetime
{
    private readonly CancellationTokenSource _stopping = new();

    public CancellationToken ApplicationStarted => CancellationToken.None;

    public CancellationToken ApplicationStopping => _stopping.Token;

    public CancellationToken ApplicationStopped => CancellationToken.None;

    public void StopApplication() => _stopping.Cancel();
}

public static class Log
{
    public static ILogger<T> For<T>() => NullLogger<T>.Instance;
}
