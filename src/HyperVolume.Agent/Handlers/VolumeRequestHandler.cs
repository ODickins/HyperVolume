using System.Globalization;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;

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
    VmLocks vmLocks,
    VirtualDiskSizeCache sizes,
    TimeProvider timeProvider,
    ILogger<VolumeRequestHandler> logger)
{
    public const long BytesPerMiB = 1024L * 1024L;

    /// <summary>Hyper-V's smallest VHDX.</summary>
    public const long MinSizeBytes = 3 * BytesPerMiB;

    /// <summary>VHDX maximum (64 TiB).</summary>
    public const long MaxSizeBytes = 64L * 1024 * 1024 * BytesPerMiB;

    private sealed record Target(Guid VmId, PoolInfo Pool, string PoolPath, VolumeKey Key, string DiskPath);

    private union Resolved(Target, ErrorResponse);

    private sealed record HostMachines(VirtualMachine Me, IReadOnlyList<VirtualMachine> All);

    private union MachineLookup(HostMachines, ErrorResponse);

    private sealed record NoQuotaLock;

    private union QuotaLockResult(IDisposable, NoQuotaLock, ErrorResponse);

    public async Task<AgentResponse> CreateAsync(CreateVolumeRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (NormaliseSize(request.SizeBytes) is not { } size)
        {
            return SizeOutOfRange(request.SizeBytes);
        }

        var resolved = Resolve(request.Name, caller);
        if (resolved.Value is not Target target)
        {
            return ErrorOf(resolved);
        }

        using var volumeLock = await volumeLocks.AcquireAsync(target.Key, cancellationToken).ConfigureAwait(false);
        using var poolLock = await poolLocks.AcquireAsync(target.Pool.Name, cancellationToken).ConfigureAwait(false);

        // Quota pools: hold the cross-host lock from the existence check to the end of the create.
        var quotaLock = await LockQuotaAsync(target, cancellationToken).ConfigureAwait(false);
        if (quotaLock.Value is ErrorResponse busy)
        {
            return busy;
        }

        using var quotaHandle = quotaLock.Value as IDisposable;

        if (File.Exists(target.DiskPath))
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
                    return Error(ErrorCode.HyperVError, $"Volume {target.Key} exists but its size can't be read: {error.Message}");
            }
        }

        if (await CheckQuotaAsync(target, size, cancellationToken).ConfigureAwait(false) is { } quotaError)
        {
            return quotaError;
        }

        switch ((await hyperV.CreateVirtualDiskAsync(target.DiskPath, size, cancellationToken).ConfigureAwait(false)).Value)
        {
            case VirtualDiskCreated:
                logger.LogInformation("Created volume {Volume} ({SizeBytes} bytes) for VM {VmId}", target.Key, size, caller.VmId);
                return VolumeOf(target, size, created: true);
            case HyperVError error:
                logger.LogError("Could not create volume {Volume} for VM {VmId}: {Error}", target.Key, caller.VmId, error.Message);
                return Error(ErrorCode.HyperVError, error.Message);
            default:
                return Error(ErrorCode.InternalError, "Unexpected result creating the volume.");
        }
    }

    public async Task<AgentResponse> AttachAsync(AttachVolumeRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var resolved = Resolve(request.Name, caller);
        if (resolved.Value is not Target target)
        {
            return ErrorOf(resolved);
        }

        using var volumeLock = await volumeLocks.AcquireAsync(target.Key, cancellationToken).ConfigureAwait(false);
        using var changeMark = volumeLocks.MarkChangedOnExit(target.Key);
        if (!File.Exists(target.DiskPath))
        {
            return NotFound(target);
        }

        var lookup = await FindMachinesAsync(caller, cancellationToken).ConfigureAwait(false);
        if (lookup.Value is not HostMachines { Me: var me, All: var machines })
        {
            return ErrorOf(lookup);
        }

        var existing = me.Disks.FirstOrDefault(d => VolumeFiles.PathsEqual(d.Path, target.DiskPath));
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
                break;
            case LeaseHeldByOther held:
                return Error(ErrorCode.VolumeInUse,
                    $"Volume {target.Key} is leased to VM {held.Lease.OwnerVmName} on host {held.Lease.HostName} until {held.Lease.ExpiresUtc:o}.");
            case LeaseCorrupt corrupt:
                return Error(ErrorCode.VolumeInUse, $"Volume {target.Key} has an unreadable lease, treated as held until {corrupt.HeldUntilUtc:o}.");
            case LeaseContended contended:
                return Error(ErrorCode.NotReady, $"The lease file of {target.Key} is busy ({contended.Reason}); retry.");
            case LeaseRootUnavailable unavailable:
                return Error(ErrorCode.VhdRootUnavailable, unavailable.Reason);
            default:
                return Error(ErrorCode.InternalError, "Unexpected lease result.");
        }

        if (existing is not null)
        {
            // Already there: the listing above is fresh from Hyper-V, so report from it.
            return await AttachedAsync(target, me, existing, alreadyAttached: true, cancellationToken).ConfigureAwait(false);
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
                await ReleaseIfTakenAsync(target, me, weTookLease, cancellationToken).ConfigureAwait(false);
                return Error(ErrorCode.NoFreeSlot,
                    $"VM {me.Name} has no free SCSI location on its {noSlot.ControllerCount} controller(s); add a SCSI controller or detach a disk.");

            case HyperVError error:
                logger.LogError("Could not attach volume {Volume} to VM {VmName} ({VmId}): {Error}", target.Key, me.Name, me.Id, error.Message);
                await ReleaseIfTakenAsync(target, me, weTookLease, cancellationToken).ConfigureAwait(false);
                return Error(ErrorCode.HyperVError, error.Message);

            default:
                return Error(ErrorCode.InternalError, "Unexpected result attaching the volume.");
        }
    }

    public async Task<AgentResponse> DetachAsync(DetachVolumeRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var resolved = Resolve(request.Name, caller);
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

        // Only ever the caller's own attachments; another VM's are never touched.
        var mine = me.Disks.Where(d => VolumeFiles.PathsEqual(d.Path, target.DiskPath)).ToList();
        foreach (var disk in mine)
        {
            if ((await hyperV.RemoveDiskAsync(me.Id, disk, cancellationToken).ConfigureAwait(false)).Value is HyperVError error)
            {
                logger.LogError("Could not detach volume {Volume} from VM {VmName} ({VmId}): {Error}", target.Key, me.Name, me.Id, error.Message);
                return Error(ErrorCode.HyperVError, error.Message);
            }

            logger.LogInformation("Detached volume {Volume} from VM {VmName} ({VmId}) at SCSI {Controller}:{Location}",
                target.Key, me.Name, me.Id, disk.ControllerNumber, disk.ControllerLocation);
        }

        // Release our own lease (even if the disk was already gone). Anyone else's is left alone.
        switch ((await leases.ReleaseAsync(target.Key, me.Id, cancellationToken).ConfigureAwait(false)).Value)
        {
            case LeaseReleased:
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

        var resolved = Resolve(request.Name, caller);
        if (resolved.Value is not Target target)
        {
            return ErrorOf(resolved);
        }

        using var volumeLock = await volumeLocks.AcquireAsync(target.Key, cancellationToken).ConfigureAwait(false);
        if (!File.Exists(target.DiskPath))
        {
            return NotFound(target);
        }

        // Only while free or the caller's: never touch a disk another VM (here or on another host) has.
        var now = timeProvider.GetUtcNow();
        switch ((await leases.ReadAsync(target.Key, cancellationToken).ConfigureAwait(false)).Value)
        {
            case LeaseFound { Lease: var lease } when !lease.IsOwnedBy(caller.VmId) && !lease.IsExpired(now):
                return Error(ErrorCode.VolumeInUse, $"Volume {target.Key} is leased to VM {lease.OwnerVmName} on host {lease.HostName}.");
            case LeaseCorrupt corrupt when !corrupt.IsExpired(now):
                return Error(ErrorCode.VolumeInUse, $"Volume {target.Key} has an unreadable lease, treated as held until {corrupt.HeldUntilUtc:o}.");
            case LeaseContended contended:
                return Error(ErrorCode.NotReady, $"The lease file of {target.Key} is busy ({contended.Reason}); retry.");
            case LeaseRootUnavailable unavailable:
                return Error(ErrorCode.VhdRootUnavailable, unavailable.Reason);
        }

        var lookup = await FindMachinesAsync(caller, cancellationToken).ConfigureAwait(false);
        if (lookup.Value is not HostMachines { All: var machines })
        {
            return ErrorOf(lookup);
        }

        if (machines.FirstOrDefault(vm => vm.Id != caller.VmId && !vm.IsOff
                && vm.Disks.Any(d => VolumeFiles.PathsEqual(d.Path, target.DiskPath))) is { } holder)
        {
            return Error(ErrorCode.VolumeInUse, $"Volume {target.Key} is attached to VM {holder.Name} on this host.");
        }

        if ((await hyperV.GetVirtualDiskSizeAsync(target.DiskPath, cancellationToken).ConfigureAwait(false)).Value is not VirtualDiskSize current)
        {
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
        if (await CheckQuotaAsync(target, size - current.VirtualSizeBytes, cancellationToken).ConfigureAwait(false) is { } quotaError)
        {
            return quotaError;
        }

        switch ((await hyperV.ResizeVirtualDiskAsync(target.DiskPath, size, cancellationToken).ConfigureAwait(false)).Value)
        {
            case VirtualDiskResized:
                logger.LogInformation("Resized volume {Volume} from {OldSizeBytes} to {SizeBytes} bytes for VM {VmId}",
                    target.Key, current.VirtualSizeBytes, size, caller.VmId);
                return VolumeOf(target, size, resized: true);
            case HyperVError error:
                logger.LogError("Could not resize volume {Volume} for VM {VmId}: {Error}", target.Key, caller.VmId, error.Message);
                return Error(ErrorCode.HyperVError, error.Message);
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
        var resolved = Resolve(request.Name, caller);
        if (resolved.Value is not Target target)
        {
            return ErrorOf(resolved);
        }

        using var volumeLock = await volumeLocks.AcquireAsync(target.Key, cancellationToken).ConfigureAwait(false);
        using var changeMark = volumeLocks.MarkChangedOnExit(target.Key);
        if (!File.Exists(target.DiskPath))
        {
            return new VolumeDeletedResponse { Pool = target.Pool.Name, Name = target.Key.Name, Deleted = false };
        }

        var now = timeProvider.GetUtcNow();
        switch ((await leases.ReadAsync(target.Key, cancellationToken).ConfigureAwait(false)).Value)
        {
            case LeaseFound { Lease: var lease } when !lease.IsExpired(now):
                return Error(ErrorCode.VolumeInUse,
                    $"Volume {target.Key} is leased to VM {lease.OwnerVmName} on host {lease.HostName} until {lease.ExpiresUtc:o}; detach it first.");
            case LeaseCorrupt corrupt when !corrupt.IsExpired(now):
                return Error(ErrorCode.VolumeInUse, $"Volume {target.Key} has an unreadable lease, treated as held until {corrupt.HeldUntilUtc:o}.");
            case LeaseContended contended:
                return Error(ErrorCode.NotReady, $"The lease file of {target.Key} is busy ({contended.Reason}); retry.");
            case LeaseRootUnavailable unavailable:
                return Error(ErrorCode.VhdRootUnavailable, unavailable.Reason);
        }

        var lookup = await FindMachinesAsync(caller, cancellationToken).ConfigureAwait(false);
        if (lookup.Value is not HostMachines { All: var machines })
        {
            return ErrorOf(lookup);
        }

        // Any VM here, even one that's off: its configuration still points at the file.
        if (machines.FirstOrDefault(vm => vm.Disks.Any(d => VolumeFiles.PathsEqual(d.Path, target.DiskPath))) is { } holder)
        {
            return Error(ErrorCode.VolumeInUse, $"Volume {target.Key} is attached to VM {holder.Name} ({holder.State}) on this host; detach it first.");
        }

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
            return Error(ErrorCode.InternalError, $"Deleting volume {target.Key} failed: {ex.Message}");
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

    /// <summary>Name, caller's pool, root available, pool folder present. The pool comes from the caller's VM ID only.</summary>
    private Resolved Resolve(string? name, CallerContext caller)
    {
        if (VolumeNames.Validate(name).Value is InvalidVolumeName invalid)
        {
            return Error(ErrorCode.InvalidArgument, $"'{name}' is not a valid volume name: {invalid.Reason}.");
        }

        var vm = inventory.Current?.Vms.GetValueOrDefault(caller.VmId);
        PoolInfo pool;
        switch (vm?.Assignment.Value)
        {
            case null:
                return Error(ErrorCode.NotReady, "The agent's inventory doesn't include this VM yet; retry shortly.");
            case PoolRefused refused:
                return Error(ErrorCode.PoolRefused, refused.Message);
            case PoolAssigned assigned:
                pool = assigned.Pool;
                break;
            default:
                return Error(ErrorCode.InternalError, "Unexpected pool assignment.");
        }

        if (vhdRoot.RequireAvailable().Value is VhdRootUnavailable unavailable)
        {
            return unavailable.ToProtocolError().ToResponse();
        }

        switch (poolFolders.Ensure(pool).Value)
        {
            case PoolFolderReady ready:
                var key = new VolumeKey(pool.Name, name!);
                return new Target(caller.VmId, pool, ready.Path, key, Path.Combine(ready.Path, VolumeFiles.DiskFileName(key.Name)));
            case PoolFolderUnavailable folderUnavailable:
                return Error(ErrorCode.VhdRootUnavailable, folderUnavailable.Reason);
            default:
                return Error(ErrorCode.InternalError, "Unexpected pool folder result.");
        }
    }

    /// <summary>
    /// The cross-host <see cref="PoolQuotaLock"/> for pools with a quota (no quota: nothing to protect, no lock, no I/O).
    /// Returns the handle to dispose (null when not needed) or a <c>notReady</c> error when another host holds it.
    /// </summary>
    private async Task<QuotaLockResult> LockQuotaAsync(Target target, CancellationToken cancellationToken)
    {
        if (target.Pool.QuotaGB is null)
        {
            return new NoQuotaLock();
        }

        return (await poolQuotaLock.AcquireAsync(target.PoolPath, cancellationToken).ConfigureAwait(false)).Value switch
        {
            PoolQuotaLockHeld held => new QuotaLockResult(held.Handle),
            PoolQuotaLockBusy busy => Error(ErrorCode.NotReady, $"Pool '{target.Pool.Name}': {busy.Reason}."),
            _ => Error(ErrorCode.InternalError, "Unexpected quota lock result."),
        };
    }

    /// <summary>Quota check against the pool's live usage (every valid VHDX in the folder now), not the last snapshot.</summary>
    private async Task<ErrorResponse?> CheckQuotaAsync(Target target, long additionalBytes, CancellationToken cancellationToken)
    {
        if (target.Pool.QuotaGB is not { } quotaGB)
        {
            return null;
        }

        long used = 0;
        foreach (var file in new DirectoryInfo(target.PoolPath).EnumerateFiles("*" + VolumeFiles.DiskExtension))
        {
            if (VolumeFiles.Parse(file.Name) is not { Kind: VolumeFileKind.Disk, Name: not null })
            {
                continue;
            }

            switch ((await sizes.GetAsync(file.FullName, file.LastWriteTimeUtc, cancellationToken).ConfigureAwait(false)).Value)
            {
                case VirtualDiskSize size:
                    used += size.VirtualSizeBytes;
                    break;
                case HyperVError error:
                    return Error(ErrorCode.NotReady, $"Pool '{target.Pool.Name}' usage is unknown ({file.Name}: {error.Message}); retry later.");
            }
        }

        return PoolQuota.Check(quotaGB * PoolQuota.BytesPerGB, used, additionalBytes).Value switch
        {
            QuotaExceeded exceeded => Error(ErrorCode.QuotaExceeded, string.Create(CultureInfo.InvariantCulture,
                $"Pool '{target.Pool.Name}' quota is {quotaGB} GiB; {exceeded.UsedBytes} bytes are used and {exceeded.RequestedBytes} more were requested.")),
            _ => null,
        };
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
                logger.LogError("Could not list VMs for a request from VM {VmId}: {Error}", caller.VmId, error.Message);
                return Error(ErrorCode.HyperVError, "Hyper-V could not list the VMs on this host; see the agent log.");
            default:
                return Error(ErrorCode.InternalError, "Unexpected VM query result.");
        }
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

        if ((await hyperV.GetVirtualDiskSizeAsync(target.DiskPath, cancellationToken).ConfigureAwait(false)).Value is not VirtualDiskSize size)
        {
            return Error(ErrorCode.HyperVError, $"Volume {target.Key} is attached, but its virtual size couldn't be read. The disk stays attached; retry the attach.");
        }

        return new VolumeAttachedResponse
        {
            Pool = target.Pool.Name,
            Name = target.Key.Name,
            Path = target.DiskPath,
            ControllerNumber = disk.ControllerNumber,
            ControllerLocation = disk.ControllerLocation,
            ControllerVmbusId = vmbusId,
            VirtualSizeBytes = size.VirtualSizeBytes,
            AlreadyAttached = alreadyAttached,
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
        Path = target.DiskPath,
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
