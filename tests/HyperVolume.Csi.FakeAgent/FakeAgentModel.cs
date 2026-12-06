using System.Text.RegularExpressions;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.FakeAgent;

/// <summary>A pool: its folder name, key (and previous key in its grace period) and quota.</summary>
public sealed class FakePool(string name, string key)
{
    public string Name { get; } = name;

    public string Key { get; set; } = key;

    /// <summary>Still accepted (a rotation's grace period) when set.</summary>
    public string? PreviousKey { get; set; }

    public long? QuotaBytes { get; set; }

    /// <summary>The pool's key file (<c>_keys\&lt;pool&gt;.json</c>) can't be used: every keyed request gets <c>poolKeyUnavailable</c>.</summary>
    public bool KeyUnavailable { get; set; }
}

/// <summary>A VM on the fake host. The caller VM of a connection is chosen by the socket it connected to.</summary>
public sealed class FakeVm(Guid vmId, string name, string? pool)
{
    public Guid VmId { get; } = vmId;

    public string Name { get; } = name;

    public string? Pool { get; set; } = pool;

    /// <summary>Not in the agent's inventory yet: every request but <c>ping</c> gets <c>notReady</c>.</summary>
    public bool InventoryReady { get; set; } = true;

    /// <summary>The VM has no usable pool: <c>handshakeRefused</c> / <c>poolRefused</c>.</summary>
    public PoolRefusalReason? Refusal { get; set; }

    /// <summary>The VM has checkpoints: attach gets <c>vmHasCheckpoints</c>.</summary>
    public bool HasCheckpoints { get; set; }

    public bool CheckpointsEnabled { get; set; }

    public int ScsiControllerCount { get; set; } = 1;

    /// <summary>Locations usable for managed disks per controller (location 0 is the OS disk's on controller 0).</summary>
    public int SlotsPerController { get; set; } = 64;

    public int? MaxManagedVolumes { get; set; } = 60;

    /// <summary>The guest-visible VMBus ID of controller <paramref name="number"/>: stable per VM.</summary>
    public Guid ControllerVmbusId(int number)
    {
        Span<byte> bytes = stackalloc byte[16];
        VmId.TryWriteBytes(bytes);
        bytes[15] ^= (byte)(number + 1);
        return new Guid(bytes);
    }
}

/// <summary>A lease file: who holds the volume, until when; or a corrupt file (held until it expires).</summary>
public sealed record FakeLease(Guid OwnerVmId, DateTimeOffset ExpiresUtc, bool Corrupt = false, string? OwnerVmName = null, string? OwnerHostName = null);

/// <summary>A volume (<c>&lt;pool&gt;\&lt;name&gt;.vhdx</c>) with its lease, attachment and checkpoint state.</summary>
public sealed class FakeVolume(string pool, string name, long sizeBytes)
{
    public string Pool { get; } = pool;

    public string Name { get; } = name;

    public long SizeBytes { get; set; } = sizeBytes;

    public long FileSizeBytes { get; set; } = 4 * 1024 * 1024;

    public FakeLease? Lease { get; set; }

    /// <summary>The VM (on this host) it is attached to, and where.</summary>
    public Guid? AttachedTo { get; set; }

    public int ControllerNumber { get; set; }

    public int ControllerLocation { get; set; }

    /// <summary>A checkpoint has chained it (<c>inCheckpointChain</c> on attach, detach, resize and delete).</summary>
    public bool InCheckpointChain { get; set; }

    /// <summary>The three-way stat can't tell whether the file exists (V3-001): <c>notReady</c> where the agent stats it.</summary>
    public bool StatCantTell { get; set; }

    /// <summary>
    /// The VHDX's virtual disk ID as the agent reports it (<c>volumeAttached</c> / <c>volumeInfo</c>); null = Hyper-V
    /// reported none. Default: <see cref="DefaultDiskIdFor"/>.
    /// </summary>
    public string? VirtualDiskId { get; set; } = DefaultDiskIdFor(pool, name);

