using System.Globalization;
using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Handlers;

/// <summary>
/// createVolume / attachVolume / detachVolume / resizeVolume. Every operation acts only for the caller VM (from the
/// socket), only inside the caller's pool folder, only while the VHDX root is available, and under the volume's
/// <see cref="VolumeLocks"/> lock for its whole duration. All operations are idempotent. Nothing here deletes a VHDX.
/// </summary>
public sealed class VolumeRequestHandler(
    IVhdRootState vhdRoot,
    IVolumeInventory inventory,
    PoolFolders poolFolders,
    IHyperVHost hyperV,
    ILeaseStore leases,
    VolumeLocks volumeLocks,
    PoolLocks poolLocks,
    PoolQuotaLock poolQuotaLock,
    LivePoolSettings livePools,
    VmLocks vmLocks,
    PoolCapacity capacity,
    IOptionsMonitor<CapacityOptions> capacityOptions,
    IClusterConfigState clusterConfig,
    TimeProvider timeProvider,
    ILogger<VolumeRequestHandler> logger,
    LeaseHoldState? holdState = null)
{
    public const long BytesPerMiB = 1024L * 1024L;

    /// <summary>Hyper-V's smallest VHDX.</summary>
    public const long MinSizeBytes = 3 * BytesPerMiB;

    /// <summary>VHDX maximum (64 TiB).</summary>
    public const long MaxSizeBytes = 64L * 1024 * 1024 * BytesPerMiB;

    /// <summary>What a VM is told when this host's VMs can't be listed (Hyper-V failing or not answering): retry.</summary>
    public const string HyperVUnavailableMessage =
        "Hyper-V on this host isn't answering right now, so the volume can't be attached or detached here; retry. The agent keeps holding the leases it has; see the agent log.";

    private sealed record Target(Guid VmId, PoolInfo Pool, PoolSource Source, string PoolPath, VolumeKey Key, string DiskPath);

    private union Resolved(Target, ErrorResponse);

    private sealed record HostMachines(VirtualMachine Me, IReadOnlyList<VirtualMachine> All);

    private union MachineLookup(HostMachines, ErrorResponse);

    private union QuotaLockResult(IDisposable, ErrorResponse);

    private readonly CallerPools _callerPools = new(inventory, vhdRoot, poolFolders);
    private readonly CheckpointInspector _checkpoints = new(hyperV);
    private readonly VmLogThrottle _statFailureLog = new(timeProvider);
    private readonly VmLogThrottle _leaseLog = new(timeProvider);
    private readonly VmLogThrottle _leaseFileLog = new(timeProvider);
    private readonly VmLogThrottle _hyperVLog = new(timeProvider);
    private readonly VmLogThrottle _slotLog = new(timeProvider);

    /// <summary>Stats a volume file (found / confirmed not found / can't tell). Tests replace it to inject failures.</summary>
    internal Func<string, VolumeFileStat> StatFile { get; init; } = VolumeFiles.Stat;

    public async Task<AgentResponse> CreateAsync(CreateVolumeRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (NormaliseSize(request.SizeBytes) is not { } size)
        {
            return SizeOutOfRange(request.SizeBytes);
        }

        var resolved = Resolve(request.Name, request.ExpectedStorageId, caller);
        if (resolved.Value is not Target target)
        {
            return ErrorOf(resolved);
        }

        using var volumeLock = await volumeLocks.AcquireAsync(target.Key, cancellationToken).ConfigureAwait(false);
        using var poolLock = await poolLocks.AcquireAsync(target.Pool.Name, cancellationToken).ConfigureAwait(false);

        // Hold the cross-host pool lock from the existence check to the end of the create, so the usage and space
        // checked are still true when the file appears.
        var quotaLock = await LockQuotaAsync(target, cancellationToken).ConfigureAwait(false);
        if (quotaLock.Value is ErrorResponse busy)
        {
            return busy;
        }

        using var quotaHandle = quotaLock.Value as IDisposable;

        var stat = StatDisk(target, "create");
        if (stat.Value is VolumeFileStatFailed)
        {
            return CantTell(target);
        }

        if (stat.Value is VolumeFileFound)
        {
            // Idempotent retry, or a name clash. An unreadable existing file is reported, never replaced or deleted.
            switch ((await hyperV.GetVirtualDiskSizeAsync(target.DiskPath, cancellationToken).ConfigureAwait(false)).Value)
            {
                case VirtualDiskSize existing when existing.VirtualSizeBytes == size:
                    return VolumeOf(target, size, created: false);
                case VirtualDiskSize existing:
                    return Error(ErrorCode.AlreadyExists,
                        $"Volume {target.Key} already exists with size {existing.VirtualSizeBytes} bytes (requested {size}).");
                case HyperVError error:
                    logger.LogError("Volume {Volume} exists but its size can't be read: {Error}", target.Key, error.Message);
                    return HyperVFailure($"Volume {target.Key} exists but its size can't be read", error);
            }
        }

        if (await CheckLimitsAsync(target, size, size, isCreate: true, cancellationToken).ConfigureAwait(false) is { } limitError)
        {
            return limitError;
        }

        switch ((await hyperV.CreateVirtualDiskAsync(target.DiskPath, size, cancellationToken).ConfigureAwait(false)).Value)
        {
            case VirtualDiskCreated:
                logger.LogInformation("Created volume {Volume} ({SizeBytes} bytes) for VM {VmId}", target.Key, size, caller.VmId);
                return VolumeOf(target, size, created: true);
            case HyperVError { TimedOut: true } timedOut:
                // A stuck VMMS: the provisioner retries every few seconds and the hold-only Error already says why, so
                // at most one line a minute per VM.
                if (_hyperVLog.ShouldLog(caller.VmId, out var suppressedCreates))
                {
                    logger.LogWarning("Could not create volume {Volume} for VM {VmId}: {Error}. {Suppressed} similar warning(s) were not logged.",
                        target.Key, caller.VmId, timedOut.Message, suppressedCreates);
                }

                return HyperVFailure($"Hyper-V could not create volume {target.Key}", timedOut);
            case HyperVError error:
                logger.LogError("Could not create volume {Volume} for VM {VmId}: {Error}", target.Key, caller.VmId, error.Message);
                return HyperVFailure($"Hyper-V could not create volume {target.Key}", error);
            default:
                return Error(ErrorCode.InternalError, "Unexpected result creating the volume.");
        }
    }

    public async Task<AgentResponse> AttachAsync(AttachVolumeRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var resolved = Resolve(request.Name, request.ExpectedStorageId, caller);
        if (resolved.Value is not Target target)
        {
            return ErrorOf(resolved);
        }

        using var volumeLock = await volumeLocks.AcquireAsync(target.Key, cancellationToken).ConfigureAwait(false);
        using var changeMark = volumeLocks.MarkChangedOnExit(target.Key);
        var lookup = await FindMachinesAsync(caller, cancellationToken).ConfigureAwait(false);
        if (lookup.Value is not HostMachines { Me: var me, All: var machines })
        {
            return ErrorOf(lookup);
        }

        // The checkpoint gates come first, as documented (vmHasCheckpoints also on an idempotent re-attach). Both are
        // retryable, so neither tells the caller the disk isn't attached to it.
        // A chained volume's .vhdx is a stale parent: attaching it anywhere would lose (or corrupt) the checkpoint's data.
        if (await RefuseIfChainedAsync(target, machines, "attach", cancellationToken).ConfigureAwait(false) is { } chained)
        {
            return chained;
        }

        // A checkpoint taken (or applied) later would chain the disk; refuse while the VM has any, retry once merged.
        if (me.Checkpoints is { Count: > 0 } checkpoints)
        {
            logger.LogWarning("Refused to attach volume {Volume} to VM {VmName} ({VmId}): the VM has {Count} checkpoint(s)", target.Key, me.Name, me.Id, checkpoints.Count);
            return new VmHasCheckpoints(me.Name, checkpoints.Count).ToProtocolError();
        }

        // V3-001: "attached to the caller" is decided next, from the fresh listing, before the file probe and the lease,
        // so notFound, volumeInUse and noFreeSlot always mean the volume isn't attached to the caller.
        if (me.Disks.FirstOrDefault(d => VolumeFiles.PathsEqual(d.Path, target.DiskPath)) is { } existing)
        {
            return await AlreadyAttachedAsync(target, me, existing, changeMark, cancellationToken).ConfigureAwait(false);
        }

        switch (StatDisk(target, "attach").Value)
        {
            case VolumeFileNotFound:
                return NotFound(target);
            case VolumeFileStatFailed:
                return CantTell(target);
        }

        var otherHolder = machines.FirstOrDefault(vm => vm.Id != me.Id && vm.Disks.Any(d => VolumeFiles.PathsEqual(d.Path, target.DiskPath)));
        if (otherHolder is { IsOff: false })
        {
            return Error(ErrorCode.VolumeInUse, $"Volume {target.Key} is attached to VM {otherHolder.Name} on this host.");
        }

        if (otherHolder is not null)
        {
            return Error(ErrorCode.NotReady,
                $"Volume {target.Key} is still attached to VM {otherHolder.Name}, which is off; the agent detaches it within one reconcile cycle. Retry.");
        }

        bool weTookLease;
        switch ((await leases.TryAcquireAsync(target.Key, me.Id, me.Name, cancellationToken).ConfigureAwait(false)).Value)
        {
            case LeaseAcquired acquired:
                weTookLease = acquired.Kind != AcquireKind.AlreadyOwned;
                changeMark.Set();
                // Renewed by the hold ticker until a cycle holds it itself (it may be kept even if the attach times out).
                holdState?.AddRequestHold(new HeldVolumeLease(target.Key, me.Id, me.Name));
                break;
            case LeaseHeldByOther held:
                return Error(ErrorCode.VolumeInUse, $"Volume {target.Key} is {HeldBy(held.Lease)}.");
            case LeaseCorrupt corrupt:
                return Error(ErrorCode.VolumeInUse, $"Volume {target.Key} has an unreadable lease, treated as held until {corrupt.HeldUntilUtc:o}.");
            case LeaseContended contended:
                return LeaseBusy(target, contended.Reason);
            case LeaseRootUnavailable unavailable:
                return LeaseRootDown(target, unavailable.Reason);
            default:
                return Error(ErrorCode.InternalError, "Unexpected lease result.");
        }

        DiskAttachResult result;
        using (await vmLocks.AcquireAsync(me.Id, cancellationToken).ConfigureAwait(false))
        {
            result = await hyperV.AttachDiskAsync(me.Id, target.DiskPath, cancellationToken).ConfigureAwait(false);
        }

        switch (result.Value)
        {
            case AttachedVirtualDisk disk:
                logger.LogInformation("Attached volume {Volume} to VM {VmName} ({VmId}) at SCSI {Controller}:{Location}",
                    target.Key, me.Name, me.Id, disk.ControllerNumber, disk.ControllerLocation);
                return await ReadBackAttachedAsync(target, me, caller, cancellationToken).ConfigureAwait(false);

            case NoFreeScsiSlot noSlot:
                if (_slotLog.ShouldLog(me.Id, out var suppressedSlots))
                {
                    logger.LogWarning("Could not attach volume {Volume} to VM {VmName} ({VmId}): no free SCSI location ({Controllers} controller(s), {Attached} device(s) attached); detach a disk or add a SCSI controller. {Suppressed} similar warning(s) were not logged.",
                        target.Key, me.Name, me.Id, noSlot.ControllerCount, noSlot.AttachedCount, suppressedSlots);
                }

                await ReleaseIfTakenAsync(target, me, weTookLease, cancellationToken).ConfigureAwait(false);
                return Error(ErrorCode.NoFreeSlot,
                    $"VM {me.Name} has no free SCSI location: {noSlot.ControllerCount} controller(s), {noSlot.AttachedCount} device(s) attached. The agent never adds controllers; detach a disk or add a SCSI controller to the VM.");

            case HyperVError { TimedOut: true } timedOut:
                // S3: Hyper-V may still complete the attach, so the lease stays; the next good cycle releases it if the
                // disk isn't attached by then (a lease of a VM here that doesn't have the disk).
                logger.LogError("Attaching volume {Volume} to VM {VmName} ({VmId}) timed out; keeping its lease: {Error}", target.Key, me.Name, me.Id, timedOut.Message);
                return HyperVFailure($"Hyper-V could not attach volume {target.Key} to VM {me.Name}", timedOut);

            case HyperVError error:
                logger.LogError("Could not attach volume {Volume} to VM {VmName} ({VmId}): {Error}", target.Key, me.Name, me.Id, error.Message);
                await ReleaseIfTakenAsync(target, me, weTookLease, cancellationToken).ConfigureAwait(false);
                return HyperVFailure($"Hyper-V could not attach volume {target.Key} to VM {me.Name}", error);

            default:
                return Error(ErrorCode.InternalError, "Unexpected result attaching the volume.");
        }
    }

    public async Task<AgentResponse> DetachAsync(DetachVolumeRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var resolved = Resolve(request.Name, request.ExpectedStorageId, caller);
        if (resolved.Value is not Target target)
        {
            return ErrorOf(resolved);
        }

        using var volumeLock = await volumeLocks.AcquireAsync(target.Key, cancellationToken).ConfigureAwait(false);
        using var changeMark = volumeLocks.MarkChangedOnExit(target.Key);
        var lookup = await FindMachinesAsync(caller, cancellationToken).ConfigureAwait(false);
        if (lookup.Value is not HostMachines { Me: var me })
        {
            return ErrorOf(lookup);
        }

        // Through a checkpoint chain the caller has an .avhdx: removing it would lose the data in it. Never; and keep the lease.
        if (await RefuseIfChainedAsync(target, [me], "detach", cancellationToken).ConfigureAwait(false) is { } chained)
        {
            return chained;
        }

        // Only ever the caller's own attachments; another VM's are never touched.
        var mine = me.Disks.Where(d => VolumeFiles.PathsEqual(d.Path, target.DiskPath)).ToList();
        foreach (var disk in mine)
        {
            changeMark.Set();
            if ((await hyperV.RemoveDiskAsync(me.Id, disk, cancellationToken).ConfigureAwait(false)).Value is HyperVError error)
            {
                // Never release on a failure (or a timeout: the removal may still complete): the next good cycle sorts it out.
                logger.LogError("Could not detach volume {Volume} from VM {VmName} ({VmId}): {Error}", target.Key, me.Name, me.Id, error.Message);
                return HyperVFailure($"Hyper-V could not detach volume {target.Key} from VM {me.Name}", error);
            }

            logger.LogInformation("Detached volume {Volume} from VM {VmName} ({VmId}) at SCSI {Controller}:{Location}",
                target.Key, me.Name, me.Id, disk.ControllerNumber, disk.ControllerLocation);
        }

        // Release our own lease (even if the disk was already gone). Anyone else's is left alone.
        switch ((await leases.ReleaseAsync(target.Key, me.Id, cancellationToken).ConfigureAwait(false)).Value)
        {
            case LeaseReleased:
                changeMark.Set();
                logger.LogInformation("Released the lease on volume {Volume} for VM {VmName} ({VmId})", target.Key, me.Name, me.Id);
                break;
            case LeaseContended or LeaseRootUnavailable:
                // The disk is detached; the reconciler releases the lease of a VM that no longer has the disk.
                logger.LogWarning("Detached volume {Volume} but couldn't release its lease now; the reconciler will", target.Key);
                break;
        }

        return new VolumeDetachedResponse { Pool = target.Pool.Name, Name = target.Key.Name, WasAttached = mine.Count > 0 };
    }

    public async Task<AgentResponse> ResizeAsync(ResizeVolumeRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (NormaliseSize(request.SizeBytes) is not { } size)
        {
            return SizeOutOfRange(request.SizeBytes);
        }

        var resolved = Resolve(request.Name, request.ExpectedStorageId, caller);
        if (resolved.Value is not Target target)
        {
            return ErrorOf(resolved);
        }

        using var volumeLock = await volumeLocks.AcquireAsync(target.Key, cancellationToken).ConfigureAwait(false);
        switch (StatDisk(target, "resize").Value)
        {
            case VolumeFileNotFound:
                return NotFound(target);
            case VolumeFileStatFailed:
                return CantTell(target);
        }

        var lookup = await FindMachinesAsync(caller, cancellationToken).ConfigureAwait(false);
        if (lookup.Value is not HostMachines { All: var machines })
        {
            return ErrorOf(lookup);
        }

        // Growing a parent under a checkpoint breaks the chain. Checked first: the chained VM holds the lease, but the
        // reason that matters is the chain.
        if (await RefuseIfChainedAsync(target, machines, "resize", cancellationToken).ConfigureAwait(false) is { } chained)
        {
            return chained;
        }

        // Only while free or the caller's: never touch a disk another VM (here or on another host) has.
        var now = timeProvider.GetUtcNow();
        switch ((await leases.ReadAsync(target.Key, cancellationToken).ConfigureAwait(false)).Value)
        {
            case LeaseFound { Lease: var lease } when !lease.IsOwnedBy(caller.VmId) && !lease.IsExpired(now):
                return Error(ErrorCode.VolumeInUse, $"Volume {target.Key} is {HeldBy(lease, withExpiry: false)}.");
            case LeaseCorrupt corrupt when !corrupt.IsExpired(now):
                return Error(ErrorCode.VolumeInUse, $"Volume {target.Key} has an unreadable lease, treated as held until {corrupt.HeldUntilUtc:o}.");
            case LeaseContended contended:
                return LeaseBusy(target, contended.Reason);
            case LeaseRootUnavailable unavailable:
                return LeaseRootDown(target, unavailable.Reason);
        }

        if (machines.FirstOrDefault(vm => vm.Id != caller.VmId && !vm.IsOff
                && vm.Disks.Any(d => VolumeFiles.PathsEqual(d.Path, target.DiskPath))) is { } holder)
        {
            return Error(ErrorCode.VolumeInUse, $"Volume {target.Key} is attached to VM {holder.Name} on this host.");
        }

        VirtualDiskSize current;
        switch ((await hyperV.GetVirtualDiskSizeAsync(target.DiskPath, cancellationToken).ConfigureAwait(false)).Value)
        {
            case VirtualDiskSize read:
                current = read;
                break;
            case HyperVError error:
                logger.LogError("The size of volume {Volume} can't be read: {Error}", target.Key, error.Message);
                return HyperVFailure($"The size of volume {target.Key} can't be read", error);
            default:
                return Error(ErrorCode.HyperVError, $"The size of volume {target.Key} can't be read.");
        }

        if (size == current.VirtualSizeBytes)
        {
            return VolumeOf(target, size, resized: false);
        }

        if (size < current.VirtualSizeBytes)
        {
            return Error(ErrorCode.InvalidArgument,
                $"Volume {target.Key} is {current.VirtualSizeBytes} bytes; volumes can only grow (requested {size}).");
        }

        using var poolLock = await poolLocks.AcquireAsync(target.Pool.Name, cancellationToken).ConfigureAwait(false);
        var quotaLock = await LockQuotaAsync(target, cancellationToken).ConfigureAwait(false);
        if (quotaLock.Value is ErrorResponse busy)
        {
            return busy;
        }

        using var quotaHandle = quotaLock.Value as IDisposable;
        if (await CheckLimitsAsync(target, size - current.VirtualSizeBytes, size, isCreate: false, cancellationToken).ConfigureAwait(false) is { } limitError)
        {
            return limitError;
        }

        switch ((await hyperV.ResizeVirtualDiskAsync(target.DiskPath, size, cancellationToken).ConfigureAwait(false)).Value)
        {
            case VirtualDiskResized:
                logger.LogInformation("Resized volume {Volume} from {OldSizeBytes} to {SizeBytes} bytes for VM {VmId}",
                    target.Key, current.VirtualSizeBytes, size, caller.VmId);
                return VolumeOf(target, size, resized: true);
            case HyperVError error:
                logger.LogError("Could not resize volume {Volume} for VM {VmId}: {Error}", target.Key, caller.VmId, error.Message);
                return HyperVFailure($"Hyper-V could not resize volume {target.Key}", error);
            default:
                return Error(ErrorCode.InternalError, "Unexpected result resizing the volume.");
        }
    }

    /// <summary>
    /// The one place a VHDX is ever deleted. Only the caller's pool, only by name, only when nothing holds it: no live
    /// (or unreadable, unexpired) lease, including the caller's own (detach first), and no VM on this host has it
    /// attached, whatever its state. An expired lease counts as gone and is removed with the disk.
    /// </summary>
    public async Task<AgentResponse> DeleteAsync(DeleteVolumeRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var resolved = Resolve(request.Name, request.ExpectedStorageId, caller);
        if (resolved.Value is not Target target)
        {
            return ErrorOf(resolved);
        }

        using var volumeLock = await volumeLocks.AcquireAsync(target.Key, cancellationToken).ConfigureAwait(false);
        using var changeMark = volumeLocks.MarkChangedOnExit(target.Key);
        // Only a confirmed "not found" is deleted:false: the CSI takes it as success and Kubernetes forgets the PV, so a
        // transient stat failure answered that way would orphan the VHDX (V3-001).
        switch (StatDisk(target, "delete").Value)
        {
            case VolumeFileNotFound:
                return new VolumeDeletedResponse { Pool = target.Pool.Name, Name = target.Key.Name, Deleted = false };
            case VolumeFileStatFailed:
                return CantTell(target);
        }

        var lookup = await FindMachinesAsync(caller, cancellationToken).ConfigureAwait(false);
        if (lookup.Value is not HostMachines { All: var machines })
        {
            return ErrorOf(lookup);
        }

        // A checkpoint file descending from it (attached or not) would be left without its parent. Checked first: it's
        // the reason that needs a human, even when a chained VM also holds the lease.
        if (await RefuseIfChainedAsync(target, machines, "delete", cancellationToken).ConfigureAwait(false) is { } chained)
        {
            return chained;
        }

        var now = timeProvider.GetUtcNow();
        switch ((await leases.ReadAsync(target.Key, cancellationToken).ConfigureAwait(false)).Value)
        {
            case LeaseFound { Lease: var lease } when !lease.IsExpired(now):
                return Error(ErrorCode.VolumeInUse, $"Volume {target.Key} is {HeldBy(lease)}; detach it first.");
            case LeaseCorrupt corrupt when !corrupt.IsExpired(now):
                return Error(ErrorCode.VolumeInUse, $"Volume {target.Key} has an unreadable lease, treated as held until {corrupt.HeldUntilUtc:o}.");
            case LeaseContended contended:
                return LeaseBusy(target, contended.Reason);
            case LeaseRootUnavailable unavailable:
                return LeaseRootDown(target, unavailable.Reason);
        }

        // Any VM here, even one that's off: its configuration still points at the file.
        if (machines.FirstOrDefault(vm => vm.Disks.Any(d => VolumeFiles.PathsEqual(d.Path, target.DiskPath))) is { } holder)
        {
            return Error(ErrorCode.VolumeInUse, $"Volume {target.Key} is attached to VM {holder.Name} ({holder.State}) on this host; detach it first.");
        }

        changeMark.Set();
        try
        {
            File.Delete(target.DiskPath);
        }
        catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020))
        {
            // Open somewhere we couldn't see (another host). Hyper-V's lock is only the last safety net; report it.
            logger.LogWarning("Volume {Volume} is open elsewhere; not deleted", target.Key);
            return Error(ErrorCode.VolumeInUse, $"Volume {target.Key} is in use (the file is open); detach it first.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError("Could not delete volume {Volume}: {Error}", target.Key, ex.Message);
            return Error(ErrorCode.InternalError, $"Deleting volume {target.Key} failed ({ex.GetType().Name}); the agent log on the Hyper-V host has the details.");
        }

        logger.LogInformation("Deleted volume {Volume} ({Path}) at the request of VM {VmId}", target.Key, target.DiskPath, caller.VmId);

        // Only an expired lease can be left at this point; Guid.Empty removes nothing else.
        await leases.ReleaseAsync(target.Key, Guid.Empty, cancellationToken).ConfigureAwait(false);
        return new VolumeDeletedResponse { Pool = target.Pool.Name, Name = target.Key.Name, Deleted = true };
    }

    /// <summary>Requested size rounded up to a whole MiB (at least <see cref="MinSizeBytes"/>), or null if out of range.</summary>
    public static long? NormaliseSize(long requested)
    {
        if (requested is < 1 or > MaxSizeBytes)
        {
            return null;
        }

        var rounded = (requested + BytesPerMiB - 1) / BytesPerMiB * BytesPerMiB;
        return Math.Max(rounded, MinSizeBytes);
    }

    /// <summary>
    /// Name (and <c>expectedStorageId</c>'s format), cluster settings present, caller's pool, root available, storage ID
    /// as expected (<c>storageIdMismatch</c> before anything is touched), pool folder present. The pool comes from the
    /// caller's VM ID only. Every request here mutates something, so all are refused without cluster settings.
    /// </summary>
    private Resolved Resolve(string? name, string? expectedStorageId, CallerContext caller)
    {
        if (VolumeNames.Validate(name).Value is InvalidVolumeName invalid)
        {
            return Error(ErrorCode.InvalidArgument, $"'{name}' is not a valid volume name: {invalid.Reason}.");
        }

        if (StorageIdCheck.ValidateFormat(expectedStorageId) is { } badStorageId)
        {
            return badStorageId;
        }

        if (!clusterConfig.Current.HasConfig)
        {
            return ClusterConfigErrors.Unavailable();
        }

        return _callerPools.Resolve(caller, expectedStorageId).Value switch
        {
            CallerPool cp => new Target(cp.VmId, cp.Pool, cp.Source, cp.PoolPath, new VolumeKey(cp.Pool.Name, name!),
                Path.Combine(cp.PoolPath, VolumeFiles.DiskFileName(name!))),
            ErrorResponse error => error,
            _ => Error(ErrorCode.InternalError, "Unexpected request state."),
        };
    }

    /// <summary>
    /// The cross-host <see cref="PoolQuotaLock"/>, for every pool (quota or not: the CSV space check needs it too).
    /// Returns the handle to dispose or a <c>notReady</c> error when another host holds it.
    /// </summary>
    private async Task<QuotaLockResult> LockQuotaAsync(Target target, CancellationToken cancellationToken) =>
        (await poolQuotaLock.AcquireAsync(target.PoolPath, cancellationToken).ConfigureAwait(false)).Value switch
        {
            PoolQuotaLockHeld held => new QuotaLockResult(held.Handle),
            PoolQuotaLockBusy busy => QuotaLockBusy(target, busy.Reason),
            _ => Error(ErrorCode.InternalError, "Unexpected quota lock result."),
        };

    /// <summary>
    /// The pool's limits, read fresh from cluster.json (<see cref="LivePoolSettings"/>: a <c>pool set</c> made under this
    /// same lock applies now, on every host), in order: suspended (<c>poolSuspended</c>), the per-volume cap on the new
    /// size, the volume count (create only), then quota and space (<see cref="CheckSpaceAsync"/>). Call under the pool
    /// locks. Null = allowed.
    /// </summary>
    private async Task<ErrorResponse?> CheckLimitsAsync(Target target, long additionalBytes, long newSizeBytes, bool isCreate, CancellationToken cancellationToken)
    {
        PoolInfo pool;
        switch (livePools.Describe(Path.GetDirectoryName(target.PoolPath) ?? target.PoolPath, target.Pool.Name, target.Source).Value)
        {
            case PoolInfo fresh:
                pool = fresh;
                break;
            case PoolNoLongerAvailable gone:
                // Pool names are fine on the wire (the caller's own pool); the reason names only it.
                return Error(ErrorCode.NotReady, $"Pool '{target.Pool.Name}' was just changed in the cluster settings ({gone.Reason}); this VM is reassigned shortly. Retry.");
            default:
                return Error(ErrorCode.InternalError, "Unexpected pool settings result.");
        }

        if (pool.Suspended)
        {
            // Debug: a provisioner retries a refused create, and a suspension can last hours.
            logger.LogDebug("Refused to {Action} volume {Volume} for VM {VmId}: pool {Pool} is suspended",
                isCreate ? "create" : "grow", target.Key, target.VmId, target.Pool.Name);
            return Error(ErrorCode.PoolSuspended,
                $"Pool '{target.Pool.Name}' is suspended by an administrator: volumes can't be created or grown in it until it is resumed. Attach, detach and delete still work.");
        }

        if (pool.MaxVolumeGB is { } maxGB && newSizeBytes > maxGB * PoolQuota.BytesPerGB)
        {
            return Error(ErrorCode.QuotaExceeded, string.Create(CultureInfo.InvariantCulture,
                $"Pool '{target.Pool.Name}' allows volumes of at most {maxGB * PoolQuota.BytesPerGB} bytes ({maxGB} GiB, its per-volume cap); requested {newSizeBytes}."));
        }

        if (isCreate && pool.MaxVolumes is { } maxVolumes)
        {
            switch (PoolCapacity.CountVolumes(target.PoolPath))
            {
                case null:
                    logger.LogWarning("The volumes of pool {Pool} can't be counted ({Path}); create answered notReady", target.Pool.Name, target.PoolPath);
                    return Error(ErrorCode.NotReady, $"Pool '{target.Pool.Name}' volumes can't be counted right now; retry later.");
                case { } count when count >= maxVolumes:
                    return Error(ErrorCode.QuotaExceeded, string.Create(CultureInfo.InvariantCulture,
                        $"Pool '{target.Pool.Name}' already has {count} volumes, its limit of {maxVolumes}."));
            }
        }

        return await CheckSpaceAsync(target, pool, additionalBytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Quota (against the pool's live usage: every valid VHDX in the folder now, not the last snapshot) and CSV space
    /// beyond the reserve. Call under the pool locks. Null = allowed.
    /// </summary>
    private async Task<ErrorResponse?> CheckSpaceAsync(Target target, PoolInfo pool, long additionalBytes, CancellationToken cancellationToken)
    {
        CsvSpace space;
        switch (capacity.MeasureSpace(target.PoolPath).Value)
        {
            case CsvSpace measured:
                space = measured;
                break;
            case DiskSpaceUnavailable unavailable:
                logger.LogError("Free space of pool {Pool} can't be read: {Reason}", target.Pool.Name, unavailable.Reason);
                return Error(ErrorCode.NotReady, $"The free space of pool '{target.Pool.Name}' can't be read; retry later. The agent log on the Hyper-V host has the reason.");
            default:
                return Error(ErrorCode.InternalError, "Unexpected disk space result.");
        }

        long? quotaBytes = pool.QuotaGB * PoolQuota.BytesPerGB;
        long used = 0;
        if (quotaBytes is not null)
        {
            switch ((await capacity.MeasureUsageAsync(target.PoolPath, cancellationToken).ConfigureAwait(false)).Value)
            {
                case PoolUsageNow now:
                    used = now.VirtualBytes;
                    break;
                case PoolUsageUnknown unknown:
                    logger.LogWarning("Usage of pool {Pool} is unknown: {Reason}", target.Pool.Name, unknown.Reason);
                    return Error(ErrorCode.NotReady, $"Pool '{target.Pool.Name}' usage is unknown (a disk's virtual size can't be read); retry later.");
            }
        }

        switch (PoolCapacity.Check(space, quotaBytes, used, additionalBytes).Value)
        {
            case QuotaExceeded exceeded:
                return Error(ErrorCode.QuotaExceeded, string.Create(CultureInfo.InvariantCulture,
                    $"Pool '{target.Pool.Name}' quota exceeded: requested {exceeded.RequestedBytes} bytes, {exceeded.RemainingBytes} remaining of {exceeded.QuotaBytes}."));
            case InsufficientSpace insufficient:
                logger.LogWarning("Refused {Bytes} bytes in pool {Pool}: the CSV has no space beyond the {Percent}% reserve", additionalBytes, target.Pool.Name, capacityOptions.CurrentValue.ReservePercent);
                return Error(ErrorCode.InsufficientSpace, string.Create(CultureInfo.InvariantCulture,
                    $"No space for {insufficient.RequestedBytes} bytes: {insufficient.AvailableBytes} bytes available on the volume beyond the {capacityOptions.CurrentValue.ReservePercent}% reserve."));
            default:
                return null;
        }
    }

    /// <summary>
    /// <c>inCheckpointChain</c> when the volume is chained: through a disk attached to one of <paramref name="machines"/>,
    /// or, for every action but detach, a checkpoint file beside it. Detach looks only at the caller's own disks.
    /// </summary>
    private async Task<ErrorResponse?> RefuseIfChainedAsync(Target target, IReadOnlyList<VirtualMachine> machines, string action, CancellationToken cancellationToken)
    {
        var root = Path.GetDirectoryName(target.PoolPath) ?? target.PoolPath;
        Guid? onlyVm = action == "detach" ? target.VmId : null;
        if ((await _checkpoints.CheckAsync(root, target.Key, machines, cancellationToken, onlyVm).ConfigureAwait(false)).Value is not InCheckpointChain chained)
        {
            return null;
        }

        logger.LogWarning("Refused to {Action} volume {Volume} for VM {VmId}: it is in a checkpoint chain ({Chain})",
            action, target.Key, target.VmId, string.Join(" -> ", chained.ChainPaths));
        return chained.ToProtocolError();
    }

    /// <summary>This host's VMs right now (not the last snapshot), and the caller among them.</summary>
    private async Task<MachineLookup> FindMachinesAsync(CallerContext caller, CancellationToken cancellationToken)
    {
        switch ((await hyperV.GetVirtualMachinesAsync(cancellationToken).ConfigureAwait(false)).Value)
        {
            case VirtualMachineList list when list.Machines.FirstOrDefault(vm => vm.Id == caller.VmId) is { } me:
                return new HostMachines(me, list.Machines);
            case VirtualMachineList:
                return Error(ErrorCode.NotReady, "The calling VM isn't visible on this host right now (live migration?); retry.");
            case HyperVError error:
                // Retryable (plan 06 B): a failing or stuck VMMS clears by itself or is restarted; the leases are held meanwhile.
                if (_hyperVLog.ShouldLog(caller.VmId, out var suppressedListings))
                {
                    logger.LogWarning("Could not list VMs for a request from VM {VmId}: {Error}. {Suppressed} similar warning(s) were not logged.",
                        caller.VmId, error.Message, suppressedListings);
                }

                return Error(ErrorCode.NotReady, HyperVUnavailableMessage);
            default:
                return Error(ErrorCode.InternalError, "Unexpected VM query result.");
        }
    }

    /// <summary>
    /// Already attached to the caller (V3-001): success from the fresh listing whatever the file probe would say, with
    /// the caller's lease ensured where possible. A lease held by another VM, or corrupt and unexpired, is
    /// <c>leaseConflict</c> (split brain or corruption: never <c>volumeInUse</c>, which would read as "not attached to
    /// you"). A lease that can't be written now (busy, root unavailable) doesn't fail it: the reconciler renews the lease
    /// of a disk attached to a running VM.
    /// </summary>
    private async Task<AgentResponse> AlreadyAttachedAsync(Target target, VirtualMachine me, AttachedVirtualDisk disk, VolumeChangeMark changeMark, CancellationToken cancellationToken)
    {
        switch ((await leases.TryAcquireAsync(target.Key, me.Id, me.Name, cancellationToken).ConfigureAwait(false)).Value)
        {
            case LeaseAcquired acquired:
                if (acquired.Kind != AcquireKind.AlreadyOwned)
                {
                    changeMark.Set();
                }

                holdState?.AddRequestHold(new HeldVolumeLease(target.Key, me.Id, me.Name));
                break;
            case LeaseHeldByOther held:
                LogLeaseProblem(target, me, $"its lease is held by VM {held.Lease.OwnerVmName} on host {held.Lease.HostName}", "answered leaseConflict");
                return Error(ErrorCode.LeaseConflict,
                    $"Volume {target.Key} is attached to VM {me.Name}, but its lease is held by {Holder(held.Lease)}.");
            case LeaseCorrupt corrupt:
                LogLeaseProblem(target, me, $"its lease is unreadable ({corrupt.Reason})", "answered leaseConflict");
                return Error(ErrorCode.LeaseConflict,
                    $"Volume {target.Key} is attached to VM {me.Name}, but its lease is unreadable, treated as held until {corrupt.HeldUntilUtc:o}.");
            case LeaseContended contended:
                LogLeaseProblem(target, me, $"its lease file is busy ({contended.Reason})", "reported attached; the reconciler renews the lease");
                break;
            case LeaseRootUnavailable unavailable:
                LogLeaseProblem(target, me, $"its lease can't be written ({unavailable.Reason})", "reported attached; the reconciler renews the lease");
                break;
        }

        // Already there: the listing above is fresh from Hyper-V, so report from it.
        return await AttachedAsync(target, me, disk, alreadyAttached: true, cancellationToken).ConfigureAwait(false);
    }

    private void LogLeaseProblem(Target target, VirtualMachine me, string problem, string outcome)
    {
        if (_leaseLog.ShouldLog(me.Id, out var suppressed))
        {
            logger.LogWarning("Volume {Volume} is attached to VM {VmName} ({VmId}), but {Problem}; {Outcome}. {Suppressed} similar warning(s) were not logged.",
                target.Key, me.Name, me.Id, problem, outcome, suppressed);
        }
    }

    /// <summary>Stats the volume's disk file; a stat that fails is logged (throttled per VM: a pod can repeat it).</summary>
    private VolumeFileStat StatDisk(Target target, string action)
    {
        var stat = StatFile(target.DiskPath);
        if (stat.Value is VolumeFileStatFailed failed && _statFailureLog.ShouldLog(target.VmId, out var suppressed))
        {
            logger.LogWarning("Can't tell whether volume {Volume} exists ({Reason}); {Action} answered notReady. {Suppressed} similar warning(s) were not logged.",
                target.Key, failed.Reason, action, suppressed);
        }

        return stat;
    }

    /// <summary>The stat's reason (it can quote the path) is logged by <see cref="StatDisk"/>; the VM gets a generic message.</summary>
    private static ErrorResponse CantTell(Target target) =>
        Error(ErrorCode.NotReady, $"Whether volume {target.Key} exists can't be told right now (file system error); retry.");

    /// <summary>
    /// A Hyper-V failure as a VM sees it: <paramref name="what"/> (names the volume, never a path) and the WMI code; the
    /// caller logs <see cref="HyperVError.Message"/>, which can quote paths and Hyper-V's own text.
    /// </summary>
    internal static ErrorResponse HyperVFailure(string what, HyperVError error) =>
        error.TimedOut
            ? Error(ErrorCode.NotReady, $"{what}: Hyper-V on this host didn't answer in time; retry. The agent log on the Hyper-V host has the details.")
            : Error(ErrorCode.HyperVError, error.WmiCode is { } code
            ? $"{what} (WMI: {code}). The agent log on the Hyper-V host has the details."
            : $"{what}. The agent log on the Hyper-V host has the details.");

    /// <summary>
    /// Who holds a lease, for a <c>volumeInUse</c>/<c>leaseConflict</c> message: "leased to VM X on host Y until T", or
    /// for a pinned lease "held by VM X on host Y while it is saved" (never the far-future sentinel).
    /// </summary>
    internal static string HeldBy(Lease lease, bool withExpiry = true) => $"leased to {Holder(lease, withExpiry)}";

    /// <summary>"VM X on host Y until T", or "VM X on host Y while that VM is saved (…)" for a pinned lease.</summary>
    internal static string Holder(Lease lease, bool withExpiry = true) => lease.IsPinned
        ? lease.PinnedReason == PinReasons.HostShutdownSave
            ? $"VM {lease.OwnerVmName} on host {lease.HostName}, pinned for that host's shutdown (no expiry; freed when the VM is running again on a live host, or turned off)"
            : $"VM {lease.OwnerVmName} on host {lease.HostName} while that VM is saved (no expiry; resume or turn off the VM to free it, or, if the VM no longer exists, an administrator releases the lease on the host)"
        : withExpiry
            ? $"VM {lease.OwnerVmName} on host {lease.HostName} until {lease.ExpiresUtc:o}"
            : $"VM {lease.OwnerVmName} on host {lease.HostName}";

    private ErrorResponse LeaseBusy(Target target, string reason)
    {
        if (_leaseFileLog.ShouldLog(target.VmId, out var suppressed))
        {
            logger.LogWarning("The lease file of volume {Volume} is busy ({Reason}); answered notReady. {Suppressed} similar warning(s) were not logged.",
                target.Key, reason, suppressed);
        }

        return Error(ErrorCode.NotReady, $"The lease file of {target.Key} is busy; retry.");
    }

    private ErrorResponse LeaseRootDown(Target target, string reason)
    {
        if (_leaseFileLog.ShouldLog(target.VmId, out var suppressed))
        {
            logger.LogWarning("The lease of volume {Volume} can't be read or written ({Reason}); answered vhdRootUnavailable. {Suppressed} similar warning(s) were not logged.",
                target.Key, reason, suppressed);
        }

        return Error(ErrorCode.VhdRootUnavailable, VhdRootUnavailable.WireMessage);
    }

    private ErrorResponse QuotaLockBusy(Target target, string reason)
    {
        if (_leaseFileLog.ShouldLog(target.VmId, out var suppressed))
        {
            logger.LogWarning("Pool {Pool}: {Reason}; answered notReady. {Suppressed} similar warning(s) were not logged.", target.Pool.Name, reason, suppressed);
        }

        return Error(ErrorCode.NotReady, $"Pool '{target.Pool.Name}': its quota lock is held by another request or host; retry.");
    }

    /// <summary>
    /// After a successful attach: list the VMs again and take the disk's placement from that listing (the same code
    /// path as the inventory), never from the attach call. The disk stays attached and the lease held whatever happens.
    /// </summary>
    private async Task<AgentResponse> ReadBackAttachedAsync(Target target, VirtualMachine me, CallerContext caller, CancellationToken cancellationToken)
    {
        var lookup = await FindMachinesAsync(caller, cancellationToken).ConfigureAwait(false);
        if (lookup.Value is not HostMachines { Me: var now })
        {
            var error = ErrorOf(lookup);
            return error with { Message = $"Volume {target.Key} was attached, but reading it back failed: {error.Message} The disk stays attached; retry the attach." };
        }

        if (now.Disks.FirstOrDefault(d => VolumeFiles.PathsEqual(d.Path, target.DiskPath)) is not { } disk)
        {
            logger.LogError("Attached volume {Volume} to VM {VmName} ({VmId}), but Hyper-V doesn't list it on the VM afterwards", target.Key, me.Name, me.Id);
            return Error(ErrorCode.HyperVError, $"Volume {target.Key} was attached, but Hyper-V doesn't list it on the VM afterwards; retry the attach.");
        }

        return await AttachedAsync(target, me, disk, alreadyAttached: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The attach response from a disk as Hyper-V lists it. Without a controller VMBus ID or a virtual size the guest
    /// can't identify the disk safely, so that's an error (the disk stays attached and the lease held), never success.
    /// </summary>
    private async Task<AgentResponse> AttachedAsync(Target target, VirtualMachine me, AttachedVirtualDisk disk, bool alreadyAttached, CancellationToken cancellationToken)
    {
        if (disk.ControllerVmbusId is not { } vmbusId)
        {
            logger.LogError(
                "Volume {Volume} is attached to VM {VmName} ({VmId}) at SCSI {Controller}:{Location}, but that controller's VMBus ID couldn't be read; reporting controllerUnresolved",
                target.Key, me.Name, me.Id, disk.ControllerNumber, disk.ControllerLocation);
            return Error(ErrorCode.ControllerUnresolved, string.Create(CultureInfo.InvariantCulture,
                $"Volume {target.Key} is attached at SCSI {disk.ControllerNumber}:{disk.ControllerLocation}, but the controller's VMBus ID (VirtualSystemIdentifiers) couldn't be read, so the guest can't identify the disk safely. The disk stays attached; retry the attach or detach it."));
        }

        // Size and virtual disk ID in one read (the guest checks both before formatting or mounting).
        var read = await hyperV.GetVirtualDiskInfoAsync(target.DiskPath, cancellationToken).ConfigureAwait(false);
        if (read.Value is not VirtualDiskInfo info)
        {
            var problem = read.Value as HyperVError;
            logger.LogError("Volume {Volume} is attached to VM {VmName} ({VmId}), but its virtual size couldn't be read: {Error}",
                target.Key, me.Name, me.Id, problem?.Message ?? "no result");
            if (problem is { TimedOut: true })
            {
                return Error(ErrorCode.NotReady, $"Volume {target.Key} is attached, but Hyper-V on this host didn't answer in time reading its size. The disk stays attached; retry the attach.");
            }

            var code = problem?.WmiCode is { } wmi ? $" (WMI: {wmi})" : "";
            return Error(ErrorCode.HyperVError, $"Volume {target.Key} is attached, but its virtual size couldn't be read{code}. The disk stays attached; retry the attach.");
        }

        return new VolumeAttachedResponse
        {
            Pool = target.Pool.Name,
            Name = target.Key.Name,
            ControllerNumber = disk.ControllerNumber,
            ControllerLocation = disk.ControllerLocation,
            ControllerVmbusId = vmbusId,
            VirtualSizeBytes = info.VirtualSizeBytes,
            AlreadyAttached = alreadyAttached,
            VirtualDiskId = info.VirtualDiskId,
        };
    }

    private async Task ReleaseIfTakenAsync(Target target, VirtualMachine me, bool weTookLease, CancellationToken cancellationToken)
    {
        if (weTookLease)
        {
            await leases.ReleaseAsync(target.Key, me.Id, cancellationToken).ConfigureAwait(false);
        }
    }

    private static VolumeResponse VolumeOf(Target target, long size, bool? created = null, bool? resized = null) => new()
    {
        Pool = target.Pool.Name,
        Name = target.Key.Name,
        SizeBytes = size,
        Created = created,
        Resized = resized,
    };

    private static ErrorResponse NotFound(Target target) =>
        Error(ErrorCode.NotFound, $"Volume {target.Key} doesn't exist in pool '{target.Pool.Name}'.");

    private static ErrorResponse SizeOutOfRange(long requested) =>
        Error(ErrorCode.InvalidArgument, string.Create(CultureInfo.InvariantCulture,
            $"sizeBytes must be between 1 and {MaxSizeBytes} (got {requested}); it is rounded up to a whole MiB, at least {MinSizeBytes}."));

    private static ErrorResponse ErrorOf(Resolved resolved) =>
        resolved.Value as ErrorResponse ?? Error(ErrorCode.InternalError, "Unexpected request state.");

    private static ErrorResponse ErrorOf(MachineLookup lookup) =>
        lookup.Value as ErrorResponse ?? Error(ErrorCode.InternalError, "Unexpected request state.");

    private static ErrorResponse Error(ErrorCode code, string message) => new() { Code = code, Message = message };
}
