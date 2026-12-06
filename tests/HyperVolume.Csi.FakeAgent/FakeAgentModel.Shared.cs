using HyperVolume.Protocol;

namespace HyperVolume.Csi.FakeAgent;

/// <summary>A first-format claim on a shared volume (plan 07 D7), as <c>volume.json</c> records it.</summary>
public sealed record FakeSharedClaim(
    long Generation,
    Guid VmId,
    DateTimeOffset ExpiresUtc,
    string? Uuid = null,
    bool Abandoned = false,
    bool AbandonedAfterFailedMkfs = false,
    string? PreviousUuid = null);

/// <summary>A shared (VHD Set) volume: <c>_shared\&lt;pool&gt;\&lt;name&gt;</c>, or the pool's heartbeat volume (<c>_o2hb</c>).</summary>
public sealed class FakeSharedVolume(string pool, string name, SharedVolumeKind kind, long sizeBytes, int slots)
{
    public string Pool { get; } = pool;

    /// <summary>The CSI name, or <c>_o2hb</c> for the heartbeat volume.</summary>
    public string Name { get; } = name;

    public SharedVolumeKind Kind { get; } = kind;

    public long SizeBytes { get; set; } = sizeBytes;

    public int Slots { get; } = slots;

    public bool Formatted { get; set; }

    public string? FsUuid { get; set; }

    public FakeSharedClaim? Claim { get; set; }

    /// <summary>Holder leases (VM IDs, any host).</summary>
    public HashSet<Guid> Holders { get; } = [];

    /// <summary>VMs on this host it is attached to, and where (controller, location).</summary>
    public Dictionary<Guid, (int Controller, int Location)> AttachedTo { get; } = [];

    /// <summary>What Hyper-V reports as the set's disk ID; null by default (unverified for VHD Sets, D17).</summary>
    public string? VirtualDiskId { get; set; }
}

/// <summary>A VM's settings that matter to OCFS2 (<c>getSharedNodeStatus</c>, the attach checks).</summary>
public sealed class FakeSharedVmSettings
{
    public VmCriticalErrorAction CriticalErrorAction { get; set; } = VmCriticalErrorAction.None;

    public VmStopAction StopAction { get; set; } = VmStopAction.ShutDown;

    public bool Clustered { get; set; }

    public bool? ClusterSettingsOk { get; set; }

    public string? ClusterProblem { get; set; }
}

/// <summary>
/// The fake agent's shared-volume requests (plan 07 D6, D7, D9, D11), simplified to one host: the same order of checks,
/// codes and refusals as the plan specifies, the first-format claim with its 20-minute expiry, and the cluster record's
/// compare-and-swap and transition rules.
/// </summary>
public sealed partial class FakeAgentModel
{
    public const string HeartbeatName = "_o2hb";
    public static readonly TimeSpan ClaimTtl = TimeSpan.FromMinutes(20);

    /// <summary>cluster.json's <c>SharedVolumes.Enabled</c>.</summary>
    public bool SharedVolumesEnabled { get; set; } = true;

    /// <summary>Keyed by (pool, name or <c>_o2hb</c>).</summary>
    public Dictionary<(string Pool, string Name), FakeSharedVolume> SharedVolumes { get; } = [];

    public Dictionary<Guid, FakeSharedVmSettings> SharedVmSettings { get; } = [];

