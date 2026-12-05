using System.Buffers.Text;
using System.Text;
using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Handlers;

/// <summary>A decoded <c>listVolumes</c> token: list names after <see cref="AfterName"/> (null = from the start).</summary>
public sealed record ListPosition(string? AfterName);

public sealed record InvalidListToken(string Reason);

public union ListTokenResult(ListPosition, InvalidListToken);

/// <summary>Where a volume is attached to the caller (from a live listing). <see cref="Disk"/> null = not attached to it.</summary>
public sealed record CallerPlacement(AttachedVirtualDisk? Disk, bool ThroughChain)
{
    public static readonly CallerPlacement None = new(null, false);

    public bool Attached => Disk is not null;
}

/// <summary>
/// <c>capacity</c>, <c>listVolumes</c> and <c>getVolume</c>: read-only (no <see cref="VolumeLocks"/>, no change mark),
/// scoped to the caller's pool (by the socket's VM ID only), refused while the caller has no pool or the VHDX root is
/// unavailable.
/// </summary>
public sealed class PoolRequestHandler(
    CallerPools callerPools,
    PoolCapacity capacity,
    ILeaseStore leases,
    VirtualDiskSizeCache sizes,
    CheckpointInspector checkpoints,
    IHyperVHost hyperV,
    TimeProvider timeProvider,
    ILogger<PoolRequestHandler> logger)
{
    private union EntryResult(VolumeListEntry, ErrorResponse);

    private readonly VmLogThrottle _statFailureLog = new(timeProvider);
    private readonly VmLogThrottle _hyperVLog = new(timeProvider);

    /// <summary>Stats a volume file (found / confirmed not found / can't tell). Tests replace it to inject failures.</summary>
    internal Func<string, VolumeFileStat> StatFile { get; init; } = VolumeFiles.Stat;

    /// <summary>Most entries a page returns; a missing, zero or larger <c>maxEntries</c> means this.</summary>
    public const int MaxEntriesCap = 1000;

    private const string TokenPrefix = "after:";

    public async Task<AgentResponse> CapacityAsync(CapacityRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var resolved = callerPools.Resolve(caller);
        if (resolved.Value is not CallerPool pool)
        {
            return resolved.Value as ErrorResponse ?? Error(ErrorCode.InternalError, "Unexpected request state.");
        }

        CsvSpace space;
        switch (capacity.MeasureSpace(pool.PoolPath).Value)
        {
            case CsvSpace measured:
                space = measured;
                break;
            case DiskSpaceUnavailable unavailable:
                logger.LogError("Free space of pool {Pool} can't be read: {Reason}", pool.Pool.Name, unavailable.Reason);
                return Error(ErrorCode.NotReady, $"The free space of pool '{pool.Pool.Name}' can't be read; retry later. The agent log on the Hyper-V host has the reason.");
            default:
                return Error(ErrorCode.InternalError, "Unexpected disk space result.");
        }

        var usageResult = await capacity.MeasureUsageAsync(pool.PoolPath, cancellationToken).ConfigureAwait(false);
        if (usageResult.Value is not PoolUsageNow usage)
        {
            if (usageResult.Value is PoolUsageUnknown unknown)
            {
                logger.LogWarning("Usage of pool {Pool} is unknown: {Reason}", pool.Pool.Name, unknown.Reason);
            }

            return Error(ErrorCode.NotReady, $"Pool '{pool.Pool.Name}' usage is unknown (a disk's virtual size can't be read); retry later.");
        }

        long? quotaBytes = pool.Pool.QuotaGB * PoolQuota.BytesPerGB;
        return new CapacityResponse
        {
            Pool = pool.Pool.Name,
            QuotaBytes = quotaBytes,
            UsedVirtualBytes = usage.VirtualBytes,
            AllocatableBytes = PoolCapacity.Allocatable(space, quotaBytes, usage.VirtualBytes),
        };
    }

    /// <summary>
    /// Valid volumes in the caller's pool folder, by name (ordinal). Attachment comes from the lease files on the
    /// shared volume, which cover every host, not from this host's WMI view.
    /// </summary>
    public async Task<AgentResponse> ListVolumesAsync(ListVolumesRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.MaxEntries is < 0)
        {
            return Error(ErrorCode.InvalidArgument, $"maxEntries must not be negative (got {request.MaxEntries}).");
        }

        if (DecodeToken(request.StartingToken).Value is not ListPosition position)
        {
            return Error(ErrorCode.InvalidToken, "startingToken is not a token this agent issued; start the listing again without one.");
        }

        var resolved = callerPools.Resolve(caller);
        if (resolved.Value is not CallerPool pool)
        {
            return resolved.Value as ErrorResponse ?? Error(ErrorCode.InternalError, "Unexpected request state.");
        }

        var limit = request.MaxEntries is null or 0 ? MaxEntriesCap : Math.Min(request.MaxEntries.Value, MaxEntriesCap);
        var names = new DirectoryInfo(pool.PoolPath).EnumerateFiles("*" + VolumeFiles.DiskExtension)
            .Where(f => !VolumeFiles.IsReservedFile(f.Name))
            .Select(f => (File: f, Parsed: VolumeFiles.Parse(f.Name)))
            .Where(f => f.Parsed is { Kind: VolumeFileKind.Disk, Name: not null })
            .Where(f => position.AfterName is null || string.CompareOrdinal(f.Parsed.Name, position.AfterName) > 0)
            .OrderBy(f => f.Parsed.Name, StringComparer.Ordinal)
            .Take(limit + 1)
            .ToList();

        // Checkpoint .avhdx files in the folder, by the volume they descend from (Hyper-V puts them beside the parent).
        var root = Path.GetDirectoryName(pool.PoolPath) ?? pool.PoolPath;
        var children = (await checkpoints.FindChildrenAsync(root, pool.PoolPath, cancellationToken).ConfigureAwait(false))
            .GroupBy(c => c.Volume)
            .ToDictionary(g => g.Key, g => g.Count());

        var now = timeProvider.GetUtcNow();
        var entries = new List<VolumeListEntry>(Math.Min(limit, names.Count));
        foreach (var (file, parsed) in names.Take(limit))
        {
            switch ((await EntryAsync(new VolumeKey(pool.Pool.Name, parsed.Name!), file, children, now, cancellationToken).ConfigureAwait(false)).Value)
            {
                case VolumeListEntry entry:
                    entries.Add(entry);
                    break;
                case ErrorResponse error:
                    return error;
            }
        }

        return new VolumeListResponse
        {
            Pool = pool.Pool.Name,
            Volumes = entries,
            NextToken = names.Count > limit ? EncodeToken(entries[^1].Name) : null,
        };
    }

    /// <summary>
    /// One volume of the caller's pool with the caller's placement from a live Hyper-V listing (never the inventory
    /// snapshot). Prelude as for the volume requests (name, <c>expectedStorageId</c>, pool, root, storage ID), but no
    /// cluster-settings gate: it changes nothing. As for attach (V3-001), "attached to the caller" is decided from the
    /// listing first, so <c>notFound</c> always means the volume isn't attached to the caller: a file that can't be found
    /// while Hyper-V lists it on the caller is <c>notReady</c>, and a stat that can't tell is <c>notReady</c> too.
    /// </summary>
    public async Task<AgentResponse> GetVolumeAsync(GetVolumeRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (VolumeNames.Validate(request.Name).Value is InvalidVolumeName invalid)
        {
            return Error(ErrorCode.InvalidArgument, $"'{request.Name}' is not a valid volume name: {invalid.Reason}.");
        }

        if (StorageIdCheck.ValidateFormat(request.ExpectedStorageId) is { } badStorageId)
        {
            return badStorageId;
        }

        var resolved = callerPools.Resolve(caller, request.ExpectedStorageId);
        if (resolved.Value is not CallerPool pool)
        {
            return resolved.Value as ErrorResponse ?? Error(ErrorCode.InternalError, "Unexpected request state.");
        }

        var key = new VolumeKey(pool.Pool.Name, request.Name);
        var diskPath = Path.Combine(pool.PoolPath, VolumeFiles.DiskFileName(request.Name));
        var root = Path.GetDirectoryName(pool.PoolPath) ?? pool.PoolPath;

        VirtualMachine me;
        switch ((await hyperV.GetVirtualMachinesAsync(cancellationToken).ConfigureAwait(false)).Value)
        {
            case VirtualMachineList list when list.Machines.FirstOrDefault(vm => vm.Id == caller.VmId) is { } found:
                me = found;
                break;
            case VirtualMachineList:
                return Error(ErrorCode.NotReady, "The calling VM isn't visible on this host right now (live migration?); retry.");
            case HyperVError error:
                // Retryable: a stuck or failing VMMS clears by itself (or a human restarts it); the lease is kept meanwhile.
                // A stuck VMMS: kubelet retries and the hold-only Error already says why: one line a minute per VM.
                if (_hyperVLog.ShouldLog(caller.VmId, out var suppressed))
                {
                    logger.LogWarning("Could not list VMs for a request from VM {VmId}: {Error}. {Suppressed} similar warning(s) were not logged.",
                        caller.VmId, error.Message, suppressed);
                }

                return Error(ErrorCode.NotReady, VolumeRequestHandler.HyperVUnavailableMessage);
            default:
                return Error(ErrorCode.InternalError, "Unexpected VM query result.");
        }

        var placement = await PlacementAsync(root, key, me, cancellationToken).ConfigureAwait(false);

        var stat = StatFile(diskPath);
        if (stat.Value is VolumeFileNotFound && !placement.Attached)
        {
            return Error(ErrorCode.NotFound, $"Volume {key} doesn't exist in pool '{pool.Pool.Name}'.");
        }

        var file = new FileInfo(diskPath);
        var problem = stat.Value switch
        {
            VolumeFileStatFailed failed => failed.Reason,
            VolumeFileNotFound => "Hyper-V lists it on this VM, but the file can't be found",
            _ => null,
        };
        if (problem is null)
        {
            try
            {
                file.Refresh();
                _ = file.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problem = ex.Message;
            }
        }

        if (problem is not null)
        {
            if (_statFailureLog.ShouldLog(caller.VmId, out var suppressed))
            {
                logger.LogWarning("Can't tell whether volume {Volume} exists ({Reason}); getVolume answered notReady. {Suppressed} similar warning(s) were not logged.",
                    key, problem, suppressed);
            }

            return Error(ErrorCode.NotReady, $"Whether volume {key} exists can't be told right now (file system error); retry.");
        }

        var children = (await checkpoints.FindChildrenAsync(root, pool.PoolPath, cancellationToken).ConfigureAwait(false))
            .GroupBy(c => c.Volume)
            .ToDictionary(g => g.Key, g => g.Count());
        var described = await EntryAsync(key, file, children, timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        if (described.Value is not VolumeListEntry entry)
        {
            return described.Value as ErrorResponse ?? Error(ErrorCode.InternalError, "Unexpected request state.");
        }

        var disk = placement.Disk;

        // The disk ID only where the caller can use it: attached directly (a chained volume is never staged).
        string? virtualDiskId = null;
        if (placement is { Attached: true, ThroughChain: false }
            && (await hyperV.GetVirtualDiskInfoAsync(diskPath, cancellationToken).ConfigureAwait(false)).Value is VirtualDiskInfo info)
        {
            virtualDiskId = info.VirtualDiskId;
        }

        return new VolumeInfoResponse
        {
            Pool = pool.Pool.Name,
            Name = entry.Name,
            VirtualSizeBytes = entry.VirtualSizeBytes,
            LeaseOwnerVmId = entry.LeaseOwnerVmId,
            LeaseOwnerVmName = entry.LeaseOwnerVmName,
            LeaseOwnerHostName = entry.LeaseOwnerHostName,
            LeaseExpiresUtc = entry.LeaseExpiresUtc,
            LeasePinned = entry.LeasePinned,
            LeasePinnedUtc = entry.LeasePinnedUtc,
            Attached = entry.Attached,
            InCheckpointChain = entry.InCheckpointChain || placement.ThroughChain,
            CheckpointChildCount = entry.CheckpointChildCount,
            AttachedToCaller = placement.Attached,
            AttachedThroughChain = placement.ThroughChain,
            ControllerNumber = disk?.ControllerNumber,
            ControllerLocation = disk?.ControllerLocation,
            ControllerVmbusId = disk?.ControllerVmbusId,
            AttachedFile = disk is null ? null : VolumeFiles.FileNameOf(disk.Path),
            VirtualDiskId = virtualDiskId,
        };
    }

    /// <summary>
    /// Where <paramref name="key"/> is attached to <paramref name="me"/>: a direct attachment of its <c>.vhdx</c> wins,
    /// else a disk that belongs to it through a checkpoint chain (<see cref="CheckpointInspector.BindAsync"/>).
    /// </summary>
    private async Task<CallerPlacement> PlacementAsync(string root, VolumeKey key, VirtualMachine me, CancellationToken cancellationToken)
    {
        CallerPlacement? chained = null;
        foreach (var disk in me.Disks)
        {
            if ((await checkpoints.BindAsync(root, disk, cancellationToken).ConfigureAwait(false)).Value is ManagedDisk managed && managed.Key == key)
            {
                if (!managed.InCheckpointChain)
                {
                    return new CallerPlacement(disk, ThroughChain: false);
                }

                chained ??= new CallerPlacement(disk, ThroughChain: true);
            }
        }

        return chained ?? CallerPlacement.None;
    }

    /// <summary>
    /// The <c>listVolumes</c> entry for one volume file: sizes, lease (from the lease file on the shared volume, which
    /// covers every host) and checkpoint children. A busy lease is <c>notReady</c>.
    /// </summary>
    private async Task<EntryResult> EntryAsync(
        VolumeKey key, FileInfo file, Dictionary<VolumeKey, int> children, DateTimeOffset now, CancellationToken cancellationToken)
    {
        long? virtualSize = (await sizes.GetAsync(file.FullName, file.LastWriteTimeUtc, cancellationToken).ConfigureAwait(false)).Value is VirtualDiskSize size
            ? size.VirtualSizeBytes
            : null;
        var entry = new VolumeListEntry
        {
            Name = key.Name,
            VirtualSizeBytes = virtualSize,
            LeaseOwnerVmId = null,
            LeaseOwnerVmName = null,
            LeaseOwnerHostName = null,
            LeaseExpiresUtc = null,
            Attached = false,
            InCheckpointChain = children.ContainsKey(key),
            CheckpointChildCount = children.GetValueOrDefault(key),
        };

        switch ((await leases.ReadAsync(key, cancellationToken).ConfigureAwait(false)).Value)
        {
            case LeaseFound { Lease: var lease }:
                return entry with
                {
                    LeaseOwnerVmId = lease.OwnerVmId,
                    LeaseOwnerVmName = lease.OwnerVmName,
                    LeaseOwnerHostName = lease.HostName,
                    LeaseExpiresUtc = lease.ExpiresUtc,
                    Attached = !lease.IsExpired(now),
                    LeasePinned = lease.IsPinned,
                    LeasePinnedUtc = lease.IsPinned ? lease.PinnedUtc : null,
                };
            case LeaseCorrupt corrupt:
                // Unreadable: no owner to report, but it counts as held until it expires (as everywhere else).
                return entry with { LeaseExpiresUtc = corrupt.HeldUntilUtc, Attached = !corrupt.IsExpired(now) };
            case LeaseContended contended:
                logger.LogWarning("The lease file of volume {Volume} is busy ({Reason}); answered notReady", key, contended.Reason);
                return Error(ErrorCode.NotReady, $"The lease file of {key} is busy; retry.");
            case LeaseRootUnavailable unavailable:
                logger.LogWarning("The lease of volume {Volume} can't be read ({Reason}); answered vhdRootUnavailable", key, unavailable.Reason);
                return Error(ErrorCode.VhdRootUnavailable, VhdRootUnavailable.WireMessage);
            default:
                return entry;
        }
    }

    /// <summary>Opaque to clients: base64url of <c>after:&lt;last returned name&gt;</c>.</summary>
    public static string EncodeToken(string lastName) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(TokenPrefix + lastName));

    /// <summary>Null/empty = from the start. Anything not produced by <see cref="EncodeToken"/> for a valid name is invalid.</summary>
    public static ListTokenResult DecodeToken(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return new ListPosition(null);
        }

        string text;
        try
        {
            text = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(token));
        }
        catch (FormatException)
        {
            return new InvalidListToken("not base64url");
        }

        if (!text.StartsWith(TokenPrefix, StringComparison.Ordinal))
        {
            return new InvalidListToken("unknown token format");
        }

        var name = text[TokenPrefix.Length..];
        return VolumeNames.Validate(name).Value is InvalidVolumeName
            ? new InvalidListToken("the token doesn't name a valid volume")
            : new ListPosition(name);
    }

    private static ErrorResponse Error(ErrorCode code, string message) => new() { Code = code, Message = message };
}
