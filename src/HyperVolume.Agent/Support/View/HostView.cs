using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Support.View;

/// <summary>What the host view is built from: the root, this host, one moment, the one VM listing, read-only Hyper-V.</summary>
/// <param name="ExtraNames">Volumes named elsewhere (<c>--volume</c>): stat'ed even when no file was listed.</param>
/// <param name="ServiceState">The agent service's state (from <c>agent.service</c>), or null when unknown.</param>
public sealed record HostViewInput(
    string Root,
    string HostName,
    DateTimeOffset Now,
    VmScope Scope,
    IHyperVHost HyperV,
    Func<string, VolumeFileStat> Stat,
    LeasesOptions Leases,
    ReconcilerOptions Reconciler,
    PoolCatalog Catalog,
    IReadOnlyList<VolumeKey> ExtraNames,
    string? ServiceState,
    DateTimeOffset? HyperVUnavailableSince = null,
    IReadOnlyList<Collectors.OtherHost>? Hosts = null);

/// <summary>The host view: the three documents, the problems found, and the volumes (for the text renderings).</summary>
public sealed record HostViewResult(VolumesDocument Volumes, HeldByDocument HeldBy, AttachmentsDocument Attachments, IReadOnlyList<string> Problems);

/// <summary>
/// This host's view of the VHDX root (owner request 2026-12-04): what it observed, including what it couldn't read,
/// never what "should" be there. Read-only, the same reads as <c>volume show</c> and the reconciler: directory listings
/// (never following a reparse point), the volume file stat (for names known from elsewhere), lease files through
/// <see cref="LeaseStore.Inspect"/>, Hyper-V through one listing and cached disk info. A volume whose reads fail
/// degrades to <c>?</c>, never to a guess. The verdict is <see cref="VolumeVerdicts.Decide"/>, the same as
/// <c>volume show</c>'s.
/// </summary>
public static class HostView
{
    public const int FormatVersion = 1;

    /// <summary>A lease time this far ahead of now suggests a clock is off (gross skew only, amendment 13).</summary>
    public static readonly TimeSpan SkewTolerance = TimeSpan.FromSeconds(5);

    /// <param name="onRows">Called with the rows so far (every few rows), so a timeout keeps what was read (amendment 3).</param>
    public static async Task<HostViewResult> BuildAsync(HostViewInput input, Action<VolumesDocument>? onRows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var root = input.Root;
        var now = input.Now;
        var problems = new List<string>();
        var inspector = new CheckpointInspector(input.HyperV);
        var listing = input.Scope.Listing;

        // What Hyper-V has attached on this host, bound to volumes (directly or through a checkpoint chain).
        var attached = new Dictionary<VolumeKey, List<LocalAttachment>>();
        var bound = new Dictionary<(Guid, AttachedVirtualDisk), DiskBinding>();
        foreach (var vm in listing ?? [])
        {
            foreach (var disk in vm.Disks)
            {
                var binding = await inspector.BindAsync(root, disk, cancellationToken).ConfigureAwait(false);
                bound[(vm.Id, disk)] = binding;
                if (binding.Value is ManagedDisk managed)
                {
                    Get(attached, managed.Key).Add(new LocalAttachment(vm, disk, managed.Chain));
                }
            }
        }

        // What is in the root and its pool folders, as listed.
        var scans = ScanRoot(root, problems, out var rootListed);
        var unlisted = scans.Values.Where(v => !v.Listed).Select(v => v.Pool).Order(StringComparer.Ordinal).ToList();
        var children = new Dictionary<VolumeKey, List<string>>();
        var checkpointFiles = new List<ViewCheckpointFile>();
        foreach (var scan in scans.Values.Where(s => s.Listed && s.Checkpoints.Count > 0))
        {
            var traced = await inspector.FindChildrenAsync(root, VolumeFiles.PoolPath(root, scan.Pool), cancellationToken).ConfigureAwait(false);
            foreach (var (name, size, written) in scan.Checkpoints)
            {
                var child = traced.FirstOrDefault(c => string.Equals(VolumeFiles.FileNameOf(c.Path), name, StringComparison.OrdinalIgnoreCase));
                if (child is not null)
                {
                    Get(children, child.Volume).Add(name);
                }

                checkpointFiles.Add(new ViewCheckpointFile(scan.Pool, name, size, written, child?.Volume.Name, child?.Confirmed ?? false));
            }
        }

        var keys = new SortedSet<VolumeKey>();
        foreach (var scan in scans.Values)
        {
            keys.UnionWith(scan.Disks.Keys.Select(n => new VolumeKey(scan.Pool, n)));
            keys.UnionWith(scan.Leases.Keys.Select(n => new VolumeKey(scan.Pool, n)));
        }

        keys.UnionWith(attached.Keys);
        keys.UnionWith(input.ExtraNames);

        var rows = new List<ViewVolume>();
        var leases = new Dictionary<VolumeKey, LeaseReadResult>();
        foreach (var key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var local = listing is null ? null : (IReadOnlyList<LocalAttachment>)(attached.GetValueOrDefault(key) ?? []);
            ViewVolume row;
            try
            {
                (row, var lease) = await RowAsync(input, scans.GetValueOrDefault(key.Pool), key, local, children.GetValueOrDefault(key) ?? [], cancellationToken).ConfigureAwait(false);
                leases[key] = lease;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                row = new ViewVolume(key.Pool, key.Name, new ViewDiskFile(ViewStat.Unknown, Problem: ex.Message), new ViewLease(ViewStat.Unknown, ViewLeaseState.Unknown),
                    null, new ViewChain([], false), new VolumeVerdict(VolumeVerdictCode.CantTell, "").CodeName, "can't tell (this volume couldn't be read)", [], ex.Message);
            }

            rows.Add(row);
            if (rows.Count % 25 == 0)
            {
                onRows?.Invoke(Document(input, rows, checkpointFiles, complete: false, rootListed, unlisted));
            }
        }

        var volumes = Document(input, rows, checkpointFiles, complete: true, rootListed, unlisted);
        var heldBy = HeldBy(input, rows, leases, attached, problems);
        var attachments = Attachments(input, bound, problems);
        Problems(input, rows, leases, checkpointFiles, problems);
        return new HostViewResult(volumes, heldBy, attachments, problems);
    }