    /// <summary>Each pool's cluster record (<c>_shared\&lt;pool&gt;\_o2hb\cluster.json</c>).</summary>
    public Dictionary<string, SharedClusterRecord> ClusterRecords { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every cluster record put the fake accepted, in order.</summary>
    public List<SharedClusterRecord> ClusterRecordPuts { get; } = [];

    public FakeSharedVolume AddSharedVolume(string pool, string name, long sizeBytes, int slots = 8, SharedVolumeKind kind = SharedVolumeKind.Ocfs2)
    {
        lock (Gate)
        {
            var volume = new FakeSharedVolume(pool, name, kind, sizeBytes, slots);
            SharedVolumes[(pool, name)] = volume;
            return volume;
        }
    }

    public FakeSharedVolume? SharedVolume(string pool, string name)
    {
        lock (Gate)
        {
            return SharedVolumes.GetValueOrDefault((pool, name));
        }
    }

    public FakeSharedVmSettings SharedSettings(Guid vmId)
    {
        lock (Gate)
        {
            if (!SharedVmSettings.TryGetValue(vmId, out var settings))
            {
                settings = new FakeSharedVmSettings();
                SharedVmSettings[vmId] = settings;
            }

            return settings;
        }
    }

    private AgentResponse HandleShared(AgentRequest request, FakeVm vm, FakePool pool) => request switch
    {
        CreateSharedVolumeRequest create => SharedPrelude(create.Name, create.Kind, create.ExpectedStorageId) ?? CreateShared(pool, create),
        AttachSharedVolumeRequest attach => SharedPrelude(attach.Name, attach.Kind, attach.ExpectedStorageId) ?? AttachShared(vm, pool, NameOf(attach.Name, attach.Kind)),
        FormatSharedVolumeRequest format => SharedPrelude(format.Name, format.Kind, format.ExpectedStorageId) ?? FormatShared(vm, pool, NameOf(format.Name, format.Kind), format),
        DetachSharedVolumeRequest detach => SharedPrelude(detach.Name, detach.Kind, detach.ExpectedStorageId) ?? DetachShared(vm, pool, NameOf(detach.Name, detach.Kind)),
        ResizeSharedVolumeRequest resize => SharedPrelude(resize.Name, null, resize.ExpectedStorageId) ?? ResizeShared(vm, pool, resize),
        DeleteSharedVolumeRequest delete => SharedPrelude(delete.Name, null, delete.ExpectedStorageId) ?? DeleteShared(pool, delete.Name),
        GetSharedVolumeRequest get => SharedPrelude(get.Name, get.Kind, get.ExpectedStorageId) ?? GetShared(vm, pool, NameOf(get.Name, get.Kind)),
        GetSharedVolumeSizeRequest size => SharedPrelude(size.Name, null, size.ExpectedStorageId) ?? SizeShared(pool, size.Name),
        GetSharedNodeStatusRequest status => SharedPrelude(null, SharedVolumeKind.O2hb, status.ExpectedStorageId) ?? (AgentResponse)NodeStatus(vm, pool),
        GetSharedClusterRecordRequest get => SharedPrelude(null, SharedVolumeKind.O2hb, get.ExpectedStorageId)
            ?? (AgentResponse)new SharedClusterRecordResponse { Record = ClusterRecords.GetValueOrDefault(pool.Name) },
        PutSharedClusterRecordRequest put => SharedPrelude(null, SharedVolumeKind.O2hb, put.ExpectedStorageId) ?? PutRecord(vm, pool, put),
        _ => Error(ErrorCode.InternalError, "not a shared request"),
    };

    private static string NameOf(string? name, SharedVolumeKind? kind) => kind == SharedVolumeKind.O2hb ? HeartbeatName : name!;

    private ErrorResponse? SharedPrelude(string? name, SharedVolumeKind? kind, string? expectedStorageId)
    {
        if (kind != SharedVolumeKind.O2hb && (name is null || name.Length > 85 || !VolumeName().IsMatch(name)))
        {
            return Error(ErrorCode.InvalidArgument, $"'{name}' is not a valid shared volume name (at most 85 characters).");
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

    private AgentResponse CreateShared(FakePool pool, CreateSharedVolumeRequest create)
    {
        var kind = create.Kind ?? SharedVolumeKind.Ocfs2;
        var name = NameOf(create.Name, kind);
        var size = (create.SizeBytes + MiB - 1) / MiB * MiB;
        if (SharedVolumes.GetValueOrDefault((pool.Name, name)) is { } existing)
        {
            return existing.SizeBytes == size
                ? new SharedVolumeResponse { Pool = pool.Name, Name = name, SizeBytes = size, Created = false }
                : Error(ErrorCode.AlreadyExists, $"Shared volume '{name}' exists with a different size.");
        }

        if (!SharedVolumesEnabled)
        {
            return new SharedRefusedResponse { Reason = SharedRefusalReason.SharedVolumesUnavailable, Message = "Shared volumes aren't enabled on this storage." };
        }

        if (create.SizeBytes < 1 || create.SizeBytes > 64L * 1024 * 1024 * MiB)
        {
            return Error(ErrorCode.InvalidArgument, "sizeBytes must be from 1 byte to 64 TiB.");
        }

        if (kind == SharedVolumeKind.Ocfs2 && QuotaError(pool, size) is { } quota)
        {
            return quota;
        }

        SharedVolumes[(pool.Name, name)] = new FakeSharedVolume(pool.Name, name, kind, size, create.Slots);
        return new SharedVolumeResponse { Pool = pool.Name, Name = name, SizeBytes = size, Created = true };
    }

    private AgentResponse AttachShared(FakeVm vm, FakePool pool, string name)
    {
        var settings = SharedSettings(vm.VmId);
        if (settings.CriticalErrorAction != VmCriticalErrorAction.None)
        {
            return new SharedRefusedResponse { Reason = SharedRefusalReason.VmCriticalErrorPause, Message = $"VM {vm.Name}'s automatic critical error action must be None for OCFS2." };
        }

        if (settings.StopAction == VmStopAction.Save)
        {
            return new SharedRefusedResponse { Reason = SharedRefusalReason.VmStopActionSave, Message = $"VM {vm.Name}'s automatic stop action is Save." };
        }

        if (settings.Clustered && settings.ClusterSettingsOk != true)
        {
            return settings.ClusterSettingsOk is null
                ? Error(ErrorCode.NotReady, "The VM's failover cluster settings can't be read right now; retry.")
                : new SharedRefusedResponse { Reason = SharedRefusalReason.VmClusterSavePath, Message = settings.ClusterProblem ?? "OfflineAction is Save." };
        }

        if (vm.HasCheckpoints)
        {
            return Error(ErrorCode.VmHasCheckpoints, "The VM has checkpoints; remove them before attaching disks.");
        }

        if (SharedVolumes.GetValueOrDefault((pool.Name, name)) is not { } volume)
        {
            return Error(ErrorCode.NotFound, $"Shared volume '{name}' does not exist.");
        }

        var already = volume.AttachedTo.ContainsKey(vm.VmId);
        if (!already)
        {
            if (FreeSlot(vm) is not var (controller, location))
            {
                return Error(ErrorCode.NoFreeSlot, "Every SCSI location on the VM is taken.");
            }

            volume.AttachedTo[vm.VmId] = (controller, location);
        }

        volume.Holders.Add(vm.VmId);
        var now = timeProvider.GetUtcNow();
        if (!volume.Formatted && (volume.Claim is null || volume.Claim.Abandoned || volume.Claim.ExpiresUtc <= now))
        {
            var old = volume.Claim;
            var previousUuid = old is { } o && (o.ExpiresUtc <= now || o.AbandonedAfterFailedMkfs) ? o.Uuid : null;
            volume.Claim = new FakeSharedClaim((old?.Generation ?? 0) + 1, vm.VmId, now + ClaimTtl, PreviousUuid: previousUuid);
        }

        var (c, l) = volume.AttachedTo[vm.VmId];
        return new SharedVolumeAttachedResponse
        {
            Pool = pool.Name,
            Name = name,
            ControllerNumber = c,
            ControllerLocation = l,
            ControllerVmbusId = vm.ControllerVmbusId(c),
            VirtualSizeBytes = volume.SizeBytes,
            AlreadyAttached = already,
            VirtualDiskId = volume.VirtualDiskId,
            Slots = volume.Slots,
            Formatted = volume.Formatted,
            FsUuid = volume.FsUuid,
            Claim = ClaimOf(volume, vm),
        };
    }

    /// <summary>The wire claim (the agent's <c>SharedFormatClaims.WireClaim</c>): none once formatted or abandoned; UUIDs only to the claimant.</summary>
    private static SharedFormatClaim? ClaimOf(FakeSharedVolume volume, FakeVm vm)
    {
        if (volume.Formatted || volume.Claim is not { Abandoned: false } claim)
        {
            return null;
        }

        var ours = claim.VmId == vm.VmId;
        return new SharedFormatClaim(claim.Generation, claim.ExpiresUtc, ours, ours ? claim.Uuid : null, ours ? claim.PreviousUuid : null);
    }

    /// <summary>
    /// A port of the agent's <c>SharedFormatClaims.Apply</c> (plan 07 D7): a malformed UUID → <c>invalidArgument</c>; not
    /// the current claim (generation, VM) → <c>leaseConflict</c>; once formatted every action learns it's formatted, except
    /// a <c>done</c> naming another UUID (<c>leaseConflict</c>); an abandoned or expired claim → <c>leaseConflict</c>;
    /// <c>renew</c> keeps a recorded UUID (another → <c>invalidArgument</c>); <c>done</c> needs a UUID matching the
    /// recorded one (else <c>invalidArgument</c>). UUIDs compare as GUIDs.
    /// </summary>
    private AgentResponse FormatShared(FakeVm vm, FakePool pool, string name, FormatSharedVolumeRequest format)
    {
        if (SharedVolumes.GetValueOrDefault((pool.Name, name)) is not { } volume)
        {
            return Error(ErrorCode.NotFound, $"Shared volume '{name}' does not exist.");
        }

        if (format.Uuid is not null && !Guid.TryParse(format.Uuid, out _))
        {
            return Error(ErrorCode.InvalidArgument, $"uuid '{format.Uuid}' is not a UUID.");
        }

        var claim = volume.Claim;
        if (claim is null || claim.Generation != format.Generation || claim.VmId != vm.VmId)
        {
            return Error(ErrorCode.LeaseConflict, "Only the current claim may act on the format claim; attach again.");
        }

        if (volume.Formatted)
        {
            if (format.Action == SharedFormatAction.Done && format.Uuid is not null && !SameUuid(format.Uuid, volume.FsUuid))
            {
                return Error(ErrorCode.LeaseConflict, "The volume is already formatted with another UUID.");
            }

            return new SharedVolumeFormatResponse { Formatted = true, FsUuid = volume.FsUuid };
        }

        var now = timeProvider.GetUtcNow();
        if (claim.Abandoned || claim.ExpiresUtc <= now)
        {
            return Error(ErrorCode.LeaseConflict, "The claim is no longer current; attach again.");
        }

        switch (format.Action)
        {
            case SharedFormatAction.Renew:
                if (format.Uuid is not null && claim.Uuid is { } recorded && !SameUuid(format.Uuid, recorded))
                {
                    return Error(ErrorCode.InvalidArgument, "This claim already recorded another filesystem UUID; it can't change.");
                }

                volume.Claim = claim with { Uuid = claim.Uuid ?? format.Uuid, ExpiresUtc = now + ClaimTtl };
                return new SharedVolumeFormatResponse { Formatted = false, Claim = ClaimOf(volume, vm) };
            case SharedFormatAction.Done:
                if (format.Uuid is null)
                {
                    return Error(ErrorCode.InvalidArgument, "done needs the formatted filesystem's uuid.");
                }

                if (claim.Uuid is { } intended && !SameUuid(format.Uuid, intended))
                {
                    return Error(ErrorCode.InvalidArgument, "done reports another UUID than the one this claim recorded.");
                }

                volume.Formatted = true;
                volume.FsUuid = format.Uuid;
                volume.Claim = claim with { Uuid = claim.Uuid ?? format.Uuid };
                return new SharedVolumeFormatResponse { Formatted = true, FsUuid = format.Uuid };
            case SharedFormatAction.Abandon:
                volume.Claim = claim with { Abandoned = true, AbandonedAfterFailedMkfs = format.AfterFailedMkfs };
                return new SharedVolumeFormatResponse { Formatted = false };
            default:
                return Error(ErrorCode.InvalidArgument, "Unknown format action.");
        }
    }

    private static bool SameUuid(string a, string? b) =>
        b is not null && Guid.TryParse(a, out var x) && Guid.TryParse(b, out var y) ? x == y : string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// As the agent while it may not release holder leases (the pending window after an agent restart): a shared detach
    /// still removes the disk but keeps the caller's holder lease and answers <c>notReady</c>.
    /// </summary>
    public bool HolderReleaseBlocked { get; set; }

    private AgentResponse DetachShared(FakeVm vm, FakePool pool, string name)
    {
        var volume = SharedVolumes.GetValueOrDefault((pool.Name, name));
        var was = volume is not null && volume.AttachedTo.Remove(vm.VmId);
        if (HolderReleaseBlocked && volume is not null && volume.Holders.Contains(vm.VmId))
        {
            return Error(ErrorCode.NotReady, "The disk was removed, but the holder lease can't be released yet (the agent restarted recently); retry later.");
        }

        volume?.Holders.Remove(vm.VmId);
        return new VolumeDetachedResponse { Pool = pool.Name, Name = name, WasAttached = was };
    }

    private AgentResponse ResizeShared(FakeVm vm, FakePool pool, ResizeSharedVolumeRequest resize)
    {
        if (SharedVolumes.GetValueOrDefault((pool.Name, resize.Name)) is not { } volume)
        {
            return Error(ErrorCode.NotFound, $"Shared volume '{resize.Name}' does not exist.");
        }

        if (!volume.Holders.Contains(vm.VmId))
        {
            return Error(ErrorCode.VolumeInUse, "Only a holder of the shared volume may resize it.");
        }

        var size = (resize.SizeBytes + MiB - 1) / MiB * MiB;
        if (size < volume.SizeBytes)
        {
            return Error(ErrorCode.InvalidArgument, "A volume can't shrink.");
        }

        if (size == volume.SizeBytes)
        {
            return new SharedVolumeResponse { Pool = pool.Name, Name = resize.Name, SizeBytes = size, Resized = false };
        }

        if (QuotaError(pool, size - volume.SizeBytes) is { } quota)
        {
            return quota;
        }

        volume.SizeBytes = size;
        return new SharedVolumeResponse { Pool = pool.Name, Name = resize.Name, SizeBytes = size, Resized = true };
    }

    private AgentResponse DeleteShared(FakePool pool, string name)
    {
        if (SharedVolumes.GetValueOrDefault((pool.Name, name)) is not { } volume)
        {
            // As the agent: a delete that finds the folder gone answers deleted:true.
            return new VolumeDeletedResponse { Pool = pool.Name, Name = name, Deleted = true };
        }

        if (volume.Holders.Count > 0 || volume.AttachedTo.Count > 0)
        {
            return Error(ErrorCode.VolumeInUse, $"Shared volume '{name}' has holder leases or is attached; detach it everywhere first.");
        }

        SharedVolumes.Remove((pool.Name, name));
        return new VolumeDeletedResponse { Pool = pool.Name, Name = name, Deleted = true };
    }

    private AgentResponse GetShared(FakeVm vm, FakePool pool, string name)
    {
        if (SharedVolumes.GetValueOrDefault((pool.Name, name)) is not { } volume)
        {
            return Error(ErrorCode.NotFound, $"Shared volume '{name}' does not exist.");
        }

        var mine = volume.AttachedTo.TryGetValue(vm.VmId, out var at);
        return new SharedVolumeInfoResponse
        {
            Pool = pool.Name,
            Name = name,
            SizeBytes = volume.SizeBytes,
            Formatted = volume.Formatted,
            HolderVmIds = [.. volume.Holders.Order()],
            AttachedToCaller = mine,
            Placement = mine ? new SharedVolumePlacement(at.Controller, at.Location, vm.ControllerVmbusId(at.Controller)) : null,
            VirtualDiskId = mine ? volume.VirtualDiskId : null,
            FsUuid = volume.FsUuid,
        };
    }

    private AgentResponse SizeShared(FakePool pool, string name) =>
        SharedVolumes.GetValueOrDefault((pool.Name, name)) is { } volume
            ? new SharedVolumeSizeResponse { SizeBytes = volume.SizeBytes }
            : Error(ErrorCode.NotFound, $"Shared volume '{name}' does not exist.");

    private SharedNodeStatusResponse NodeStatus(FakeVm vm, FakePool pool)
    {
        var settings = SharedSettings(vm.VmId);
        return new SharedNodeStatusResponse
        {
            CriticalErrorAction = settings.CriticalErrorAction,
            AutomaticStopAction = settings.StopAction,
            Clustered = settings.Clustered,
            ClusterSettingsOk = settings.Clustered ? settings.ClusterSettingsOk : null,
            ClusterProblem = settings.Clustered && settings.ClusterSettingsOk == false ? settings.ClusterProblem : null,
            CheckpointCount = vm.HasCheckpoints ? 1 : 0,
            SharedDisks = [.. SharedVolumes.Values
                .Where(v => v.Pool == pool.Name && v.AttachedTo.ContainsKey(vm.VmId))
                .OrderBy(v => v.Name, StringComparer.Ordinal)
                .Select(v => new SharedNodeDisk
                {
                    Name = v.Kind == SharedVolumeKind.O2hb ? null : v.Name,
                    Kind = v.Kind == SharedVolumeKind.O2hb ? SharedVolumeKind.O2hb : null,
                    ControllerVmbusId = vm.ControllerVmbusId(v.AttachedTo[vm.VmId].Controller),
                    ControllerLocation = v.AttachedTo[vm.VmId].Location,
                    SizeBytes = v.SizeBytes,
                })],
        };
    }

    /// <summary>
    /// A port of the agent's <c>SharedClusterRecordRules.Check</c> (plan 07 D6): CAS on the generation, the creation gate,
    /// the record's shape, fixed fields, <c>rebindApproved</c> only from the host command, the heartbeat UUID set once, no
    /// removal, at most one added or changed entry per put, an append only for the caller with number = nextNodeNumber,
    /// a nodeName change only of the caller's own entry, a re-bind only with an unexpired approval and the old VM holding no
    /// <c>_o2hb</c> lease, and no duplicate ip, hostname (case-insensitive) or vmId.
    /// </summary>
    private AgentResponse PutRecord(FakeVm vm, FakePool pool, PutSharedClusterRecordRequest put)
    {
        var stored = ClusterRecords.GetValueOrDefault(pool.Name);
        var proposed = put.Record;
        if (stored is null)
        {
            if (put.ExpectedGeneration != 0)
            {
                return Error(ErrorCode.LeaseConflict, "There is no cluster record yet; a creating put uses 0.");
            }

            if (!SharedVolumesEnabled)
            {
                return new SharedRefusedResponse { Reason = SharedRefusalReason.SharedVolumesUnavailable, Message = "Shared volumes aren't enabled on this storage." };
            }

            if (RecordShape(proposed) is { } invalid)
            {
                return Refused(invalid);
            }

            if (proposed.RebindApproved is not null)
            {
                return Refused("rebindApproved is written only by the host command 'shared ocfs2-rebind'.");
            }

            var createOk = proposed.Nodes.Count == 0 || (proposed.Nodes is [var only] && only.VmId == vm.VmId && only.Number == proposed.NextNodeNumber - 1);
            return createOk ? Store(pool, proposed with { Generation = 1 }) : Refused("a new cluster record may hold only the creating VM's own entry, numbered nextNodeNumber - 1.");
        }

        if (put.ExpectedGeneration != stored.Generation)
        {
            return Error(ErrorCode.LeaseConflict, $"The cluster record is at generation {stored.Generation}, not {put.ExpectedGeneration}; read it again.");
        }

        if (RecordShape(proposed) is { } shape)
        {
            return Refused(shape);
        }

        if (proposed.ClusterName != stored.ClusterName || proposed.Port != stored.Port || proposed.DeadThreshold != stored.DeadThreshold
            || proposed.IdleTimeoutMs != stored.IdleTimeoutMs || proposed.KeepaliveDelayMs != stored.KeepaliveDelayMs
            || proposed.ReconnectDelayMs != stored.ReconnectDelayMs || proposed.FenceMethod != stored.FenceMethod)
        {
            return Refused("Fixed fields never change through a put.");
        }

        if (proposed.RebindApproved is { } carried && carried != stored.RebindApproved)
        {
            return Refused("rebindApproved is written only by the host command 'shared ocfs2-rebind'.");
        }

        if (stored.HeartbeatRegionUuid is { } hb && !string.Equals(hb, proposed.HeartbeatRegionUuid, StringComparison.Ordinal))
        {
            return Refused("heartbeatRegionUuid is set once and never changes.");
        }

        var before = stored.Nodes.GroupBy(n => n.Number).ToDictionary(g => g.Key, g => g.First());
        var after = proposed.Nodes.ToDictionary(n => n.Number);
        if (stored.Nodes.FirstOrDefault(n => !after.ContainsKey(n.Number)) is { } removed)
        {
            return Refused($"node {removed.Number} can't be removed online.");
        }

        var added = proposed.Nodes.Where(n => !before.ContainsKey(n.Number)).ToList();
        var changed = proposed.Nodes.Where(n => before.TryGetValue(n.Number, out var old) && old != n).ToList();
        if (added.Count + changed.Count > 1)
        {
            return Refused("a put may add or change at most one node entry.");
        }

        if (added is [var entry])
        {
            if (entry.VmId != vm.VmId)
            {
                return Refused("a node may only register itself.");
            }

            if (entry.Number != stored.NextNodeNumber || proposed.NextNodeNumber != stored.NextNodeNumber + 1)
            {
                return Refused($"a new entry takes number {stored.NextNodeNumber} (nextNodeNumber).");
            }
        }
        else if (proposed.NextNodeNumber != stored.NextNodeNumber)
        {
            return Refused("nextNodeNumber changes only when an entry is added.");
        }

        var rebound = false;
        if (changed is [var updated])
        {
            var old = before[updated.Number];
            if (old.Hostname != updated.Hostname || old.Ip != updated.Ip)
            {
                return Refused($"node {old.Number}'s hostname and ip can't change online.");
            }

            if (old.VmId == updated.VmId)
            {
                if (old.VmId != vm.VmId)
                {
                    return Refused($"only node {old.Hostname} itself may change its nodeName.");
                }
            }
            else
            {
                if (updated.VmId != vm.VmId)
                {
                    return Refused($"node {old.Hostname} can only be re-bound to the calling VM.");
                }

                if (stored.RebindApproved is not { } approval || approval.Hostname != old.Hostname)
                {
                    return Refused($"re-binding node {old.Hostname} to another VM needs an administrator's approval: run 'shared ocfs2-rebind --hostname {old.Hostname} --confirm' on a Hyper-V host.");
                }

                if (approval.ExpiresUtc <= timeProvider.GetUtcNow())
                {
                    return Refused($"the approval to re-bind node {old.Hostname} expired.");
                }

                if (SharedVolumes.Values.Any(v => v.Pool == pool.Name && v.Kind == SharedVolumeKind.O2hb && v.Holders.Contains(old.VmId)))
                {
                    return Refused($"node {old.Hostname}'s previous VM still holds the heartbeat volume; turn it off first.");
                }

                rebound = true;
            }
        }

        foreach (var (what, key) in new (string, Func<SharedClusterNode, string>)[] { ("ip", n => n.Ip), ("hostname", n => n.Hostname.ToLowerInvariant()), ("vmId", n => n.VmId.ToString()) })
        {
            if (proposed.Nodes.GroupBy(key).FirstOrDefault(g => g.Count() > 1) is { } clash)
            {
                return Refused($"the {what} '{clash.Key}' would appear twice.");
            }
        }

        return Store(pool, proposed with { Generation = stored.Generation + 1, RebindApproved = rebound ? null : stored.RebindApproved });
    }

    /// <summary>The agent's <c>SharedClusterRecordRules.Shape</c>.</summary>
    private static string? RecordShape(SharedClusterRecord record)
    {
        if (string.IsNullOrEmpty(record.ClusterName) || record.ClusterName.Length > 16 || !record.ClusterName.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            return "clusterName must be 1-16 characters of [A-Za-z0-9_-].";
        }

        if (record.Port is < 1 or > 65535 || record.DeadThreshold is < 3 or > 10000 || record.IdleTimeoutMs is < 1000 or > 3_600_000
            || record.KeepaliveDelayMs < 1 || record.KeepaliveDelayMs >= record.IdleTimeoutMs || record.ReconnectDelayMs is < 1 or > 3_600_000
            || record.FenceMethod != SharedFenceMethod.Reset || record.NextNodeNumber is < 0 or > 255)
        {
            return "a fixed field is out of range.";
        }

        if (record.HeartbeatRegionUuid is { } uuid && (uuid.Length is 0 or > 64 || !uuid.All(c => char.IsAsciiHexDigit(c) || c == '-')))
        {
            return "heartbeatRegionUuid must be a UUID.";
        }

        static bool RecordName(string? value, int max) =>
            !string.IsNullOrEmpty(value) && value.Length <= max && value[0] != '.' && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

        foreach (var node in record.Nodes)
        {
            // The agent's name rule (hostname 1-64, nodeName 1-63, both [A-Za-z0-9._-]), with its messages.
            if (!RecordName(node.Hostname, 64))
            {
                return "a node's hostname must be 1-64 characters of [A-Za-z0-9._-], not starting with '.' ('.' and '..' are refused).";
            }

            if (!RecordName(node.NodeName, 63))
            {
                return $"node {node.Hostname}'s nodeName must be 1-63 characters of [A-Za-z0-9._-], not starting with '.' ('.' and '..' are refused).";
            }

            if (string.IsNullOrEmpty(node.Hostname) || node.Hostname.Length > 64 || string.IsNullOrEmpty(node.NodeName) || node.NodeName.Length > 63
                || !System.Net.IPAddress.TryParse(node.Ip, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || ip.ToString() != node.Ip
                || node.Number < 0 || node.Number >= record.NextNodeNumber || node.VmId == Guid.Empty)
            {
                return $"node {node.Hostname} is malformed.";
            }
        }

        return record.Nodes.GroupBy(n => n.Number).Any(g => g.Count() > 1) ? "a node number appears twice." : null;
    }

    private SharedClusterRecordResponse Store(FakePool pool, SharedClusterRecord record)
    {
        ClusterRecords[pool.Name] = record;
        ClusterRecordPuts.Add(record);
        return new SharedClusterRecordResponse { Record = record };
    }

    private static SharedRefusedResponse Refused(string message) =>
        new() { Reason = SharedRefusalReason.ClusterRecordChangeRefused, Message = message };
}
