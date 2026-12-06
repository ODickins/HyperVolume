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
            Claim = volume.Formatted || volume.Claim is null ? null : ClaimOf(volume.Claim, vm),
        };
    }

    /// <summary>The wire claim: <c>uuid</c> and <c>previousUuid</c> only for the claimant, as the agent sends them.</summary>
    private static SharedFormatClaim ClaimOf(FakeSharedClaim claim, FakeVm vm) => claim.VmId == vm.VmId
        ? new(claim.Generation, claim.ExpiresUtc, true, claim.Uuid, claim.PreviousUuid)
        : new(claim.Generation, claim.ExpiresUtc, false);

    private AgentResponse FormatShared(FakeVm vm, FakePool pool, string name, FormatSharedVolumeRequest format)
    {
        if (SharedVolumes.GetValueOrDefault((pool.Name, name)) is not { } volume)
        {
            return Error(ErrorCode.NotFound, $"Shared volume '{name}' does not exist.");
        }

        if (volume.Claim is not { } claim || claim.Generation != format.Generation || claim.VmId != vm.VmId)
        {
            return Error(ErrorCode.LeaseConflict, "Only the current claim may act on the format claim.");
        }

        var now = timeProvider.GetUtcNow();
        switch (format.Action)
        {
            case SharedFormatAction.Renew:
                if (volume.Formatted || claim.Abandoned || claim.ExpiresUtc <= now)
                {
                    return Error(ErrorCode.LeaseConflict, "The claim is no longer current.");
                }

                if (format.Uuid is not null && claim.Uuid is not null && format.Uuid != claim.Uuid)
                {
                    return Error(ErrorCode.InvalidArgument, "The claim already recorded another UUID.");
                }

                volume.Claim = claim with { ExpiresUtc = now + ClaimTtl, Uuid = format.Uuid ?? claim.Uuid };
                break;
            case SharedFormatAction.Done:
                if (volume.Formatted)
                {
                    return volume.FsUuid == format.Uuid
                        ? new SharedVolumeFormatResponse { Formatted = true, FsUuid = volume.FsUuid }
                        : Error(ErrorCode.InvalidArgument, "Formatted with another UUID.");
                }

                if (claim.Abandoned || claim.ExpiresUtc <= now)
                {
                    return Error(ErrorCode.LeaseConflict, "The claim is no longer current.");
                }

                if (claim.Uuid is not null && format.Uuid != claim.Uuid)
                {
                    return Error(ErrorCode.InvalidArgument, "done names another UUID than the claim recorded.");
                }

                volume.Formatted = true;
                volume.FsUuid = format.Uuid;
                break;
            case SharedFormatAction.Abandon:
                volume.Claim = claim with { Abandoned = true, AbandonedAfterFailedMkfs = format.AfterFailedMkfs };
                break;
        }

        return new SharedVolumeFormatResponse
        {
            Formatted = volume.Formatted,
            FsUuid = volume.FsUuid,
            Claim = volume.Formatted || volume.Claim is null ? null : ClaimOf(volume.Claim, vm),
        };
    }

    private AgentResponse DetachShared(FakeVm vm, FakePool pool, string name)
    {
        var volume = SharedVolumes.GetValueOrDefault((pool.Name, name));
        var was = volume is not null && volume.AttachedTo.Remove(vm.VmId);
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

    /// <summary>The cluster record rules (plan 07 D6): CAS, creation gate, fixed fields, set-once heartbeat UUID, append/rename/re-bind.</summary>
    private AgentResponse PutRecord(FakeVm vm, FakePool pool, PutSharedClusterRecordRequest put)
    {
        var stored = ClusterRecords.GetValueOrDefault(pool.Name);
        if ((stored?.Generation ?? 0) != put.ExpectedGeneration)
        {
            return Error(ErrorCode.LeaseConflict, "The cluster record changed (generation mismatch); read it again.");
        }

        var record = put.Record;
        if (stored is null)
        {
            if (!SharedVolumesEnabled)
            {
                return new SharedRefusedResponse { Reason = SharedRefusalReason.SharedVolumesUnavailable, Message = "Shared volumes aren't enabled on this storage." };
            }

            if (record.Nodes.Count > 0 || record.HeartbeatRegionUuid is not null)
            {
                return Refused("The creating put may only create the record.");
            }

            return Store(pool, record with { Generation = 1 });
        }

        if (record.ClusterName != stored.ClusterName || record.Port != stored.Port || record.DeadThreshold != stored.DeadThreshold
            || record.IdleTimeoutMs != stored.IdleTimeoutMs || record.KeepaliveDelayMs != stored.KeepaliveDelayMs
            || record.ReconnectDelayMs != stored.ReconnectDelayMs || record.FenceMethod != stored.FenceMethod)
        {
            return Refused("Fixed fields never change through a put.");
        }

        if (stored.HeartbeatRegionUuid is not null && record.HeartbeatRegionUuid != stored.HeartbeatRegionUuid)
        {
            return Refused("The heartbeat region UUID is set once.");
        }

        var now = timeProvider.GetUtcNow();
        var added = record.Nodes.Where(n => stored.Nodes.All(s => s.Number != n.Number)).ToList();
        var removed = stored.Nodes.Where(s => record.Nodes.All(n => n.Number != s.Number)).ToList();
        if (removed.Count > 0)
        {
            return Refused("Entries are never removed online.");
        }

        if (added.Count > 1 || (added.Count == 1 && (added[0].VmId != vm.VmId || added[0].Number != stored.NextNodeNumber || record.NextNodeNumber != stored.NextNodeNumber + 1)))
        {
            return Refused("Only the caller's own entry, numbered nextNodeNumber, may be appended.");
        }

        if (added.Count == 0 && record.NextNodeNumber != stored.NextNodeNumber)
        {
            return Refused("nextNodeNumber only moves with an append.");
        }

        if (record.Nodes.GroupBy(n => n.Ip).Any(g => g.Count() > 1) || record.Nodes.GroupBy(n => n.Hostname).Any(g => g.Count() > 1)
            || record.Nodes.GroupBy(n => n.VmId).Any(g => g.Count() > 1))
        {
            return Refused("The record would hold a duplicate ip, hostname or vmId.");
        }

        foreach (var before in stored.Nodes)
        {
            var after = record.Nodes.First(n => n.Number == before.Number);
            if (after == before)
            {
                continue;
            }

            if (after.Hostname != before.Hostname || after.Ip != before.Ip)
            {
                return Refused($"Entry {before.Number}'s hostname or ip can't change online.");
            }

            var nodeNameOnly = after.VmId == before.VmId && before.VmId == vm.VmId;
            var rebind = after.VmId == vm.VmId && after.VmId != before.VmId
                && stored.RebindApproved is { } approval && approval.Hostname == before.Hostname && approval.ExpiresUtc > now
                && !SharedVolumes.Values.Any(v => v.Pool == pool.Name && v.Kind == SharedVolumeKind.O2hb && v.Holders.Contains(before.VmId));
            if (!nodeNameOnly && !rebind)
            {
                return Refused($"Entry {before.Number} can't be re-bound to this VM without the administrator's approval (shared ocfs2-rebind).");
            }
        }

        return Store(pool, record with { Generation = stored.Generation + 1, RebindApproved = stored.RebindApproved });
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