    private static VolumesDocument Document(
        HostViewInput input, List<ViewVolume> rows, List<ViewCheckpointFile> checkpoints, bool complete, bool rootListed, IReadOnlyList<string> unlisted) =>
        new(FormatVersion, input.HostName, input.Now, input.Scope.Listing is null ? null : input.Scope.ListedAtUtc, input.Scope.Problem, complete, [.. rows], [.. checkpoints],
            RootUnlisted: !rootListed, UnlistedPools: unlisted);

    private static async Task<(ViewVolume Row, LeaseReadResult Lease)> RowAsync(
        HostViewInput input, PoolScan? scan, VolumeKey key, IReadOnlyList<LocalAttachment>? local, IReadOnlyList<string> children, CancellationToken cancellationToken)
    {
        var diskPath = VolumeFiles.DiskPath(input.Root, key);
        VolumeFileStat stat;
        ViewDiskFile disk;
        if (scan is { Listed: true } && scan.Disks.TryGetValue(key.Name, out var listed))
        {
            // Listed entries need no stat (amendment 22).
            stat = new VolumeFileFound();
            disk = new ViewDiskFile(ViewStat.Yes, listed.Size, listed.Written);
        }
        else
        {
            stat = input.Stat(diskPath);
            disk = stat.Value switch
            {
                VolumeFileFound => new ViewDiskFile(ViewStat.Yes, SizeOf(diskPath), WrittenOf(diskPath)),
                VolumeFileStatFailed failed => new ViewDiskFile(ViewStat.Unknown, Win32Error: failed.Win32Error, Problem: failed.Reason),
                _ => new ViewDiskFile(ViewStat.No),
            };
        }

        if (disk.Stat == ViewStat.Yes)
        {
            disk = (await input.HyperV.GetVirtualDiskInfoAsync(diskPath, cancellationToken).ConfigureAwait(false)).Value switch
            {
                VirtualDiskInfo info => disk with { VirtualSizeBytes = info.VirtualSizeBytes, VirtualDiskId = info.VirtualDiskId, Type = info.Type.ToString() },
                HyperVError error => disk with { InfoProblem = error.Message },
                _ => disk,
            };
        }

        var leasePath = VolumeFiles.LeasePath(input.Root, key);
        LeaseReadResult lease;
        string leaseStat;
        (long Size, DateTimeOffset? Written)? leaseFile = null;
        if (scan is { Listed: true } && !scan.Leases.ContainsKey(key.Name))
        {
            lease = new NoLease();
            leaseStat = ViewStat.No;
        }
        else
        {
            lease = LeaseStore.Inspect(leasePath, key, input.Leases.Ttl);
            leaseStat = lease.Value switch
            {
                NoLease => ViewStat.No,
                LeaseContended => ViewStat.Unknown,
                _ => ViewStat.Yes,
            };
            // A write time that can't be read is unknown (null), never 0001-01-01 (C12).
            leaseFile = scan?.Leases.GetValueOrDefault(key.Name) is { } info ? (info.Size, info.Written) : SizeOf(leasePath) is { } size ? (size, WrittenOf(leasePath)) : null;
        }

        var listingAt = input.Scope.Listing is null ? (HashSet<Guid>?)null : [.. input.Scope.Listing.Select(v => v.Id)];
        var viewLease = lease.Value switch
        {
            LeaseFound { Lease: var l } => new ViewLease(leaseStat, l.IsExpired(input.Now) ? ViewLeaseState.Expired : ViewLeaseState.Live, l.OwnerVmId, l.OwnerVmName, l.HostName,
                l.AcquiredUtc, l.RenewedUtc, l.ExpiresUtc, l.Generation, null, null, listingAt?.Contains(l.OwnerVmId) ?? false,
                Pinned: l.IsPinned, PinnedUtc: l.IsPinned ? l.PinnedUtc : null, PinnedReason: l.IsPinned ? l.PinnedReason : null),
            LeaseCorrupt corrupt => new ViewLease(leaseStat, ViewLeaseState.Corrupt, CorruptReason: corrupt.Reason, HeldUntilUtc: corrupt.HeldUntilUtc),
            LeaseContended contended => new ViewLease(leaseStat, ViewLeaseState.Locked, CorruptReason: contended.Reason),
            _ => new ViewLease(leaseStat, ViewLeaseState.None),
        };
        if (leaseFile is { } lf)
        {
            viewLease = viewLease with { SizeBytes = lf.Size, LastWriteUtc = lf.Written };
        }

        var attachments = local?.Select(a => new ViewAttachment(a.Vm.Id, a.Vm.Name, a.Vm.State.ToString(), a.Disk.ControllerNumber, a.Disk.ControllerLocation,
            a.Disk.ControllerVmbusId, VolumeFiles.FileNameOf(a.Disk.Path), a.ThroughChain, [.. (a.Chain ?? []).Select(VolumeFiles.FileNameOf)])).ToList();
        var verdict = VolumeVerdicts.Decide(new VolumeVerdictFindings(stat, lease, local, children.Count, input.HostName, input.Now));
        var advice = VolumeCommand.Advise(new VolumeFindings(input.HostName, input.Now, lease, local, children, input.Reconciler.IntervalSeconds,
                LocalVms: input.Scope.Listing, Volume: key))
            .Select(CliSpan.TextOf)
            .ToList();
        return (new ViewVolume(key.Pool, key.Name, disk, viewLease, attachments, new ViewChain(children, local?.Any(a => a.ThroughChain) ?? false),
            verdict.CodeName, verdict.Text, advice), lease);
    }