    /// <summary>A GUID derived from pool and name, in Hyper-V's style (uppercase, braces).</summary>
    public static string DefaultDiskIdFor(string pool, string name) => DiskGuidFor(pool, name).ToString("B").ToUpperInvariant();

    public static Guid DiskGuidFor(string pool, string name) =>
        new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(pool + "/" + name)));
}

/// <summary>
/// The fake agent's state and request handling: the same authorisation order as <c>RequestAuthoriser</c> and the same
/// checks, codes and orderings as <c>VolumeRequestHandler</c> / <c>PoolRequestHandler</c> as documented in CLAUDE.md
/// (simplified: one host, no reconciler), and the shared-volume requests of plan 07 (<c>FakeAgentModel.Shared.cs</c>). Thread-safe: every request runs under <see cref="Gate"/>; tests that change
/// the model while requests may run take it too.
/// </summary>
public sealed partial class FakeAgentModel(TimeProvider timeProvider)
{
    public const string AgentVersion = "0.1.0-fake";

    public const long MiB = 1024 * 1024;
    public static readonly TimeSpan LeaseTtl = TimeSpan.FromMinutes(5);

    public Lock Gate { get; } = new();

    public Guid? StorageId { get; set; } = Guid.Parse("5d0c4a5e-0f4b-4c7a-9b1e-2f6a8e3d7c11");

    public bool RootAvailable { get; set; } = true;

    public string HostName { get; set; } = "fake-host";

    public long CsvTotalBytes { get; set; } = 1024L * 1024 * MiB;

    public long CsvFreeBytes { get; set; } = 512L * 1024 * MiB;

    public long ReserveBytes { get; set; } = 10L * 1024 * MiB;

