using System.Collections.Concurrent;
using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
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
    ILogger<VolumeReconciler> logger,
    LeaseHoldState? holdState = null,
    HostIdentity? host = null) : BackgroundService
{
    private readonly LeaseHoldState _holdState = holdState ?? new LeaseHoldState();
    private readonly string _hostName = (host ?? new HostIdentity()).HostName;
    private readonly TimedSuppressor _unavailableWarnings = new(timeProvider, UnavailableWarningInterval);
    private List<HeldVolumeLease> _cycleHolds = [];
    private int _failedListings;
    private DateTimeOffset? _firstFailure;
    private bool _alarmed;
    private int _cycleNumber;
    private bool _seedWarned;
    private readonly Dictionary<string, HostStatus?> _hostStatuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(VolumeKey Key, string Host), DateTimeOffset> _pinHostGoneSince = [];
    private readonly HashSet<(VolumeKey Key, string Host)> _pinHostGoneWarned = [];
    private readonly HashSet<(VolumeKey Key, string Host)> _pinHostGoneSeen = [];

    /// <summary>A pinned lease whose host has had no live status this long gets a Warning (re-review nit 4).</summary>
    public static readonly TimeSpan PinHostGoneWarningAfter = TimeSpan.FromHours(1);
    private (TimeSpan Ttl, TimeSpan Renew, int Interval, TimeSpan Budget)? _timingsChecked;

    /// <summary>While this host can't list its VMs, the Warning that it still holds leases repeats this often.</summary>
    public static readonly TimeSpan UnavailableWarningInterval = TimeSpan.FromMinutes(15);

    /// <summary>The "Hyper-V not answering" alarm fires after this many failed listings in a row, or <see cref="AlarmAfter"/>.</summary>
    public const int AlarmAfterFailures = 2;

    public static readonly TimeSpan AlarmAfter = TimeSpan.FromSeconds(60);

    /// <summary>How long a cycle waits for a volume a request holds before renewing its lease without the lock.</summary>
    public static readonly TimeSpan DefaultVolumeLockWait = TimeSpan.FromSeconds(3);

    /// <summary>See <see cref="DefaultVolumeLockWait"/> (tests shorten it).</summary>
    internal TimeSpan VolumeLockWait { get; init; } = DefaultVolumeLockWait;

    private readonly SemaphoreSlim _cycleLock = new(1, 1);
    private readonly RepeatSuppressor _repeats = new();

    /// <summary>
    /// How long a lease this host pinned may name it after the VM left before that is warned about. A quick migration
    /// of a saved VM looks the same at first: the destination's agent re-pins the lease with its own host name at its
    /// next cycle (test cluster, 2026-12-13: the source warned 0.1 s before the destination took it over).
    /// </summary>
    public static readonly TimeSpan PinnedOwnerGoneGrace = TimeSpan.FromMinutes(2);

    /// <summary>When this host first saw each of its pinned leases with the VM no longer here (see <see cref="PinnedOwnerGoneGrace"/>).</summary>
    private readonly ConcurrentDictionary<VolumeKey, DateTimeOffset> _pinnedOwnerGoneSince = new();
    private VmNamePatterns _allowedVms = new(reconcilerOptions.CurrentValue.EffectiveAllowedVmNamePatterns);
    private IReadOnlyList<string>? _allowedPatterns;
    private bool _inactive;
    private readonly VirtualDiskSizeCache _sizes = new(hyperV);
    private readonly HashSet<VolumeKey> _unreadableSizes = [];

    /// <summary>Read live: cluster.json changes apply from the next cycle.</summary>
    private ReconcilerOptions Options => reconcilerOptions.CurrentValue;

    private LeasesOptions LeaseOptions => leaseOptionsMonitor.CurrentValue;
    private readonly CheckpointInspector _checkpoints = new(hyperV);
    private readonly TimedSuppressor _chainErrors = new(timeProvider, ChainErrorInterval);
    private HashSet<VolumeKey> _chained = [];
    private bool _paused;

    /// <summary>Errors about a chained volume that needs a human repeat at most this often.</summary>
    public static readonly TimeSpan ChainErrorInterval = TimeSpan.FromMinutes(10);

    /// <summary>Volumes whose chain Warning was logged (a chain another host's VM holds the lease for is only Debug).</summary>
    private readonly HashSet<VolumeKey> _chainWarned = [];

    /// <summary>
    /// A lease that stays contended (another host keeps the file open through every retry) in this many cycles in a row
    /// gets the "Problem … the lease" Warning; before that, Debug. On a busy, slow CSV a contended cycle now and then is
    /// normal (test cluster, 2026-12-15).
    /// </summary>
    public const int ContendedWarnAfterCycles = 3;

    private readonly ConditionAge<VolumeKey> _contended = new(timeProvider);

    /// <summary>
    /// Checkpoint files that no VM on this host uses get their Error only after this long. While <c>Checkpoint-VM</c>
    /// runs on slow storage, Hyper-V creates the <c>.avhdx</c> well before the VM's listing shows the chain (test cluster,
    /// 2026-12-15: one cycle in that window logged the Error on the VM's own host).
    /// </summary>
    public static readonly TimeSpan OrphanCheckpointGrace = TimeSpan.FromMinutes(2);

    private readonly ConditionAge<VolumeKey> _orphanChildren = new(timeProvider);

    /// <summary>
    /// Removing a disk from an off VM that keeps failing (the VM is still off) is a Warning first and an Error only after
    /// this long: during a failover the cluster registers the VM as off for a moment before starting it, and Hyper-V
    /// refuses the removal (test cluster, 2026-12-15: <c>RemoveResourceSettings returned 32775</c>, running 10 s later).
    /// </summary>
    public static readonly TimeSpan OffVmRemovalErrorGrace = TimeSpan.FromMinutes(2);

    private readonly ConditionAge<(VolumeKey Key, Guid VmId)> _offRemovalFailing = new(timeProvider);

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
            _contended.EndCycle();
            _orphanChildren.EndCycle();
            _offRemovalFailing.EndCycle();
            _cycleLock.Release();
        }
    }

    private async Task RunCycleCoreAsync(CancellationToken cancellationToken)
    {
        // Volumes changed by requests after this point are skipped this cycle (see VolumeLocks).
        var cycleStamp = volumeLocks.CurrentStamp;
        var requestHoldMark = _holdState.RequestHoldMark;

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

        // Review item 1: while this cycle runs (a hung listing, a hung disk removal: up to minutes), the hold set is
        // renewed on its own timer, so no single Hyper-V call can hold a renewal up past the TTL.
        using var tickerStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ticker = HoldTickerAsync(scan, tickerStop.Token);
        try
        {
            if (await RunCycleWithScanAsync(root, scan, cycleStamp, cancellationToken).ConfigureAwait(false))
            {
                // A complete cycle judged every lease a request added before it started: it holds them itself now.
                _holdState.ClearRequestHolds(requestHoldMark);
            }
        }
        finally
        {
            await tickerStop.CancelAsync().ConfigureAwait(false);
            await ticker.ConfigureAwait(false);
        }
    }

    /// <returns>True when the cycle was complete (a good listing, no abort).</returns>
    private async Task<bool> RunCycleWithScanAsync(string root, RootScan scan, long cycleStamp, CancellationToken cancellationToken)
    {

        // 3. VMs on this host, their pools, and the managed disks attached to them. A listing that fails, times out or
        // is refused by the guard (another one is stuck) makes this a hold-only cycle: keep renewing exactly what the
        // last good cycle held, change nothing else. "Can't see" never becomes "free".
        var health = hyperV as IHyperVCallHealth;
        WarnIfTimingsTooTight(health);
        var timeoutsBefore = health?.TimedOutCalls ?? 0;
        var query = await hyperV.GetVirtualMachinesAsync(cancellationToken).ConfigureAwait(false);
        if (query.Value is not VirtualMachineList vmList)
        {
            var message = query.Value is HyperVError error ? error.Message : "no result";
            await HoldOnlyAsync(scan, message, cancellationToken).ConfigureAwait(false);
            return false;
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

        // A timeout while binding the attached disks (the chain walk) drives lease decisions: the cycle is hold-only
        // (amendment S2). The listing itself answered, so the alarm names the call that didn't.
        string TimeoutReason() => $"a Hyper-V call timed out during this cycle ({health?.LastTimedOut ?? "unknown"})";
        if (health is not null && health.TimedOutCalls != timeoutsBefore)
        {
            await HoldOnlyAsync(scan, TimeoutReason(), cancellationToken).ConfigureAwait(false);
            return false;
        }

        WarnAboutCheckpointSettings(vmList.Machines, attachments);
        WarnAboutStopActions(vmList.Machines, attachments);

        // Item 3: a timeout reading checkpoint children or virtual sizes only makes that volume's chain (taken by name,
        // so refusing) or size unknown; it never freezes the cycle. Only timeouts after this point abort it.
        var (children, unconfirmedChildren) = await FindCheckpointChildrenAsync(root, scan, cancellationToken).ConfigureAwait(false);
        var virtualSizes = await ReadVirtualSizesAsync(scan, cancellationToken).ConfigureAwait(false);
        var timeoutsBeforeVolumes = health?.TimedOutCalls ?? 0;
        bool TimedOutThisCycle() => health is not null && health.TimedOutCalls != timeoutsBeforeVolumes;

        var previousHolds = _holdState.Holds;
        _cycleHolds = [];
        var aborted = false;

        // 4-6. Each volume independently, under its in-process lock. The order rotates every cycle, so one slow volume
        // isn't always first (a timeout on it would otherwise make every cycle hold-only from the start).
        var ordered = scan.Disks.Keys.Concat(scan.Leases).Concat(attachments.Keys).Concat(children.Keys).Distinct().Order().ToList();
        var offset = ordered.Count == 0 ? 0 : _cycleNumber++ % ordered.Count;
        var keys = ordered.Skip(offset).Concat(ordered.Take(offset)).ToList();
        var snapshots = new List<VolumeSnapshot>(keys.Count);
        _hostStatuses.Clear();
        _pinHostGoneSeen.Clear();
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

            VolumeSnapshot snapshot;
            try
            {
                aborted = aborted || TimedOutThisCycle();
                if (aborted)
                {
                    // After the first timeout in the per-volume step the rest of the cycle only holds (amendment S2).
                    snapshot = Snapshot(context, await HoldVolumeAsync(context, previousHolds, cancellationToken).ConfigureAwait(false));
                }
                else
                {
                    using var volumeLock = await volumeLocks.TryAcquireAsync(key, VolumeLockWait, cancellationToken).ConfigureAwait(false);
                    if (volumeLock is null || volumeLocks.ChangedSince(key, cycleStamp))
                    {
                        // A request holds the volume, or changed it after this cycle's scan and VM listing: our view is stale.
                        // Only renew what this host already holds for the same VM (amendment S1): never acquire or release.
                        logger.LogDebug("Volume {Volume} is busy or changed during this cycle; only renewing this host's own lease, checking it fully next cycle", key);
                        snapshot = Snapshot(context, await RenewOwnedOnlyAsync(context, cancellationToken).ConfigureAwait(false));
                    }
                    else
                    {
                        snapshot = await ReconcileVolumeAsync(context, cancellationToken).ConfigureAwait(false);
                    }
                }

                if (snapshot.Lease.Status == LeaseStatus.Unknown)
                {
                    CarryHolds(key, previousHolds);
                }

                snapshots.Add(snapshot);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Reconciling volume {Volume} failed; continuing with the other volumes", key);
                CarryHolds(key, previousHolds);
                snapshot = Snapshot(context, new LeaseContended(ex.Message));
                snapshots.Add(snapshot);
            }

            // After the volume's step, so the lease as it now is decides how loud a chain is: one another host's VM
            // holds the lease for is that host's to report.
            ReportChainTransition(context, snapshot.Lease);
            ReportUnconfirmedChildren(context, unconfirmedChildren.GetValueOrDefault(key), snapshot.Lease);
        }

        // An aborted cycle counts towards the alarm like a failed listing; a complete one clears it.
        var cycleHolds = new LeaseHolds(
            timeProvider.GetUtcNow(),
            vmList.Machines.ToDictionary(vm => vm.Id, vm => new HeldVm(vm.Id, vm.Name, vm.State, vm.StopAction)),
            [.. _cycleHolds.Distinct()],
            Seeded: false);
        if (aborted)
        {
            ReportListingFailure(TimeoutReason(), timeProvider.GetUtcNow(), cycleHolds);
        }
        else
        {
            ListingSucceeded();
        }

        // Exactly what this cycle held: the set a hold-only cycle renews if Hyper-V stops answering.
        _holdState.Publish(cycleHolds);

        // Chains that cleared: their volumes are back to normal (the Information line was logged above).
        _chained = chainedNow;
        _chainWarned.IntersectWith(chainedNow);

        // Pins whose host came back (or that went away) are forgotten, so a later loss is reported again.
        foreach (var gone in _pinHostGoneSince.Keys.Where(k => !_pinHostGoneSeen.Contains(k)).ToList())
        {
            _pinHostGoneSince.Remove(gone);
            _pinHostGoneWarned.Remove(gone);
        }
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
        inventory.Publish(new VolumeInventorySnapshot(timeProvider.GetUtcNow(), root, snapshots, usage, vmPools, _holdState.HyperVUnavailableSince));
        return !aborted;
    }

    /// <summary>
    /// Review item 1: the hold ticker. Every half renew interval while a cycle runs, the hold set (the last good cycle's,
    /// seeded from this host's live lease files if there is none yet) is renewed where due, independently of whatever
    /// Hyper-V call the cycle is waiting on. Never changes the hold set itself (the cycle does), never waits for a volume
    /// the cycle is working on (it renews that one itself), logs quietly. Ends with the cycle; never throws.
    /// </summary>
    private async Task HoldTickerAsync(RootScan scan, CancellationToken stop)
    {
        var warned = new HashSet<VolumeKey>();
        try
        {
            while (true)
            {
                await Task.Delay(LeaseOptions.RenewInterval / 2, timeProvider, stop).ConfigureAwait(false);

                // Seeded quietly: a slow but healthy first listing isn't an outage (the hold-only cycle warns).
                var holds = _holdState.Holds ?? await SeedHoldsAsync(scan, stop, quiet: true).ConfigureAwait(false);
                foreach (var held in holds.Leases.Concat(_holdState.RequestHolds).Distinct())
                {
                    try
                    {
                        using var volumeLock = await volumeLocks.TryAcquireAsync(held.Key, TimeSpan.Zero, stop).ConfigureAwait(false);
                        if (volumeLock is not null)
                        {
                            await HoldLeaseAsync(held, stop, quiet: true).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
                    {
                        // One lease failing never stops the others (nit 3); once per volume per cycle (ticker-local).
                        if (warned.Add(held.Key))
                        {
                            logger.LogWarning(ex, "Renewing the held lease on volume {Volume} during the reconcile cycle failed; continuing with the others", held.Key);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Renewing held leases during the reconcile cycle failed; the cycle renews them itself");
        }
    }

    /// <summary>
    /// Review item 1: at startup and whenever the timings change (a cluster.json apply), a Warning when a lease could
    /// lapse while one Hyper-V call hangs: TTL − renew interval ≤ the call budget (timeout + 5 s) + the reconcile interval.
    /// </summary>
    private void WarnIfTimingsTooTight(IHyperVCallHealth? health)
    {
        if (health is null)
        {
            return;
        }

        var timings = (LeaseOptions.Ttl, LeaseOptions.RenewInterval, Options.IntervalSeconds, health.CallBudget);
        if (_timingsChecked == timings)
        {
            return;
        }

        _timingsChecked = timings;
        var slack = LeaseOptions.Ttl - LeaseOptions.RenewInterval;
        var worst = health.CallBudget + TimeSpan.FromSeconds(Options.IntervalSeconds);
        if (slack <= worst)
        {
            logger.LogWarning(
                "Leases:TtlSeconds ({Ttl} s) minus Leases:RenewIntervalSeconds ({Renew} s) is {Slack} s, not more than Agent:HyperVTimeoutSeconds + 5 s + Reconciler:IntervalSeconds ({Worst} s): a lease renewal can come late while a Hyper-V call hangs. The agent renews held leases while a listing is pending and revives its own barely-expired leases, but another host could take a lapsed one in that window. Raise TtlSeconds or lower HyperVTimeoutSeconds.",
                LeaseOptions.TtlSeconds, LeaseOptions.RenewIntervalSeconds, slack.TotalSeconds, worst.TotalSeconds);
        }
    }

    /// <summary>
    /// The hold-only cycle (plan 06 C), when this host can't list its VMs (failed, timed out, or refused while another
    /// call is stuck) or a Hyper-V call timed out mid-cycle: renew exactly the leases the last good cycle held, where this
    /// host still owns them; nothing else (no acquire, detach, release, orphan clean-up or pool folder). With no good
    /// cycle yet (the agent restarted while VMMS is stuck), the set is seeded from this host's own live lease files.
    /// The inventory is republished from the last good one, marked with when Hyper-V stopped answering.
    /// </summary>
    private async Task HoldOnlyAsync(RootScan scan, string reason, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var holds = _holdState.Holds ?? await SeedHoldsAsync(scan, cancellationToken).ConfigureAwait(false);
        if (holds.Seeded && !_seedWarned)
        {
            _seedWarned = true;
            logger.LogWarning(
                "No VM listing has succeeded since the agent started: holding this host's {Count} live lease(s) for {VmCount} VM(s), taken from the lease files, until Hyper-V answers",
                holds.Leases.Count, holds.Vms.Count);
        }

        ReportListingFailure(reason, now, holds);

        var kept = new List<HeldVolumeLease>();
        var current = new Dictionary<VolumeKey, LeaseReadResult>();
        foreach (var held in holds.Leases.Concat(_holdState.RequestHolds).Distinct())
        {
            try
            {
                var (keep, lease) = await HoldLeaseAsync(held, cancellationToken).ConfigureAwait(false);
                if (keep)
                {
                    kept.Add(held);
                }

                current[held.Key] = lease;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // One lease failing never stops the others; it stays held (we couldn't tell otherwise).
                kept.Add(held);
                if (_repeats.IsNew($"{held.Key}|hold-threw"))
                {
                    logger.LogWarning(ex, "Holding the lease on volume {Volume} failed; still holding it, continuing with the others", held.Key);
                }
            }
        }

        _holdState.Publish(holds with { Leases = kept });
        if (inventory.Current is { } last)
        {
            var volumes = last.Volumes
                .Select(v => current.TryGetValue(v.Key, out var lease) ? v with { Lease = LeaseSnapshot.From(lease, now) } : v)
                .ToList();
            inventory.Publish(last with { TakenUtc = now, Volumes = volumes, HyperVUnavailableSince = _holdState.HyperVUnavailableSince });
        }
    }

    /// <summary>
    /// A volume after the cycle aborted at a timeout (item 5): the previous cycle's holds on it, plus a lease this cycle's
    /// listing shows this host holding (owner a VM here that has the disk and isn't off, host this host, not expired),
    /// renewed when due; nothing else.
    /// </summary>
    private async Task<LeaseReadResult> HoldVolumeAsync(VolumeContext context, LeaseHolds? holds, CancellationToken cancellationToken)
    {
        var key = context.Key;
        LeaseReadResult? last = null;
        foreach (var held in holds?.Leases.Where(l => l.Key == key) ?? [])
        {
            var (keep, lease) = await HoldLeaseAsync(held, cancellationToken).ConfigureAwait(false);
            if (keep)
            {
                _cycleHolds.Add(held);
            }

            last = lease;
        }

        var current = last ?? await leases.ReadAsync(key, cancellationToken).ConfigureAwait(false);
        if (current.Value is LeaseFound { Lease: var seen }
            && IsThisHost(seen)
            && !seen.IsExpired(timeProvider.GetUtcNow())
            && context.Attachments.FirstOrDefault(a => a.Vm.Id == seen.OwnerVmId && !a.Vm.IsOff) is { Vm: var vm }
            && !_cycleHolds.Any(h => h.Key == key && h.VmId == vm.Id))
        {
            var fresh = new HeldVolumeLease(key, vm.Id, vm.Name);
            var (keep, lease) = await HoldLeaseAsync(fresh, cancellationToken).ConfigureAwait(false);
            if (keep)
            {
                _cycleHolds.Add(fresh);
            }

            current = lease;
        }

        return current;
    }

    /// <summary>
    /// One held lease in a hold-only step: renewed when due, only while its owner is still the held VM and its host this
    /// host (<see cref="ILeaseStore.RenewIfHostAsync"/>, decided inside the exclusive handle: no ping-pong with a
    /// migration destination); a pinned lease stays pinned. An expired lease is never revived. Returns whether to keep
    /// holding it, and the lease as it now is.
    /// </summary>
    /// <param name="quiet">From the hold ticker (another thread than the cycle): Debug logs only, no repeat suppressor.</param>
    private async Task<(bool Keep, LeaseReadResult Lease)> HoldLeaseAsync(HeldVolumeLease held, CancellationToken cancellationToken, bool quiet = false)
    {
        var key = held.Key;
        // A request can't be changing it (Hyper-V is down), but don't wait long if one holds it: the store is atomic anyway.
        // (The ticker takes the lock itself, without waiting.)
        using var volumeLock = quiet ? null : await volumeLocks.TryAcquireAsync(key, VolumeLockWait, cancellationToken).ConfigureAwait(false);
        if (quiet)
        {
            return await RenewHeldQuietlyAsync(held, cancellationToken).ConfigureAwait(false);
        }

        var now = timeProvider.GetUtcNow();
        var lease = await leases.ReadAsync(key, cancellationToken).ConfigureAwait(false);
        switch (lease.Value)
        {
            case LeaseFound { Lease: var owned } when owned.IsOwnedBy(held.VmId) && string.Equals(owned.HostName, _hostName, StringComparison.OrdinalIgnoreCase):
                if (owned.IsExpired(now) && now - owned.ExpiresUtc >= RevivalGrace)
                {
                    logger.LogWarning(
                        "The lease on volume {Volume} for VM {VmName} ({VmId}) expired at {ExpiresUtc:o}, longer than a TTL ago, while Hyper-V wasn't answering; not reviving it",
                        key, held.VmName, held.VmId, owned.ExpiresUtc);
                    return (false, lease);
                }

                if (!owned.IsExpired(now) && now - owned.RenewedUtc < LeaseOptions.RenewInterval)
                {
                    return (true, lease);
                }

                // A barely-expired own lease (this host let it lapse, e.g. while a hung Hyper-V call held the cycle up)
                // is renewed: owner and host are checked unchanged inside the exclusive handle, so nobody else took it.
                var renewed = await leases.RenewIfHostAsync(key, held.VmId, RevivalGrace, cancellationToken).ConfigureAwait(false);
                switch (renewed.Value)
                {
                    case LeaseRenewed { Lease: var renewedLease }:
                        logger.LogDebug("Held the lease on volume {Volume} for VM {VmName} ({VmId}) while Hyper-V isn't answering{Until}",
                            key, held.VmName, held.VmId, renewedLease.IsPinned ? " (pinned)" : $", until {renewedLease.ExpiresUtc:o}");
                        return (true, new LeaseFound(renewedLease));
                    case LeaseContended or LeaseRootUnavailable:
                        if (_repeats.IsNew($"{key}|hold-failed"))
                        {
                            logger.LogWarning("Could not renew the held lease on volume {Volume} for VM {VmName} ({VmId}) this cycle: {Result}; retrying",
                                key, held.VmName, held.VmId, Describe(ToReadResult(renewed)));
                        }

                        return (true, lease);
                    default:
                        logger.LogInformation("Stopped holding the lease on volume {Volume} for VM {VmName} ({VmId}): {Result}",
                            key, held.VmName, held.VmId, Describe(ToReadResult(renewed)));
                        return (false, ToReadResult(renewed));
                }

            case LeaseContended or LeaseRootUnavailable:
                if (_repeats.IsNew($"{key}|hold-failed"))
                {
                    logger.LogWarning("Could not read the held lease on volume {Volume} this cycle: {Result}; retrying", key, Describe(lease));
                }

                return (true, lease);

            default:
                // Released, taken over (another VM, or this VM via another host after a migration), or unreadable.
                logger.LogInformation("Stopped holding the lease on volume {Volume} for VM {VmName} ({VmId}): it is now {Result}",
                    key, held.VmName, held.VmId, Describe(lease));
                return (false, lease);
        }
    }

    /// <summary>The ticker's renewal: the same rules as <see cref="HoldLeaseAsync"/>, Debug logs only.</summary>
    private async Task<(bool Keep, LeaseReadResult Lease)> RenewHeldQuietlyAsync(HeldVolumeLease held, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var lease = await leases.ReadAsync(held.Key, cancellationToken).ConfigureAwait(false);
        if (lease.Value is not LeaseFound { Lease: var owned } || !owned.IsOwnedBy(held.VmId) || !IsThisHost(owned)
            || (owned.IsExpired(now) && now - owned.ExpiresUtc >= RevivalGrace)
            || (!owned.IsExpired(now) && now - owned.RenewedUtc < LeaseOptions.RenewInterval))
        {
            return (true, lease);
        }

        var renewed = await leases.RenewIfHostAsync(held.Key, held.VmId, RevivalGrace, cancellationToken).ConfigureAwait(false);
        logger.LogDebug("Renewed the held lease on volume {Volume} for VM {VmName} ({VmId}) while the cycle waits: {Result}",
            held.Key, held.VmName, held.VmId, Describe(ToReadResult(renewed)));
        return (true, ToReadResult(renewed));
    }

    /// <summary>
    /// After a restart with no good listing yet: this host's own live leases (host name = this host, not expired). Their
    /// owners weren't off when last renewed. Expired leases are never revived.
    /// </summary>
    private async Task<LeaseHolds> SeedHoldsAsync(RootScan scan, CancellationToken cancellationToken, bool quiet = false)
    {
        var now = timeProvider.GetUtcNow();
        var seeded = new List<HeldVolumeLease>();
        foreach (var key in scan.Leases.Order())
        {
            if ((await leases.ReadAsync(key, cancellationToken).ConfigureAwait(false)).Value is LeaseFound { Lease: var lease }
                && string.Equals(lease.HostName, _hostName, StringComparison.OrdinalIgnoreCase)
                && !lease.IsExpired(now))
            {
                seeded.Add(new HeldVolumeLease(key, lease.OwnerVmId, lease.OwnerVmName));
            }
        }

        var vms = seeded
            .DistinctBy(l => l.VmId)
            .ToDictionary(l => l.VmId, l => new HeldVm(l.VmId, l.VmName, VmState.Unknown, VmAutomaticStopAction.Unknown));
        // The Warning is the hold-only cycle's (once a listing has actually failed); seeding itself is quiet.
        logger.LogDebug("Seeded the hold set from this host's {Count} live lease file(s) for {VmCount} VM(s)", seeded.Count, vms.Count);
        var holds = new LeaseHolds(null, vms, seeded, Seeded: true);
        _holdState.Publish(holds);
        return holds;
    }

    /// <summary>
    /// A listing failed: the alarm (nit 16: after <see cref="AlarmAfterFailures"/> in a row or <see cref="AlarmAfter"/>) is
    /// one Error, then a Warning every <see cref="UnavailableWarningInterval"/> while it lasts; before it, one Warning.
    /// </summary>
    private void ReportListingFailure(string reason, DateTimeOffset now, LeaseHolds holds)
    {
        _failedListings++;
        _firstFailure ??= now;
        var vmCount = holds.Leases.Select(l => l.VmId).Distinct().Count();
        var from = holds.ListedUtc is { } listed
            ? "the listing at " + listed.ToString("o", System.Globalization.CultureInfo.InvariantCulture)
            : "the lease files (no listing since the agent started)";
        if (!_alarmed && (_failedListings >= AlarmAfterFailures || now - _firstFailure >= AlarmAfter))
        {
            _alarmed = true;
            _unavailableWarnings.ShouldLog("unavailable");
            logger.LogError(
                "Hyper-V isn't answering on this host since {Since:o} ({Reason}). Holding {Count} lease(s) for {VmCount} VM(s) taken from {HoldsFrom}, and changing nothing else: no acquire, detach, release or clean-up until Hyper-V answers. Volumes on this host can't be attached or detached meanwhile. See the runbook: Hyper-V not answering.",
                _firstFailure, reason, holds.Leases.Count, vmCount, from);
            _holdState.SetUnavailableSince(_firstFailure);
        }
        else if (_alarmed && _unavailableWarnings.ShouldLog("unavailable"))
        {
            logger.LogWarning(
                "Hyper-V still isn't answering (since {Since:o}; {Reason}): still holding {Count} lease(s) for {VmCount} VM(s) taken from {HoldsFrom}. Volumes on this host can't be attached or detached until Hyper-V answers.",
                _firstFailure, reason, holds.Leases.Count, vmCount, from);
        }
        else if (!_alarmed && _repeats.IsNew("hyperv-not-answering"))
        {
            logger.LogWarning("Hyper-V didn't answer ({Reason}); only holding this host's leases this cycle", reason);
        }
    }

    private void ListingSucceeded()
    {
        if (_alarmed)
        {
            logger.LogInformation("Hyper-V answers again (it didn't from {Since:o}); normal reconciling resumes", _firstFailure);
        }

        _alarmed = false;
        _failedListings = 0;
        _firstFailure = null;
        _unavailableWarnings.Clear("unavailable");
        _holdState.SetUnavailableSince(null);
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

        return new VmSnapshot(vm.Id, vm.Name, vm.State, assignment, vm.Scsi, vm.Checkpoints, vm.StopAction);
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

    /// <summary>
    /// Once per VM (while it lasts): a VM with HyperVolume disks whose automatic stop action isn't ShutDown (owner
    /// decision B4 (b)). Save keeps the volumes' state in the saved memory across a host reboot (the leases are pinned
    /// at PRESHUTDOWN and while it is saved, so its volumes stay held until it is resumed or turned off); TurnOff loses
    /// unwritten data.
    /// </summary>
    private void WarnAboutStopActions(IEnumerable<VirtualMachine> machines, Dictionary<VolumeKey, List<Attachment>> attachments)
    {
        var withDisks = attachments.Values.SelectMany(list => list).Select(a => a.Vm.Id).ToHashSet();
        foreach (var vm in machines.Where(vm => withDisks.Contains(vm.Id) && vm.StopAction is VmAutomaticStopAction.Save or VmAutomaticStopAction.TurnOff))
        {
            if (_repeats.IsNew($"stop-action|{vm.Id}|{vm.StopAction}"))
            {
                logger.LogWarning(
                    vm.StopAction == VmAutomaticStopAction.Save
                        ? "VM {VmName} ({VmId}) has HyperVolume disks and its automatic stop action is {StopAction}: a host shutdown saves it with its volumes' state in memory, so its volumes stay held (leases pinned) until it is resumed or turned off. Node VMs should shut down cleanly. Hyper-V changes the stop action only while the VM is off: drain the node, shut the VM down, run Set-VM -Name '{VmName}' -AutomaticStopAction ShutDown, then start it and uncordon the node."
                        : "VM {VmName} ({VmId}) has HyperVolume disks and its automatic stop action is {StopAction}: a host shutdown cuts its power and loses data not yet written to its volumes. Node VMs should shut down cleanly. Hyper-V changes the stop action only while the VM is off: drain the node, shut the VM down, run Set-VM -Name '{VmName}' -AutomaticStopAction ShutDown, then start it and uncordon the node.",
                    vm.Name, vm.Id, vm.StopAction, vm.Name);
            }
        }
    }

    /// <summary>
    /// Checkpoint <c>.avhdx</c> files in each pool folder, grouped by the volume they descend from; and, separately, the
    /// ones whose chain Hyper-V couldn't read (taken by name), reported once the volume's lease is known
    /// (<see cref="ReportUnconfirmedChildren"/>).
    /// </summary>
    private async Task<(Dictionary<VolumeKey, List<string>> Children, Dictionary<VolumeKey, List<string>> Unconfirmed)> FindCheckpointChildrenAsync(
        string root, RootScan scan, CancellationToken cancellationToken)
    {
        var byVolume = new Dictionary<VolumeKey, List<string>>();
        var unconfirmed = new Dictionary<VolumeKey, List<string>>();
        foreach (var pool in scan.PoolFolders.Order(StringComparer.Ordinal))
        {
            foreach (var child in await _checkpoints.FindChildrenAsync(root, VolumeFiles.PoolPath(root, pool), cancellationToken).ConfigureAwait(false))
            {
                if (!byVolume.TryGetValue(child.Volume, out var list))
                {
                    byVolume[child.Volume] = list = [];
                }

                list.Add(child.Path);
                if (!child.Confirmed)
                {
                    if (!unconfirmed.TryGetValue(child.Volume, out var guessed))
                    {
                        unconfirmed[child.Volume] = guessed = [];
                    }

                    guessed.Add(child.Path);
                }
            }
        }

        return (byVolume, unconfirmed);
    }

    /// <summary>
    /// Checkpoint files whose chain Hyper-V couldn't read, so they were taken by name (refusing is safe). Warning once
    /// while it lasts, except when a live lease names a VM that isn't on this host: that VM's host has the file open
    /// (which is why this host can't read it) and reports the chain itself, so Debug. Logging only: the volume is treated
    /// as chained either way.
    /// </summary>
    private void ReportUnconfirmedChildren(VolumeContext context, IReadOnlyList<string>? files, LeaseSnapshot lease)
    {
        var elsewhere = IsLeasedElsewhere(context, lease);
        foreach (var file in files ?? [])
        {
            if (!_repeats.IsNew($"child-unconfirmed|{file}|{(elsewhere ? "elsewhere" : "here")}"))
            {
                continue;
            }

            if (elsewhere)
            {
                logger.LogDebug(
                    "Cannot read the checkpoint chain of {File}; going by its name, treating volume {Volume} as in a checkpoint chain (VM {OwnerVmName} on host {OwnerHost} holds its lease and has the file open; that host reports it)",
                    file, context.Key, lease.OwnerVmName, lease.HostName);
            }
            else
            {
                logger.LogWarning(
                    "Cannot read the checkpoint chain of {File}; going by its name, treating volume {Volume} as in a checkpoint chain",
                    file, context.Key);
            }
        }
    }

    /// <summary>
    /// Warning when a volume first shows up in a checkpoint chain (Debug when a live lease names a VM on another host:
    /// that host reports it); Information when it's out again (Debug if it was never warned about).
    /// </summary>
    private void ReportChainTransition(VolumeContext context, LeaseSnapshot lease)
    {
        var key = context.Key;
        var was = _chained.Contains(key);
        if (context.InCheckpointChain)
        {
            if (IsLeasedElsewhere(context, lease))
            {
                if (!was)
                {
                    logger.LogDebug(
                        "Volume {Volume} is in a Hyper-V checkpoint chain ({Chain}); its lease is held by VM {OwnerVmName} on host {OwnerHost}, which reports it",
                        key, DescribeChain(context), lease.OwnerVmName, lease.HostName);
                }
            }
            else if (_chainWarned.Add(key))
            {
                logger.LogWarning(
                    "Volume {Volume} is in a Hyper-V checkpoint chain ({Chain}). Attach, detach, resize and delete are refused until the checkpoint is merged; the agent never removes, merges or modifies checkpoint files.",
                    key, DescribeChain(context));
            }
        }
        else if (was)
        {
            _chainErrors.Clear($"{key}|off-chained");
            _chainErrors.Clear($"{key}|orphan-children");
            if (_chainWarned.Remove(key))
            {
                logger.LogInformation("Volume {Volume} is no longer in a checkpoint chain; normal handling resumes", key);
            }
            else
            {
                logger.LogDebug("Volume {Volume} is no longer in a checkpoint chain", key);
            }
        }
    }

    /// <summary>A live (or pinned) lease whose VM isn't on this host: that VM's host is the one to report on the volume.</summary>
    private static bool IsLeasedElsewhere(VolumeContext context, LeaseSnapshot lease) =>
        lease is { Status: LeaseStatus.Held, OwnerVmId: { } owner } && !context.LocalVms.ContainsKey(owner);

    private static string DescribeChain(VolumeContext context)
    {
        var parts = context.Attachments
            .Where(a => a.Chain is not null)
            .Select(a => $"VM {a.Vm.Name} ({a.Vm.Id}) has {string.Join(" -> ", a.Chain!)}")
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
                if (_unreadableSizes.Remove(key))
                {
                    logger.LogInformation("The virtual size of volume {Volume} can be read again; pool usage is complete", key);
                }
            }
            else
            {
                sizes[key] = null;
                if (result.Value is HyperVError error)
                {
                    _unreadableSizes.Add(key);
                    if (_repeats.IsNew($"size|{key}"))
                    {
                        logger.LogWarning(
                            "Cannot read the virtual size of volume {Volume}; pool usage is incomplete (while it can't be read, creates and resizes in a pool with a quota answer notReady): {Error}",
                            key, error.Message);
                    }
                }
            }
        }

        _sizes.Retain(scan.Disks.Values.Select(f => f.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase));
        _unreadableSizes.IntersectWith(scan.Disks.Keys);
        return sizes;
    }

    private async Task<VolumeSnapshot> ReconcileVolumeAsync(VolumeContext context, CancellationToken cancellationToken)
    {
        var key = context.Key;
        LeaseReadResult lease = context.HasLeaseFile
            ? await leases.ReadAsync(key, cancellationToken).ConfigureAwait(false)
            : new NoLease();
        WarnIfPinInconsistent(key, lease);

        // 4. Disks attached to local VMs.
        foreach (var (vm, disk, chain) in context.Attachments)
        {
            if (!_allowedVms.IsAllowed(vm.Name))
            {
                if (_repeats.IsNew($"{key}|not-allowed|{vm.Id}"))
                {
                    logger.LogWarning(
                        "Volume {Volume} is attached to VM {VmName} ({VmId}), which doesn't match Reconciler:AllowedVmNamePatterns; leaving the VM and its lease alone{SavedNote}",
                        key, vm.Name, vm.Id, SavedNote(vm));
                }

                continue;
            }

            if (vm.State is VmState.Transitioning or VmState.Unknown)
            {
                // Saving, FastSaving, starting, stopping...: keep this host's own lease for it (a Save longer than the TTL
                // must not let it lapse right before the VHDX is closed), but never acquire, release, pin or unpin.
                lease = await HoldForTransitionalVmAsync(key, vm, lease, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (vm.State == VmState.Off && chain is not null)
            {
                // Removing the .avhdx would throw away everything written since the checkpoint. A human merges it.
                if (_chainErrors.ShouldLog($"{key}|off-chained"))
                {
                    logger.LogError(
                        "Volume {Volume} is attached to VM {VmName} ({VmId}), which is off, through a checkpoint chain ({Chain}). Not removing it: that would lose the data in the checkpoint. Manual intervention needed: delete or merge the VM's checkpoints (Remove-VMCheckpoint -VMName '{VmName}'), then the disk is freed as usual.",
                        key, vm.Name, vm.Id, string.Join(" -> ", chain), vm.Name);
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
                        "Volume {Volume} from pool {Pool} is attached to VM {VmName} ({VmId}), which is not off and belongs to {VmPool}. Pools are trust boundaries; changing nothing.{SavedNote}",
                        key, key.Pool, vm.Name, vm.Id, vmPool, SavedNote(vm));
                }

                continue;
            }

            if (vm.State == VmState.Saved)
            {
                // Its worker process has exited, so nothing locks the VHDX: the lease is the only protection (plan 06 A).
                lease = await PinLeaseAsync(context, vm, lease, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (_holdState.ShutdownPinned && lease.Value is LeaseFound { Lease: { IsPinned: true } shutdownPin } && shutdownPin.IsOwnedBy(vm.Id))
            {
                // The host is shutting down and the lease was pinned for it: never unpin until VMMS has saved the VM.
                lease = await HoldForTransitionalVmAsync(key, vm, lease, cancellationToken).ConfigureAwait(false);
                continue;
            }

            lease = await EnsureLeaseAsync(context, vm, lease, cancellationToken).ConfigureAwait(false);
        }

        // 5. Stale lease: owned by a VM on this host that doesn't have the disk attached.
        if (lease.Value is LeaseFound { Lease: var held }
            && context.LocalVms.TryGetValue(held.OwnerVmId, out var owner)
            && context.Attachments.All(a => a.Vm.Id != owner.Id))
        {
            _pinnedOwnerGoneSince.TryRemove(key, out _);
            if (held.IsPinned && owner.State is VmState.Saved or VmState.Transitioning or VmState.Unknown)
            {
                // S8: a pinned lease whose owner is still saved (or saving) but doesn't list the disk: keep it, never guess.
                if (_repeats.IsNew($"{key}|pinned-no-disk|{owner.Id}"))
                {
                    logger.LogWarning(
                        "The lease on volume {Volume} is pinned for VM {VmName} ({VmId}), which is {State} but Hyper-V doesn't list the disk on it. Leaving the lease pinned: nothing frees a pinned lease automatically. If the disk was removed on purpose, resume or turn off the VM, or release it with: HyperVolume.Agent.exe volume release-lease{PoolArgument} --name {Name} --confirm",
                        key, owner.Name, owner.Id, owner.State, PoolArgument(key), key.Name);
                }

                Hold(key, owner.Id, owner.Name);
            }
            else
            {
                lease = await ReleaseStaleLeaseAsync(context, owner, lease, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (lease.Value is LeaseFound { Lease: { IsPinned: true } pinned }
                 && string.Equals(pinned.HostName, _hostName, StringComparison.OrdinalIgnoreCase)
                 && !context.LocalVms.ContainsKey(pinned.OwnerVmId))
        {
            // S8: only this host's pinned leases. The VM was deleted, or moved to a host whose agent takes it over:
            // give that agent PinnedOwnerGoneGrace to do so before warning.
            var now = timeProvider.GetUtcNow();
            var since = _pinnedOwnerGoneSince.GetOrAdd(key, now);
            if (now - since >= PinnedOwnerGoneGrace && _repeats.IsNew($"{key}|pinned-owner-gone|{pinned.OwnerVmId}"))
            {
                logger.LogWarning(
                    "The lease on volume {Volume} is pinned by this host for VM {VmName} ({VmId}), which has not been on this host for {Minutes:0} min, and no other host has taken the lease over (the VM was deleted, or moved to a host whose agent isn't running). It stays pinned: nothing frees a pinned lease automatically. If the VM is gone for good, release it with: HyperVolume.Agent.exe volume release-lease{PoolArgument} --name {Name} --confirm",
                    key, pinned.OwnerVmName, pinned.OwnerVmId, (now - since).TotalMinutes, PoolArgument(key), key.Name);
            }
            else if (now == since)
            {
                logger.LogDebug(
                    "The lease on volume {Volume} is pinned by this host for VM {VmName} ({VmId}), which is no longer on this host; waiting up to {GraceSeconds:0} s for the VM's new host to take it over",
                    key, pinned.OwnerVmName, pinned.OwnerVmId, PinnedOwnerGoneGrace.TotalSeconds);
            }
        }
        else
        {
            _pinnedOwnerGoneSince.TryRemove(key, out _);
        }

        // 6. Orphan lease: no VHDX beside it (and no checkpoint file descending from it).
        if (context.DiskFile is null && context.Attachments.Count == 0 && context.Children.Count == 0)
        {
            lease = await RemoveOrphanLeaseAsync(context, lease, cancellationToken).ConfigureAwait(false);
        }

        ReportOrphanCheckpointChildren(context, lease);
        WarnIfPinHostGone(context, lease);
        return Snapshot(context, lease);
    }

    /// <summary>
    /// Checkpoint files descend from the volume but no VM on this host has it through a chain. If another host's VM holds
    /// a live lease, that host reports it; if the lease can't be read this cycle, nobody can tell (Debug); otherwise,
    /// once that has lasted <see cref="OrphanCheckpointGrace"/> (a checkpoint being taken looks the same at first),
    /// someone needs to look (Error). Never touched.
    /// </summary>
    private void ReportOrphanCheckpointChildren(VolumeContext context, LeaseReadResult lease)
    {
        var key = context.Key;
        if (context.Children.Count == 0 || context.Attachments.Any(a => a.Chain is not null))
        {
            _orphanChildren.Clear(key);
            return;
        }

        var now = timeProvider.GetUtcNow();
        if (lease.Value is LeaseContended or LeaseRootUnavailable || lease.Value is LeaseCorrupt corrupt && !corrupt.IsExpired(now))
        {
            // Can't tell who holds the volume this cycle: never an alarm on a guess.
            _orphanChildren.Keep(key);
            logger.LogDebug("Volume {Volume} has checkpoint files that no VM on this host is using, but its lease can't be read this cycle ({Lease}); checking again next cycle",
                key, Describe(lease));
            return;
        }

        if (lease.Value is LeaseFound { Lease: var held } && !held.IsExpired(now) && !context.LocalVms.ContainsKey(held.OwnerVmId))
        {
            _orphanChildren.Clear(key);
            logger.LogDebug("Volume {Volume} has checkpoint files and is leased to VM {OwnerVmName} on host {OwnerHost}; that host reports it", key, held.OwnerVmName, held.HostName);
            return;
        }

        var (age, cycles) = _orphanChildren.Observe(key);
        if (age < OrphanCheckpointGrace)
        {
            if (cycles == 1)
            {
                logger.LogDebug(
                    "Volume {Volume} has checkpoint files that no VM on this host is using yet ({Files}); a checkpoint may still be being taken (Hyper-V lists the new chain on the VM only later). Reporting it if it lasts {GraceSeconds:0} s",
                    key, string.Join(", ", context.Children), OrphanCheckpointGrace.TotalSeconds);
            }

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
                // Not due: nothing to write, unless another host's name is on it (the VM just migrated here: take it now).
                if (!owned.IsPinned && !owned.IsExpired(now) && now - owned.RenewedUtc < LeaseOptions.RenewInterval && IsThisHost(owned))
                {
                    Hold(key, vm.Id, vm.Name);
                    return lease;
                }

                // A renewal always writes the normal TTL, so a pinned lease is unpinned right away (VM resumed, or off with a chain).
                var renewed = await leases.RenewAsync(key, vm.Id, cancellationToken).ConfigureAwait(false);
                if (renewed.Value is LeaseRenewed { Lease: var renewedLease })
                {
                    if (owned.IsPinned)
                    {
                        logger.LogInformation(
                            "VM {VmName} ({VmId}) is {State}: the lease on volume {Volume} is back to the normal TTL (was pinned since {PinnedUtc:o}, {PinnedReason})",
                            vm.Name, vm.Id, vm.State, key, owned.PinnedUtc, owned.PinnedReason ?? "no reason recorded");
                    }
                    else if (owned.IsExpired(now))
                    {
                        // Seen on a real host (2026-12-05): an agent stopped for longer than the TTL took its leases back
                        // silently, so nothing showed the window in which the volumes weren't protected by a live lease.
                        logger.LogInformation(
                            "Renewed the lease on volume {Volume} for VM {VmName} ({VmId}), which had lapsed for {LapsedSeconds:0} s (expired at {ExpiredUtc:o}, last renewed at {LastRenewedUtc:o} by host {LastHost}): no agent renewed it in time (stopped, or Hyper-V or the VHDX root not answering)",
                            key, vm.Name, vm.Id, (now - owned.ExpiresUtc).TotalSeconds, owned.ExpiresUtc, owned.RenewedUtc, owned.HostName);
                    }
                    else if (!IsThisHost(owned))
                    {
                        // The VM was live-migrated (or failed over) here: the renewal put this host's name on the lease.
                        logger.LogInformation(
                            "VM {VmName} ({VmId}) is now on this host: the lease on volume {Volume} moved from host {PreviousHost} (live migration or failover)",
                            vm.Name, vm.Id, key, owned.HostName);
                    }
                    else
                    {
                        logger.LogDebug("Renewed the lease on volume {Volume} for VM {VmName} ({VmId}) until {ExpiresUtc:o}", key, vm.Name, vm.Id, renewedLease.ExpiresUtc);
                    }

                    Hold(key, vm.Id, vm.Name);
                    return new LeaseFound(renewedLease);
                }

                return ReportUnexpected(key, vm, "renewing", ToReadResult(renewed));

            case LeaseFound { Lease: var other } when !other.IsExpired(now):
                if (_repeats.IsNew($"{key}|split|{vm.Id}|{other.OwnerVmId}"))
                {
                    logger.LogError(
                        "Volume {Volume} is attached to VM {VmName} ({VmId}), which is not off, but is leased to VM {OwnerVmName} ({OwnerVmId}) via host {OwnerHost} ({Until}). This means split-brain or a bug; changing nothing.",
                        key, vm.Name, vm.Id, other.OwnerVmName, other.OwnerVmId, other.HostName, Until(other));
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
            Hold(key, vm.Id, vm.Name);
            return new LeaseFound(newLease);
        }

        return ReportUnexpected(key, vm, "acquiring", ToReadResult(acquired));
    }

    /// <summary>
    /// A Saved VM (from a successful listing) in the volume's pool: its lease is pinned (no expiry), refreshed every
    /// renew interval while it stays saved (it also shows this host is alive). Acquiring it here (it had lapsed) is an
    /// alarm (S6): the volume may have been used elsewhere while the VM's memory still holds its old state.
    /// </summary>
    private async Task<LeaseReadResult> PinLeaseAsync(VolumeContext context, VirtualMachine vm, LeaseReadResult lease, CancellationToken cancellationToken)
    {
        var key = context.Key;
        var now = timeProvider.GetUtcNow();
        Lease? previous = null;
        switch (lease.Value)
        {
            case LeaseFound { Lease: var owned } when owned.IsOwnedBy(vm.Id):
                if (owned.IsPinned && owned.PinnedReason == PinReasons.VmSaved && now - owned.RenewedUtc < LeaseOptions.RenewInterval
                    && string.Equals(owned.HostName, _hostName, StringComparison.OrdinalIgnoreCase))
                {
                    Hold(key, vm.Id, vm.Name);
                    return lease;
                }

                break;

            case LeaseFound { Lease: var other } when !other.IsExpired(now):
                if (_repeats.IsNew($"{key}|split|{vm.Id}|{other.OwnerVmId}"))
                {
                    logger.LogError(
                        "Volume {Volume} is attached to VM {VmName} ({VmId}), which is saved, but is leased to VM {OwnerVmName} ({OwnerVmId}) via host {OwnerHost}{Until}. This means split-brain or a bug; changing nothing (the saved VM's lease is not pinned).",
                        key, vm.Name, vm.Id, other.OwnerVmName, other.OwnerVmId, other.HostName, other.IsPinned ? " (pinned)" : $" until {other.ExpiresUtc:o}");
                }

                return lease;

            case LeaseFound { Lease: var lapsed }:
                previous = lapsed;
                break;

            case LeaseCorrupt corrupt when !corrupt.IsExpired(now):
                if (_repeats.IsNew($"{key}|corrupt"))
                {
                    logger.LogWarning(
                        "Volume {Volume} is attached to VM {VmName} ({VmId}), which is saved, but its lease file is unreadable ({Reason}); treating it as held until {HeldUntilUtc:o} and changing nothing (not pinned)",
                        key, vm.Name, vm.Id, corrupt.Reason, corrupt.HeldUntilUtc);
                }

                return lease;

            case LeaseContended or LeaseRootUnavailable:
                return ReportUnexpected(key, vm, "reading", lease);
        }

        var pinned = await leases.PinAsync(key, vm.Id, vm.Name, PinReasons.VmSaved, cancellationToken).ConfigureAwait(false);
        if (pinned.Value is not LeaseAcquired { Lease: var newLease } result)
        {
            return ReportUnexpected(key, vm, "pinning", ToReadResult(pinned));
        }

        Hold(key, vm.Id, vm.Name);
        switch (result.Kind)
        {
            case AcquireKind.AlreadyOwned when result.Previous is { IsPinned: false } before:
                logger.LogInformation(
                    "VM {VmName} ({VmId}) is saved: pinned the lease on volume {Volume} (no expiry; was until {ExpiresUtc:o}). It stays held until the VM is resumed or turned off.",
                    vm.Name, vm.Id, key, before.ExpiresUtc);
                break;
            case AcquireKind.AlreadyOwned when result.Previous is { } moved && !string.Equals(moved.HostName, _hostName, StringComparison.OrdinalIgnoreCase):
                // A saved VM quick-migrated (or its role moved) here: the lease follows the VM, pinned all along.
                logger.LogInformation(
                    "VM {VmName} ({VmId}) is saved and now on this host: took over the lease on volume {Volume} from host {PreviousHost} and kept it pinned (no expiry; {Was}, generation {Generation})",
                    vm.Name, vm.Id, key, moved.HostName, moved.IsPinned ? $"pinned since {moved.PinnedUtc:o}, {moved.PinnedReason ?? "no reason recorded"}" : $"was live until {moved.ExpiresUtc:o}", newLease.Generation);
                break;
            case AcquireKind.AlreadyOwned when result.Previous is { PinnedReason: var oldReason } && oldReason != PinReasons.VmSaved:
                logger.LogInformation("VM {VmName} ({VmId}) is saved: the lease on volume {Volume} stays pinned (was {PinnedReason}, now {NewReason})",
                    vm.Name, vm.Id, key, oldReason ?? "no reason recorded", PinReasons.VmSaved);
                break;
            case AcquireKind.AlreadyOwned:
                logger.LogDebug("Refreshed the pinned lease on volume {Volume} for saved VM {VmName} ({VmId})", key, vm.Name, vm.Id);
                break;
            default:
                if (_repeats.IsNew($"{key}|saved-lapsed|{vm.Id}"))
                {
                    var was = previous ?? result.Previous;
                    logger.LogError(
                        "VM {VmName} ({VmId}) was saved while its lease on volume {Volume} had lapsed ({Kind}; previous owner {PreviousOwner}, generation {Generation}). Pinned it now, but check the volume wasn't used elsewhere before resuming {VmName}: resuming a saved VM over a disk another VM wrote corrupts its filesystem.",
                        vm.Name, vm.Id, key, result.Kind, was is null ? "none" : $"VM {was.OwnerVmName} ({was.OwnerVmId}) via host {was.HostName}", was?.Generation, vm.Name);
                }

                break;
        }

        return new LeaseFound(newLease);
    }

    /// <summary>
    /// A VM that is transitioning (or in an unknown state), or a lease pinned for a host shutdown: renew this host's own
    /// lease for it when due, keeping a pin as it is (<see cref="ILeaseStore.RenewIfHostAsync"/>). Never acquires,
    /// releases, pins or unpins (amendment B1).
    /// </summary>
    private async Task<LeaseReadResult> HoldForTransitionalVmAsync(VolumeKey key, VirtualMachine vm, LeaseReadResult lease, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (lease.Value is not LeaseFound { Lease: var owned } || !owned.IsOwnedBy(vm.Id) || !string.Equals(owned.HostName, _hostName, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogDebug("Volume {Volume}: VM {VmName} ({VmId}) is {State} (EnabledState {EnabledState}) and this host holds no lease for it; changing nothing this cycle",
                key, vm.Name, vm.Id, vm.State, vm.EnabledState);
            return lease;
        }

        Hold(key, vm.Id, vm.Name);
        if (now - owned.RenewedUtc < LeaseOptions.RenewInterval && !owned.IsExpired(now))
        {
            return lease;
        }

        var renewed = await leases.RenewIfHostAsync(key, vm.Id, RevivalGrace, cancellationToken).ConfigureAwait(false);
        if (renewed.Value is LeaseRenewed { Lease: var renewedLease })
        {
            logger.LogDebug("Renewed the lease on volume {Volume} for VM {VmName} ({VmId}), which is {State}{Pinned}",
                key, vm.Name, vm.Id, vm.State, renewedLease.IsPinned ? " (stays pinned)" : $", until {renewedLease.ExpiresUtc:o}");
            return new LeaseFound(renewedLease);
        }

        return ReportUnexpected(key, vm, "renewing", ToReadResult(renewed));
    }

    /// <summary>
    /// A volume a request holds (or changed since this cycle's listing): only renew a lease this host already holds for
    /// a VM this listing shows with the disk and not off, keeping its pin state (amendment S1). Lock-free: the lease
    /// store's read-modify-write is atomic across hosts.
    /// </summary>
    private async Task<LeaseReadResult> RenewOwnedOnlyAsync(VolumeContext context, CancellationToken cancellationToken)
    {
        var key = context.Key;
        LeaseReadResult lease = context.HasLeaseFile ? await leases.ReadAsync(key, cancellationToken).ConfigureAwait(false) : new NoLease();
        if (lease.Value is LeaseFound { Lease: var owned }
            && context.Attachments.FirstOrDefault(a => a.Vm.Id == owned.OwnerVmId) is { Vm: var vm }
            && !vm.IsOff
            && _allowedVms.IsAllowed(vm.Name)
            && (vm.State is VmState.Transitioning or VmState.Unknown || IsInPool(context, vm, out _)))
        {
            return await HoldForTransitionalVmAsync(key, vm, lease, cancellationToken).ConfigureAwait(false);
        }

        return lease;
    }

    /// <summary>
    /// How long after its expiry this host's own lease may still be renewed in a hold path (<see cref="ILeaseStore.RenewIfHostAsync"/>):
    /// one TTL. Only ever for a lease whose owner and host are unchanged, i.e. that this host let lapse itself.
    /// </summary>
    private TimeSpan RevivalGrace => LeaseOptions.Ttl;

    private bool IsThisHost(Lease lease) => string.Equals(lease.HostName, _hostName, StringComparison.OrdinalIgnoreCase);

    /// <summary>"until T", or "pinned" (never the sentinel date).</summary>
    private static string Until(Lease lease) => lease.IsPinned
        ? $"pinned{(lease.PinnedReason is { } why ? $", {why}" : "")}"
        : $"until {lease.ExpiresUtc.ToString("o", System.Globalization.CultureInfo.InvariantCulture)}";

    /// <summary>Item 6: a lease this cycle couldn't read or decide keeps the hold the previous cycle had on it.</summary>
    private void CarryHolds(VolumeKey key, LeaseHolds? previous)
    {
        foreach (var held in previous?.Leases.Where(l => l.Key == key) ?? [])
        {
            if (!_cycleHolds.Contains(held))
            {
                _cycleHolds.Add(held);
            }
        }
    }

    /// <summary>
    /// Re-review nit 4: a lease pinned by another host that has had no live <c>_hosts</c> status (heartbeat within
    /// <see cref="HostStatusService.StaleAfter"/>) for <see cref="PinHostGoneWarningAfter"/>: nothing frees it
    /// automatically, so a Warning once per lease (until the host is live again or the lease changes) names the volume,
    /// VM and host and the manual release. The host's silence is measured from its last heartbeat + 15 min, or, with no
    /// status file at all, from when this agent first saw the pin.
    /// </summary>
    private void WarnIfPinHostGone(VolumeContext context, LeaseReadResult lease)
    {
        if (lease.Value is not LeaseFound { Lease: { IsPinned: true } pinned } || IsThisHost(pinned))
        {
            return;
        }

        var key = (context.Key, pinned.HostName);
        if (!_hostStatuses.TryGetValue(pinned.HostName, out var status))
        {
            var path = HostStatusService.FileFor(context.Root, pinned.HostName);
            _hostStatuses[pinned.HostName] = status = pinned.HostName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && File.Exists(path)
                ? HostStatusService.Read(path, out _)
                : null;
        }

        var now = timeProvider.GetUtcNow();
        if (status is not null && HostStatusService.IsLive(status, now))
        {
            return;
        }

        _pinHostGoneSeen.Add(key);
        var silentSince = status is not null
            ? status.LastHeartbeatUtc + HostStatusService.StaleAfter
            : _pinHostGoneSince.TryGetValue(key, out var first) ? first : _pinHostGoneSince[key] = now;
        _pinHostGoneSince.TryAdd(key, silentSince);
        if (now - silentSince >= PinHostGoneWarningAfter && _pinHostGoneWarned.Add(key))
        {
            logger.LogWarning(
                "The lease on volume {Volume} is pinned for VM {VmName} ({VmId}) by host {Host}, which has had no live status since {Since:o} ({Detail}). Nothing frees a pinned lease automatically; if {Host} won't return, release it from any host with: HyperVolume.Agent.exe volume release-lease{PoolArgument} --name {Name} --confirm",
                context.Key, pinned.OwnerVmName, pinned.OwnerVmId, pinned.HostName, silentSince,
                status is null ? "no status file" : $"last heartbeat {status.LastHeartbeatUtc:o}", pinned.HostName, PoolArgument(context.Key), context.Key.Name);
        }
    }

    /// <summary>Records that this cycle holds <paramref name="key"/>'s lease for the VM (the hold-only set).</summary>
    private void Hold(VolumeKey key, Guid vmId, string vmName) => _cycleHolds.Add(new HeldVolumeLease(key, vmId, vmName));

    /// <summary>The pin fields disagree with the expiry: a Warning (once while it lasts), never corruption (amendment B2).</summary>
    private void WarnIfPinInconsistent(VolumeKey key, LeaseReadResult lease)
    {
        if (lease.Value is LeaseFound { Lease: { HasInconsistentPin: true } odd } && _repeats.IsNew($"{key}|pin-inconsistent"))
        {
            logger.LogWarning(
                "The lease on volume {Volume} (VM {VmName}, host {HostName}) is {Until} but has pinnedUtc {PinnedUtc} and pinnedReason {PinnedReason}; the expiry decides (it is {State}).",
                key, odd.OwnerVmName, odd.HostName, Until(odd), odd.PinnedUtc?.ToString("o", System.Globalization.CultureInfo.InvariantCulture) ?? "none", odd.PinnedReason ?? "none",
                odd.IsPinned ? "pinned" : "not pinned");
        }
    }

    private static string SavedNote(VirtualMachine vm) =>
        vm.State == VmState.Saved ? " It is saved, and its lease is NOT pinned: another host could attach the disk while the VM's memory still holds its state." : "";

    private static string PoolArgument(VolumeKey key) => key.Pool == PoolNames.DefaultFolder ? "" : $" --pool {key.Pool}";

    private async Task<LeaseReadResult> HandleOffVmAsync(VolumeContext context, VirtualMachine vm, AttachedVirtualDisk disk, LeaseReadResult lease, CancellationToken cancellationToken)
    {
        var key = context.Key;
        var removal = await hyperV.RemoveDiskAsync(vm.Id, disk, cancellationToken).ConfigureAwait(false);
        if (removal.Value is HyperVError error)
        {
            await ReportOffRemovalFailureAsync(key, vm, disk, error, cancellationToken).ConfigureAwait(false);
            return lease;
        }

        _offRemovalFailing.Clear((key, vm.Id));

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

    /// <summary>
    /// Removing the disk from an off VM failed. The listing may be stale: during a failover the cluster registers the VM
    /// as off for a moment before starting it (test cluster, 2026-12-15). So the VM's state is checked again with a fresh
    /// listing: no longer off (or no longer on this host) → Information, the disk stays; still off (or the listing
    /// fails) → Warning, and an Error once the failure has lasted <see cref="OffVmRemovalErrorGrace"/>. The lease is
    /// left as it is either way; the next cycle decides again from its own listing.
    /// </summary>
    private async Task ReportOffRemovalFailureAsync(VolumeKey key, VirtualMachine vm, AttachedVirtualDisk disk, HyperVError error, CancellationToken cancellationToken)
    {
        var recheck = await hyperV.GetVirtualMachinesAsync(cancellationToken).ConfigureAwait(false);
        if (recheck.Value is VirtualMachineList list)
        {
            var current = list.Machines.FirstOrDefault(m => m.Id == vm.Id);
            if (current is null)
            {
                _offRemovalFailing.Clear((key, vm.Id));
                logger.LogInformation(
                    "VM {VmName} ({VmId}) was off but is no longer on this host (moved, e.g. by the failover cluster); volume {Volume} wasn't removed from it here ({Error}). The lease is left as it is.",
                    vm.Name, vm.Id, key, error.Message);
                return;
            }

            if (!current.IsOff)
            {
                _offRemovalFailing.Clear((key, vm.Id));
                logger.LogInformation(
                    "VM {VmName} ({VmId}) was off but is now {State} (started again, e.g. by the failover cluster); left volume {Volume} attached (removing it had failed: {Error}). The lease is left as it is.",
                    vm.Name, vm.Id, current.State, key, error.Message);
                return;
            }
        }

        var (age, cycles) = _offRemovalFailing.Observe((key, vm.Id));
        if (age >= OffVmRemovalErrorGrace)
        {
            if (_repeats.IsNew($"{key}|off-remove-error|{vm.Id}"))
            {
                logger.LogError(
                    "Could not remove volume {Volume} ({Path}) from VM {VmName} ({VmId}), which is off: {Error}. Failing for {Minutes:0} min. The lease is left as it is.",
                    key, disk.Path, vm.Name, vm.Id, error.Message, age.TotalMinutes);
            }
        }
        else if (cycles == 1)
        {
            logger.LogWarning(
                "Could not remove volume {Volume} ({Path}) from VM {VmName} ({VmId}), which is off: {Error}. The lease is left as it is; retrying next cycle.",
                key, disk.Path, vm.Name, vm.Id, error.Message);
        }
        else
        {
            logger.LogDebug(
                "Could not remove volume {Volume} ({Path}) from VM {VmName} ({VmId}), which is off: {Error} ({Cycles} cycles in a row); retrying next cycle",
                key, disk.Path, vm.Name, vm.Id, error.Message, cycles);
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
                    "While {Activity} the lease on volume {Volume} for VM {VmName} ({VmId}), found it held by VM {OwnerVmName} ({OwnerVmId}) via host {OwnerHost} ({Until}). Changing nothing.",
                    activity, key, vm.Name, vm.Id, other.OwnerVmName, other.OwnerVmId, other.HostName, Until(other));
                break;
            default:
                if (result.Value is LeaseContended && _contended.Observe(key).Cycles is var cycles && cycles < ContendedWarnAfterCycles)
                {
                    // Another host had the file open through every retry: normal now and then on a busy CSV.
                    logger.LogDebug("Problem {Activity} the lease on volume {Volume} for VM {VmName} ({VmId}): {Result}; {Cycles} cycle(s) in a row, retrying next cycle",
                        activity, key, vm.Name, vm.Id, Describe(result), cycles);
                    break;
                }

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
        LeaseFound found => $"held by VM {found.Lease.OwnerVmName} ({found.Lease.OwnerVmId}), {Until(found.Lease)}",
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
        LeaseLapsed lapsed => new LeaseFound(lapsed.Lease),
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
