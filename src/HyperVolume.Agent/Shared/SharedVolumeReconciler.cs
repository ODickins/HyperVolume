using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Shared;

/// <summary>A holder lease this host holds for a VM here (the hold set: what a hold-only cycle and the ticker renew).</summary>
public sealed record HeldHolderLease(SharedVolumeKey Key, Guid VmId, string VmName);

/// <summary>What the last shared cycle saw: the holder leases it held, and whether it was hold-only (VMs not listed).</summary>
public sealed record SharedVolumeInventorySnapshot(DateTimeOffset TakenUtc, IReadOnlyList<HeldHolderLease> Held, bool HoldOnly);

/// <summary>The shared reconciler's own inventory (plan 07 D5); the exclusive <see cref="VolumeInventory"/> is untouched.</summary>
public sealed class SharedVolumeInventory
{
    private volatile SharedVolumeInventorySnapshot? _current;

    public SharedVolumeInventorySnapshot? Current => _current;

    public void Publish(SharedVolumeInventorySnapshot snapshot) => _current = snapshot;
}

/// <summary>
/// Keeps holder leases in line with the shared disks attached to VMs on this host (plan 07 D5). Same
/// <c>Reconciler:IntervalSeconds</c> and allow-list as <see cref="VolumeReconciler"/>, its own locks
/// (<see cref="SharedVolumeLocks"/>), its own VM listing (<see cref="SharedHyperVListing"/>) and its own inventory.
/// <para>
/// <b>Idle without the feature:</b> each cycle, while cluster settings exist and the root monitor reports the root
/// available, it stats <c>VhdRoot\_shared</c> once (on a worker thread, at most 10 s; a timeout skips the cycle). Absent →
/// nothing else: no Hyper-V call, and the listing host is never even created. Present → one extra VM listing per interval.
/// </para>
/// <para>
/// Per VM here with a disk under <c>_shared</c>: Running → ensure/renew its holder lease; Paused → keep it, and an Error;
/// Saved → pin it, and an Error ("resuming it after other nodes recovered its journal can corrupt the filesystem"); Off →
/// remove the disk, release the lease; Transitioning/Unknown → hold; another pool's volume → Error, nothing changed. Also
/// an Error for a holder VM whose critical error action isn't None, whose stop action is Save, whose cluster settings fail
/// the D2 checks, that has checkpoints, or whose VHD Set shows members not in <c>volume.json</c> (best effort). Errors
/// repeat at most every 10 min per VM and volume. Holder leases of a VM listed here without the disk are released by
/// compare-and-delete when this host wrote them (a pinned one is kept); an expired one of a VM not listed here, written
/// by this host, only when the failover cluster confirms no VM resource with that ID exists ("can't see" never becomes
/// "free"). A failed listing renews this host's holder leases only (hold-only); a ticker renews them every
/// <c>RenewIntervalSeconds</c> while a cycle runs.
/// </para>
/// </summary>
public sealed class SharedVolumeReconciler(
    IOptionsMonitor<ReconcilerOptions> reconcilerOptions,
    IOptionsMonitor<LeasesOptions> leaseOptions,
    IOptionsMonitor<SharedVolumesOptions> sharedOptions,
    IVhdRootState vhdRoot,
    IClusterConfigState clusterConfig,
    SharedHyperVListing listing,
    ISharedDiskHost disks,
    HolderLeaseStore holders,
    SharedVolumeLocks locks,
    PoolCatalog pools,
    IClusterVmSettingsLookup clusterSettings,
    IClusterVmLookup clusterVms,
    SharedVolumeInventory inventory,
    TimeProvider timeProvider,
    ILogger<SharedVolumeReconciler> logger,
    HostIdentity? host = null,
    PendingSharedAttaches? pendingAttaches = null) : BackgroundService
{
    /// <summary>How long the <c>_shared</c> stat may take (hung storage) before the cycle is skipped.</summary>
    public static readonly TimeSpan StatTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Errors about a holder VM's settings or state repeat at most this often per VM and volume.</summary>
    public static readonly TimeSpan ErrorInterval = TimeSpan.FromMinutes(10);

    /// <summary>A VM's cluster settings and critical error action are re-read at most this often.</summary>
    public static readonly TimeSpan SettingsCacheFor = TimeSpan.FromMinutes(5);

    private readonly string _hostName = (host ?? new HostIdentity()).HostName;
    private readonly SemaphoreSlim _cycleLock = new(1, 1);
    private readonly TimedSuppressor _errors = new(timeProvider, ErrorInterval);
    private readonly Dictionary<Guid, (DateTimeOffset At, ClusterVmSettingsResult Result)> _clusterCache = [];
    private readonly Dictionary<Guid, (DateTimeOffset At, VmCriticalErrorAction Action)> _criticalCache = [];
    private readonly Dictionary<SharedVolumeKey, DateTimeOffset> _membersChecked = [];
    private IReadOnlyList<HeldHolderLease> _held = [];
    private Task<VolumeFileStat>? _pendingStat;
    private Task<List<(SharedVolumeKey Key, Lease Lease)>>? _pendingLeaseRead;
    private bool _pendingSeeded;
    private bool _pathsWarned;

    /// <summary>How long a cycle waits for a volume a request holds before only renewing (tests shorten it).</summary>
    internal TimeSpan VolumeLockWait { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>The <c>_shared</c> stat (tests replace it to count or hang it).</summary>
    internal Func<string, VolumeFileStat> SharedFolderStat { get; init; } = VolumeFiles.Stat;

    /// <summary>The pending-attach record this reconciler consults (the DI singleton; tests check the wiring).</summary>
    internal PendingSharedAttaches? PendingAttaches => pendingAttaches;

    private ReconcilerOptions Options => reconcilerOptions.CurrentValue;

    private TimeSpan Ttl => leaseOptions.CurrentValue.Ttl;

    private TimeSpan RenewInterval => TimeSpan.FromSeconds(leaseOptions.CurrentValue.RenewIntervalSeconds);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await vhdRoot.WhenFirstChecked.WaitAsync(stoppingToken).ConfigureAwait(false);
            await clusterConfig.WhenFirstLoaded.WaitAsync(stoppingToken).ConfigureAwait(false);
            await RunCycleSafelyAsync(stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Options.IntervalSeconds), timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                var period = TimeSpan.FromSeconds(Options.IntervalSeconds);
                if (timer.Period != period)
                {
                    timer.Period = period;
                }

                await RunCycleSafelyAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task RunCycleSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RunCycleAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Shared volume reconcile cycle failed; retrying next cycle");
        }
    }

    /// <summary>One pass. Only one runs at a time.</summary>
    public async Task RunCycleAsync(CancellationToken cancellationToken)
    {
        await _cycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RunCycleCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _cycleLock.Release();
        }
    }

    private async Task RunCycleCoreAsync(CancellationToken cancellationToken)
    {
        // No cluster settings → change nothing (as the exclusive reconciler); root unavailable → can't see the leases.
        if (!clusterConfig.Current.HasConfig || vhdRoot.Path is not { } root || vhdRoot.Current.Value is VhdRootUnavailable)
        {
            return;
        }

        var sharedRoot = SharedVolumeFiles.SharedRoot(root);
        // Single-flight (as VhdRootMonitor's probe): a stat still hung on the CSV from an earlier cycle is waited for
        // again, never joined by a second thread, so a hung CSV ties up one thread at most. Three-way: only a confirmed
        // "not found" means no shared volumes; "can't tell" (a failed or hung stat) renews this host's holder leases.
        if (_pendingStat is not { IsCompleted: false })
        {
            _pendingStat = Task.Run(() => SharedFolderStat(sharedRoot), CancellationToken.None);
        }

        VolumeFileStat stat;
        try
        {
            stat = await _pendingStat.WaitAsync(StatTimeout, timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            stat = new VolumeFileStatFailed($"no answer within {StatTimeout.TotalSeconds:0} s");
        }

        if (stat.Value is VolumeFileStatFailed failed)
        {
            if (_errors.ShouldLog("shared-stat"))
            {
                logger.LogWarning("Whether the shared volume folder exists can't be told ({Reason}); only renewing this host's {Count} holder lease(s) this cycle", failed.Reason, _held.Count);
            }

            // After a restart nothing is held yet: seed from this host's lease files, bounded as the stat (the same CSV).
            if ((_held.Count == 0 || NeedsPendingSeed) && await ReadOwnLeasesBoundedAsync(root, cancellationToken).ConfigureAwait(false) is { } own)
            {
                SeedPending(own);
                if (_held.Count == 0)
                {
                    _held = HeldFrom(own);
                }
            }

            await RenewHeldAsync(_held, cancellationToken).ConfigureAwait(false);
            return;
        }

        _errors.Clear("shared-stat");
        var exists = stat.Value is VolumeFileFound;
        WarnIfPathsMayBeTooLong(root, exists);
        if (!exists)
        {
            return;
        }

        // After an agent start, an attach from before it may still complete: no holder lease this host wrote is released
        // in the first PendingSharedAttaches.PendingFor (read once, lazily, here).
        if (NeedsPendingSeed)
        {
            if (await ReadOwnLeasesBoundedAsync(root, cancellationToken).ConfigureAwait(false) is not { } own)
            {
                // Can't tell which leases are ours: release nothing this cycle.
                await RenewHeldAsync(_held, cancellationToken).ConfigureAwait(false);
                return;
            }

            SeedPending(own);
        }

        var stamp = locks.CurrentStamp;
        using var tickerStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ticker = HoldTickerAsync(tickerStop.Token);
        try
        {
            await RunWithListingAsync(root, stamp, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await tickerStop.CancelAsync().ConfigureAwait(false);
            await ticker.ConfigureAwait(false);
        }
    }

    private async Task RunWithListingAsync(string root, long stamp, CancellationToken cancellationToken)
    {
        var query = await listing.Host.GetVirtualMachinesAsync(cancellationToken).ConfigureAwait(false);
        if (query.Value is not VirtualMachineList list)
        {
            // "Can't see" never becomes "free": renew this host's holder leases only.
            var reason = query.Value is HyperVError error ? error.Message : "no result";
            if (_errors.ShouldLog("listing"))
            {
                logger.LogWarning("Shared volumes: this host's VMs can't be listed ({Reason}); only renewing this host's holder leases", reason);
            }

            if (_held.Count == 0)
            {
                _held = await SeedFromFilesAsync(root, cancellationToken).ConfigureAwait(false);
            }

            await RenewHeldAsync(_held, cancellationToken).ConfigureAwait(false);
            inventory.Publish(new SharedVolumeInventorySnapshot(timeProvider.GetUtcNow(), _held, HoldOnly: true));
            return;
        }

        _errors.Clear("listing");
        var allowed = new VmNamePatterns(Options.EffectiveAllowedVmNamePatterns);
        var held = new List<HeldHolderLease>();
        var attached = new HashSet<(SharedVolumeKey Key, Guid VmId)>();
        foreach (var vm in list.Machines)
        {
            foreach (var disk in vm.Disks)
            {
                if (SharedVolumeFiles.ParseDisk(root, disk.Path) is not { } parsed)
                {
                    continue;
                }

                attached.Add((parsed.Key, vm.Id));
                if (await ReconcileAttachmentAsync(root, vm, disk, parsed, allowed, stamp, cancellationToken).ConfigureAwait(false))
                {
                    held.Add(new HeldHolderLease(parsed.Key, vm.Id, vm.Name));
                }
            }
        }

        await ReleaseStaleHoldersAsync(root, list.Machines, attached, allowed, stamp, cancellationToken).ConfigureAwait(false);
        _held = [.. held.Distinct()];
        inventory.Publish(new SharedVolumeInventorySnapshot(timeProvider.GetUtcNow(), _held, HoldOnly: false));
    }

    /// <returns>True when this host now holds the VM's holder lease (it goes into the hold set).</returns>
    private async Task<bool> ReconcileAttachmentAsync(string root, VirtualMachine vm, AttachedVirtualDisk disk, SharedDiskPath parsed, VmNamePatterns allowed, long stamp, CancellationToken cancellationToken)
    {
        var key = parsed.Key;
        var errorKey = $"{vm.Id}/{key}";
        if (!allowed.IsAllowed(vm.Name))
        {
            if (_errors.ShouldLog($"allow:{errorKey}"))
            {
                logger.LogWarning("VM {VmName} ({VmId}) has shared volume {Volume} attached but isn't on the allowed VM list; not touched", vm.Name, vm.Id, key);
            }

            return false;
        }

        if (pools.Assign(vm.Name, vm.Notes).Value is not PoolAssigned { Pool.Name: var vmPool } || vmPool != key.Pool)
        {
            if (_errors.ShouldLog($"pool:{errorKey}"))
            {
                logger.LogError("VM {VmName} ({VmId}) has shared volume {Volume} of another pool attached; nothing changed (a pool is the trust boundary)", vm.Name, vm.Id, key);
            }

            return false;
        }

        bool kept;
        using (var volumeLock = await locks.TryAcquireAsync(key, VolumeLockWait, cancellationToken).ConfigureAwait(false))
        {
            if (volumeLock is null || locks.ChangedSince(key, stamp))
            {
                // A request holds or just changed it: only renew what this host already holds for the VM (as rule S1).
                return await RenewOwnAsync(key, vm, cancellationToken).ConfigureAwait(false);
            }

            switch (vm.State)
            {
                case VmState.Running or VmState.Paused:
                    kept = await EnsureLeaseAsync(root, key, vm, pin: false, cancellationToken).ConfigureAwait(false);
                    if (vm.State == VmState.Paused && _errors.ShouldLog($"paused:{errorKey}"))
                    {
                        logger.LogError("VM {VmName} holds OCFS2 volume {Volume} and is Paused: resuming it after other nodes recovered its journal can corrupt the filesystem; turn it off instead", vm.Name, key);
                    }

                    break;

                case VmState.Saved:
                    kept = await EnsureLeaseAsync(root, key, vm, pin: true, cancellationToken).ConfigureAwait(false);
                    if (_errors.ShouldLog($"saved:{errorKey}"))
                    {
                        logger.LogError("VM {VmName} holds OCFS2 volume {Volume} and is Saved: resuming it after other nodes recovered its journal can corrupt the filesystem; turn it off instead (its holder lease is pinned)", vm.Name, key);
                    }

                    return kept;

                case VmState.Off:
                    await HandleOffAsync(root, vm, disk, parsed, cancellationToken).ConfigureAwait(false);
                    return false;

                default:
                    // Transitioning/Unknown: hold, never acquire or release.
                    return await RenewOwnAsync(key, vm, cancellationToken).ConfigureAwait(false);
            }
        }

        // The settings checks only log, and some lookups are slow (root\MSCluster): never under the volume's lock, which
        // requests wait for while holding the pool locks and _quota.lock.
        if (vm.State == VmState.Running)
        {
            await CheckHolderSettingsAsync(root, vm, key, errorKey, cancellationToken).ConfigureAwait(false);
        }

        return kept;
    }

    /// <summary>How long a cycle waits for a volume's <c>volume.lock</c> before leaving a lease to create for the next cycle.</summary>
    internal TimeSpan FileLockWait { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Running/Paused: acquire if missing, renew when due, at once if another host wrote it or it is pinned. Saved
    /// (<paramref name="pin"/>): written pinned. Creating or taking over a holder lease happens under <c>volume.lock</c>,
    /// like an attach's, so a delete on another host (which refuses while any holder lease file exists, under that lock)
    /// can never run between its check and the new lease ("attached ⇒ a holder lease exists"); busy → left for the next cycle.
    /// </summary>
    private async Task<bool> EnsureLeaseAsync(string root, SharedVolumeKey key, VirtualMachine vm, bool pin, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var current = (await holders.ReadAsync(key, vm.Id, cancellationToken).ConfigureAwait(false)).Value;
        if (!pin && current is LeaseFound { Lease: var lease } && !lease.IsPinned && !lease.IsExpired(now)
            && string.Equals(lease.HostName, _hostName, StringComparison.OrdinalIgnoreCase) && lease.RenewedUtc + RenewInterval > now)
        {
            return true;
        }

        if (current is LeaseContended or LeaseRootUnavailable)
        {
            return _held.Any(h => h.Key == key && h.VmId == vm.Id);
        }

        IDisposable? fileLock = null;
        if (current is NoLease or LeaseCorrupt)
        {
            switch ((await SharedFileStore.LockAsync(SharedVolumeFiles.VolumeFolder(root, key), cancellationToken, FileLockWait).ConfigureAwait(false)).Value)
            {
                case SharedLockHeld held:
                    fileLock = held.Handle;
                    break;
                case SharedLockBusy busy:
                    logger.LogDebug("volume.lock of shared volume {Volume} is busy ({Reason}); the holder lease of VM {VmName} is taken next cycle", key, busy.Reason, vm.Name);
                    return false;
                default:
                    logger.LogDebug("Shared volume {Volume}'s folder is gone; no holder lease taken for VM {VmName}", key, vm.Name);
                    return false;
            }
        }

        using (fileLock)
        {
            var result = pin
                ? (await holders.PinAsync(key, vm.Id, vm.Name, PinReasons.VmSaved, cancellationToken).ConfigureAwait(false)).Value
                : (await holders.TryAcquireAsync(key, vm.Id, vm.Name, cancellationToken).ConfigureAwait(false)).Value;
            switch (result)
            {
                case LeaseAcquired acquired:
                    if (acquired.Kind == AcquireKind.AlreadyOwned)
                    {
                        logger.LogDebug("Renewed the holder lease of VM {VmName} on shared volume {Volume}", vm.Name, key);
                    }
                    else
                    {
                        logger.LogInformation("Took the holder lease of VM {VmName} ({VmId}) on shared volume {Volume} ({Kind}{Pinned})", vm.Name, vm.Id, key, acquired.Kind, pin ? ", pinned" : "");
                    }

                    return true;
                case LeaseCorrupt corrupt:
                    if (_errors.ShouldLog($"corrupt:{vm.Id}/{key}"))
                    {
                        logger.LogWarning("The holder lease of VM {VmName} on shared volume {Volume} is unreadable ({Reason}); taken over after {HeldUntil:o}", vm.Name, key, corrupt.Reason, corrupt.HeldUntilUtc);
                    }

                    return false;
                default:
                    return _held.Any(h => h.Key == key && h.VmId == vm.Id);
            }
        }
    }

    private async Task<bool> RenewOwnAsync(SharedVolumeKey key, VirtualMachine vm, CancellationToken cancellationToken) =>
        (await holders.RenewIfHostAsync(key, vm.Id, Ttl, cancellationToken).ConfigureAwait(false)).Value switch
        {
            LeaseRenewed => true,
            LeaseContended or LeaseRootUnavailable => _held.Any(h => h.Key == key && h.VmId == vm.Id),
            _ => false,
        };

    /// <summary>Off: remove the disk (the <c>.vhds</c>, or the recorded member when Hyper-V reports that), then release the lease.</summary>
    private async Task HandleOffAsync(string root, VirtualMachine vm, AttachedVirtualDisk disk, SharedDiskPath parsed, CancellationToken cancellationToken)
    {
        var key = parsed.Key;
        if (pendingAttaches?.MayRelease(key, vm.Id) == false)
        {
            // An earlier attach may still complete (Hyper-V adds disks to an Off VM too): wait for it to end first.
            logger.LogDebug("Not detaching shared volume {Volume} from VM {VmName} (off) yet: an attach may still complete in Hyper-V", key, vm.Name);
            return;
        }

        IReadOnlyList<string> members = [];
        if (parsed.IsMember)
        {
            var record = (await SharedFileStore.ReadRecordAsync(SharedVolumeFiles.RecordPath(root, key), key, cancellationToken).ConfigureAwait(false)).Value as SharedRecordFound;
            members = record?.Record.Members ?? [];
            if (!SharedVolumeFiles.IsRemovable(root, disk.Path, members))
            {
                if (_errors.ShouldLog($"member:{vm.Id}/{key}"))
                {
                    logger.LogError("VM {VmName} (Off) has {File} of shared volume {Volume} attached, which volume.json doesn't record as its member; not detached", vm.Name, Path.GetFileName(disk.Path), key);
                }

                return;
            }
        }

        if ((await disks.RemoveSharedDiskAsync(vm.Id, disk, members, cancellationToken).ConfigureAwait(false)).Value is HyperVError error)
        {
            logger.LogError("Could not detach shared volume {Volume} from VM {VmName} ({VmId}), which is off: {Error}", key, vm.Name, vm.Id, error.Message);
            return;
        }

        logger.LogInformation("Detached shared volume {Volume} from VM {VmName} ({VmId}), which is off", key, vm.Name, vm.Id);
        if ((await holders.ReleaseAsync(key, vm.Id, cancellationToken).ConfigureAwait(false)).Value is LeaseReleased)
        {
            logger.LogInformation("Released the holder lease of VM {VmName} on shared volume {Volume}", vm.Name, key);
        }
    }

    /// <summary>The Errors D5 lists for a Running holder: critical error action, stop action, cluster settings, checkpoints, members.</summary>
    private async Task CheckHolderSettingsAsync(string root, VirtualMachine vm, SharedVolumeKey key, string errorKey, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (!_criticalCache.TryGetValue(vm.Id, out var critical) || now - critical.At >= SettingsCacheFor)
        {
            var read = (await disks.GetCriticalErrorActionAsync(vm.Id, cancellationToken).ConfigureAwait(false)).Value;
            critical = (now, read is CriticalErrorActionRead r ? r.Action : VmCriticalErrorAction.Unknown);
            _criticalCache[vm.Id] = critical;
        }

        if (critical.Action == VmCriticalErrorAction.Pause && _errors.ShouldLog($"critical:{errorKey}"))
        {
            logger.LogError("VM {VmName} holds OCFS2 volume {Volume} and its automatic critical error action is Pause: a storage stall pauses it, and resuming it after other nodes recovered its journal can corrupt the filesystem. Set-VM -AutomaticCriticalErrorAction None", vm.Name, key);
        }
        else if (critical.Action == VmCriticalErrorAction.Unknown && _errors.ShouldLog($"critical-unknown:{errorKey}"))
        {
            logger.LogWarning("VM {VmName} holds OCFS2 volume {Volume}, but its automatic critical error action can't be read: it must be None (check with Get-VM | Select Name, AutomaticCriticalErrorAction)", vm.Name, key);
        }

        if (vm.StopAction == VmAutomaticStopAction.Save && _errors.ShouldLog($"stop:{errorKey}"))
        {
            logger.LogError("VM {VmName} holds OCFS2 volume {Volume} and its automatic stop action is Save: a host shutdown would save it. Drain the node, shut the VM down and Set-VM -AutomaticStopAction ShutDown", vm.Name, key);
        }

        if (!_clusterCache.TryGetValue(vm.Id, out var cluster) || now - cluster.At >= SettingsCacheFor)
        {
            cluster = (now, await clusterSettings.GetAsync(vm.Id, cancellationToken).ConfigureAwait(false));
            _clusterCache[vm.Id] = cluster;
        }

        if (cluster.Result.Value is ClusterVmSettingsFound found && ClusterVmSettingsRules.Check(found.Settings).Value is ClusterSettingsRefused refused
            && _errors.ShouldLog($"cluster:{errorKey}"))
        {
            logger.LogError("VM {VmName} holds OCFS2 volume {Volume}, but {Problem} ({Setting})", vm.Name, key, refused.Message, refused.Setting);
        }

        if (vm.Checkpoints is { Count: > 0 } checkpoints && _errors.ShouldLog($"checkpoints:{errorKey}"))
        {
            logger.LogError("VM {VmName} holds OCFS2 volume {Volume} and has {Count} checkpoint(s): VMs holding a VHD Set can't take standard or production checkpoints; remove them", vm.Name, key, checkpoints.Count);
        }

        // Best effort, at most every ErrorInterval per volume: a set may not answer while in use elsewhere.
        if (_membersChecked.TryGetValue(key, out var last) && now - last < ErrorInterval)
        {
            return;
        }

        _membersChecked[key] = now;
        if ((await SharedFileStore.ReadRecordAsync(SharedVolumeFiles.RecordPath(root, key), key, cancellationToken).ConfigureAwait(false)).Value is SharedRecordFound { Record: { IsReady: true } record }
            && (await disks.GetVhdSetMembersAsync(SharedVolumeFiles.DiskPath(root, key), cancellationToken).ConfigureAwait(false)).Value is VhdSetMembers members)
        {
            var unknown = members.Paths
                .Where(p => !VolumeFiles.PathsEqual(p, SharedVolumeFiles.DiskPath(root, key)))
                .Where(p => !record.Members.Contains(Path.GetFileName(p), StringComparer.OrdinalIgnoreCase))
                .ToList();
            if (unknown.Count > 0)
            {
                logger.LogError("The VHD Set of shared volume {Volume} shows members volume.json doesn't record ({Members}): a checkpoint or a backup product may have added them; resolve it by hand", key, string.Join(", ", unknown));
            }
        }
    }

    /// <summary>
    /// Holder leases with no matching attachment here: a VM listed here without the disk → released (compare-and-delete)
    /// when this host wrote it and it isn't pinned; a VM not listed here → released only when this host wrote it, it
    /// expired, it isn't pinned, and the failover cluster confirms no VM resource with that ID (it was deleted, not moved).
    /// </summary>
    private async Task ReleaseStaleHoldersAsync(string root, IReadOnlyList<VirtualMachine> machines, HashSet<(SharedVolumeKey Key, Guid VmId)> attached, VmNamePatterns allowed, long stamp, CancellationToken cancellationToken)
    {
        var byId = machines.ToDictionary(vm => vm.Id);
        foreach (var key in VolumeKeys(root))
        {
            if ((await holders.ListAsync(key, cancellationToken).ConfigureAwait(false)).Value is not HolderLeasesListed listed)
            {
                continue;
            }

            foreach (var file in listed.Files)
            {
                if (file is not { VmId: { } vmId, State.Value: LeaseFound { Lease: var lease } } || attached.Contains((key, vmId)))
                {
                    continue;
                }

                if (lease.IsPinned || !string.Equals(lease.HostName, _hostName, StringComparison.OrdinalIgnoreCase))
                {
                    // Another host's lease (that host refreshes it), or pinned: never released here.
                    continue;
                }

                if (pendingAttaches?.MayRelease(key, vmId) == false)
                {
                    // A timed-out attach of this volume to this VM may still complete (or VHD Set calls are stuck).
                    logger.LogDebug("Keeping the holder lease of VM {VmId} on shared volume {Volume}: an attach may still complete in Hyper-V", vmId, key);
                    continue;
                }

                var now = timeProvider.GetUtcNow();
                if (byId.TryGetValue(vmId, out var vm))
                {
                    // As the exclusive reconciler: a VM not on the allow-list is never touched; nor one in transition.
                    if (vm.State is VmState.Transitioning or VmState.Unknown || !allowed.IsAllowed(vm.Name))
                    {
                        continue;
                    }
                }
                else
                {
                    if (!lease.IsExpired(now))
                    {
                        continue;
                    }

                    var confirmed = await Task.Run(() => clusterVms.Find(vmId), CancellationToken.None).ConfigureAwait(false);
                    if (confirmed.Value is not ClusterVmNotFound)
                    {
                        if (_errors.ShouldLog($"gone:{vmId}/{key}"))
                        {
                            logger.LogWarning("Holder lease of VM {VmName} ({VmId}) on shared volume {Volume} expired and the VM isn't on this host, but the failover cluster can't confirm it was deleted ({Answer}); kept. Free it with 'shared release-lease' once the VM is gone",
                                lease.OwnerVmName, vmId, key, Describe(confirmed));
                        }

                        continue;
                    }
                }

                using var volumeLock = await locks.TryAcquireAsync(key, VolumeLockWait, cancellationToken).ConfigureAwait(false);
                if (volumeLock is null || locks.ChangedSince(key, stamp))
                {
                    continue;
                }

                if ((await holders.ReleaseIfUnchangedAsync(key, lease, cancellationToken).ConfigureAwait(false)).Value is LeaseReleased)
                {
                    logger.LogInformation("Released the holder lease of VM {VmName} ({VmId}) on shared volume {Volume}: {Reason}",
                        lease.OwnerVmName, vmId, key, byId.ContainsKey(vmId) ? "the VM no longer has the disk" : "the VM no longer exists in the cluster");
                }
            }
        }
    }

    private static string Describe(ClusterVmLookupResult result) => result.Value switch
    {
        ClusterVmFound found => $"cluster resource '{found.ResourceName}' ({found.State})",
        NotAClusterNode => "not a failover cluster node",
        ClusterLookupFailed failed => failed.Reason,
        _ => "no answer",
    };

    /// <summary>Every shared volume folder (valid pool folder and name, or <c>_o2hb</c>); unreadable folders are skipped.</summary>
    private static IEnumerable<SharedVolumeKey> VolumeKeys(string root)
    {
        // Never through a reparse point, at any level (_shared itself, pool folders, volume folders).
        foreach (var poolFolder in SharedVolumeFiles.SafeSubfolders(SharedVolumeFiles.SharedRoot(root)) ?? [])
        {
            if (VolumeFiles.PoolFolderOrNull(Path.GetFileName(poolFolder)) is not { } pool)
            {
                continue;
            }

            foreach (var volume in SharedVolumeFiles.SafeSubfolders(poolFolder) ?? [])
            {
                var name = Path.GetFileName(volume);
                if (name == SharedVolumeFiles.HeartbeatName || SharedVolumeFiles.ValidateName(name) is null)
                {
                    yield return new SharedVolumeKey(pool, name);
                }
            }
        }
    }

    /// <summary>After a restart with no good listing yet: this host's own live holder leases.</summary>
    private async Task<List<HeldHolderLease>> SeedFromFilesAsync(string root, CancellationToken cancellationToken)
    {
        var own = await ReadOwnLeasesAsync(root, cancellationToken).ConfigureAwait(false);
        SeedPending(own);
        return HeldFrom(own);
    }

    /// <summary>The live holder leases this host wrote, as the hold set (logged when any).</summary>
    private List<HeldHolderLease> HeldFrom(List<(SharedVolumeKey Key, Lease Lease)> own)
    {
        var now = timeProvider.GetUtcNow();
        var seeded = own.Where(o => !o.Lease.IsExpired(now)).Select(o => new HeldHolderLease(o.Key, o.Lease.OwnerVmId, o.Lease.OwnerVmName)).ToList();
        if (seeded.Count > 0)
        {
            logger.LogWarning("Shared volumes: holding {Count} holder lease(s) taken from the lease files until this host's VMs can be listed", seeded.Count);
        }

        return seeded;
    }

    /// <summary>Every readable holder lease written by this host (expired included).</summary>
    private async Task<List<(SharedVolumeKey Key, Lease Lease)>> ReadOwnLeasesAsync(string root, CancellationToken cancellationToken)
    {
        var own = new List<(SharedVolumeKey Key, Lease Lease)>();
        foreach (var key in VolumeKeys(root))
        {
            if ((await holders.ListAsync(key, cancellationToken).ConfigureAwait(false)).Value is HolderLeasesListed listed)
            {
                own.AddRange(listed.Files
                    .Select(f => f.State.Value)
                    .OfType<LeaseFound>()
                    .Where(f => string.Equals(f.Lease.HostName, _hostName, StringComparison.OrdinalIgnoreCase))
                    .Select(f => (key, f.Lease)));
            }
        }

        return own;
    }

    /// <summary>
    /// <see cref="ReadOwnLeasesAsync"/> on a worker thread within <see cref="StatTimeout"/> (single-flight, as the
    /// <c>_shared</c> stat: a read still hung from an earlier cycle is waited for again, never started twice). Null = no answer.
    /// </summary>
    private async Task<List<(SharedVolumeKey Key, Lease Lease)>?> ReadOwnLeasesBoundedAsync(string root, CancellationToken cancellationToken)
    {
        if (_pendingLeaseRead is not { IsCompleted: false })
        {
            _pendingLeaseRead = Task.Run(() => ReadOwnLeasesAsync(root, CancellationToken.None), CancellationToken.None);
        }

        try
        {
            return await _pendingLeaseRead.WaitAsync(StatTimeout, timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("Shared volumes: this host's holder lease files can't be read ({Error})", ex.Message);
            return null;
        }
    }

    /// <summary>The startup seed of pending attaches is still to be done (only while its window is open).</summary>
    private bool NeedsPendingSeed => !_pendingSeeded && pendingAttaches is { InStartupWindow: true };

    private void SeedPending(List<(SharedVolumeKey Key, Lease Lease)> own)
    {
        if (_pendingSeeded || pendingAttaches is null)
        {
            return;
        }

        _pendingSeeded = true;
        pendingAttaches.SeedAfterStart(own.Select(o => (o.Key, o.Lease.OwnerVmId)));
        if (own.Count > 0 && pendingAttaches.InStartupWindow)
        {
            logger.LogInformation("Shared volumes: after the agent start, none of this host's {Count} holder lease(s) is released for {Minutes} min (an attach from before the start may still complete)",
                own.Count, PendingSharedAttaches.PendingFor.TotalMinutes);
        }
    }

    private async Task RenewHeldAsync(IReadOnlyList<HeldHolderLease> held, CancellationToken cancellationToken)
    {
        foreach (var lease in held)
        {
            try
            {
                if ((await holders.RenewIfHostAsync(lease.Key, lease.VmId, Ttl, cancellationToken).ConfigureAwait(false)).Value is LeaseLapsed lapsed)
                {
                    logger.LogWarning("The holder lease of VM {VmName} on shared volume {Volume} expired at {Expired:o}, too long ago to revive", lease.VmName, lease.Key, lapsed.Lease.ExpiresUtc);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Could not renew the holder lease of VM {VmName} on shared volume {Volume}: {Error}", lease.VmName, lease.Key, ex.Message);
            }
        }
    }

    /// <summary>While a cycle runs, renews the last cycle's hold set every <c>RenewIntervalSeconds</c> (slow Hyper-V calls can't let them lapse).</summary>
    private async Task HoldTickerAsync(CancellationToken stop)
    {
        try
        {
            using var timer = new PeriodicTimer(RenewInterval, timeProvider);
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                await RenewHeldAsync(_held, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// D1: warns (only when <c>_shared</c> exists or <c>SharedVolumes.Enabled</c> is set) when the worst-case member path
    /// would exceed <see cref="VolumeFiles.MaxSafePathLength"/>.
    /// </summary>
    private void WarnIfPathsMayBeTooLong(string root, bool sharedExists)
    {
        if (_pathsWarned || (!sharedExists && !sharedOptions.CurrentValue.Enabled))
        {
            return;
        }

        _pathsWarned = true;
        var worstCase = SharedVolumeFiles.WorstCaseMemberPathLength(root, pools.LongestPoolFolderLength);
        if (worstCase > VolumeFiles.MaxSafePathLength)
        {
            logger.LogWarning("Worst-case shared volume member path is {Length} characters, over {Limit}: long names may fail; consider a shorter VHDX root",
                worstCase, VolumeFiles.MaxSafePathLength);
        }
    }
}