    public Dictionary<string, FakePool> Pools { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<Guid, FakeVm> Vms { get; } = [];

    /// <summary>Keyed by (pool, name).</summary>
    public Dictionary<(string Pool, string Name), FakeVolume> Volumes { get; } = [];

    public FakePool AddPool(string name, string key, long? quotaBytes = null)
    {
        lock (Gate)
        {
            var pool = new FakePool(name, key) { QuotaBytes = quotaBytes };
            Pools[name] = pool;
            return pool;
        }
    }

    public FakeVm AddVm(Guid vmId, string name, string? pool)
    {
        lock (Gate)
        {
            var vm = new FakeVm(vmId, name, pool);
            Vms[vmId] = vm;
            return vm;
        }
    }

    public FakeVolume AddVolume(string pool, string name, long sizeBytes)
    {
        lock (Gate)
        {
            var volume = new FakeVolume(pool, name, sizeBytes);
            Volumes[(pool, name)] = volume;
            return volume;
        }
    }

    public FakeVolume? Volume(string pool, string name)
    {
        lock (Gate)
        {
            return Volumes.GetValueOrDefault((pool, name));
        }
    }

    /// <summary>Attaches <paramref name="volume"/> to <paramref name="vmId"/> at the first free location, with its lease.</summary>
    public void AttachDirectly(FakeVolume volume, Guid vmId)
    {
        lock (Gate)
        {
            var vm = Vms[vmId];
            var (controller, location) = FreeSlot(vm) ?? throw new InvalidOperationException("No free slot.");
            volume.AttachedTo = vmId;
            volume.ControllerNumber = controller;
            volume.ControllerLocation = location;
            volume.Lease = new FakeLease(vmId, timeProvider.GetUtcNow() + LeaseTtl, OwnerVmName: vm.Name, OwnerHostName: HostName);
        }
    }

    /// <summary>One request from <paramref name="callerVmId"/>: the reply, and whether it passed the key check.</summary>
    public (AgentResponse Response, bool Authorised) Handle(AgentRequest request, Guid callerVmId)
    {
        lock (Gate)
        {
            if (request.Value is PingRequest)
            {
                return (new PongResponse { AgentVersion = AgentVersion }, false);
            }

            if (Authorise(request, callerVmId, out var vm, out var pool) is { } refusal)
            {
                return (refusal, false);
            }

            AgentResponse response = request switch
            {
                PingRequest => new PongResponse { AgentVersion = AgentVersion },
                HandshakeRequest => Handshake(vm, pool),
                CreateVolumeRequest create => Prelude(create.Name, create.ExpectedStorageId) ?? Create(pool, create),
                AttachVolumeRequest attach => Prelude(attach.Name, attach.ExpectedStorageId) ?? Attach(vm, pool, attach.Name),
                DetachVolumeRequest detach => Prelude(detach.Name, detach.ExpectedStorageId) ?? Detach(vm, pool, detach.Name),
                ResizeVolumeRequest resize => Prelude(resize.Name, resize.ExpectedStorageId) ?? Resize(vm, pool, resize),
                DeleteVolumeRequest delete => Prelude(delete.Name, delete.ExpectedStorageId) ?? Delete(pool, delete.Name),
                CapacityRequest => Capacity(pool),
                ListVolumesRequest => List(pool),
                GetVolumeRequest get => Prelude(get.Name, get.ExpectedStorageId) ?? Get(vm, pool, get.Name),
                CreateSharedVolumeRequest or AttachSharedVolumeRequest or FormatSharedVolumeRequest or DetachSharedVolumeRequest
                    or ResizeSharedVolumeRequest or DeleteSharedVolumeRequest or GetSharedVolumeRequest or GetSharedVolumeSizeRequest
                    or GetSharedNodeStatusRequest or GetSharedClusterRecordRequest or PutSharedClusterRecordRequest
                    => HandleShared(request, vm, pool),
            };
            return (response, true);
        }
    }

    /// <summary>The authoriser's order: inventory, pool assignment, root, key present, key file, key value.</summary>
    private AgentResponse? Authorise(AgentRequest request, Guid callerVmId, out FakeVm vm, out FakePool pool)
    {
        vm = null!;
        pool = null!;
        if (Vms.GetValueOrDefault(callerVmId) is not { InventoryReady: true } found)
        {
            return Error(ErrorCode.NotReady, "The agent's inventory doesn't include this VM yet; retry shortly.");
        }

        vm = found;
        if (found.Refusal is { } reason || found.Pool is null || !Pools.ContainsKey(found.Pool))
        {
            return request.Value is HandshakeRequest
                ? new HandshakeRefusedResponse
                {
                    AgentVersion = AgentVersion,
                    CallerVmId = callerVmId,
                    Reason = found.Refusal ?? PoolRefusalReason.NoPool,
                    Message = "This VM can't use HyperVolume; see the agent log on its host.",
                }
                : Error(ErrorCode.PoolRefused, "This VM can't use HyperVolume; see the agent log on its host.");
        }

        pool = Pools[found.Pool];
        if (!RootAvailable)
        {
            return Error(ErrorCode.VhdRootUnavailable, "The Hyper-V host's storage for HyperVolume is unavailable right now; retry.");
        }

        var key = (request.Value as IAuthenticatedRequest)?.AuthKey?.Value;
        if (string.IsNullOrEmpty(key))
        {
            return new UnauthorizedResponse { Reason = UnauthorizedReason.MissingKey, Message = "This request needs the pool key (authKey)." };
        }

        if (pool.KeyUnavailable)
        {
            return Error(ErrorCode.PoolKeyUnavailable, "The pool's key can't be read right now; retry.");
        }

        if (key == pool.Key || (pool.PreviousKey is not null && key == pool.PreviousKey))
        {
            return null;
        }

        return new UnauthorizedResponse { Reason = UnauthorizedReason.InvalidKey, Message = "The authKey was not accepted; check the hypervolume-auth Secret." };
    }

    private HandshakeResponse Handshake(FakeVm vm, FakePool pool)
    {
        var attached = Attached(vm.VmId).Where(v => v.Pool == pool.Name).ToList();
        var used = Volumes.Values.Where(v => v.Pool == pool.Name).ToList();
        List<HandshakeWarning> warnings = [];
        if (vm.CheckpointsEnabled)
        {
            warnings.Add(new HandshakeWarning(HandshakeWarningCode.CheckpointsEnabled, "Checkpoints are enabled for this VM."));
        }

        if (vm.HasCheckpoints)
        {
            warnings.Add(new HandshakeWarning(HandshakeWarningCode.HasCheckpoints, "This VM has checkpoints."));
        }

        return new HandshakeResponse
        {
            AgentVersion = AgentVersion,
            HostName = HostName,
            CallerVmId = vm.VmId,
            InventoryReady = true,
            Pool = new PoolDetails(pool.Name, pool.QuotaBytes / (1024 * MiB), Gb(used.Sum(v => v.SizeBytes))),
            AttachedDisks = [.. attached
                .OrderBy(v => v.ControllerNumber).ThenBy(v => v.ControllerLocation)
                .Select(v => new AttachedDisk(v.Pool, v.Name, v.ControllerNumber, v.ControllerLocation,
                    vm.ControllerVmbusId(v.ControllerNumber), AttachedFileOf(v), v.InCheckpointChain))],
            ScsiControllerCount = vm.ScsiControllerCount,
            ScsiFreeSlots = (vm.ScsiControllerCount * vm.SlotsPerController) - Attached(vm.VmId).Count() - SharedAttached(vm.VmId).Count() - 1,
            ManagedAttachedCount = attached.Count,
            MaxManagedVolumes = vm.MaxManagedVolumes,
            Warnings = warnings,
            StorageId = RootAvailable ? StorageId : null,
            ClusterConfig = new ClusterConfigInfo(ClusterConfigSource.Shared),
        };
    }

    /// <summary>Name valid, <c>expectedStorageId</c> a UUID, then the storage ID check (before anything is touched).</summary>
    private ErrorResponse? Prelude(string name, string? expectedStorageId)
    {
        if (!VolumeName().IsMatch(name))
        {
            return Error(ErrorCode.InvalidArgument, $"'{name}' is not a valid volume name.");
        }

        if (expectedStorageId is null)
        {
            return null;
        }

        if (!Guid.TryParse(expectedStorageId, out var expected))
        {
            return Error(ErrorCode.InvalidArgument, "expectedStorageId is not a UUID.");
        }

        return StorageId == expected ? null : Error(ErrorCode.StorageIdMismatch, "The volume's storage ID isn't this VHDX root's storage ID.");
    }

    private AgentResponse Create(FakePool pool, CreateVolumeRequest create)
    {
        if (create.SizeBytes < 1 || create.SizeBytes > 64L * 1024 * 1024 * MiB)
        {
            return Error(ErrorCode.InvalidArgument, "sizeBytes must be from 1 byte to 64 TiB.");
        }

        var size = Math.Max(3 * MiB, (create.SizeBytes + MiB - 1) / MiB * MiB);
        if (Volumes.GetValueOrDefault((pool.Name, create.Name)) is { } existing)
        {
            if (existing.StatCantTell)
            {
                return NotReadyStat();
            }

            return existing.SizeBytes == size
                ? VolumeReply(existing, created: false)
                : Error(ErrorCode.AlreadyExists, $"Volume '{create.Name}' exists with a different size.");
        }

        if (QuotaError(pool, size) is { } quota)
        {
            return quota;
        }

        var volume = new FakeVolume(pool.Name, create.Name, size);
        Volumes[(pool.Name, create.Name)] = volume;
        CsvFreeBytes -= volume.FileSizeBytes;
        return VolumeReply(volume, created: true);
    }

    /// <summary>V3-001: checkpoint gates, then "attached to the caller" from the fresh listing, then the file stat, then holders.</summary>
    private AgentResponse Attach(FakeVm vm, FakePool pool, string name)
    {
        var volume = Volumes.GetValueOrDefault((pool.Name, name));
        if (volume is { InCheckpointChain: true })
        {
            return Error(ErrorCode.InCheckpointChain, $"Volume '{name}' is chained by a checkpoint.");
        }

        if (vm.HasCheckpoints)
        {
            return Error(ErrorCode.VmHasCheckpoints, "The VM has checkpoints; remove them before attaching disks.");
        }

        var now = timeProvider.GetUtcNow();
        if (volume is not null && volume.AttachedTo == vm.VmId)
        {
            if (volume.Lease is { } lease && lease.ExpiresUtc > now && (lease.Corrupt || lease.OwnerVmId != vm.VmId))
            {
                return Error(ErrorCode.LeaseConflict, $"Volume '{name}' is attached to this VM, but its lease is another VM's or corrupt.");
            }

            volume.Lease = new FakeLease(vm.VmId, now + LeaseTtl, OwnerVmName: vm.Name, OwnerHostName: HostName);
            return AttachedReply(vm, volume, alreadyAttached: true);
        }

        if (volume is { StatCantTell: true })
        {
            return NotReadyStat();
        }

        if (volume is null)
        {
            return Error(ErrorCode.NotFound, $"Volume '{name}' does not exist.");
        }

        if (volume.AttachedTo is { } other && other != vm.VmId)
        {
            return Error(ErrorCode.VolumeInUse, $"Volume '{name}' is attached to another VM.");
        }

        if (volume.Lease is { } held && held.ExpiresUtc > now && (held.Corrupt || held.OwnerVmId != vm.VmId))
        {
            return Error(ErrorCode.VolumeInUse, $"Volume '{name}' is leased by another VM.");
        }

        if (FreeSlot(vm) is not var (controller, location))
        {
            return Error(ErrorCode.NoFreeSlot, "Every SCSI location on the VM is taken.");
        }

        volume.AttachedTo = vm.VmId;
        volume.ControllerNumber = controller;
        volume.ControllerLocation = location;
        volume.Lease = new FakeLease(vm.VmId, now + LeaseTtl, OwnerVmName: vm.Name, OwnerHostName: HostName);
        return AttachedReply(vm, volume, alreadyAttached: false);
    }

    private AgentResponse Detach(FakeVm vm, FakePool pool, string name)
    {
        var volume = Volumes.GetValueOrDefault((pool.Name, name));
        if (volume is { InCheckpointChain: true })
        {
            return Error(ErrorCode.InCheckpointChain, $"Volume '{name}' is chained by a checkpoint.");
        }

        var wasAttached = volume is not null && volume.AttachedTo == vm.VmId;
        if (volume is not null)
        {
            if (wasAttached)
            {
                volume.AttachedTo = null;
            }

            if (volume.Lease is { Corrupt: false } lease && lease.OwnerVmId == vm.VmId)
            {
                volume.Lease = null;
            }
        }

        return new VolumeDetachedResponse { Pool = pool.Name, Name = name, WasAttached = wasAttached };
    }

    private AgentResponse Resize(FakeVm vm, FakePool pool, ResizeVolumeRequest resize)
    {
        var volume = Volumes.GetValueOrDefault((pool.Name, resize.Name));
        if (volume is { StatCantTell: true })
        {
            return NotReadyStat();
        }

        if (volume is null)
        {
            return Error(ErrorCode.NotFound, $"Volume '{resize.Name}' does not exist.");
        }

        if (volume.InCheckpointChain)
        {
            return Error(ErrorCode.InCheckpointChain, $"Volume '{resize.Name}' is chained by a checkpoint.");
        }

        var size = (resize.SizeBytes + MiB - 1) / MiB * MiB;
        if (size < volume.SizeBytes)
        {
            return Error(ErrorCode.InvalidArgument, "A volume can't shrink.");
        }

        var now = timeProvider.GetUtcNow();
        if ((volume.AttachedTo is { } other && other != vm.VmId)
            || (volume.Lease is { } lease && lease.ExpiresUtc > now && (lease.Corrupt || lease.OwnerVmId != vm.VmId)))
        {
            return Error(ErrorCode.VolumeInUse, $"Volume '{resize.Name}' is held by another VM.");
        }

        if (size == volume.SizeBytes)
        {
            return VolumeReply(volume, resized: false);
        }

        if (QuotaError(pool, size - volume.SizeBytes) is { } quota)
        {
            return quota;
        }

        volume.SizeBytes = size;
        return VolumeReply(volume, resized: true);
    }

    private AgentResponse Delete(FakePool pool, string name)
    {
        var volume = Volumes.GetValueOrDefault((pool.Name, name));
        if (volume is { StatCantTell: true })
        {
            return NotReadyStat();
        }

        if (volume is null)
        {
            return new VolumeDeletedResponse { Pool = pool.Name, Name = name, Deleted = false };
        }

        if (volume.InCheckpointChain)
        {
            return Error(ErrorCode.InCheckpointChain, $"Volume '{name}' is chained by a checkpoint.");
        }

        if (volume.AttachedTo is not null || (volume.Lease is { } lease && lease.ExpiresUtc > timeProvider.GetUtcNow()))
        {
            return Error(ErrorCode.VolumeInUse, $"Volume '{name}' is attached or leased; detach it first.");
        }

        Volumes.Remove((pool.Name, name));
        CsvFreeBytes += volume.FileSizeBytes;
        return new VolumeDeletedResponse { Pool = pool.Name, Name = name, Deleted = true };
    }

    private AgentResponse Get(FakeVm vm, FakePool pool, string name)
    {
        var volume = Volumes.GetValueOrDefault((pool.Name, name));
        if (volume is { StatCantTell: true })
        {
            return NotReadyStat();
        }

        if (volume is null)
        {
            return Error(ErrorCode.NotFound, $"Volume '{name}' does not exist.");
        }

        var mine = volume.AttachedTo == vm.VmId;
        return new VolumeInfoResponse
        {
            Pool = pool.Name,
            Name = name,
            VirtualSizeBytes = volume.SizeBytes,
            LeaseOwnerVmId = volume.Lease is { Corrupt: false } lease ? lease.OwnerVmId : null,
            LeaseOwnerVmName = volume.Lease is { Corrupt: false } named ? named.OwnerVmName : null,
            LeaseOwnerHostName = volume.Lease is { Corrupt: false } hosted ? hosted.OwnerHostName : null,
            LeaseExpiresUtc = volume.Lease?.ExpiresUtc,
            Attached = volume.AttachedTo is not null,
            InCheckpointChain = volume.InCheckpointChain,
            CheckpointChildCount = volume.InCheckpointChain ? 1 : 0,
            AttachedToCaller = mine,
            AttachedThroughChain = mine && volume.InCheckpointChain,
            ControllerNumber = mine ? volume.ControllerNumber : null,
            ControllerLocation = mine ? volume.ControllerLocation : null,
            ControllerVmbusId = mine ? vm.ControllerVmbusId(volume.ControllerNumber) : null,
            AttachedFile = mine ? AttachedFileOf(volume) : null,
            VirtualDiskId = mine && !volume.InCheckpointChain ? volume.VirtualDiskId : null,
        };
    }

    private CapacityResponse Capacity(FakePool pool)
    {
        var usedVirtual = Volumes.Values.Where(v => v.Pool == pool.Name).Sum(v => v.SizeBytes);
        var space = Math.Max(0, CsvFreeBytes - ReserveBytes);
        var allocatable = pool.QuotaBytes is { } quota ? Math.Min(space, Math.Max(0, quota - usedVirtual)) : space;
        return new CapacityResponse
        {
            Pool = pool.Name,
            QuotaBytes = pool.QuotaBytes,
            UsedVirtualBytes = usedVirtual,
            AllocatableBytes = allocatable,
        };
    }

    private VolumeListResponse List(FakePool pool) => new()
    {
        Pool = pool.Name,
        NextToken = null,
        Volumes = [.. Volumes.Values.Where(v => v.Pool == pool.Name).OrderBy(v => v.Name, StringComparer.Ordinal).Select(v => new VolumeListEntry
        {
            Name = v.Name,
            VirtualSizeBytes = v.SizeBytes,
            LeaseOwnerVmId = v.Lease is { Corrupt: false } lease ? lease.OwnerVmId : null,
            LeaseOwnerVmName = v.Lease?.OwnerVmName,
            LeaseOwnerHostName = v.Lease?.OwnerHostName,
            LeaseExpiresUtc = v.Lease?.ExpiresUtc,
            Attached = v.AttachedTo is not null,
            InCheckpointChain = v.InCheckpointChain,
            CheckpointChildCount = v.InCheckpointChain ? 1 : 0,
        })],
    };

    private ErrorResponse? QuotaError(FakePool pool, long increase)
    {
        var used = Volumes.Values.Where(v => v.Pool == pool.Name).Sum(v => v.SizeBytes);
        if (pool.QuotaBytes is { } quota && used + increase > quota)
        {
            return Error(ErrorCode.QuotaExceeded, $"The pool's quota of {quota} bytes doesn't allow this size.");
        }

        return CsvFreeBytes - ReserveBytes <= 0 ? Error(ErrorCode.InsufficientSpace, "The CSV has no free space beyond the reserve.") : null;
    }

    private (int Controller, int Location)? FreeSlot(FakeVm vm)
    {
        var taken = Attached(vm.VmId).Select(v => (v.ControllerNumber, v.ControllerLocation)).Concat(SharedAttached(vm.VmId)).ToHashSet();
        for (var controller = 0; controller < vm.ScsiControllerCount; controller++)
        {
            for (var location = controller == 0 ? 1 : 0; location < vm.SlotsPerController; location++)
            {
                if (!taken.Contains((controller, location)))
                {
                    return (controller, location);
                }
            }
        }

        return null;
    }

    private IEnumerable<FakeVolume> Attached(Guid vmId) => Volumes.Values.Where(v => v.AttachedTo == vmId);

    /// <summary>Slots the VM's shared (VHD Set) disks take: empty without shared volumes, so existing behaviour is unchanged.</summary>
    private IEnumerable<(int Controller, int Location)> SharedAttached(Guid vmId) =>
        SharedVolumes.Values.Where(v => v.AttachedTo.ContainsKey(vmId)).Select(v => v.AttachedTo[vmId]);

    private VolumeAttachedResponse AttachedReply(FakeVm vm, FakeVolume volume, bool alreadyAttached) => new()
    {
        Pool = volume.Pool,
        Name = volume.Name,
        ControllerNumber = volume.ControllerNumber,
        ControllerLocation = volume.ControllerLocation,
        ControllerVmbusId = vm.ControllerVmbusId(volume.ControllerNumber),
        VirtualSizeBytes = volume.SizeBytes,
        AlreadyAttached = alreadyAttached,
        VirtualDiskId = volume.VirtualDiskId,
    };

    private static VolumeResponse VolumeReply(FakeVolume volume, bool? created = null, bool? resized = null) => new()
    {
        Pool = volume.Pool,
        Name = volume.Name,
        SizeBytes = volume.SizeBytes,
        Created = created,
        Resized = resized,
    };

    private static ErrorResponse NotReadyStat() => Error(ErrorCode.NotReady, "The volume's file couldn't be checked right now; retry.");

    private static ErrorResponse Error(ErrorCode code, string message) => new() { Code = code, Message = message };

    /// <summary>The attached file's name as the agent reports it (never a folder): the <c>.vhdx</c>, or a checkpoint <c>.avhdx</c>.</summary>
    public static string AttachedFileOf(FakeVolume volume) =>
        volume.InCheckpointChain ? $"{volume.Name}_A1B2C3D4-0000-4000-8000-000000000001.avhdx" : $"{volume.Name}.vhdx";

    private static double Gb(long bytes) => Math.Round(bytes / (1024.0 * MiB), 2);

    [GeneratedRegex("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$")]
    private static partial Regex VolumeName();
}