    /// <summary>
    /// <c>held-by-this-host</c>: the leases this host maintains (its host name, or its owner VM is here; a corrupt lease
    /// whose disk a VM here has) with their renewal status (amendment 10), and the managed disks its VMs have attached
    /// with the lease that covers each.
    /// </summary>
    private static HeldByDocument HeldBy(
        HostViewInput input, List<ViewVolume> rows, Dictionary<VolumeKey, LeaseReadResult> leases, Dictionary<VolumeKey, List<LocalAttachment>> attached, List<string> problems)
    {
        var listing = input.Scope.Listing;
        var allowed = new VmNamePatterns(input.Reconciler.EffectiveAllowedVmNamePatterns);
        var overdueAfter = input.Leases.RenewInterval + (2 * TimeSpan.FromSeconds(input.Reconciler.IntervalSeconds));
        var held = new List<HeldLease>();
        foreach (var (key, lease) in leases.OrderBy(l => l.Key))
        {
            var here = attached.GetValueOrDefault(key) ?? [];
            switch (lease.Value)
            {
                case LeaseFound { Lease: var l }:
                    var vm = listing?.FirstOrDefault(v => v.Id == l.OwnerVmId);
                    if (vm is null && !string.Equals(l.HostName, input.HostName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var disk = vm is null ? null : here.FirstOrDefault(a => a.Vm.Id == vm.Id);
                    var age = input.Now - l.RenewedUtc;
                    var (status, hint) = l.IsPinned
                        ? vm is null
                            ? (listing is null ? "pinned (VMs not listed)" : "pinned, VM not on host", listing is null ? null : "<- nothing frees it: if the VM is gone for good, 'volume release-lease'")
                            : ($"pinned (VM {vm.State}{(l.PinnedReason is { } why ? $", {why}" : "")})", vm.State == VmState.Saved ? "<- held until the VM is resumed or turned off" : null)
                        : vm is null
                        ? (listing is null ? "? (VMs not listed)" : "VM not on host", listing is null ? null : "<- migrated? the new host's agent takes it over within one cycle")
                        : vm.State is VmState.Transitioning or VmState.Unknown ? ($"not renewed by design (VM {vm.State})", null)
                        : !allowed.IsAllowed(vm.Name) ? ("not renewed by design (VM not on the allow-list)", null)
                        : vm.IsOff ? ("not renewed by design (VM off: the agent detaches and releases)", null)
                        : l.IsExpired(input.Now) ? ("EXPIRED", "<- not renewed: check the service and its log")
                        : disk is null ? ("disk not attached", "<- the agent releases it next cycle")
                        : age > overdueAfter ? ("renewal overdue", "<- the reconciler is behind or stuck")
                        : ("ok", null);
                    held.Add(new HeldLease(key.Pool, key.Name, l.OwnerVmId, vm?.Name ?? l.OwnerVmName, vm?.State.ToString(), l.HostName, l.RenewedUtc, l.ExpiresUtc,
                        (long)age.TotalSeconds, l.Generation, status, disk is null ? null : $"{disk.Disk.ControllerNumber}:{disk.Disk.ControllerLocation}", disk?.ThroughChain ?? false, hint));
                    break;
                case LeaseCorrupt corrupt when here.Count > 0:
                    var holder = here[0];
                    held.Add(new HeldLease(key.Pool, key.Name, holder.Vm.Id, holder.Vm.Name, holder.Vm.State.ToString(), null, null, corrupt.HeldUntilUtc, null, null,
                        "corrupt", $"{holder.Disk.ControllerNumber}:{holder.Disk.ControllerLocation}", holder.ThroughChain, $"<- {corrupt.Reason}"));
                    break;
            }
        }

        var disks = new List<HeldDisk>();
        foreach (var (key, list) in attached.OrderBy(a => a.Key))
        {
            var lease = leases.GetValueOrDefault(key);
            foreach (var a in list.OrderBy(a => a.Vm.Name, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Disk.ControllerNumber).ThenBy(a => a.Disk.ControllerLocation))
            {
                var text = lease.Value switch
                {
                    LeaseFound { Lease: var l } when l.OwnerVmId == a.Vm.Id => l.IsExpired(input.Now) ? "ours, EXPIRED" : "ours, live",
                    LeaseFound { Lease: var l } when !l.IsExpired(input.Now) => $"another VM's ({l.OwnerVmName}@{l.HostName}) live",
                    LeaseFound => a.Vm.IsOff ? "expired (agent will detach)" : "expired",
                    LeaseCorrupt => "corrupt",
                    LeaseContended => "? (lease file locked)",
                    _ => a.Vm.IsOff ? "none (agent will detach)" : "none",
                };
                if (a.ThroughChain)
                {
                    text += " (through a checkpoint chain)";
                }

                var problem = a.Vm.IsOff || !text.StartsWith("ours, live", StringComparison.Ordinal);
                disks.Add(new HeldDisk(a.Vm.Id, a.Vm.Name, a.Vm.State.ToString(), a.Disk.ControllerNumber, a.Disk.ControllerLocation, key.Pool, key.Name,
                    VolumeFiles.FileNameOf(a.Disk.Path), a.ThroughChain, text, problem));
                if (text.StartsWith("another VM's", StringComparison.Ordinal) && !a.Vm.IsOff)
                {
                    problems.Add($"{key}: attached to {a.Vm.Name} ({a.Vm.State}) here but leased to {text["another VM's (".Length..text.IndexOf(')', StringComparison.Ordinal)]} (split brain: the agent changes nothing)");
                }
                else if (text.StartsWith("none", StringComparison.Ordinal) && !a.Vm.IsOff)
                {
                    problems.Add($"{key}: attached to {a.Vm.Name} ({a.Vm.State}) here with no lease");
                }
                else if (a.Vm.IsOff)
                {
                    problems.Add($"{key}: VM {a.Vm.Name} is off but still has the disk at SCSI {a.Disk.ControllerNumber}:{a.Disk.ControllerLocation} (the agent detaches it)");
                }
            }
        }

        foreach (var vm in attached.Values.SelectMany(list => list).Select(a => a.Vm).Where(vm => vm.StopAction == VmAutomaticStopAction.Save).DistinctBy(vm => vm.Id))
        {
            problems.Add($"VM {vm.Name} has HyperVolume disks and its automatic stop action is Save (vmAutomaticStopSaves): a host shutdown saves it and its volumes stay held until it is resumed or turned off; set it to ShutDown (Hyper-V changes it only while the VM is off: drain the node and shut the VM down first)");
        }

        if (input.HyperVUnavailableSince is { } since)
        {
            problems.Add($"this host's agent can't list its VMs since {since:u} (Hyper-V not answering): it only holds the leases it last saw (hold-only) and attaches, detaches and releases nothing");
        }

        foreach (var h in held.Where(h => h.Status is "VM not on host" or "EXPIRED" or "disk not attached" or "renewal overdue" or "pinned, VM not on host"))
        {
            problems.Add(h.Status switch
            {
                "pinned, VM not on host" => $"{h.Pool}/{h.Name}: lease pinned by this host for VM {h.VmName}, which isn't on this host; nothing frees it automatically (volume release-lease once the VM is gone for good)",
                "VM not on host" => $"{h.Pool}/{h.Name}: lease names this host for VM {h.VmName}, which isn't on this host",
                "disk not attached" => $"{h.Pool}/{h.Name}: live lease of VM {h.VmName} on this host, which doesn't have the disk",
                "EXPIRED" => $"{h.Pool}/{h.Name}: this host's lease for VM {h.VmName} expired (not renewed)",
                _ => $"{h.Pool}/{h.Name}: lease renewal overdue for VM {h.VmName} (renewed {h.AgeSeconds} s ago)",
            });
        }

        return new HeldByDocument(FormatVersion, input.HostName, input.Now, input.ServiceState,
            held.Count(h => h.Status != "ok" && !h.Status.StartsWith("not renewed by design", StringComparison.Ordinal) && !h.Status.StartsWith("pinned (VM", StringComparison.Ordinal)),
            disks.Count(d => d.Problem), held, disks, input.Scope.Problem, input.HyperVUnavailableSince);
    }

    /// <summary>The reverse view: every VM in scope and its SCSI disks (file names only); the rest as a count.</summary>
    private static AttachmentsDocument Attachments(HostViewInput input, Dictionary<(Guid, AttachedVirtualDisk), DiskBinding> bound, List<string> problems)
    {
        var vms = new List<VmView>();
        foreach (var vm in input.Scope.InScope.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
        {
            var assignment = input.Catalog.Assign(vm.Name, vm.Notes).Value;
            var pool = assignment is PoolAssigned a ? a.Pool.Name : null;
            var disks = new List<VmDiskView>();
            foreach (var disk in vm.Disks.OrderBy(d => d.ControllerNumber).ThenBy(d => d.ControllerLocation))
            {
                var managed = bound.GetValueOrDefault((vm.Id, disk)).Value as ManagedDisk;
                var otherPool = managed is not null && pool is not null && managed.Key.Pool != pool;
                if (otherPool)
                {
                    problems.Add($"{managed!.Key}: attached to VM {vm.Name}, which is in pool {pool} (cross-pool attachment)");
                }

                disks.Add(new VmDiskView(VolumeFiles.FileNameOf(disk.Path), disk.ControllerNumber, disk.ControllerLocation, disk.ControllerVmbusId,
                    managed?.Key.Pool, managed?.Key.Name, managed?.InCheckpointChain ?? false, SupportContext.IsUnderRoot(input.Root, disk.Path), otherPool));
            }

            vms.Add(new VmView(vm.Id, vm.Name, vm.State.ToString(), pool, (assignment as PoolAssigned)?.Source.ToString(), (assignment as PoolRefused)?.Message,
                vm.Scsi?.ControllerCount, vm.Scsi?.UsedSlots, vm.Checkpoints?.Count, vm.Checkpoints?.Type.ToString(), disks, vm.StopAction.ToString()));
        }

        return new AttachmentsDocument(FormatVersion, input.HostName, input.Now, input.Scope.Listing is null ? null : input.Scope.ListedAtUtc, input.Scope.Problem, vms, input.Scope.Others);
    }

    private static void Problems(HostViewInput input, List<ViewVolume> rows, Dictionary<VolumeKey, LeaseReadResult> leases, List<ViewCheckpointFile> checkpoints, List<string> problems)
    {
        if (input.Scope.Problem is { } listing)
        {
            problems.Add($"this host's VMs couldn't be listed: {listing}");
        }

        foreach (var row in rows)
        {
            var key = $"{row.Pool}/{row.Name}";
            switch (row.Verdict)
            {
                case "orphanLease":
                    problems.Add($"{key}: orphan lease (no .vhdx){(row.Lease.OwnerVmName is { } vm ? $"; lease of VM {vm}@{row.Lease.HostName}, {row.Lease.State}" : "")}");
                    break;
                case "cantTell":
                    problems.Add($"{key}: can't tell ({row.Vhdx.Problem ?? row.RowProblem ?? "unknown"}{(row.Vhdx.Win32Error is { } e ? $"; error {e}" : "")})");
                    break;
                case "chain":
                    problems.Add($"{key}: in a checkpoint chain ({string.Join(", ", row.Chain.Children)}); merge or delete the checkpoints, never the .avhdx by hand");
                    break;
                case "leaseLocked":
                    problems.Add($"{key}: the lease file stayed locked while it was read (LeaseContended)");
                    break;
                case "leaseUnreadable":
                    problems.Add($"{key}: lease unreadable ({row.Lease.CorruptReason}), held until {row.Lease.HeldUntilUtc:u}");
                    break;
                case "missing":
                    problems.Add($"{key}: no .vhdx and no lease (named by an attachment or --volume)");
                    break;
            }

            if (row.Lease is { Pinned: true, HostName: { } pinHost } hostPin
                && !string.Equals(pinHost, input.HostName, StringComparison.OrdinalIgnoreCase)
                && input.Hosts is { } hosts
                && hosts.FirstOrDefault(h => string.Equals(h.Name, pinHost, StringComparison.OrdinalIgnoreCase)) is var known
                && known is not { Live: true })
            {
                problems.Add($"{key}: lease pinned for VM {hostPin.OwnerVmName} by host {pinHost}, which has no live status ({(known is null ? "no status file" : $"last heartbeat {known.LastHeartbeatUtc:u}")}): nothing frees it automatically; if {pinHost} won't return, 'volume release-lease'");
            }

            if (row.Lease is { Pinned: true } pinned)
            {
                problems.Add($"{key}: lease pinned for VM {pinned.OwnerVmName} on host {pinned.HostName}{(pinned.PinnedUtc is { } at ? $" since {at:u}" : "")}{(pinned.PinnedReason is { } why ? $" ({why})" : "")}: held, with no expiry, until the VM is resumed or turned off");
            }

            if (row.Lease is { RenewedUtc: { } renewed, AcquiredUtc: { } acquired })
            {
                var ahead = new[] { renewed, acquired }.Max() - input.Now;
                if (ahead > SkewTolerance)
                {
                    problems.Add($"{key}: the lease was written {ahead.TotalSeconds:0} s in the future (by {row.Lease.HostName}): a host's clock is off (only gross skew is detectable here)");
                }
            }
        }

        foreach (var orphan in checkpoints.Where(c => c.Volume is null))
        {
            problems.Add($"{orphan.Pool}/{orphan.FileName}: checkpoint file not traced to a volume");
        }
    }

    private sealed record PoolScan(
        string Pool,
        bool Listed,
        Dictionary<string, (long Size, DateTimeOffset Written)> Disks,
        Dictionary<string, (long Size, DateTimeOffset Written)> Leases,
        List<(string Name, long Size, DateTimeOffset Written)> Checkpoints);

    /// <summary>The root's pool folders, listed one level (never following a reparse point); problems as found.</summary>
    private static Dictionary<string, PoolScan> ScanRoot(string root, List<string> problems, out bool listed)
    {
        listed = false;
        var scans = new Dictionary<string, PoolScan>(StringComparer.Ordinal);
        IReadOnlyList<FileSystemInfo> entries;
        try
        {
            entries = [.. new DirectoryInfo(root).EnumerateFileSystemInfos()];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add($"the VHDX root can't be listed: {ex.Message}{ErrorCode(ex)}");
            return scans;
        }

        listed = true;

        foreach (var entry in entries.OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            if (entry is FileInfo file)
            {
                if (VolumeFiles.Parse(file.Name).Kind != VolumeFileKind.Other)
                {
                    problems.Add($"{ControlChars.Escape(file.Name)} is directly in the VHDX root: not managed (volumes live in pool folders)");
                }

                continue;
            }

            if (VolumeFiles.IsReservedFolder(entry.Name))
            {
                continue;
            }

            if (VolumeFiles.PoolFolderOrNull(entry.Name) is not { } pool)
            {
                problems.Add($"folder {ControlChars.Escape(entry.Name)} in the VHDX root is not a pool folder (ignored by the agent)");
                continue;
            }

            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                problems.Add($"pool folder {pool} is a reparse point: not followed");
                scans[pool] = new PoolScan(pool, false, [], [], []);
                continue;
            }

            scans[pool] = ScanPool(root, pool, problems);
        }

        return scans;
    }

    private static PoolScan ScanPool(string root, string pool, List<string> problems)
    {
        var scan = new PoolScan(pool, true, new(StringComparer.Ordinal), new(StringComparer.Ordinal), []);
        try
        {
            foreach (var entry in new DirectoryInfo(VolumeFiles.PoolPath(root, pool)).EnumerateFileSystemInfos())
            {
                if (entry is not FileInfo file)
                {
                    problems.Add($"{pool}: subfolder {ControlChars.Escape(entry.Name)} (ignored by the agent)");
                    continue;
                }

                if (VolumeFiles.IsReservedFile(file.Name))
                {
                    continue;
                }

                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    problems.Add($"{pool}: {ControlChars.Escape(file.Name)} is a reparse point (link): not followed");
                    continue;
                }

                if (CheckpointFiles.IsCheckpointDiskPath(file.Name))
                {
                    scan.Checkpoints.Add((file.Name, file.Length, file.LastWriteTimeUtc));
                    continue;
                }

                var parsed = VolumeFiles.Parse(file.Name);
                switch (parsed)
                {
                    case { Kind: VolumeFileKind.Disk, Name: { } disk }:
                        scan.Disks[disk] = (file.Length, file.LastWriteTimeUtc);
                        break;
                    case { Kind: VolumeFileKind.Lease, Name: { } lease }:
                        scan.Leases[lease] = (file.Length, file.LastWriteTimeUtc);
                        break;
                    case { Kind: not VolumeFileKind.Other, InvalidReason: { } reason }:
                        problems.Add($"{pool}: {ControlChars.Escape(file.Name)} has an invalid volume name ({reason}); the agent ignores it");
                        break;
                }
            }

            return scan;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add($"pool folder {pool} can't be listed: {ex.Message}{ErrorCode(ex)}");
            return scan with { Listed = false };
        }
    }

    private static string ErrorCode(Exception ex) => VolumeFiles.Win32ErrorOf(ex) is { } code ? $" (error {code})" : "";

    private static long? SizeOf(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static DateTimeOffset? WrittenOf(string path)
    {
        try
        {
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static List<T> Get<T>(Dictionary<VolumeKey, List<T>> map, VolumeKey key)
    {
        if (!map.TryGetValue(key, out var list))
        {
            map[key] = list = [];
        }

        return list;
    }
}
