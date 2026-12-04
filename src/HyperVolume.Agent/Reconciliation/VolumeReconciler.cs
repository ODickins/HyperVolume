using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Reconciliation;

/// <summary>
/// Keeps lease files in line with what is attached to VMs on this host, and frees disks from VMs that are off.
/// Runs at startup and every <see cref="ReconcilerOptions.IntervalSeconds"/>. Works pool folder by pool folder
/// (<c>VhdRoot\&lt;pool&gt;\&lt;name&gt;.vhdx</c>). Never touches VMs on other hosts, never deletes a VHDX, and changes
/// nothing while the VHDX root is unavailable.
/// </summary>
public sealed class VolumeReconciler(
    IOptionsMonitor<ReconcilerOptions> reconcilerOptions,
    IOptionsMonitor<LeasesOptions> leaseOptionsMonitor,
    IVhdRootState vhdRoot,
    IHyperVHost hyperV,
    ILeaseStore leases,
    VolumeLocks volumeLocks,
    VolumeInventory inventory,
    PoolCatalog pools,
    PoolFolders poolFolders,
    IClusterConfigState clusterConfig,
    TimeProvider timeProvider,
    ILogger<VolumeReconciler> logger) : BackgroundService
{
    private readonly SemaphoreSlim _cycleLock = new(1, 1);
    private readonly RepeatSuppressor _repeats = new();
    private VmNamePatterns _allowedVms = new(reconcilerOptions.CurrentValue.EffectiveAllowedVmNamePatterns);
    private IReadOnlyList<string>? _allowedPatterns;
    private bool _inactive;
    private readonly VirtualDiskSizeCache _sizes = new(hyperV);

    /// <summary>Read live: cluster.json changes apply from the next cycle.</summary>
    private ReconcilerOptions Options => reconcilerOptions.CurrentValue;

    private LeasesOptions LeaseOptions => leaseOptionsMonitor.CurrentValue;
    private readonly CheckpointInspector _checkpoints = new(hyperV);
    private readonly TimedSuppressor _chainErrors = new(timeProvider, ChainErrorInterval);
    private HashSet<VolumeKey> _chained = [];
    private bool _paused;

    /// <summary>Errors about a chained volume that needs a human repeat at most this often.</summary>
    public static readonly TimeSpan ChainErrorInterval = TimeSpan.FromMinutes(10);

    /// <param name="Chain">Set when the VM has the volume through a checkpoint chain (attached file first, the volume's <c>.vhdx</c> last).</param>
    private sealed record Attachment(VirtualMachine Vm, AttachedVirtualDisk Disk, IReadOnlyList<string>? Chain = null);

    private sealed record RootScan(HashSet<string> PoolFolders, Dictionary<VolumeKey, FileInfo> Disks, HashSet<VolumeKey> Leases);

    private sealed record VolumeContext(
        VolumeKey Key,
        string Root,
        FileInfo? DiskFile,
        long? VirtualSizeBytes,
        bool HasLeaseFile,
        IReadOnlyList<Attachment> Attachments,
        IReadOnlyDictionary<Guid, VirtualMachine> LocalVms,
        IReadOnlyDictionary<Guid, VmSnapshot> VmPools,
        IReadOnlyList<string> Children)
    {
        public bool InCheckpointChain => Children.Count > 0 || Attachments.Any(a => a.Chain is not null);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await vhdRoot.WhenFirstChecked.WaitAsync(stoppingToken).ConfigureAwait(false);
            await clusterConfig.WhenFirstLoaded.WaitAsync(stoppingToken).ConfigureAwait(false);
            logger.LogInformation(
                "Reconciler started: every {IntervalSeconds} s, allowed VM names {Patterns}, default pool {DefaultPool}, implicit pools {AllowImplicit}",
                Options.IntervalSeconds, Options.EffectiveAllowedVmNamePatterns,
                pools.DefaultEnabled ? "enabled" : "disabled", pools.AllowImplicit);
            WarnIfPathsMayBeTooLong();

            await RunCycleSafelyAsync(stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Options.IntervalSeconds), timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                // Reconciler:IntervalSeconds is hot-reloadable.
                var period = TimeSpan.FromSeconds(Options.IntervalSeconds);
                if (timer.Period != period)
                {
                    logger.LogInformation("Reconcile interval changed to {IntervalSeconds} s", Options.IntervalSeconds);
                    timer.Period = period;
                }

                await RunCycleSafelyAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Warns when <c>VhdRoot\&lt;longest pool&gt;\&lt;128-char name&gt;.lease</c> would exceed <see cref="VolumeFiles.MaxSafePathLength"/>.</summary>
    internal void WarnIfPathsMayBeTooLong()
    {
        if (vhdRoot.Path is not { } root)
        {
            return;
        }

        var worstCase = VolumeFiles.WorstCaseLeasePathLength(root, pools.LongestPoolFolderLength);
        if (worstCase > VolumeFiles.MaxSafePathLength)
        {
            logger.LogWarning(
                "Worst-case volume file path is {Length} characters (VHDX root {VhdRoot} + {PoolLength}-character pool folder + {NameLength}-character volume name + '{Extension}'), over {Limit}. Long volume names may fail; consider a shorter VHDX root.",
                worstCase, root, pools.LongestPoolFolderLength, VolumeNames.MaxLength, VolumeFiles.LeaseExtension, VolumeFiles.MaxSafePathLength);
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
            logger.LogError(ex, "Reconcile cycle failed; retrying next cycle");
        }
    }

    /// <summary>One full reconcile pass. Only one runs at a time.</summary>
    public async Task RunCycleAsync(CancellationToken cancellationToken)
    {
        await _cycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RunCycleCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _repeats.EndCycle();
            _cycleLock.Release();
        }
    }

    private async Task RunCycleCoreAsync(CancellationToken cancellationToken)
    {
        // Volumes changed by requests after this point are skipped this cycle (see VolumeLocks).
        var cycleStamp = volumeLocks.CurrentStamp;

        // 0. No cluster settings (no valid cluster.json, no last-known-good): take no actions at all.
        if (!clusterConfig.Current.HasConfig)
        {
            if (!_inactive)
            {
                logger.LogWarning("Reconciler inactive: there are no cluster settings (no valid cluster.json and no last-known-good copy). Nothing is changed until there are.");
                _inactive = true;
            }

            return;
        }

        if (_inactive)
        {
            logger.LogInformation("Reconciler active again: cluster settings from {Source}", clusterConfig.Current.Source);
            _inactive = false;
        }

        // Reconciler:AllowedVmNamePatterns is hot-reloadable.
        if (!ReferenceEquals(_allowedPatterns, Options.EffectiveAllowedVmNamePatterns))
        {
            _allowedPatterns = Options.EffectiveAllowedVmNamePatterns;
            _allowedVms = new VmNamePatterns(_allowedPatterns);
        }

        // 1. Never act blind: with the root unavailable we can't see leases, so we change nothing.
        if (vhdRoot.Path is not { } root || vhdRoot.Current.Value is VhdRootUnavailable)
        {
            if (!_paused)
            {
                var reason = vhdRoot.Current.Value is VhdRootUnavailable unavailable ? unavailable.Reason : "not configured";
                logger.LogWarning("Reconciler paused: the VHDX root is unavailable ({Reason}). No leases are released, no disks are removed and no pool folders are created until it is back.", reason);
                _paused = true;
            }

            return;
        }

        if (_paused)
        {
            logger.LogInformation("Reconciler resumed: the VHDX root {VhdRoot} is available again", root);
            _paused = false;
        }

        // 2. Pool folders, volumes and leases on disk.
        RootScan scan;
        try
        {
            scan = ScanRoot(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Cannot list the VHDX root {VhdRoot}; skipping this cycle: {Error}", root, ex.Message);
            return;
        }

        // 3. VMs on this host, their pools, and the managed disks attached to them.
        var query = await hyperV.GetVirtualMachinesAsync(cancellationToken).ConfigureAwait(false);
        if (query.Value is not VirtualMachineList vmList)
        {
            var message = query.Value is HyperVError error ? error.Message : "no result";
            if (_repeats.IsNew($"hyperv|{message}"))
            {
                logger.LogError("Cannot list the VMs on this host; changing nothing this cycle: {Error}", message);
            }

            return;
        }

        var localVms = vmList.Machines.ToDictionary(vm => vm.Id);
        var vmPools = vmList.Machines.ToDictionary(vm => vm.Id, vm => AssignPool(vm));
        EnsurePoolFolders(vmPools.Values, scan);

        // Managed disks attached to local VMs: directly (<name>.vhdx) or through a checkpoint chain (.avhdx → … → <name>.vhdx).
        var attachments = new Dictionary<VolumeKey, List<Attachment>>();
        foreach (var vm in vmList.Machines)
        {
            foreach (var disk in vm.Disks)
            {
                if ((await _checkpoints.BindAsync(root, disk, cancellationToken).ConfigureAwait(false)).Value is ManagedDisk managed)
                {
                    if (!attachments.TryGetValue(managed.Key, out var list))
                    {
                        attachments[managed.Key] = list = [];
                    }

                    list.Add(new Attachment(vm, disk, managed.Chain));
                }
            }
        }

        WarnAboutCheckpointSettings(vmList.Machines, attachments);
        var children = await FindCheckpointChildrenAsync(root, scan, cancellationToken).ConfigureAwait(false);
        var virtualSizes = await ReadVirtualSizesAsync(scan, cancellationToken).ConfigureAwait(false);

        // 4-6. Each volume independently, under its in-process lock.
        var keys = scan.Disks.Keys.Concat(scan.Leases).Concat(attachments.Keys).Concat(children.Keys).Distinct().Order().ToList();
        var snapshots = new List<VolumeSnapshot>(keys.Count);
        var chainedNow = new HashSet<VolumeKey>();
        foreach (var key in keys)
        {
            var context = new VolumeContext(
                key,
                root,
                scan.Disks.GetValueOrDefault(key),
                virtualSizes.GetValueOrDefault(key),
                scan.Leases.Contains(key),
                attachments.TryGetValue(key, out var attached) ? attached : [],
                localVms,
                vmPools,
                children.TryGetValue(key, out var childFiles) ? childFiles : []);
            if (context.InCheckpointChain)
            {
                chainedNow.Add(key);
            }

            ReportChainTransition(context);
            try
            {
                using (await volumeLocks.AcquireAsync(key, cancellationToken).ConfigureAwait(false))
                {
                    if (volumeLocks.ChangedSince(key, cycleStamp))
                    {
                        // An attach/detach request changed it after this cycle's scan and VM listing: our view is stale.
                        logger.LogDebug("Volume {Volume} changed during this cycle; checking it next cycle", key);
                        var current = context.HasLeaseFile ? await leases.ReadAsync(key, cancellationToken).ConfigureAwait(false) : new NoLease();
                        snapshots.Add(Snapshot(context, current));
                        continue;
                    }

                    snapshots.Add(await ReconcileVolumeAsync(context, cancellationToken).ConfigureAwait(false));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Reconciling volume {Volume} failed; continuing with the other volumes", key);
                snapshots.Add(Snapshot(context, new LeaseContended(ex.Message)));
            }
        }

        // Chains that cleared: their volumes are back to normal (the Information line was logged above).
        _chained = chainedNow;
        _checkpoints.Chains.Retain(attachments.Values.SelectMany(list => list)
            .SelectMany(a => a.Chain ?? [])
            .Concat(children.Values.SelectMany(files => files))
            .Concat(scan.Disks.Values.Select(f => f.FullName))
            .Select(p => VolumeFiles.NormalisePath(p) ?? p)
            .ToHashSet(StringComparer.OrdinalIgnoreCase));

        // 7. Publish what we found, with per-pool totals.
        var usage = scan.PoolFolders.ToDictionary(
            pool => pool,
            pool =>
            {
                var disks = snapshots.Where(s => s.Pool == pool && s.DiskFileExists).ToList();
                return new PoolUsage(
                    pool,
                    disks.Count,
                    disks.Sum(d => d.VirtualSizeBytes ?? 0),
                    disks.Sum(d => d.FileSizeBytes ?? 0),
                    disks.Count(d => d.VirtualSizeBytes is null));
            },
            StringComparer.Ordinal);
        inventory.Publish(new VolumeInventorySnapshot(timeProvider.GetUtcNow(), root, snapshots, usage, vmPools));
    }

    private RootScan ScanRoot(string root)
    {
        var scan = new RootScan(new HashSet<string>(StringComparer.Ordinal), [], []);
        foreach (var file in Directory.EnumerateFiles(root))
        {
            var name = Path.GetFileName(file);
            if (VolumeFiles.Parse(name).Kind != VolumeFileKind.Other && _repeats.IsNew($"root-file|{name}"))
            {
                logger.LogWarning(
                    "Ignoring {File}: files directly in the VHDX root are not managed. Volumes live in pool folders (VhdRoot\\<pool>\\<name>.vhdx; '{DefaultPool}' for the default pool).",
                    file, PoolNames.DefaultFolder);
            }
        }

        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var folderName = Path.GetFileName(directory);
            if (VolumeFiles.IsReservedFolder(folderName))
            {
                // _config, _hosts, _keys and _support: HyperVolume's own folders, never pools or volumes.
                continue;
            }

            if (VolumeFiles.PoolFolderOrNull(folderName) is not { } pool)
            {
                if (_repeats.IsNew($"folder|{folderName}"))
                {
                    logger.LogWarning(
                        "Ignoring folder {Folder}: it is not a pool folder ('{DefaultPool}', or a normalised pool name: lowercase a-z, 0-9 and '-')",
                        directory, PoolNames.DefaultFolder);
                }

                continue;
            }

            scan.PoolFolders.Add(pool);
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (VolumeFiles.IsReservedFile(Path.GetFileName(file)))
                {
                    // _quota.lock, a legacy _pool.json/_pool.lock: never volumes, leases or orphans.
                    continue;
                }

                var parsed = VolumeFiles.Parse(Path.GetFileName(file));
                switch (parsed)
                {
                    case { Kind: VolumeFileKind.Other }:
                        break;
                    case { Name: null }:
                        if (_repeats.IsNew($"invalid-name|{file}"))
                        {
                            logger.LogWarning("Ignoring {File}: not a valid volume name ({Reason})", file, parsed.InvalidReason);
                        }

                        break;
                    case { Kind: VolumeFileKind.Disk, Name: { } name }:
                        scan.Disks[new VolumeKey(pool, name)] = new FileInfo(file);
                        break;
                    case { Kind: VolumeFileKind.Lease, Name: { } name }:
                        scan.Leases.Add(new VolumeKey(pool, name));
                        break;
                }
            }
        }

        return scan;
    }

    private VmSnapshot AssignPool(VirtualMachine vm)
    {
        var assignment = pools.Assign(vm.Name, vm.Notes);
        if (assignment.Value is PoolRefused refused && _repeats.IsNew($"pool|{vm.Id}|{refused.Reason}|{refused.Message}"))
        {
            switch (refused.Reason)
            {
                case PoolRefusalReason.ConflictingTags or PoolRefusalReason.InvalidPoolName:
                    logger.LogError("VM {VmName} ({VmId}) has no pool and will be refused: {Message}", vm.Name, vm.Id, refused.Message);
                    break;
                case PoolRefusalReason.NoPool or PoolRefusalReason.PoolNotAllowed:
                    logger.LogWarning("VM {VmName} ({VmId}) has no pool and will be refused: {Message}", vm.Name, vm.Id, refused.Message);
                    break;
                default:
                    logger.LogDebug("VM {VmName} ({VmId}) is refused: {Message}", vm.Name, vm.Id, refused.Message);
                    break;
            }
        }

        return new VmSnapshot(vm.Id, vm.Name, vm.State, assignment, vm.Scsi, vm.Checkpoints);
    }

    /// <summary>Once per VM (while it lasts): a VM with HyperVolume disks whose checkpoint type isn't Disabled.</summary>
    private void WarnAboutCheckpointSettings(IEnumerable<VirtualMachine> machines, Dictionary<VolumeKey, List<Attachment>> attachments)
    {
        var withDisks = attachments.Values.SelectMany(list => list).Select(a => a.Vm.Id).ToHashSet();
        foreach (var vm in machines.Where(vm => withDisks.Contains(vm.Id)))
        {
            var type = vm.Checkpoints?.Type ?? CheckpointType.Unknown;
            if (type != CheckpointType.Disabled && _repeats.IsNew($"checkpoint-type|{vm.Id}|{type}"))
            {
                logger.LogWarning(
                    "VM {VmName} ({VmId}) has HyperVolume disks and its checkpoint type is {CheckpointType}, not Disabled. A checkpoint (including a backup's recovery checkpoint) chains those disks, and attach, detach, resize and delete are refused until it is merged. Run: Set-VM -Name '{VmName}' -CheckpointType Disabled",
                    vm.Name, vm.Id, type, vm.Name);
            }
        }
    }

    /// <summary>Checkpoint <c>.avhdx</c> files in each pool folder, grouped by the volume they descend from.</summary>
    private async Task<Dictionary<VolumeKey, List<string>>> FindCheckpointChildrenAsync(string root, RootScan scan, CancellationToken cancellationToken)
    {
        var byVolume = new Dictionary<VolumeKey, List<string>>();
        foreach (var pool in scan.PoolFolders.Order(StringComparer.Ordinal))
        {
            foreach (var child in await _checkpoints.FindChildrenAsync(root, VolumeFiles.PoolPath(root, pool), cancellationToken).ConfigureAwait(false))
            {
                if (!byVolume.TryGetValue(child.Volume, out var list))
                {
                    byVolume[child.Volume] = list = [];
                }

                list.Add(child.Path);
                if (!child.Confirmed && _repeats.IsNew($"child-unconfirmed|{child.Path}"))
                {
                    logger.LogWarning(
                        "Cannot read the checkpoint chain of {File}; going by its name, treating volume {Volume} as in a checkpoint chain",
                        child.Path, child.Volume);
                }
            }
        }

        return byVolume;
    }

    /// <summary>Warning when a volume first shows up in a checkpoint chain; Information when it's out again.</summary>
    private void ReportChainTransition(VolumeContext context)
    {
        var key = context.Key;
        var was = _chained.Contains(key);
        if (context.InCheckpointChain && !was)
        {
            logger.LogWarning(
                "Volume {Volume} is in a Hyper-V checkpoint chain ({Chain}). Attach, detach, resize and delete are refused until the checkpoint is merged; the agent never removes, merges or modifies checkpoint files.",
                key, DescribeChain(context));
        }
        else if (!context.InCheckpointChain && was)
        {
            _chainErrors.Clear($"{key}|off-chained");
            _chainErrors.Clear($"{key}|orphan-children");
            logger.LogInformation("Volume {Volume} is no longer in a checkpoint chain; normal handling resumes", key);
        }
    }

    private static string DescribeChain(VolumeContext context)
    {
        var parts = context.Attachments
            .Where(a => a.Chain is not null)
            .Select(a => $"VM {a.Vm.Name} ({a.Vm.Id}) has {string.Join(" → ", a.Chain!)}")
            .ToList();
        if (context.Children.Count > 0)
        {
            parts.Add($"checkpoint files: {string.Join(", ", context.Children)}");
        }

        return string.Join("; ", parts);
    }

    /// <summary>Creates the folder of every pool a VM on this host is assigned to (first use). The root is known to be available here.</summary>
    private void EnsurePoolFolders(IEnumerable<VmSnapshot> vms, RootScan scan)
    {
        var needed = vms
            .Select(vm => vm.Assignment.Value)
            .OfType<PoolAssigned>()
            .Select(assigned => assigned.Pool)
            .DistinctBy(pool => pool.Name)
            .Where(pool => !scan.PoolFolders.Contains(pool.Name));
        foreach (var pool in needed)
        {
            switch (poolFolders.Ensure(pool).Value)
            {
                case PoolFolderReady:
                    scan.PoolFolders.Add(pool.Name);
                    break;
                case PoolFolderUnavailable unavailable when _repeats.IsNew($"pool-folder|{pool.Name}|{unavailable.Reason}"):
                    logger.LogWarning("Cannot create the folder for pool {Pool}: {Reason}", pool.Name, unavailable.Reason);
                    break;
            }
        }
    }

    private async Task<Dictionary<VolumeKey, long?>> ReadVirtualSizesAsync(RootScan scan, CancellationToken cancellationToken)
    {
        var sizes = new Dictionary<VolumeKey, long?>();
        foreach (var (key, file) in scan.Disks)
        {
            DateTime lastWrite;
            try
            {
                file.Refresh();
                lastWrite = file.LastWriteTimeUtc;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                sizes[key] = null;
                continue;
            }

            var result = await _sizes.GetAsync(file.FullName, lastWrite, cancellationToken).ConfigureAwait(false);
            if (result.Value is VirtualDiskSize size)
            {
                sizes[key] = size.VirtualSizeBytes;
            }
            else
            {
                sizes[key] = null;
                if (result.Value is HyperVError error && _repeats.IsNew($"size|{key}"))
                {
                    logger.LogWarning("Cannot read the virtual size of volume {Volume}; pool usage is incomplete: {Error}", key, error.Message);
                }
            }
        }

        _sizes.Retain(scan.Disks.Values.Select(f => f.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase));
        return sizes;
    }

    private async Task<VolumeSnapshot> ReconcileVolumeAsync(VolumeContext context, CancellationToken cancellationToken)
    {
        var key = context.Key;
        LeaseReadResult lease = context.HasLeaseFile
            ? await leases.ReadAsync(key, cancellationToken).ConfigureAwait(false)
            : new NoLease();

        // 4. Disks attached to local VMs.
        foreach (var (vm, disk, chain) in context.Attachments)
        {
            if (!_allowedVms.IsAllowed(vm.Name))
            {
                if (_repeats.IsNew($"{key}|not-allowed|{vm.Id}"))
                {
                    logger.LogWarning(
                        "Volume {Volume} is attached to VM {VmName} ({VmId}), which doesn't match Reconciler:AllowedVmNamePatterns; leaving the VM and its lease alone",
                        key, vm.Name, vm.Id);
                }

                continue;
            }

            if (vm.State is VmState.Transitioning or VmState.Unknown)
            {
                logger.LogDebug("Volume {Volume}: VM {VmName} ({VmId}) is {State} (EnabledState {EnabledState}); skipping it this cycle",
                    key, vm.Name, vm.Id, vm.State, vm.EnabledState);
                continue;
            }

            if (vm.State == VmState.Off && chain is not null)
            {
                // Removing the .avhdx would throw away everything written since the checkpoint. A human merges it.
                if (_chainErrors.ShouldLog($"{key}|off-chained"))
                {
                    logger.LogError(
                        "Volume {Volume} is attached to VM {VmName} ({VmId}), which is off, through a checkpoint chain ({Chain}). Not removing it: that would lose the data in the checkpoint. Manual intervention needed: delete or merge the VM's checkpoints (Remove-VMCheckpoint -VMName '{VmName}'), then the disk is freed as usual.",
                        key, vm.Name, vm.Id, string.Join(" → ", chain), vm.Name);
                }

                if (IsInPool(context, vm, out _))
                {
                    // Keep the volume held for this VM so no other node can attach the stale parent.
                    lease = await EnsureLeaseAsync(context, vm, lease, cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            if (vm.State == VmState.Off)
            {
                // Freeing a disk from an off VM is always safe, whichever pool the VM is in.
                lease = await HandleOffVmAsync(context, vm, disk, lease, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!IsInPool(context, vm, out var vmPool))
            {
                if (_repeats.IsNew($"{key}|cross-pool|{vm.Id}"))
                {
                    logger.LogError(
                        "Volume {Volume} from pool {Pool} is attached to VM {VmName} ({VmId}), which is not off and belongs to {VmPool}. Pools are trust boundaries; changing nothing.",
                        key, key.Pool, vm.Name, vm.Id, vmPool);
                }

                continue;
            }

            lease = await EnsureLeaseAsync(context, vm, lease, cancellationToken).ConfigureAwait(false);
        }

        // 5. Stale lease: owned by a VM on this host that doesn't have the disk attached.
        if (lease.Value is LeaseFound { Lease: var held }
            && context.LocalVms.TryGetValue(held.OwnerVmId, out var owner)
            && context.Attachments.All(a => a.Vm.Id != owner.Id))
        {
            lease = await ReleaseStaleLeaseAsync(context, owner, lease, cancellationToken).ConfigureAwait(false);
        }

        // 6. Orphan lease: no VHDX beside it (and no checkpoint file descending from it).
        if (context.DiskFile is null && context.Attachments.Count == 0 && context.Children.Count == 0)
        {
            lease = await RemoveOrphanLeaseAsync(context, lease, cancellationToken).ConfigureAwait(false);
        }

        ReportOrphanCheckpointChildren(context, lease);
        return Snapshot(context, lease);
    }

    /// <summary>
    /// Checkpoint files descend from the volume but no VM on this host has it through a chain. If another host's VM holds
    /// a live lease, that host reports it; otherwise someone needs to look. Never touched.
    /// </summary>
    private void ReportOrphanCheckpointChildren(VolumeContext context, LeaseReadResult lease)
    {
        if (context.Children.Count == 0 || context.Attachments.Any(a => a.Chain is not null))
        {
            return;
        }

        var now = timeProvider.GetUtcNow();
        if (lease.Value is LeaseFound { Lease: var held } && !held.IsExpired(now) && !context.LocalVms.ContainsKey(held.OwnerVmId))
        {
            logger.LogDebug("Volume {Volume} has checkpoint files and is leased to VM {OwnerVmName} on host {OwnerHost}; that host reports it", context.Key, held.OwnerVmName, held.HostName);
            return;
        }

        if (_chainErrors.ShouldLog($"{context.Key}|orphan-children"))
        {
            logger.LogError(
                "Volume {Volume} has checkpoint differencing files that no VM on this host is using: {Files}. Its .vhdx is a stale parent; detach, resize and delete are refused. Manual intervention needed: find the VM or checkpoint that owns them and merge or delete it. The agent never touches these files.",
                context.Key, string.Join(", ", context.Children));
        }
    }

    private static bool IsInPool(VolumeContext context, VirtualMachine vm, out string vmPool)
    {
        switch (context.VmPools.GetValueOrDefault(vm.Id)?.Assignment.Value)
        {
            case PoolAssigned assigned:
                vmPool = $"pool {assigned.Pool.Name}";
                return assigned.Pool.Name == context.Key.Pool;
            case PoolRefused refused:
                vmPool = $"no pool ({refused.Reason})";
                return false;
            default:
                vmPool = "no pool";
                return false;
        }
    }

    private async Task<LeaseReadResult> EnsureLeaseAsync(VolumeContext context, VirtualMachine vm, LeaseReadResult lease, CancellationToken cancellationToken)
    {
        var key = context.Key;
        var now = timeProvider.GetUtcNow();
        switch (lease.Value)
        {
            case LeaseFound { Lease: var owned } when owned.IsOwnedBy(vm.Id):
                if (!owned.IsExpired(now) && now - owned.RenewedUtc < LeaseOptions.RenewInterval)
                {
                    return lease;
                }

                var renewed = await leases.RenewAsync(key, vm.Id, cancellationToken).ConfigureAwait(false);
                if (renewed.Value is LeaseRenewed { Lease: var renewedLease })
                {
                    logger.LogDebug("Renewed the lease on volume {Volume} for VM {VmName} ({VmId}) until {ExpiresUtc:o}", key, vm.Name, vm.Id, renewedLease.ExpiresUtc);
                    return new LeaseFound(renewedLease);
                }

                return ReportUnexpected(key, vm, "renewing", ToReadResult(renewed));

            case LeaseFound { Lease: var other } when !other.IsExpired(now):
                if (_repeats.IsNew($"{key}|split|{vm.Id}|{other.OwnerVmId}"))
                {
                    logger.LogError(
                        "Volume {Volume} is attached to VM {VmName} ({VmId}), which is not off, but is leased to VM {OwnerVmName} ({OwnerVmId}) via host {OwnerHost} until {ExpiresUtc:o}. This means split-brain or a bug; changing nothing.",
                        key, vm.Name, vm.Id, other.OwnerVmName, other.OwnerVmId, other.HostName, other.ExpiresUtc);
                }

                return lease;

            case LeaseCorrupt corrupt when !corrupt.IsExpired(now):
                if (_repeats.IsNew($"{key}|corrupt"))
                {
                    logger.LogWarning(
                        "Volume {Volume} is attached to VM {VmName} ({VmId}) but its lease file is unreadable ({Reason}); treating it as held until {HeldUntilUtc:o} and changing nothing",
                        key, vm.Name, vm.Id, corrupt.Reason, corrupt.HeldUntilUtc);
                }

                return lease;

            case LeaseContended or LeaseRootUnavailable:
                return ReportUnexpected(key, vm, "reading", lease);
        }

        // No lease, an expired lease, or a corrupt one past its hold time: take it.
        var reason = DescribeFreeLease(lease);
        var acquired = await leases.TryAcquireAsync(key, vm.Id, vm.Name, cancellationToken).ConfigureAwait(false);
        if (acquired.Value is LeaseAcquired { Lease: var newLease } result)
        {
            logger.LogInformation(
                "Acquired the lease on volume {Volume} for VM {VmName} ({VmId}) ({Kind}, generation {Generation}): {Reason}",
                key, vm.Name, vm.Id, result.Kind, newLease.Generation, reason);
            return new LeaseFound(newLease);
        }

        return ReportUnexpected(key, vm, "acquiring", ToReadResult(acquired));
    }

    private async Task<LeaseReadResult> HandleOffVmAsync(VolumeContext context, VirtualMachine vm, AttachedVirtualDisk disk, LeaseReadResult lease, CancellationToken cancellationToken)
    {
        var key = context.Key;
        var removal = await hyperV.RemoveDiskAsync(vm.Id, disk, cancellationToken).ConfigureAwait(false);
        if (removal.Value is HyperVError error)
        {
            logger.LogError(
                "Could not remove volume {Volume} ({Path}) from VM {VmName} ({VmId}), which is off: {Error}. The lease is left as it is.",
                key, disk.Path, vm.Name, vm.Id, error.Message);
            return lease;
        }

        logger.LogInformation(
            "Removed volume {Volume} ({Path}, SCSI {Controller}:{Location}) from VM {VmName} ({VmId}) because the VM is off",
            key, disk.Path, disk.ControllerNumber, disk.ControllerLocation, vm.Name, vm.Id);

        var now = timeProvider.GetUtcNow();
        switch (lease.Value)
        {
            case LeaseFound { Lease: var held } when !held.IsOwnedBy(vm.Id) && !held.IsExpired(now):
                logger.LogInformation(
                    "Left the lease on volume {Volume} alone: it belongs to VM {OwnerVmName} ({OwnerVmId}) via host {OwnerHost}, which took over while VM {VmName} ({VmId}) was down",
                    key, held.OwnerVmName, held.OwnerVmId, held.HostName, vm.Name, vm.Id);
                return lease;
            case LeaseFound:
            case LeaseCorrupt c when c.IsExpired(now):
                return await ReleaseAsync(key, vm.Id, $"VM {vm.Name} ({vm.Id}) is off and no longer has the disk", cancellationToken).ConfigureAwait(false);
            case LeaseCorrupt corrupt:
                logger.LogWarning("Left the unreadable lease on volume {Volume} alone until {HeldUntilUtc:o}", key, corrupt.HeldUntilUtc);
                return lease;
            default:
                return lease;
        }
    }

    private async Task<LeaseReadResult> ReleaseStaleLeaseAsync(VolumeContext context, VirtualMachine owner, LeaseReadResult lease, CancellationToken cancellationToken)
    {
        var key = context.Key;
        if (!_allowedVms.IsAllowed(owner.Name))
        {
            if (_repeats.IsNew($"{key}|stale-not-allowed|{owner.Id}"))
            {
                logger.LogWarning(
                    "Volume {Volume} is leased to VM {VmName} ({VmId}) on this host, which doesn't have it attached, but the VM doesn't match Reconciler:AllowedVmNamePatterns; leaving the lease alone",
                    key, owner.Name, owner.Id);
            }

            return lease;
        }

        if (owner.State is VmState.Transitioning or VmState.Unknown)
        {
            logger.LogDebug("Volume {Volume}: lease owner VM {VmName} ({VmId}) is {State}; checking its stale lease next cycle", key, owner.Name, owner.Id, owner.State);
            return lease;
        }

        var reason = $"owner VM {owner.Name} ({owner.Id}) is on this host but doesn't have the disk attached";
        return await ReleaseAsync(key, owner.Id, reason, cancellationToken).ConfigureAwait(false);
    }

    private async Task<LeaseReadResult> RemoveOrphanLeaseAsync(VolumeContext context, LeaseReadResult lease, CancellationToken cancellationToken)
    {
        var key = context.Key;
        var now = timeProvider.GetUtcNow();
        if (lease.Value is not (LeaseFound or LeaseCorrupt))
        {
            return lease;
        }

        var expired = lease.Value switch
        {
            LeaseFound found => found.Lease.IsExpired(now),
            LeaseCorrupt corrupt => corrupt.IsExpired(now),
            _ => false,
        };

        if (!expired)
        {
            if (_repeats.IsNew($"{key}|orphan-live"))
            {
                logger.LogDebug("Lease {Volume} has no {DiskFile}; leaving it until it expires", key, VolumeFiles.DiskFileName(key.Name));
            }

            return lease;
        }

        var reason = $"orphan lease: there is no {VolumeFiles.DiskFileName(key.Name)} in pool folder {key.Pool} and the lease has expired";
        logger.LogWarning("Removing the lease file for volume {Volume}: {Reason}", key, reason);
        return await ReleaseAsync(key, Guid.Empty, reason, cancellationToken).ConfigureAwait(false);
    }

    private async Task<LeaseReadResult> ReleaseAsync(VolumeKey key, Guid vmId, string reason, CancellationToken cancellationToken)
    {
        var released = await leases.ReleaseAsync(key, vmId, cancellationToken).ConfigureAwait(false);
        switch (released.Value)
        {
            case LeaseReleased { Previous: var previous }:
                logger.LogInformation(
                    "Released the lease on volume {Volume} (was VM {OwnerVmName} ({OwnerVmId}), generation {Generation}): {Reason}",
                    key, previous?.OwnerVmName ?? "unknown", previous?.OwnerVmId, previous?.Generation, reason);
                return new NoLease();
            case NoLease:
                return new NoLease();
            default:
                var result = ToReadResult(released);
                if (_repeats.IsNew($"{key}|release-failed"))
                {
                    logger.LogWarning("Did not release the lease on volume {Volume} ({Reason}): {Result}", key, reason, Describe(result));
                }

                return result;
        }
    }

    private LeaseReadResult ReportUnexpected(VolumeKey key, VirtualMachine vm, string activity, LeaseReadResult result)
    {
        switch (result.Value)
        {
            case LeaseFound { Lease: var other } when !other.IsOwnedBy(vm.Id):
                logger.LogError(
                    "While {Activity} the lease on volume {Volume} for VM {VmName} ({VmId}), found it held by VM {OwnerVmName} ({OwnerVmId}) via host {OwnerHost} until {ExpiresUtc:o}. Changing nothing.",
                    activity, key, vm.Name, vm.Id, other.OwnerVmName, other.OwnerVmId, other.HostName, other.ExpiresUtc);
                break;
            default:
                if (_repeats.IsNew($"{key}|unexpected|{activity}"))
                {
                    logger.LogWarning("Problem {Activity} the lease on volume {Volume} for VM {VmName} ({VmId}): {Result}; retrying next cycle",
                        activity, key, vm.Name, vm.Id, Describe(result));
                }

                break;
        }

        return result;
    }

    private VolumeSnapshot Snapshot(VolumeContext context, LeaseReadResult lease) => new(
        context.Key.Pool,
        context.Key.Name,
        VolumeFiles.DiskPath(context.Root, context.Key),
        context.DiskFile is not null,
        context.DiskFile is { } file ? SafeLength(file) : null,
        context.VirtualSizeBytes,
        context.Attachments
            .Select(a => new VolumeAttachment(a.Vm.Id, a.Vm.Name, a.Vm.State, a.Disk.Path, a.Disk.ControllerNumber, a.Disk.ControllerLocation, a.Disk.ControllerVmbusId, a.Chain))
            .ToList(),
        LeaseSnapshot.From(lease, timeProvider.GetUtcNow()),
        context.Children);

    private static long? SafeLength(FileInfo file)
    {
        try
        {
            return file.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string DescribeFreeLease(LeaseReadResult lease) => lease.Value switch
    {
        LeaseFound { Lease: var expired } => $"the lease of VM {expired.OwnerVmName} ({expired.OwnerVmId}) expired at {expired.ExpiresUtc:o}",
        LeaseCorrupt corrupt => $"the unreadable lease passed its hold time at {corrupt.HeldUntilUtc:o} ({corrupt.Reason})",
        _ => "the volume had no lease",
    };

    private static string Describe(LeaseReadResult result) => result.Value switch
    {
        LeaseFound found => $"held by VM {found.Lease.OwnerVmName} ({found.Lease.OwnerVmId}) until {found.Lease.ExpiresUtc:o}",
        NoLease => "no lease",
        LeaseCorrupt corrupt => $"unreadable ({corrupt.Reason}), held until {corrupt.HeldUntilUtc:o}",
        LeaseContended contended => $"contended ({contended.Reason})",
        LeaseRootUnavailable unavailable => $"VHDX root unavailable ({unavailable.Reason})",
        _ => "unknown",
    };

    private static LeaseReadResult ToReadResult(LeaseAcquireResult result) => result.Value switch
    {
        LeaseAcquired acquired => new LeaseFound(acquired.Lease),
        LeaseHeldByOther held => new LeaseFound(held.Lease),
        LeaseCorrupt corrupt => corrupt,
        LeaseContended contended => contended,
        LeaseRootUnavailable unavailable => unavailable,
        _ => new LeaseContended("no result"),
    };

    private static LeaseReadResult ToReadResult(LeaseRenewResult result) => result.Value switch
    {
        LeaseRenewed renewed => new LeaseFound(renewed.Lease),
        NoLease none => none,
        LeaseHeldByOther held => new LeaseFound(held.Lease),
        LeaseCorrupt corrupt => corrupt,
        LeaseContended contended => contended,
        LeaseRootUnavailable unavailable => unavailable,
        _ => new LeaseContended("no result"),
    };

    private static LeaseReadResult ToReadResult(LeaseReleaseResult result) => result.Value switch
    {
        LeaseReleased => new NoLease(),
        NoLease none => none,
        LeaseHeldByOther held => new LeaseFound(held.Lease),
        LeaseCorrupt corrupt => corrupt,
        LeaseContended contended => contended,
        LeaseRootUnavailable unavailable => unavailable,
        _ => new LeaseContended("no result"),
    };
}
