using System.Globalization;
using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Shared;

/// <summary>
/// The shared-volume requests (plan 07 D6). Every request acts only for the caller VM (from the socket), only inside the
/// caller's pool (<c>VhdRoot\_shared\&lt;pool&gt;\</c>), only while the root is available, checks
/// <c>expectedStorageId</c> before anything is touched, and follows the disclosure rule (names and codes, never a host
/// path or raw Hyper-V text). Mutating requests need cluster settings (<c>clusterConfigUnavailable</c> first). Lock order
/// everywhere: <see cref="PoolLocks"/> → <see cref="PoolQuotaLock"/> → <see cref="SharedVolumeLocks"/> → <c>volume.lock</c>
/// → <see cref="VmLocks"/>. VM listings go through the shared code's own guard (<see cref="SharedHyperVListing"/>), VHD Set
/// calls through <see cref="GuardedSharedDiskHost"/>: never the existing guard. New refusal reasons are
/// <see cref="SharedRefusedResponse"/>; existing meanings reuse <see cref="ErrorResponse"/> codes.
/// </summary>
public sealed class SharedVolumeService(
    IVhdRootState vhdRoot,
    IVolumeInventory inventory,
    PoolFolders poolFolders,
    IPoolFolderCreator folderCreator,
    SharedHyperVListing listing,
    ISharedDiskHost disks,
    HolderLeaseStore holders,
    SharedVolumeLocks locks,
    PoolLocks poolLocks,
    PoolQuotaLock poolQuotaLock,
    LivePoolSettings livePools,
    VmLocks vmLocks,
    PoolCapacity capacity,
    IOptionsMonitor<CapacityOptions> capacityOptions,
    IOptionsMonitor<SharedVolumesOptions> sharedOptions,
    IClusterConfigState clusterConfig,
    IClusterVmSettingsLookup clusterSettings,
    TimeProvider timeProvider,
    ILogger<SharedVolumeService> logger,
    LeaseHoldState? holdState = null,
    PendingSharedAttaches? pendingAttaches = null)
{
    /// <summary>Smallest shared volume: the OCFS2 driver asks for at least 1 GiB; the agent only needs a valid VHD Set.</summary>
    public const long MinSizeBytes = VolumeRequestHandler.MinSizeBytes;

    /// <summary>OCFS2 node slots a volume may be formatted for (the heartbeat volume uses 1).</summary>
    public const int MaxSlots = 255;

    /// <summary>Attempts at removing an empty volume folder a refused request made (as the deleter's).</summary>
    private const int FolderDeleteAttempts = 4;

    public const string UnavailableMessage =
        "Shared volumes aren't available on this storage: the cluster settings' SharedVolumes.Enabled is false, or the storage doesn't support shared VHD Sets (persistent reservations). An administrator enables it with 'HyperVolume.Agent.exe shared enable' on a Hyper-V host.";

    private sealed record Target(Guid VmId, PoolInfo Pool, PoolSource Source, string PoolPath, string Root, SharedVolumeKey Key)
    {
        public string Folder => SharedVolumeFiles.VolumeFolder(Root, Key);

        public string DiskPath => SharedVolumeFiles.DiskPath(Root, Key);

        public string RecordPath => SharedVolumeFiles.RecordPath(Root, Key);
    }

    private readonly CallerPools _callerPools = new(inventory, vhdRoot, poolFolders, holdState);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, VmLogThrottle> _logs = new(StringComparer.Ordinal);

    /// <summary>How long a request waits for <c>volume.lock</c> (tests shorten it).</summary>
    internal TimeSpan VolumeLockTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The three-way file and folder stat (found / confirmed not found / can't tell); tests inject failures.</summary>
    internal Func<string, VolumeFileStat> StatFile { get; init; } = VolumeFiles.Stat;

    /// <summary>The pending-attach record this service consults (the DI singleton; tests check the wiring).</summary>
    internal PendingSharedAttaches? PendingAttaches => pendingAttaches;

    private bool Enabled => sharedOptions.CurrentValue.Enabled;

    // ---- create ----

    public async Task<AgentResponse> CreateAsync(CreateSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (VolumeRequestHandler.NormaliseSize(request.SizeBytes) is not { } size)
        {
            return Error(ErrorCode.InvalidArgument, string.Create(CultureInfo.InvariantCulture,
                $"sizeBytes must be between 1 and {VolumeRequestHandler.MaxSizeBytes} (got {request.SizeBytes}); it is rounded up to a whole MiB."));
        }

        if (request.Slots is < 1 or > MaxSlots)
        {
            return Error(ErrorCode.InvalidArgument, $"slots must be between 1 and {MaxSlots} (got {request.Slots}).");
        }

        var (target, error) = Resolve(request.Name, request.Kind, request.ExpectedStorageId, caller, mutating: true);
        if (target is null)
        {
            return error;
        }

        // D9 gates only new volumes: a retried create of an existing volume answers as it always would, whatever the
        // opt-in says (reads take no lock; an existing record of another size, or a ready one, never changes here).
        switch ((await SharedFileStore.ReadRecordAsync(target.RecordPath, target.Key, cancellationToken).ConfigureAwait(false)).Value)
        {
            case SharedRecordFound { Record: var existing } when existing.SizeBytes != size:
                return Error(ErrorCode.AlreadyExists, $"Shared volume {target.Key} already exists with size {existing.SizeBytes} bytes (requested {size}).");
            case SharedRecordFound { Record: { IsReady: true } existing }:
                return SharedVolumeOf(target, existing.SizeBytes, created: false);
        }

        using var poolLock = await poolLocks.AcquireAsync(target.Pool.Name, cancellationToken).ConfigureAwait(false);
        IDisposable quotaHandle;
        switch ((await poolQuotaLock.AcquireAsync(target.PoolPath, cancellationToken).ConfigureAwait(false)).Value)
        {
            case PoolQuotaLockHeld held:
                quotaHandle = held.Handle;
                break;
            case PoolQuotaLockBusy busy:
                LogThrottled(target.VmId, "Pool {Pool}: {Reason}; createSharedVolume answered notReady", target.Pool.Name, busy.Reason);
                return Error(ErrorCode.NotReady, $"Pool '{target.Pool.Name}': its quota lock is held by another request or host; retry.");
            default:
                return Error(ErrorCode.InternalError, "Unexpected quota lock result.");
        }

        using var quota = quotaHandle;
        using var volumeLock = await locks.AcquireAsync(target.Key, cancellationToken).ConfigureAwait(false);
        if (!Enabled)
        {
            logger.LogDebug("Refused to create shared volume {Volume} for VM {VmId}: SharedVolumes.Enabled is false", target.Key, target.VmId);
            return Refused(SharedRefusalReason.SharedVolumesUnavailable, UnavailableMessage);
        }

        // The limits come before any folder is made, so a refusal leaves nothing behind (an empty folder would keep
        // 'pool remove' refusing). A volume found 'creating' is completed without them (its size is already counted).
        var limitsChecked = false;
        switch ((await SharedFileStore.ReadRecordAsync(target.RecordPath, target.Key, cancellationToken).ConfigureAwait(false)).Value)
        {
            case SharedRecordAbsent:
                if (await CheckCreateLimitsAsync(target, size, cancellationToken).ConfigureAwait(false) is { } limitError)
                {
                    return limitError;
                }

                limitsChecked = true;
                break;
            case SharedRecordUnreadable unreadable:
                logger.LogWarning("volume.json of shared volume {Volume} is unreadable ({Reason}); createSharedVolume answered notReady", target.Key, unreadable.Reason);
                return Error(ErrorCode.NotReady, $"The record of shared volume {target.Key} can't be read right now; retry. The agent log on the Hyper-V host has the details.");
        }

        if (EnsureFolder(target, out var createdFolder) is { } folderError)
        {
            return folderError;
        }

        var response = await CreateInFolderAsync(target, size, request.Slots, limitsChecked, cancellationToken).ConfigureAwait(false);
        if (createdFolder && response.Value is not SharedVolumeResponse)
        {
            await RemoveFolderIfEmptyAsync(target.Folder).ConfigureAwait(false);
        }

        return response;
    }

    /// <summary>The create steps under <c>volume.lock</c> (taken and released here, so the caller can remove an empty folder after).</summary>
    private async Task<AgentResponse> CreateInFolderAsync(Target target, long size, int slots, bool limitsChecked, CancellationToken cancellationToken)
    {
        using var fileLock = await LockFileAsync(target, cancellationToken).ConfigureAwait(false);
        if (fileLock is null || fileLock == MissingFolder)
        {
            return Error(ErrorCode.NotReady, $"Shared volume {target.Key} is busy (another request or host holds its lock); retry.");
        }

        SharedVolumeRecord record;
        switch ((await SharedFileStore.ReadRecordAsync(target.RecordPath, target.Key, cancellationToken).ConfigureAwait(false)).Value)
        {
            case SharedRecordFound { Record: var existing } when existing.SizeBytes != size:
                return Error(ErrorCode.AlreadyExists, $"Shared volume {target.Key} already exists with size {existing.SizeBytes} bytes (requested {size}).");
            case SharedRecordFound { Record: { IsReady: true } existing }:
                return SharedVolumeOf(target, existing.SizeBytes, created: false);
            case SharedRecordFound found:
                // A retry on 'creating' completes it (its size is already counted in the pool's shared usage).
                record = found.Record;
                break;
            case SharedRecordUnreadable unreadable:
                logger.LogWarning("volume.json of shared volume {Volume} is unreadable ({Reason}); createSharedVolume answered notReady", target.Key, unreadable.Reason);
                return Error(ErrorCode.NotReady, $"The record of shared volume {target.Key} can't be read right now; retry. The agent log on the Hyper-V host has the details.");
            case SharedRecordAbsent:
                switch (StatFile(target.DiskPath).Value)
                {
                    case VolumeFileFound:
                        logger.LogError("Shared volume folder {Folder} holds a {Disk} without a volume.json; not touched", target.Folder, SharedVolumeFiles.DiskFileName);
                        return Refused(SharedRefusalReason.SharedVolumeUnexpectedFiles, $"Shared volume {target.Key}'s folder holds a disk the agent has no record of; nothing was changed. An administrator checks it ('shared show').");
                    case VolumeFileStatFailed failed:
                        return CantTell(target, failed.Reason);
                }

                // Only when the volume appeared and went between the check above and the lock.
                if (!limitsChecked && await CheckCreateLimitsAsync(target, size, cancellationToken).ConfigureAwait(false) is { } limitError)
                {
                    return limitError;
                }

                record = new SharedVolumeRecord
                {
                    Pool = target.Key.Pool,
                    Name = target.Key.Name,
                    Kind = target.Key.IsHeartbeat ? SharedRecordKind.O2hb : SharedRecordKind.Ocfs2,
                    SizeBytes = size,
                    Members = [],
                    Slots = slots,
                    CreatedUtc = timeProvider.GetUtcNow(),
                    AgentVersion = Hosting.AgentInfo.Version,
                    State = SharedRecordState.Creating,
                };
                if ((await SharedFileStore.WriteRecordAsync(target.RecordPath, record, cancellationToken).ConfigureAwait(false)) is { } writeError)
                {
                    logger.LogError("Could not write volume.json of shared volume {Volume}: {Error}", target.Key, writeError);
                    return Error(ErrorCode.NotReady, $"The record of shared volume {target.Key} can't be written right now; retry.");
                }

                break;
            default:
                return Error(ErrorCode.InternalError, "Unexpected record state.");
        }

        var createdNow = false;
        switch (StatFile(target.DiskPath).Value)
        {
            case VolumeFileStatFailed failed:
                return CantTell(target, failed.Reason);
            case VolumeFileNotFound:
                switch ((await disks.CreateVhdSetAsync(target.DiskPath, size, cancellationToken).ConfigureAwait(false)).Value)
                {
                    case VhdSetCreated:
                        createdNow = true;
                        break;
                    case HyperVError hyperVError:
                        logger.LogError("Could not create the VHD Set of shared volume {Volume} for VM {VmId}: {Error}", target.Key, target.VmId, hyperVError.Message);
                        return VolumeRequestHandler.HyperVFailure($"Hyper-V could not create shared volume {target.Key}", hyperVError);
                }

                break;
        }

        // Members (recorded now: Hyper-V may not tell later while the set is in use on a CSV).
        string member;
        switch ((await disks.GetVhdSetMembersAsync(target.DiskPath, cancellationToken).ConfigureAwait(false)).Value)
        {
            case VhdSetMembers members:
                var others = members.Paths.Where(p => !VolumeFiles.PathsEqual(p, target.DiskPath)).ToList();
                if (others is not [var only] || !VolumeFiles.PathsEqual(Path.GetDirectoryName(VolumeFiles.NormalisePath(only)), target.Folder)
                    || !SharedVolumeFiles.IsMemberFileName(Path.GetFileName(only)))
                {
                    logger.LogError("The VHD Set of shared volume {Volume} has unexpected members ({Members}); left 'creating' for an administrator", target.Key, string.Join(", ", others));
                    return Error(ErrorCode.HyperVError, $"Hyper-V reported unexpected files for shared volume {target.Key}'s VHD Set; it was left unfinished. The agent log on the Hyper-V host has the details.");
                }

                member = Path.GetFileName(only);
                break;
            case HyperVError hyperVError:
                logger.LogError("Could not read the members of shared volume {Volume}'s VHD Set: {Error}", target.Key, hyperVError.Message);
                return VolumeRequestHandler.HyperVFailure($"Hyper-V could not read shared volume {target.Key}'s VHD Set", hyperVError);
            default:
                return Error(ErrorCode.InternalError, "Unexpected VHD Set result.");
        }

        // Every later write of this record keeps the members earlier attempts recorded too (union), so no file the
        // record ever named is forgotten before the roll-back or the deleter has dealt with it.
        var previousMembers = record.Members;
        record = record with { Members = [.. new[] { member }.Union(previousMembers, StringComparer.OrdinalIgnoreCase)] };

        // Persistent reservations: the folder first. Hyper-V may refuse a folder argument (as a failed call or as a
        // failed job: verify on a host), so any folder result but "supported" is followed by the new .vhds, and only the
        // .vhds result decides "unsupported" (and the roll-back).
        var validation = (await disks.ValidateSharedStorageAsync(target.Folder, cancellationToken).ConfigureAwait(false)).Value;
        if (validation is not SharedStorageSupported)
        {
            if (validation is SharedStorageUnsupported folderAnswer)
            {
                logger.LogDebug("Persistent reservation validation of shared volume {Volume}'s folder said unsupported ({Reason}); validating its disk.vhds", target.Key, folderAnswer.Reason);
            }

            validation = (await disks.ValidateSharedStorageAsync(target.DiskPath, cancellationToken).ConfigureAwait(false)).Value;
        }

        switch (validation)
        {
            case SharedStorageUnsupported unsupported:
                logger.LogError("The storage of shared volume {Volume} doesn't support persistent reservations ({Reason}); removing the files this create made", target.Key, unsupported.Reason);
                // The record is 'creating' here (a ready one never reaches this point), so no VM can have the set attached
                // (attach refuses until ready): whether this request or an earlier attempt made the set, its files go:
                // only disk.vhds, the members the record lists and the one Hyper-V reported inside the folder, and the record.
                logger.LogInformation("Rolling back shared volume {Volume} ('creating', {Made}): {Files}", target.Key, createdNow ? "made by this request" : "left by an earlier attempt",
                    string.Join(", ", record.Members.Prepend(SharedVolumeFiles.DiskFileName)));
                var rollBack = record;
                if (!RollBack(target, rollBack))
                {
                    // Keep the members known to the record, so the retry can finish the roll-back.
                    if (await SharedFileStore.WriteRecordAsync(target.RecordPath, rollBack, cancellationToken).ConfigureAwait(false) is { } keepError)
                    {
                        logger.LogWarning("Could not record the members of shared volume {Volume}: {Error}", target.Key, keepError);
                    }

                    return Error(ErrorCode.NotReady, $"Shared volume {target.Key} can't be created here (the storage doesn't support shared VHD Sets), and removing its files didn't finish; retry.");
                }

                return Refused(SharedRefusalReason.SharedVolumesUnavailable, UnavailableMessage);
            case HyperVError hyperVError:
                logger.LogError("Could not validate persistent reservations for shared volume {Volume}: {Error}", target.Key, hyperVError.Message);
                if ((await SharedFileStore.WriteRecordAsync(target.RecordPath, record, cancellationToken).ConfigureAwait(false)) is { } keep)
                {
                    logger.LogWarning("Could not record the members of shared volume {Volume}: {Error}", target.Key, keep);
                }

                return VolumeRequestHandler.HyperVFailure($"Hyper-V could not validate the storage of shared volume {target.Key}", hyperVError);
        }

        var info = (await disks.GetVhdSetInfoAsync(target.DiskPath, cancellationToken).ConfigureAwait(false)).Value as VirtualDiskInfo;
        record = record with { State = SharedRecordState.Ready, VirtualDiskId = info?.VirtualDiskId ?? record.VirtualDiskId };
        if ((await SharedFileStore.WriteRecordAsync(target.RecordPath, record, cancellationToken).ConfigureAwait(false)) is { } readyError)
        {
            logger.LogError("Could not mark shared volume {Volume} ready: {Error}", target.Key, readyError);
            return Error(ErrorCode.NotReady, $"Shared volume {target.Key} was made, but its record can't be written right now; retry.");
        }

        logger.LogInformation("Created shared volume {Volume} ({SizeBytes} bytes, {Slots} slots, member {Member}) for VM {VmId}", target.Key, size, record.Slots, member, target.VmId);
        return SharedVolumeOf(target, size, created: true);
    }

    /// <summary>D8 for a new volume: the pool limits for a data volume; only the CSV reserve for the heartbeat volume.</summary>
    private async Task<ErrorResponse?> CheckCreateLimitsAsync(Target target, long size, CancellationToken cancellationToken) =>
        target.Key.IsHeartbeat
            ? await CheckSpaceOnlyAsync(target, size).ConfigureAwait(false)
            : await CheckLimitsAsync(target, size, size, isCreate: true, cancellationToken).ConfigureAwait(false);

    /// <summary>A stat that can't tell (the reason, which may name paths, is logged): <c>notReady</c>, nothing touched.</summary>
    private ErrorResponse CantTell(Target target, string reason)
    {
        LogThrottled(target.VmId, "Can't tell whether a file of shared volume {Volume} exists ({Reason}); answered notReady", target.Key, reason);
        return Error(ErrorCode.NotReady, $"Whether shared volume {target.Key}'s files exist can't be told right now (file system error); retry.");
    }

    /// <summary>
    /// Removes a volume folder this request created when it is empty again (best effort). Retried briefly, as the deleter's
    /// final folder delete: the lock file's delete can still be pending on a CSV node for a moment (it still shows in a
    /// listing, or makes the delete fail), so only an empty folder or one holding just <c>volume.lock</c> is waited for.
    /// </summary>
    private async Task RemoveFolderIfEmptyAsync(string folder)
    {
        for (var attempt = 1; attempt <= FolderDeleteAttempts; attempt++)
        {
            try
            {
                var entries = Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).ToList();
                if (entries.Count == 0)
                {
                    Directory.Delete(folder, recursive: false);
                    logger.LogDebug("Removed the empty shared volume folder {Folder} this request had created", folder);
                    return;
                }

                if (entries is not [var only] || !string.Equals(only, SharedVolumeFiles.LockFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == FolderDeleteAttempts)
                {
                    logger.LogDebug("Could not remove the empty shared volume folder {Folder}: {Error}", folder, ex.Message);
                    return;
                }
            }

            if (attempt < FolderDeleteAttempts)
            {
                await SharedFileStore.AsyncDelay(TimeSpan.FromMilliseconds(50 * attempt), CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Removes the files the same create just made (storage can't share): the <c>.vhds</c>, its member and the record.</summary>
    /// <returns>
    /// True when the disk, its members and the record are gone. The record goes last, and only once the disk and every
    /// member are confirmed gone (three-way stat): otherwise the <c>creating</c> record stays, so a retry finishes it.
    /// </returns>
    private bool RollBack(Target target, SharedVolumeRecord record)
    {
        var files = record.Members.Select(m => Path.Combine(target.Folder, m)).Prepend(target.DiskPath).ToList();
        foreach (var path in files)
        {
            SharedFileStore.TryDelete(path);
        }

        if (files.FirstOrDefault(path => StatFile(path).Value is not VolumeFileNotFound) is { } left)
        {
            logger.LogWarning("Rolling back shared volume {Volume}: {File} is still there (or can't be checked); its 'creating' record is kept for a retry", target.Key, Path.GetFileName(left));
            return false;
        }

        SharedFileStore.TryDelete(target.RecordPath);
        return true;
    }

    // ---- attach ----

    public async Task<AgentResponse> AttachAsync(AttachSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (target, error) = Resolve(request.Name, request.Kind, request.ExpectedStorageId, caller, mutating: true);
        if (target is null)
        {
            return error;
        }

        using var volumeLock = await locks.AcquireAsync(target.Key, cancellationToken).ConfigureAwait(false);
        using var changeMark = locks.MarkChangedOnExit(target.Key);

        // Before the first listing: a roll-back decided from it keeps the lease if a recorded call ended since.
        var endSnapshot = pendingAttaches?.EndSnapshot ?? 0;
        if (await FindMachinesAsync(target.VmId, cancellationToken).ConfigureAwait(false) is not { } machines)
        {
            return Error(ErrorCode.NotReady, VolumeRequestHandler.HyperVUnavailableMessage);
        }

        if (machines.Me is null)
        {
            return Error(ErrorCode.NotReady, "The calling VM isn't visible on this host right now (live migration?); retry.");
        }

        var me = machines.Me;

        // The VM's settings first (D6): a VM that could be paused, saved or quick-migrated must never run OCFS2.
        if (await RefuseVmSettingsAsync(me, cancellationToken).ConfigureAwait(false) is { } settingsRefusal)
        {
            return settingsRefusal;
        }

        if (me.Checkpoints is { Count: > 0 } checkpoints)
        {
            logger.LogWarning("Refused to attach shared volume {Volume} to VM {VmName} ({VmId}): the VM has {Count} checkpoint(s)", target.Key, me.Name, me.Id, checkpoints.Count);
            return new VmHasCheckpoints(me.Name, checkpoints.Count).ToProtocolError();
        }

        var existing = SharedDisksOf(me, target);
        var weTookLease = false;
        var block = existing is null ? pendingAttaches?.PendingUntil(target.Key, me.Id) : null;
        if (block is not null || (existing is null && pendingAttaches?.EndedSince(target.Key, me.Id, endSnapshot) == true))
        {
            // An earlier attach of this volume to this VM may still complete in Hyper-V (or one ended after the listing,
            // which may not show its disk yet): never start a second one.
            var until = block?.UntilUtc is { } at ? at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture) : null;
            LogThrottled(me.Id, "Attach of shared volume {Volume} to VM {VmName} is blocked ({Reason}) {Until}; answered notReady", target.Key, me.Name,
                block?.Reason ?? "an earlier attach call ended after this request listed the VM", until is null ? (block is null ? "until a retry" : "until that call ends, then up to 15 min") : $"until {until}");
            return Error(ErrorCode.NotReady, until is null
                ? $"An earlier attach of shared volume {target.Key} to VM {me.Name} may still be completing in Hyper-V; retry."
                : $"An earlier attach of shared volume {target.Key} to VM {me.Name} may still be completing in Hyper-V; retry (blocked until {until}).");
        }

        if (existing is null)
        {
            // Phase 1 under volume.lock: the record must be ready, then the holder lease.
            using (var fileLock = await LockFileAsync(target, cancellationToken).ConfigureAwait(false))
            {
                if (fileLock is null)
                {
                    return Error(ErrorCode.NotReady, $"Shared volume {target.Key} is busy (another request or host holds its lock); retry.");
                }

                if (fileLock == MissingFolder)
                {
                    return NotFound(target);
                }

                switch ((await SharedFileStore.ReadRecordAsync(target.RecordPath, target.Key, cancellationToken).ConfigureAwait(false)).Value)
                {
                    case SharedRecordAbsent:
                        return NotFound(target);
                    case SharedRecordUnreadable unreadable:
                        LogThrottled(me.Id, "volume.json of shared volume {Volume} is unreadable ({Reason}); attach answered notReady", target.Key, unreadable.Reason);
                        return Error(ErrorCode.NotReady, $"The record of shared volume {target.Key} can't be read right now; retry.");
                    case SharedRecordFound { Record.IsReady: false }:
                        return Error(ErrorCode.NotReady, $"Shared volume {target.Key} is still being created; retry.");
                }

                switch ((await holders.TryAcquireAsync(target.Key, me.Id, me.Name, cancellationToken).ConfigureAwait(false)).Value)
                {
                    case LeaseAcquired acquired:
                        weTookLease = acquired.Kind != AcquireKind.AlreadyOwned;
                        changeMark.Set();
                        break;
                    case LeaseCorrupt corrupt:
                        return Error(ErrorCode.NotReady, $"This VM's holder lease on shared volume {target.Key} is unreadable, treated as held until {corrupt.HeldUntilUtc:o}; retry.");
                    case LeaseContended contended:
                        LogThrottled(me.Id, "The holder lease of shared volume {Volume} is busy ({Reason}); answered notReady", target.Key, contended.Reason);
                        return Error(ErrorCode.NotReady, $"The holder lease of {target.Key} is busy; retry.");
                    case LeaseRootUnavailable:
                        return Error(ErrorCode.VhdRootUnavailable, VhdRootUnavailable.WireMessage);
                    default:
                        return Error(ErrorCode.InternalError, "Unexpected lease result.");
                }
            }

            // Not under volume.lock: many nodes attaching one volume don't queue on it. The per-VM lock is the same one
            // exclusive attaches take, so a shared and an exclusive attach never pick the same SCSI slot.
            DiskAttachResult result;
            changeMark.Set();
            using (await vmLocks.AcquireAsync(me.Id, cancellationToken).ConfigureAwait(false))
            {
                result = await disks.AttachSharedDiskAsync(me.Id, target.DiskPath, cancellationToken).ConfigureAwait(false);
            }

            switch (result.Value)
            {
                case AttachedVirtualDisk disk:
                    logger.LogInformation("Attached shared volume {Volume} to VM {VmName} ({VmId}) at SCSI {Controller}:{Location}", target.Key, me.Name, me.Id, disk.ControllerNumber, disk.ControllerLocation);
                    break;
                case NoFreeScsiSlot noSlot:
                    LogThrottled(me.Id, "Could not attach shared volume {Volume}: VM {VmName} has no free SCSI location", target.Key, me.Name);
                    await ReleaseIfTakenAsync(target, me, weTookLease, endSnapshot, cancellationToken).ConfigureAwait(false);
                    return Error(ErrorCode.NoFreeSlot,
                        $"VM {me.Name} has no free SCSI location: {noSlot.ControllerCount} controller(s), {noSlot.AttachedCount} device(s) attached. The agent never adds controllers; detach a disk or add a SCSI controller to the VM.");
                case HyperVError { TimedOut: true } timedOut:
                    // As S3: Hyper-V may still complete it, and "attached ⇒ a holder lease file exists" is what delete relies on.
                    logger.LogError("Attaching shared volume {Volume} to VM {VmName} ({VmId}) timed out; keeping its holder lease: {Error}", target.Key, me.Name, me.Id, timedOut.Message);
                    return VolumeRequestHandler.HyperVFailure($"Hyper-V could not attach shared volume {target.Key} to VM {me.Name}", timedOut);
                case HyperVError hyperVError:
                    logger.LogError("Could not attach shared volume {Volume} to VM {VmName} ({VmId}): {Error}", target.Key, me.Name, me.Id, hyperVError.Message);

                    // "Attached ⇒ a holder lease exists": release only when a fresh listing confirms the disk isn't on the
                    // VM (a failed call can still have attached it); otherwise the reconciler sorts it out.
                    var failedEnds = pendingAttaches?.EndSnapshot ?? 0;
                    if (weTookLease && await FindMachinesAsync(target.VmId, cancellationToken).ConfigureAwait(false) is { Me: { } after } && SharedDisksOf(after, target) is null)
                    {
                        await ReleaseIfTakenAsync(target, me, weTookLease, failedEnds, cancellationToken).ConfigureAwait(false);
                    }
                    else if (weTookLease)
                    {
                        logger.LogWarning("Kept the holder lease of VM {VmName} on shared volume {Volume}: Hyper-V may have attached it after all (or the VMs can't be listed); the reconciler releases it if not", me.Name, target.Key);
                    }

                    return VolumeRequestHandler.HyperVFailure($"Hyper-V could not attach shared volume {target.Key} to VM {me.Name}", hyperVError);
            }

            // Read back from a fresh listing (the attach call's own answer isn't trusted for the guest).
            if (await FindMachinesAsync(target.VmId, cancellationToken).ConfigureAwait(false) is not { Me: { } now })
            {
                return Error(ErrorCode.NotReady, $"Shared volume {target.Key} was attached, but reading it back failed; the disk stays attached, retry the attach.");
            }

            me = now;
            existing = SharedDisksOf(now, target);
            if (existing is null)
            {
                logger.LogError("Attached shared volume {Volume} to VM {VmName} ({VmId}), but Hyper-V doesn't list it on the VM afterwards", target.Key, me.Name, me.Id);
                return Error(ErrorCode.HyperVError, $"Shared volume {target.Key} was attached, but Hyper-V doesn't list it on the VM afterwards; retry the attach.");
            }

            return await AttachedAsync(target, me, existing, alreadyAttached: false, changeMark, cancellationToken).ConfigureAwait(false);
        }

        return await AttachedAsync(target, me, existing, alreadyAttached: true, changeMark, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The attach reply from a disk Hyper-V lists on the caller: placement, live size (the record's when Hyper-V can't read
    /// an in-use set), and the claim decision (D7) under <c>volume.lock</c>. An idempotent re-attach also ensures the
    /// caller's holder lease. Without a controller VMBus ID the guest can't identify the disk: <c>controllerUnresolved</c>.
    /// </summary>
    private async Task<AgentResponse> AttachedAsync(Target target, VirtualMachine me, AttachedVirtualDisk disk, bool alreadyAttached, SharedVolumeChangeMark changeMark, CancellationToken cancellationToken)
    {
        if (disk.ControllerVmbusId is not { } vmbusId)
        {
            logger.LogError("Shared volume {Volume} is attached to VM {VmName} ({VmId}) at SCSI {Controller}:{Location}, but the controller's VMBus ID couldn't be read", target.Key, me.Name, me.Id, disk.ControllerNumber, disk.ControllerLocation);
            return Error(ErrorCode.ControllerUnresolved, string.Create(CultureInfo.InvariantCulture,
                $"Shared volume {target.Key} is attached at SCSI {disk.ControllerNumber}:{disk.ControllerLocation}, but the controller's VMBus ID couldn't be read, so the guest can't identify the disk safely. The disk stays attached; retry the attach or detach it."));
        }

        var live = (await disks.GetVhdSetInfoAsync(target.DiskPath, cancellationToken).ConfigureAwait(false)).Value as VirtualDiskInfo;
        using var fileLock = await LockFileAsync(target, cancellationToken).ConfigureAwait(false);
        if (fileLock is null || fileLock == MissingFolder)
        {
            return Error(ErrorCode.NotReady, $"Shared volume {target.Key} is attached, but its lock is busy; the disk stays attached, retry the attach.");
        }

        SharedVolumeRecord record;
        switch ((await SharedFileStore.ReadRecordAsync(target.RecordPath, target.Key, cancellationToken).ConfigureAwait(false)).Value)
        {
            case SharedRecordFound found:
                record = found.Record;
                break;
            default:
                LogThrottled(me.Id, "Shared volume {Volume} is attached to VM {VmName}, but its volume.json can't be read; attach answered notReady", target.Key, me.Name);
                return Error(ErrorCode.NotReady, $"Shared volume {target.Key} is attached, but its record can't be read right now; the disk stays attached, retry the attach.");
        }

        if (alreadyAttached)
        {
            switch ((await holders.TryAcquireAsync(target.Key, me.Id, me.Name, cancellationToken).ConfigureAwait(false)).Value)
            {
                case LeaseAcquired { Kind: not AcquireKind.AlreadyOwned }:
                    changeMark.Set();
                    break;
                case LeaseCorrupt corrupt:
                    return Error(ErrorCode.LeaseConflict, $"Shared volume {target.Key} is attached to VM {me.Name}, but its holder lease is unreadable, treated as held until {corrupt.HeldUntilUtc:o}.");
                case LeaseContended or LeaseRootUnavailable:
                    LogThrottled(me.Id, "Shared volume {Volume} is attached to VM {VmName}, but its holder lease can't be written now; the reconciler renews it", target.Key, me.Name);
                    break;
            }
        }

        if (live is null)
        {
            logger.LogDebug("The size of shared volume {Volume} can't be read from Hyper-V; using the recorded {SizeBytes} bytes", target.Key, record.SizeBytes);
        }

        var claimNow = timeProvider.GetUtcNow();
        var decision = SharedFormatClaims.DecideAtAttach(record, me.Id, claimNow);
        if (decision.Changed)
        {
            if ((await SharedFileStore.WriteRecordAsync(target.RecordPath, decision.Record, cancellationToken).ConfigureAwait(false)) is { } claimError)
            {
                logger.LogError("Could not record the format claim of shared volume {Volume}: {Error}", target.Key, claimError);
                return Error(ErrorCode.NotReady, $"Shared volume {target.Key} is attached, but its format claim can't be recorded right now; the disk stays attached, retry the attach.");
            }

            logger.LogInformation("VM {VmName} ({VmId}) claims the first format of shared volume {Volume} (generation {Generation})", me.Name, me.Id, target.Key, decision.Record.Claim!.Generation);
        }

        record = decision.Record;
        return new SharedVolumeAttachedResponse
        {
            Pool = target.Pool.Name,
            Name = target.Key.Name,
            ControllerNumber = disk.ControllerNumber,
            ControllerLocation = disk.ControllerLocation,
            ControllerVmbusId = vmbusId,
            VirtualSizeBytes = live?.VirtualSizeBytes ?? record.SizeBytes,
            AlreadyAttached = alreadyAttached,
            VirtualDiskId = live?.VirtualDiskId ?? record.VirtualDiskId,
            Slots = record.Slots,
            Formatted = record.Formatted,
            FsUuid = record.FsUuid,
            Claim = SharedFormatClaims.WireClaim(record, me.Id, claimNow),
        };
    }

    /// <summary>Critical error action None, stop action not Save, and (clustered) the D2 cluster checks. Null = fine.</summary>
    private async Task<AgentResponse?> RefuseVmSettingsAsync(VirtualMachine me, CancellationToken cancellationToken)
    {
        switch ((await disks.GetCriticalErrorActionAsync(me.Id, cancellationToken).ConfigureAwait(false)).Value)
        {
            case CriticalErrorActionRead { Action: VmCriticalErrorAction.None }:
                break;
            case CriticalErrorActionRead { Action: VmCriticalErrorAction.Pause }:
                return Refused(SharedRefusalReason.VmCriticalErrorPause,
                    $"VM {me.Name}'s automatic critical error action is Pause: OCFS2 nodes need None (a paused node resumed after its peers recovered its journal can corrupt the filesystem). Set-VM -Name {me.Name} -AutomaticCriticalErrorAction None, with the VM drained.");
            case CriticalErrorActionRead:
                return Error(ErrorCode.NotReady, $"VM {me.Name}'s automatic critical error action can't be read right now; retry.");
            case HyperVError hyperVError:
                LogThrottled(me.Id, "Could not read the critical error action of VM {VmName}: {Error}", me.Name, hyperVError.Message);
                return VolumeRequestHandler.HyperVFailure($"Hyper-V could not read VM {me.Name}'s critical error action", hyperVError);
        }

        if (me.StopAction == VmAutomaticStopAction.Save)
        {
            return Refused(SharedRefusalReason.VmStopActionSave,
                $"VM {me.Name}'s automatic stop action is Save: OCFS2 nodes must never be saved. Drain the node, shut the VM down and run Set-VM -Name {me.Name} -AutomaticStopAction ShutDown.");
        }

        switch ((await clusterSettings.GetAsync(me.Id, cancellationToken).ConfigureAwait(false)).Value)
        {
            case VmNotClustered:
                return null;
            case ClusterSettingsLookupFailed failed:
                LogThrottled(me.Id, "Could not read the failover cluster settings of VM {VmName}: {Reason}", me.Name, failed.Reason);
                return Error(ErrorCode.NotReady, $"VM {me.Name}'s failover cluster settings can't be read right now; retry.");
            case ClusterVmSettingsFound found when ClusterVmSettingsRules.Check(found.Settings).Value is ClusterSettingsRefused refused:
                return Refused(SharedRefusalReason.VmClusterSavePath, $"VM {me.Name}: {refused.Message} ({refused.Setting}). OCFS2 nodes must only ever be live-migrated or shut down.");
            default:
                return null;
        }
    }

    // ---- format ----

    public async Task<AgentResponse> FormatAsync(FormatSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (target, error) = Resolve(request.Name, request.Kind, request.ExpectedStorageId, caller, mutating: true);
        if (target is null)
        {
            return error;
        }

        using var volumeLock = await locks.AcquireAsync(target.Key, cancellationToken).ConfigureAwait(false);
        using var fileLock = await LockFileAsync(target, cancellationToken).ConfigureAwait(false);
        if (fileLock is null)
        {
            return Error(ErrorCode.NotReady, $"Shared volume {target.Key} is busy (another request or host holds its lock); retry.");
        }

        if (fileLock == MissingFolder)
        {
            return NotFound(target);
        }

        SharedVolumeRecord record;
        switch ((await SharedFileStore.ReadRecordAsync(target.RecordPath, target.Key, cancellationToken).ConfigureAwait(false)).Value)
        {
            case SharedRecordFound found:
                record = found.Record;
                break;
            case SharedRecordAbsent:
                return NotFound(target);
            default:
                return Error(ErrorCode.NotReady, $"The record of shared volume {target.Key} can't be read right now; retry.");
        }

        switch (SharedFormatClaims.Apply(record, target.VmId, request.Generation, request.Action, request.Uuid, request.AfterFailedMkfs, timeProvider.GetUtcNow()).Value)
        {
            case FormatAccepted accepted:
                if (accepted.Changed && (await SharedFileStore.WriteRecordAsync(target.RecordPath, accepted.Record, cancellationToken).ConfigureAwait(false)) is { } writeError)
                {
                    logger.LogError("Could not record format action {Action} on shared volume {Volume}: {Error}", request.Action, target.Key, writeError);
                    return Error(ErrorCode.NotReady, $"The record of shared volume {target.Key} can't be written right now; retry.");
                }

                if (accepted.Changed && request.Action != SharedFormatAction.Renew)
                {
                    logger.LogInformation("VM {VmId} reported format action {Action} on shared volume {Volume} (claim generation {Generation}, after failed mkfs: {AfterFailedMkfs})",
                        target.VmId, request.Action, target.Key, request.Generation, request.AfterFailedMkfs);
                }

                return accepted.Reply;
            case FormatRefused refused:
                return Error(refused.Code, refused.Message);
            default:
                return Error(ErrorCode.InternalError, "Unexpected format result.");
        }
    }

    // ---- detach ----

    public async Task<AgentResponse> DetachAsync(DetachSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (target, error) = Resolve(request.Name, request.Kind, request.ExpectedStorageId, caller, mutating: true);
        if (target is null)
        {
            return error;
        }

        using var volumeLock = await locks.AcquireAsync(target.Key, cancellationToken).ConfigureAwait(false);
        using var changeMark = locks.MarkChangedOnExit(target.Key);

        // Taken before the listing the release is decided from: a recorded attach call that ends in between (it may have
        // attached the disk after the listing) keeps the lease.
        var endSnapshot = pendingAttaches?.EndSnapshot ?? 0;
        if (await FindMachinesAsync(target.VmId, cancellationToken).ConfigureAwait(false) is not { } machines)
        {
            return Error(ErrorCode.NotReady, VolumeRequestHandler.HyperVUnavailableMessage);
        }

        if (machines.Me is not { } me)
        {
            return Error(ErrorCode.NotReady, "The calling VM isn't visible on this host right now (live migration?); retry.");
        }

        // Only the caller's own attachments; another VM's are never touched.
        var mine = me.Disks.Where(d => SharedVolumeFiles.ParseDisk(target.Root, d.Path)?.Key == target.Key).ToList();

        // A VHD Set member is detached only when volume.json records it (the invariant: never any other .avhdx).
        IReadOnlyList<string> members = [];
        if (mine.Any(d => SharedVolumeFiles.ParseDisk(target.Root, d.Path) is { IsMember: true }))
        {
            switch ((await SharedFileStore.ReadRecordAsync(target.RecordPath, target.Key, cancellationToken).ConfigureAwait(false)).Value)
            {
                case SharedRecordFound found:
                    members = found.Record.Members;
                    break;
                case SharedRecordUnreadable unreadable:
                    LogThrottled(me.Id, "Shared volume {Volume}: Hyper-V reports a VHD Set member attached to VM {VmName}, but volume.json can't be read ({Reason}); detach answered notReady", target.Key, me.Name, unreadable.Reason);
                    return Error(ErrorCode.NotReady, $"The record of shared volume {target.Key} can't be read right now; retry.");
            }

            if (mine.FirstOrDefault(d => !SharedVolumeFiles.IsRemovable(target.Root, d.Path, members)) is { } unrecorded)
            {
                logger.LogError("Not detaching {File} of shared volume {Volume} from VM {VmName} ({VmId}): volume.json doesn't record it as the VHD Set's member (a checkpoint or a backup product may have added it); resolve it by hand",
                    Path.GetFileName(unrecorded.Path), target.Key, me.Name, me.Id);
                return Error(ErrorCode.HyperVError, $"Shared volume {target.Key} is attached to VM {me.Name} through a file its record doesn't list ({VolumeFiles.FileNameOf(unrecorded.Path)}); nothing was detached. The agent log on the Hyper-V host has the details.");
            }
        }

        foreach (var disk in mine)
        {
            changeMark.Set();
            if ((await disks.RemoveSharedDiskAsync(me.Id, disk, members, cancellationToken).ConfigureAwait(false)).Value is HyperVError hyperVError)
            {
                logger.LogError("Could not detach shared volume {Volume} from VM {VmName} ({VmId}): {Error}", target.Key, me.Name, me.Id, hyperVError.Message);
                return VolumeRequestHandler.HyperVFailure($"Hyper-V could not detach shared volume {target.Key} from VM {me.Name}", hyperVError);
            }

            logger.LogInformation("Detached shared volume {Volume} from VM {VmName} ({VmId}) at SCSI {Controller}:{Location}", target.Key, me.Name, me.Id, disk.ControllerNumber, disk.ControllerLocation);
        }

        // Nothing attached, nothing pending for it, and no holder lease (or no volume folder at all, confirmed by a
        // three-way stat): nothing to keep, so an idempotent retry never loops through the startup window.
        if (mine.Count == 0 && pendingAttaches?.IsPending(target.Key, me.Id) != true
            && (StatFile(target.Folder).Value is VolumeFileNotFound
                || (await holders.ReadAsync(target.Key, me.Id, cancellationToken).ConfigureAwait(false)).Value is NoLease))
        {
            return new VolumeDetachedResponse { Pool = target.Pool.Name, Name = target.Key.Name, WasAttached = false };
        }

        // An earlier attach of this volume to this VM may still complete (or the agent started recently and can't know, or
        // a recorded call ended since the listing): the disk is removed, but the holder lease stays, so a late attach never
        // leaves the disk attached without one, and the answer is notReady: the CSI retries until the lease can go (on
        // another host too, after a live migration: a retry there finds nothing attached and releases it by owner).
        if (pendingAttaches?.MayReleaseSince(target.Key, me.Id, endSnapshot) == false)
        {
            LogThrottled(me.Id, "Detach of shared volume {Volume} from VM {VmName}: the disk is removed, but its holder lease is kept while an earlier attach may still complete in Hyper-V; answered notReady", target.Key, me.Name);
            return Error(ErrorCode.NotReady, $"Shared volume {target.Key} is detached from VM {me.Name}, but an earlier attach may still be completing in Hyper-V; retry the detach.");
        }

        switch ((await holders.ReleaseAsync(target.Key, me.Id, cancellationToken).ConfigureAwait(false)).Value)
        {
            case LeaseReleased:
                changeMark.Set();
                logger.LogInformation("Released the holder lease of VM {VmName} ({VmId}) on shared volume {Volume}", me.Name, me.Id, target.Key);
                break;
            case LeaseContended or LeaseCorrupt:
                logger.LogWarning("Detached shared volume {Volume} from VM {VmName} but couldn't release its holder lease now; the reconciler will", target.Key, me.Name);
                break;
        }

        return new VolumeDetachedResponse { Pool = target.Pool.Name, Name = target.Key.Name, WasAttached = mine.Count > 0 };
    }

    // ---- resize ----

    public async Task<AgentResponse> ResizeAsync(ResizeSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (VolumeRequestHandler.NormaliseSize(request.SizeBytes) is not { } size)
        {
            return Error(ErrorCode.InvalidArgument, string.Create(CultureInfo.InvariantCulture,
                $"sizeBytes must be between 1 and {VolumeRequestHandler.MaxSizeBytes} (got {request.SizeBytes}); it is rounded up to a whole MiB."));
        }

        var (target, error) = Resolve(request.Name, kind: null, request.ExpectedStorageId, caller, mutating: true);
        if (target is null)
        {
            return error;
        }

        using var poolLock = await poolLocks.AcquireAsync(target.Pool.Name, cancellationToken).ConfigureAwait(false);
        IDisposable quotaHandle;
        switch ((await poolQuotaLock.AcquireAsync(target.PoolPath, cancellationToken).ConfigureAwait(false)).Value)
        {
            case PoolQuotaLockHeld held:
                quotaHandle = held.Handle;
                break;
            default:
                return Error(ErrorCode.NotReady, $"Pool '{target.Pool.Name}': its quota lock is held by another request or host; retry.");
        }

        using var quota = quotaHandle;
        using var volumeLock = await locks.AcquireAsync(target.Key, cancellationToken).ConfigureAwait(false);
        using var fileLock = await LockFileAsync(target, cancellationToken).ConfigureAwait(false);
        if (fileLock is null)
        {
            return Error(ErrorCode.NotReady, $"Shared volume {target.Key} is busy (another request or host holds its lock); retry.");
        }

        if (fileLock == MissingFolder)
        {
            return NotFound(target);
        }

        SharedVolumeRecord record;
        switch ((await SharedFileStore.ReadRecordAsync(target.RecordPath, target.Key, cancellationToken).ConfigureAwait(false)).Value)
        {
            case SharedRecordFound { Record.IsReady: true } found:
                record = found.Record;
                break;
            case SharedRecordFound:
                return Error(ErrorCode.NotReady, $"Shared volume {target.Key} is still being created; retry.");
            case SharedRecordAbsent:
                return NotFound(target);
            default:
                return Error(ErrorCode.NotReady, $"The record of shared volume {target.Key} can't be read right now; retry.");
        }

        // The caller must be a holder (its own holder lease, live).
        var now = timeProvider.GetUtcNow();
        switch ((await holders.ReadAsync(target.Key, target.VmId, cancellationToken).ConfigureAwait(false)).Value)
        {
            case LeaseFound { Lease: var lease } when !lease.IsExpired(now):
                break;
            case LeaseContended:
                return Error(ErrorCode.NotReady, $"The holder lease of {target.Key} is busy; retry.");
            default:
                return Error(ErrorCode.VolumeInUse, $"Shared volume {target.Key} can only be resized by a VM that has it attached (this VM holds no live holder lease on it).");
        }

        // Never the recorded size here: it can be stale (a resize whose record update was lost), and deciding "grow" from
        // it could ask Hyper-V for a smaller size than the live one. Live size or notReady, as the exclusive resize.
        long current;
        switch ((await disks.GetVhdSetInfoAsync(target.DiskPath, cancellationToken).ConfigureAwait(false)).Value)
        {
            case VirtualDiskInfo info:
                current = info.VirtualSizeBytes;
                break;
            case HyperVError hyperVError:
                LogThrottled(target.VmId, "The live size of shared volume {Volume} can't be read ({Error}); resize answered notReady", target.Key, hyperVError.Message);
                return Error(ErrorCode.NotReady, $"The size of shared volume {target.Key} can't be read from Hyper-V right now; retry.");
            default:
                return Error(ErrorCode.InternalError, "Unexpected size result.");
        }
        if (size < current)
        {
            return Error(ErrorCode.InvalidArgument, $"Shared volume {target.Key} is {current} bytes; volumes can only grow (requested {size}).");
        }

        if (size == current)
        {
            // Idempotent (a lost reply): the record still follows the live size before the reply (NodeStage's size check).
            if (record.SizeBytes < current && (await SharedFileStore.WriteRecordAsync(target.RecordPath, record with { SizeBytes = current }, cancellationToken).ConfigureAwait(false)) is { } raiseError)
            {
                logger.LogError("Could not record the size of shared volume {Volume}: {Error}", target.Key, raiseError);
                return Error(ErrorCode.NotReady, $"The record of shared volume {target.Key} can't be written right now; retry.");
            }

            return SharedVolumeOf(target, current, resized: false);
        }

        if (await CheckLimitsAsync(target, size - current, size, isCreate: false, cancellationToken).ConfigureAwait(false) is { } limitError)
        {
            return limitError;
        }

        // volume.lock isn't held across the Hyper-V job (other nodes' attaches and claims don't wait on it); the pool
        // locks, _quota.lock (one resize per pool across hosts) and this volume's SharedVolumeLocks entry still are, and
        // a delete elsewhere is refused while the caller's holder lease exists.
        fileLock.Dispose();
        switch ((await disks.ResizeVhdSetAsync(target.DiskPath, size, cancellationToken).ConfigureAwait(false)).Value)
        {
            case VirtualDiskResized:
                break;
            case HyperVError hyperVError:
                logger.LogError("Could not resize shared volume {Volume} for VM {VmId}: {Error}", target.Key, target.VmId, hyperVError.Message);
                return VolumeRequestHandler.HyperVFailure($"Hyper-V could not resize shared volume {target.Key}", hyperVError);
        }

        using var relock = await LockFileAsync(target, cancellationToken).ConfigureAwait(false);
        if (relock is null || relock == MissingFolder
            || (await SharedFileStore.ReadRecordAsync(target.RecordPath, target.Key, cancellationToken).ConfigureAwait(false)).Value is not SharedRecordFound { Record: var latest })
        {
            // The set is grown; a retry (idempotent: live size = target) records the size.
            return Error(ErrorCode.NotReady, $"Shared volume {target.Key} was resized, but its record can't be updated right now; retry.");
        }

        record = latest.SizeBytes >= size ? latest : latest with { SizeBytes = size };
        if (record.SizeBytes == latest.SizeBytes)
        {
            logger.LogInformation("Resized shared volume {Volume} from {OldSizeBytes} to {SizeBytes} bytes for VM {VmId}", target.Key, current, size, target.VmId);
            return SharedVolumeOf(target, size, resized: true);
        }

        if ((await SharedFileStore.WriteRecordAsync(target.RecordPath, record, cancellationToken).ConfigureAwait(false)) is { } sizeError)
        {
            logger.LogError("Resized shared volume {Volume}, but could not record its size: {Error}", target.Key, sizeError);
            return Error(ErrorCode.NotReady, $"Shared volume {target.Key} was resized, but its record can't be written right now; retry.");
        }

        logger.LogInformation("Resized shared volume {Volume} from {OldSizeBytes} to {SizeBytes} bytes for VM {VmId}", target.Key, current, size, target.VmId);
        return SharedVolumeOf(target, size, resized: true);
    }

    // ---- delete ----

    public async Task<AgentResponse> DeleteAsync(DeleteSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (target, error) = Resolve(request.Name, kind: null, request.ExpectedStorageId, caller, mutating: true);
        if (target is null)
        {
            return error;
        }

        using var volumeLock = await locks.AcquireAsync(target.Key, cancellationToken).ConfigureAwait(false);
        using var changeMark = locks.MarkChangedOnExit(target.Key);
        var outcome = await SharedVolumeDeleter.DeleteAsync(target.Root, target.Key, async token =>
        {
            if (await FindMachinesAsync(target.VmId, token).ConfigureAwait(false) is not { } machines)
            {
                return new SharedAttachmentCheck(null, "this host's VMs can't be listed");
            }

            var holder = machines.All.FirstOrDefault(vm => SharedDisksOf(vm, target) is not null);
            return new SharedAttachmentCheck(holder is null ? null : $"{holder.Name} ({holder.State})", null);
        }, cancellationToken, VolumeLockTimeout, StatFile).ConfigureAwait(false);

        switch (outcome.Value)
        {
            case SharedDeleted deleted:
                if (deleted.Existed)
                {
                    changeMark.Set();
                    logger.LogInformation("Deleted shared volume {Volume} ({Files}) at the request of VM {VmId}", target.Key, string.Join(", ", deleted.RemovedFiles), target.VmId);
                }

                return new VolumeDeletedResponse { Pool = target.Pool.Name, Name = target.Key.Name, Deleted = true };
            case SharedDeleteHeld held:
                var vms = held.LeaseFiles.Select(f => SharedVolumeFiles.HolderOf(f)?.ToString() ?? f);
                return Error(ErrorCode.VolumeInUse, $"Shared volume {target.Key} has holder leases (VM {string.Join(", ", vms)}); detach it everywhere first.");
            case SharedDeleteAttachedHere attached:
                return Error(ErrorCode.VolumeInUse, $"Shared volume {target.Key} is attached to VM {attached.VmName} on this host; detach it first.");
            case SharedDeleteUnexpected unexpected:
                logger.LogError("Shared volume {Volume} not deleted: its folder {Folder} holds files the agent didn't record: {Files}", target.Key, target.Folder, string.Join(", ", unexpected.Files));
                return Refused(SharedRefusalReason.SharedVolumeUnexpectedFiles,
                    $"Shared volume {target.Key}'s folder holds files the agent didn't record ({string.Join(", ", unexpected.Files.Take(5))}); nothing was deleted. An administrator checks it ('shared show').");
            case SharedDeleteInUse inUse:
                logger.LogWarning("Shared volume {Volume} is open elsewhere; not deleted: {Reason}", target.Key, inUse.Reason);
                return Error(ErrorCode.VolumeInUse, $"Shared volume {target.Key} is in use (its disk is open); detach it everywhere first.");
            case SharedDeleteNotReady notReady:
                LogThrottled(target.VmId, "Shared volume {Volume} can't be deleted right now: {Reason}", target.Key, notReady.Reason);
                return Error(ErrorCode.NotReady, $"Whether shared volume {target.Key} can be deleted can't be told right now; retry.");
            case SharedDeleteFailed failed:
                changeMark.Set();
                logger.LogError("Deleting shared volume {Volume} failed part-way: {Reason}", target.Key, failed.Reason);
                return Error(ErrorCode.NotReady, $"Deleting shared volume {target.Key} didn't finish; retry. The agent log on the Hyper-V host has the details.");
            default:
                return Error(ErrorCode.InternalError, "Unexpected delete result.");
        }
    }

    // ---- read-only ----

    public async Task<AgentResponse> GetSizeAsync(GetSharedVolumeSizeRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (target, error) = Resolve(request.Name, kind: null, request.ExpectedStorageId, caller, mutating: false);
        if (target is null)
        {
            return error;
        }

        // volume.json only: no listing, no Hyper-V call (the OCFS2 driver polls it every 60 s).
        AgentResponse reply = (await SharedFileStore.ReadRecordAsync(target.RecordPath, target.Key, cancellationToken).ConfigureAwait(false)).Value switch
        {
            SharedRecordFound { Record: { IsReady: true } record } => new SharedVolumeSizeResponse { SizeBytes = record.SizeBytes },
            SharedRecordFound => Error(ErrorCode.NotReady, $"Shared volume {target.Key} is still being created; retry."),
            SharedRecordAbsent => NotFound(target),
            _ => Error(ErrorCode.NotReady, $"The record of shared volume {target.Key} can't be read right now; retry."),
        };
        return reply;
    }

    public async Task<AgentResponse> GetAsync(GetSharedVolumeRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (target, error) = Resolve(request.Name, request.Kind, request.ExpectedStorageId, caller, mutating: false);
        if (target is null)
        {
            return error;
        }

        // Placement from a live listing first, as getVolume (V3-001): notFound always means "not attached to the caller".
        if (await FindMachinesAsync(target.VmId, cancellationToken).ConfigureAwait(false) is not { } machines)
        {
            return Error(ErrorCode.NotReady, VolumeRequestHandler.HyperVUnavailableMessage);
        }

        if (machines.Me is not { } me)
        {
            return Error(ErrorCode.NotReady, "The calling VM isn't visible on this host right now (live migration?); retry.");
        }

        var attached = SharedDisksOf(me, target);
        SharedVolumeRecord record;
        switch ((await SharedFileStore.ReadRecordAsync(target.RecordPath, target.Key, cancellationToken).ConfigureAwait(false)).Value)
        {
            case SharedRecordFound found:
                record = found.Record;
                break;
            case SharedRecordAbsent when attached is null:
                return NotFound(target);
            default:
                return Error(ErrorCode.NotReady, $"The record of shared volume {target.Key} can't be read right now; retry.");
        }

        IReadOnlyList<Guid> holderIds;
        switch ((await holders.ListAsync(target.Key, cancellationToken).ConfigureAwait(false)).Value)
        {
            case HolderLeasesListed listed:
                holderIds = [.. listed.Files.Select(f => f.VmId).OfType<Guid>().Distinct()];
                break;
            default:
                return Error(ErrorCode.NotReady, $"The holder leases of shared volume {target.Key} can't be listed right now; retry.");
        }

        return new SharedVolumeInfoResponse
        {
            Pool = target.Pool.Name,
            Name = target.Key.Name,
            SizeBytes = record.SizeBytes,
            Formatted = record.Formatted,
            HolderVmIds = holderIds,
            AttachedToCaller = attached is not null,
            Placement = attached is null ? null : new SharedVolumePlacement(attached.ControllerNumber, attached.ControllerLocation, attached.ControllerVmbusId),
            VirtualDiskId = record.VirtualDiskId,
            FsUuid = record.FsUuid,
        };
    }

    public async Task<AgentResponse> GetNodeStatusAsync(GetSharedNodeStatusRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (target, error) = Resolve(SharedVolumeFiles.HeartbeatName, SharedVolumeKind.O2hb, request.ExpectedStorageId, caller, mutating: false, nameIsKind: true);
        if (target is null)
        {
            return error;
        }

        if (await FindMachinesAsync(target.VmId, cancellationToken).ConfigureAwait(false) is not { } machines)
        {
            return Error(ErrorCode.NotReady, VolumeRequestHandler.HyperVUnavailableMessage);
        }

        if (machines.Me is not { } me)
        {
            return Error(ErrorCode.NotReady, "The calling VM isn't visible on this host right now (live migration?); retry.");
        }

        var critical = (await disks.GetCriticalErrorActionAsync(me.Id, cancellationToken).ConfigureAwait(false)).Value is CriticalErrorActionRead read
            ? read.Action
            : VmCriticalErrorAction.Unknown;
        bool clustered;
        bool? settingsOk = null;
        string? problem = null;
        switch ((await clusterSettings.GetAsync(me.Id, cancellationToken).ConfigureAwait(false)).Value)
        {
            case VmNotClustered:
                clustered = false;
                break;
            case ClusterVmSettingsFound found:
                clustered = true;
                if (ClusterVmSettingsRules.Check(found.Settings).Value is ClusterSettingsRefused refused)
                {
                    settingsOk = false;
                    problem = $"{refused.Setting}: {refused.Message}";
                }
                else
                {
                    settingsOk = true;
                }

                break;
            default:
                return Error(ErrorCode.NotReady, $"VM {me.Name}'s failover cluster settings can't be read right now; retry.");
        }

        var shared = new List<SharedNodeDisk>();
        foreach (var disk in me.Disks)
        {
            // Only the caller's own pool's shared disks; a cross-pool one is the reconciler's Error, never reported here.
            if (SharedVolumeFiles.ParseDisk(target.Root, disk.Path) is not { } parsed || parsed.Key.Pool != target.Pool.Name)
            {
                continue;
            }

            var size = (await SharedFileStore.ReadRecordAsync(SharedVolumeFiles.RecordPath(target.Root, parsed.Key), parsed.Key, cancellationToken).ConfigureAwait(false)).Value is SharedRecordFound found ? found.Record.SizeBytes : 0;
            shared.Add(new SharedNodeDisk
            {
                Name = parsed.Key.IsHeartbeat ? null : parsed.Key.Name,
                Kind = parsed.Key.IsHeartbeat ? SharedVolumeKind.O2hb : null,
                ControllerVmbusId = disk.ControllerVmbusId,
                ControllerLocation = disk.ControllerLocation,
                SizeBytes = size,
            });
        }

        return new SharedNodeStatusResponse
        {
            CriticalErrorAction = critical,
            AutomaticStopAction = me.StopAction switch
            {
                VmAutomaticStopAction.TurnOff => VmStopAction.TurnOff,
                VmAutomaticStopAction.Save => VmStopAction.Save,
                VmAutomaticStopAction.ShutDown => VmStopAction.ShutDown,
                _ => VmStopAction.Unknown,
            },
            Clustered = clustered,
            ClusterSettingsOk = settingsOk,
            ClusterProblem = problem,
            CheckpointCount = me.Checkpoints?.Count ?? 0,
            SharedDisks = shared,
        };
    }

    // ---- cluster record ----

    public async Task<AgentResponse> GetClusterRecordAsync(GetSharedClusterRecordRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (target, error) = Resolve(SharedVolumeFiles.HeartbeatName, SharedVolumeKind.O2hb, request.ExpectedStorageId, caller, mutating: false, nameIsKind: true);
        if (target is null)
        {
            return error;
        }

        // No lock: a read always sees a whole record (writes are temp + move) and never blocks a put.
        AgentResponse reply = (await SharedFileStore.ReadClusterRecordAsync(SharedVolumeFiles.ClusterRecordPath(target.Root, target.Pool.Name), cancellationToken).ConfigureAwait(false)).Value switch
        {
            ClusterRecordFound found => new SharedClusterRecordResponse { Record = found.Record },
            SharedRecordAbsent => new SharedClusterRecordResponse { Record = null },
            _ => Error(ErrorCode.NotReady, "The pool's OCFS2 cluster record can't be read right now; retry."),
        };
        return reply;
    }

    public async Task<AgentResponse> PutClusterRecordAsync(PutSharedClusterRecordRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Record is null)
        {
            return Error(ErrorCode.InvalidArgument, "record is required.");
        }

        var (target, error) = Resolve(SharedVolumeFiles.HeartbeatName, SharedVolumeKind.O2hb, request.ExpectedStorageId, caller, mutating: true, nameIsKind: true);
        if (target is null)
        {
            return error;
        }

        using var volumeLock = await locks.AcquireAsync(target.Key, cancellationToken).ConfigureAwait(false);
        var createdFolder = false;
        switch (StatFile(target.Folder).Value)
        {
            case VolumeFileStatFailed failed:
                return CantTell(target, failed.Reason);
            case VolumeFileNotFound:
                // No folder, so no record: the creating put is judged by the rules first (refused while the opt-in is
                // off, an invalid record, a non-zero generation), and the folder is made only for a put they allow.
                var creating = SharedClusterRecordRules.Check(null, request.Record, request.ExpectedGeneration, target.VmId, Enabled, timeProvider.GetUtcNow(), _ => true);
                if (creating.Value is not ClusterRecordPutAllowed)
                {
                    return PutAnswer(target, creating);
                }

                if (EnsureFolder(target, out createdFolder) is { } folderError)
                {
                    return folderError;
                }

                break;
        }

        var response = await PutInFolderAsync(target, request, cancellationToken).ConfigureAwait(false);
        if (createdFolder && response.Value is not SharedClusterRecordResponse)
        {
            await RemoveFolderIfEmptyAsync(target.Folder).ConfigureAwait(false);
        }

        return response;
    }

    /// <summary>The compare-and-swap under the <c>_o2hb</c> <c>volume.lock</c> (taken and released here).</summary>
    private async Task<AgentResponse> PutInFolderAsync(Target target, PutSharedClusterRecordRequest request, CancellationToken cancellationToken)
    {
        var recordPath = SharedVolumeFiles.ClusterRecordPath(target.Root, target.Pool.Name);
        using var fileLock = await LockFileAsync(target, cancellationToken).ConfigureAwait(false);
        if (fileLock is null || fileLock == MissingFolder)
        {
            return Error(ErrorCode.NotReady, "The pool's OCFS2 cluster record is busy (another request or host holds its lock); retry.");
        }

        SharedClusterRecord? stored;
        switch ((await SharedFileStore.ReadClusterRecordAsync(recordPath, cancellationToken).ConfigureAwait(false)).Value)
        {
            case ClusterRecordFound found:
                stored = found.Record;
                break;
            case SharedRecordAbsent:
                stored = null;
                break;
            default:
                return Error(ErrorCode.NotReady, "The pool's OCFS2 cluster record can't be read right now; retry.");
        }

        // A re-bind needs the old VM to hold no live (or unreadable, unexpired) holder lease on _o2hb: read those first.
        var now = timeProvider.GetUtcNow();
        var holdsHeartbeat = new Dictionary<Guid, bool>();
        foreach (var node in request.Record.Nodes)
        {
            if (stored?.Nodes.FirstOrDefault(n => n.Number == node.Number) is { } old && old.VmId != node.VmId && !holdsHeartbeat.ContainsKey(old.VmId))
            {
                holdsHeartbeat[old.VmId] = (await holders.ReadAsync(target.Key, old.VmId, cancellationToken).ConfigureAwait(false)).Value switch
                {
                    NoLease => false,
                    LeaseFound { Lease: var lease } => !lease.IsExpired(now),
                    LeaseCorrupt corrupt => !corrupt.IsExpired(now),
                    _ => true, // can't tell: refuse the re-bind
                };
            }
        }

        // Setting heartbeatRegionUuid needs the heartbeat volume formatted with that UUID (its volume.json, same folder).
        string? heartbeatFsUuid = null;
        if (request.Record.HeartbeatRegionUuid is not null && stored?.HeartbeatRegionUuid is null
            && (await SharedFileStore.ReadRecordAsync(target.RecordPath, target.Key, cancellationToken).ConfigureAwait(false)).Value is SharedRecordFound { Record: { Formatted: true, FsUuid: { } fsUuid } })
        {
            heartbeatFsUuid = fsUuid;
        }

        var decision = SharedClusterRecordRules.Check(stored, request.Record, request.ExpectedGeneration, target.VmId, Enabled, now,
            oldVm => holdsHeartbeat.GetValueOrDefault(oldVm, true), heartbeatFsUuid);
        if (decision.Value is ClusterRecordPutAllowed allowed)
        {
            if ((await SharedFileStore.WriteAtomicAsync(recordPath, SharedFileStore.Serialize(allowed.Record), cancellationToken).ConfigureAwait(false)) is { } writeError)
            {
                logger.LogError("Could not write the OCFS2 cluster record of pool {Pool}: {Error}", target.Pool.Name, writeError);
                return Error(ErrorCode.NotReady, "The pool's OCFS2 cluster record can't be written right now; retry.");
            }

            logger.LogInformation("OCFS2 cluster record of pool {Pool} now at generation {Generation} (put by VM {VmId}{Rebound})",
                target.Pool.Name, allowed.Record.Generation, target.VmId, allowed.Rebound ? ", a re-bind" : "");
            return new SharedClusterRecordResponse { Record = allowed.Record };
        }

        return PutAnswer(target, decision);
    }

    /// <summary>The reply for a put the rules didn't allow.</summary>
    private AgentResponse PutAnswer(Target target, ClusterRecordPutDecision decision)
    {
        switch (decision.Value)
        {
            case ClusterRecordGenerationConflict conflict:
                return Error(ErrorCode.LeaseConflict, conflict.Message);
            case ClusterRecordFeatureDisabled disabled:
                return Refused(SharedRefusalReason.SharedVolumesUnavailable, disabled.Message);
            case ClusterRecordChangeRefused refused:
                logger.LogWarning("Refused a change to the OCFS2 cluster record of pool {Pool} from VM {VmId}: {Reason}", target.Pool.Name, target.VmId, refused.Message);
                return Refused(SharedRefusalReason.ClusterRecordChangeRefused, $"Cluster record change refused: {refused.Message}");
            default:
                return Error(ErrorCode.InternalError, "Unexpected cluster record result.");
        }
    }

    // ---- shared helpers ----

    /// <summary>
    /// Name (or kind) → <c>expectedStorageId</c> format → cluster settings (mutating only) → caller's pool → root available →
    /// storage ID as expected (before anything is touched) → pool folder ensured. A heartbeat request names no volume.
    /// </summary>
    private (Target? Target, AgentResponse Error) Resolve(string? name, SharedVolumeKind? kind, string? expectedStorageId, CallerContext caller, bool mutating, bool nameIsKind = false)
    {
        string volumeName;
        if (nameIsKind || kind == SharedVolumeKind.O2hb)
        {
            if (!nameIsKind && name is not null)
            {
                return (null, Error(ErrorCode.InvalidArgument, "A heartbeat (kind o2hb) request names no volume."));
            }

            volumeName = SharedVolumeFiles.HeartbeatName;
        }
        else if (SharedVolumeFiles.ValidateName(name) is { } invalid)
        {
            return (null, Error(ErrorCode.InvalidArgument, $"'{name}' is not a valid shared volume name: {invalid}."));
        }
        else
        {
            volumeName = name!;
        }

        if (StorageIdCheck.ValidateFormat(expectedStorageId) is { } badStorageId)
        {
            return (null, badStorageId);
        }

        if (mutating && !clusterConfig.Current.HasConfig)
        {
            return (null, ClusterConfigErrors.Unavailable());
        }

        switch (_callerPools.Resolve(caller, expectedStorageId).Value)
        {
            case CallerPool cp when Path.GetDirectoryName(cp.PoolPath) is { } root:
                return (new Target(cp.VmId, cp.Pool, cp.Source, cp.PoolPath, root, new SharedVolumeKey(cp.Pool.Name, volumeName)), default);
            case ErrorResponse response:
                return (null, response);
            default:
                return (null, Error(ErrorCode.InternalError, "Unexpected request state."));
        }
    }

    /// <summary>Creates <c>_shared</c>, <c>_shared\&lt;pool&gt;</c> and the volume folder with the pool-folder ACL, only while the root is available and its marker exists.</summary>
    /// <param name="createdVolumeFolder">This call created the volume's own folder (the caller removes it again, empty, on a refusal).</param>
    private ErrorResponse? EnsureFolder(Target target, out bool createdVolumeFolder)
    {
        createdVolumeFolder = false;
        if (vhdRoot.RequireAvailable().Value is not VhdRootReady)
        {
            return Error(ErrorCode.VhdRootUnavailable, VhdRootUnavailable.WireMessage);
        }

        try
        {
            foreach (var folder in new[] { SharedVolumeFiles.SharedRoot(target.Root), SharedVolumeFiles.PoolFolder(target.Root, target.Key.Pool), target.Folder })
            {
                switch (StatFile(folder).Value)
                {
                    case VolumeFileFound:
                        continue;
                    case VolumeFileStatFailed failed:
                        return CantTell(target, failed.Reason);
                }

                // The monitor's view can be a poll old: re-check the marker right before creating anything.
                if (!File.Exists(VhdRootMarker.PathFor(target.Root)))
                {
                    logger.LogWarning("Not creating {Folder}: the VHDX root marker is missing", folder);
                    return Error(ErrorCode.VhdRootUnavailable, VhdRootUnavailable.WireMessage);
                }

                folderCreator.Create(folder);
                createdVolumeFolder = folder == target.Folder;
                logger.LogInformation("Created shared volume folder {Folder}", folder);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not create the folder of shared volume {Volume}: {Error}", target.Key, ex.Message);
            return Error(ErrorCode.VhdRootUnavailable, VhdRootUnavailable.WireMessage);
        }
    }

    /// <summary>A placeholder for "the folder is missing" from <see cref="LockFileAsync"/> (disposing it does nothing).</summary>
    private static readonly IDisposable MissingFolder = new NoLock();

    /// <summary><c>volume.lock</c>: the handle, <see cref="MissingFolder"/>, or null when busy.</summary>
    private async Task<IDisposable?> LockFileAsync(Target target, CancellationToken cancellationToken)
    {
        switch ((await SharedFileStore.LockAsync(target.Folder, cancellationToken, VolumeLockTimeout).ConfigureAwait(false)).Value)
        {
            case SharedLockHeld held:
                return held.Handle;
            case SharedLockFolderMissing:
                return MissingFolder;
            case SharedLockBusy busy:
                LogThrottled(target.VmId, "volume.lock of shared volume {Volume} is busy: {Reason}", target.Key, busy.Reason);
                return null;
            default:
                return null;
        }
    }

    private sealed class NoLock : IDisposable
    {
        public void Dispose()
        {
        }
    }

    /// <summary>The caller's VM (null when it isn't on this host) and every VM here, from the shared guard's listing; null when the listing fails.</summary>
    private async Task<(VirtualMachine? Me, IReadOnlyList<VirtualMachine> All)?> FindMachinesAsync(Guid vmId, CancellationToken cancellationToken)
    {
        switch ((await listing.Host.GetVirtualMachinesAsync(cancellationToken).ConfigureAwait(false)).Value)
        {
            case VirtualMachineList list:
                return (list.Machines.FirstOrDefault(vm => vm.Id == vmId), list.Machines);
            case HyperVError hyperVError:
                LogThrottled(vmId, "Could not list VMs for a shared volume request from VM {VmId}: {Error}", vmId, hyperVError.Message);
                return null;
            default:
                return null;
        }
    }

    /// <summary>The disk of <paramref name="target"/> attached to <paramref name="vm"/> (its <c>.vhds</c>, or the member if Hyper-V reports that), or null.</summary>
    private static AttachedVirtualDisk? SharedDisksOf(VirtualMachine vm, Target target) =>
        vm.Disks.FirstOrDefault(d => SharedVolumeFiles.ParseDisk(target.Root, d.Path)?.Key == target.Key);

    /// <summary>Releases the lease this attach took, unless an attach of the volume to this VM may still complete (<see cref="PendingSharedAttaches"/>).</summary>
    private async Task ReleaseIfTakenAsync(Target target, VirtualMachine me, bool weTookLease, long endSnapshot, CancellationToken cancellationToken)
    {
        if (!weTookLease)
        {
            return;
        }

        if (pendingAttaches?.MayReleaseSince(target.Key, me.Id, endSnapshot) == false)
        {
            logger.LogInformation("Kept the holder lease of VM {VmName} on shared volume {Volume}: an earlier attach may still complete in Hyper-V; the reconciler releases it later", me.Name, target.Key);
            return;
        }

        await holders.ReleaseAsync(target.Key, me.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// D8: <c>Suspended</c>, <c>MaxVolumeGB</c>, <c>MaxVolumes</c> and <c>QuotaGB</c> against exclusive usage (the existing
    /// <see cref="PoolCapacity"/>, read-only) plus shared usage (<see cref="SharedPoolUsage"/>), then the CSV space beyond
    /// the reserve. Call under the pool locks. Null = allowed.
    /// </summary>
    private async Task<ErrorResponse?> CheckLimitsAsync(Target target, long additionalBytes, long newSizeBytes, bool isCreate, CancellationToken cancellationToken)
    {
        PoolInfo pool;
        switch (livePools.Describe(target.Root, target.Pool.Name, target.Source).Value)
        {
            case PoolInfo fresh:
                pool = fresh;
                break;
            case PoolNoLongerAvailable gone:
                return Error(ErrorCode.NotReady, $"Pool '{target.Pool.Name}' was just changed in the cluster settings ({gone.Reason}); this VM is reassigned shortly. Retry.");
            default:
                return Error(ErrorCode.InternalError, "Unexpected pool settings result.");
        }

        if (pool.Suspended)
        {
            logger.LogDebug("Refused to {Action} shared volume {Volume}: pool {Pool} is suspended", isCreate ? "create" : "grow", target.Key, target.Pool.Name);
            return Error(ErrorCode.PoolSuspended,
                $"Pool '{target.Pool.Name}' is suspended by an administrator: volumes can't be created or grown in it until it is resumed. Attach, detach and delete still work.");
        }

        if (pool.MaxVolumeGB is { } maxGB && newSizeBytes > maxGB * PoolQuota.BytesPerGB)
        {
            return Error(ErrorCode.QuotaExceeded, string.Create(CultureInfo.InvariantCulture,
                $"Pool '{target.Pool.Name}' allows volumes of at most {maxGB * PoolQuota.BytesPerGB} bytes ({maxGB} GiB, its per-volume cap); requested {newSizeBytes}."));
        }

        var needUsage = pool.QuotaGB is not null || (isCreate && pool.MaxVolumes is not null);
        SharedUsageNow shared = new(0, 0);
        if (needUsage)
        {
            switch ((await SharedPoolUsage.MeasureAsync(target.Root, target.Pool.Name, cancellationToken).ConfigureAwait(false)).Value)
            {
                case SharedUsageNow now:
                    shared = now;
                    break;
                case SharedUsageUnknown unknown:
                    logger.LogWarning("Shared usage of pool {Pool} is unknown: {Reason}", target.Pool.Name, unknown.Reason);
                    return Error(ErrorCode.NotReady, $"Pool '{target.Pool.Name}' shared volume usage can't be read right now; retry later.");
            }
        }

        if (isCreate && pool.MaxVolumes is { } maxVolumes)
        {
            switch (PoolCapacity.CountVolumes(target.PoolPath))
            {
                case null:
                    return Error(ErrorCode.NotReady, $"Pool '{target.Pool.Name}' volumes can't be counted right now; retry later.");
                case { } count when count + shared.VolumeCount >= maxVolumes:
                    return Error(ErrorCode.QuotaExceeded, string.Create(CultureInfo.InvariantCulture,
                        $"Pool '{target.Pool.Name}' already has {count + shared.VolumeCount} volumes, its limit of {maxVolumes}."));
            }
        }

        CsvSpace space;
        switch (capacity.MeasureSpace(target.PoolPath).Value)
        {
            case CsvSpace measured:
                space = measured;
                break;
            default:
                return Error(ErrorCode.NotReady, $"The free space of pool '{target.Pool.Name}' can't be read; retry later. The agent log on the Hyper-V host has the reason.");
        }

        long? quotaBytes = pool.QuotaGB * PoolQuota.BytesPerGB;
        var used = shared.VirtualBytes;
        if (quotaBytes is not null)
        {
            switch ((await capacity.MeasureUsageAsync(target.PoolPath, cancellationToken).ConfigureAwait(false)).Value)
            {
                case PoolUsageNow exclusive:
                    used += exclusive.VirtualBytes;
                    break;
                case PoolUsageUnknown:
                    return Error(ErrorCode.NotReady, $"Pool '{target.Pool.Name}' usage is unknown (a disk's virtual size can't be read); retry later.");
            }
        }

        return SpaceError(target, PoolCapacity.Check(space, quotaBytes, used, additionalBytes));
    }

    /// <summary>The heartbeat volume counts against no limit, only the CSV reserve.</summary>
    private Task<ErrorResponse?> CheckSpaceOnlyAsync(Target target, long size) =>
        Task.FromResult(capacity.MeasureSpace(target.PoolPath).Value is CsvSpace space
            ? SpaceError(target, PoolCapacity.Check(space, quotaBytes: null, 0, size))
            : Error(ErrorCode.NotReady, $"The free space of pool '{target.Pool.Name}' can't be read; retry later. The agent log on the Hyper-V host has the reason."));

    private ErrorResponse? SpaceError(Target target, SpaceCheckResult check) => check.Value switch
    {
        QuotaExceeded exceeded => Error(ErrorCode.QuotaExceeded, string.Create(CultureInfo.InvariantCulture,
            $"Pool '{target.Pool.Name}' quota exceeded: requested {exceeded.RequestedBytes} bytes, {exceeded.RemainingBytes} remaining of {exceeded.QuotaBytes}.")),
        InsufficientSpace insufficient => Error(ErrorCode.InsufficientSpace, string.Create(CultureInfo.InvariantCulture,
            $"No space for {insufficient.RequestedBytes} bytes: {insufficient.AvailableBytes} bytes available on the volume beyond the {capacityOptions.CurrentValue.ReservePercent}% reserve.")),
        _ => null,
    };

    /// <summary>A Warning at most once a minute per VM <b>and per message kind</b> (the template is the kind), so one noisy condition never hides another.</summary>
    private void LogThrottled(Guid vmId, string template, params object?[] args)
    {
        if (_logs.GetOrAdd(template, _ => new VmLogThrottle(timeProvider)).ShouldLog(vmId, out _))
        {
#pragma warning disable CA2254 // Template is a constant at every call site.
            logger.LogWarning(template, args);
#pragma warning restore CA2254
        }
    }

    private static SharedVolumeResponse SharedVolumeOf(Target target, long size, bool? created = null, bool? resized = null) => new()
    {
        Pool = target.Pool.Name,
        Name = target.Key.Name,
        SizeBytes = size,
        Created = created,
        Resized = resized,
    };

    private static ErrorResponse NotFound(Target target) =>
        Error(ErrorCode.NotFound, $"Shared volume {target.Key} doesn't exist in pool '{target.Pool.Name}'.");

    private static SharedRefusedResponse Refused(SharedRefusalReason reason, string message) => new() { Reason = reason, Message = message };

    private static ErrorResponse Error(ErrorCode code, string message) => new() { Code = code, Message = message };
}
