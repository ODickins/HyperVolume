using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Shared;

/// <summary>Everything <see cref="SharedCommand"/> needs from the machine, so tests can supply fakes.</summary>
/// <param name="HyperV">This host's VMs (read-only listing), behind the same timeout guard as the service.</param>
/// <param name="Audit">The commands' audit logger.</param>
/// <param name="ClusterVms">The failover cluster's VM resources (<c>release-lease</c>); null = not asked.</param>
public sealed record SharedCommandContext(
    string SettingsPath,
    string HostName,
    TimeProvider TimeProvider,
    Func<bool> IsElevated,
    IHyperVHost HyperV,
    TextWriter Output,
    TextWriter Error,
    Serilog.ILogger? Audit = null,
    string? User = null,
    IClusterVmLookup? ClusterVms = null)
{
    /// <summary>How long to wait for <c>_config\cluster.json.lock</c> (tests shorten it).</summary>
    public TimeSpan ConfigLockTimeout { get; init; } = ClusterConfigEditor.LockTimeout;

    /// <summary>How long to wait for a shared volume's <c>volume.lock</c> (tests shorten it).</summary>
    public TimeSpan VolumeLockTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// <c>HyperVolume.Agent.exe shared …</c> (plan 07 D15): host commands for shared (OCFS2) volumes. Every verb needs
/// elevation and an available VHDX root; <c>--pool</c> as for <c>volume</c> (omitted = the default pool). Changes are
/// audited (releases, re-bind approvals, resets and deletes at Warning). The existing <c>volume</c> verbs are untouched.
/// Exit 0 ok, 1 failure or refusal, 2 usage.
/// </summary>
public static class SharedCommand
{
    public const string Name = "shared";
    public const string Show = "show";
    public const string ReleaseLease = "release-lease";
    public const string Rebind = "ocfs2-rebind";
    public const string ResetRecord = "ocfs2-reset-record";
    public const string DeleteO2hb = "delete-o2hb";
    public const string Enable = "enable";
    public const string Disable = "disable";

    public const string PoolFlag = "--pool";
    public const string NameFlag = "--name";
    public const string O2hbFlag = "--o2hb";
    public const string HolderFlag = "--holder";
    public const string HostnameFlag = "--hostname";
    public const string ConfirmFlag = "--confirm";
    public const string ForceFlag = "--force";
    public const string DeadThresholdFlag = "--dead-threshold";
    public const string IdleTimeoutFlag = "--idle-timeout-ms";
    public const string KeepaliveFlag = "--keepalive-ms";
    public const string ReconnectFlag = "--reconnect-ms";
    public const string PortFlag = "--port";

    public const int ExitSuccess = 0;
    public const int ExitFailure = 1;
    public const int ExitUsage = 2;

    /// <summary>How long a re-bind approval lasts.</summary>
    public static readonly TimeSpan RebindApprovalLifetime = TimeSpan.FromHours(1);

    private static readonly string[] ValueFlags = [PoolFlag, NameFlag, HolderFlag, HostnameFlag, DeadThresholdFlag, IdleTimeoutFlag, KeepaliveFlag, ReconnectFlag, PortFlag];
    private static readonly string[] SwitchFlags = [O2hbFlag, ConfirmFlag, ForceFlag];
    private static readonly string[] Verbs = [Show, ReleaseLease, Rebind, ResetRecord, DeleteO2hb, Enable, Disable];

    private sealed record Args(string Verb, Dictionary<string, string> Values, HashSet<string> Switches)
    {
        public string? Value(string flag) => Values.GetValueOrDefault(flag);

        public bool Has(string flag) => Switches.Contains(flag);
    }

    /// <param name="args">Arguments after <c>shared</c>.</param>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, SharedCommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(context);
        var (output, error) = (context.Output, context.Error);
        if (CommandLine.AsksForHelp(args))
        {
            WriteUsage(output);
            return ExitSuccess;
        }

        if (Parse(args, out var problem) is not { } parsed)
        {
            error.ErrorLine(problem!);
            error.WriteLine();
            WriteUsage(error);
            return ExitUsage;
        }

        if (CheckUsage(parsed) is { } usage)
        {
            error.ErrorLine(usage);
            return ExitUsage;
        }

        var pool = "";
        if (parsed.Verb is not (Enable or Disable))
        {
            if (CommandLine.ResolvePool(parsed.Value(PoolFlag), PoolFlag, error) is not { } resolved)
            {
                return ExitUsage;
            }

            pool = resolved;
        }

        if (!context.IsElevated())
        {
            error.ErrorLine("The shared commands must run elevated (as an Administrator).");
            return ExitFailure;
        }

        if (CommandLine.RequireRoot(context.SettingsPath, error) is not { } root)
        {
            return ExitFailure;
        }

        var key = parsed.Has(O2hbFlag) || parsed.Verb is Rebind or ResetRecord or DeleteO2hb
            ? SharedVolumeKey.Heartbeat(pool)
            : new SharedVolumeKey(pool, parsed.Value(NameFlag) ?? "");
        return parsed.Verb switch
        {
            Show => await ShowAsync(root, key, context, cancellationToken).ConfigureAwait(false),
            ReleaseLease => await ReleaseLeaseAsync(root, key, Guid.Parse(parsed.Value(HolderFlag)!), parsed.Has(ForceFlag), context, cancellationToken).ConfigureAwait(false),
            Rebind => await RebindAsync(root, key, parsed.Value(HostnameFlag)!, context, cancellationToken).ConfigureAwait(false),
            ResetRecord => await ResetAsync(root, key, parsed, context, cancellationToken).ConfigureAwait(false),
            DeleteO2hb => await DeleteHeartbeatAsync(root, key, context, cancellationToken).ConfigureAwait(false),
            _ => await SetEnabledAsync(root, parsed.Verb == Enable, context, cancellationToken).ConfigureAwait(false),
        };
    }

    // ---- show ----

    private static async Task<int> ShowAsync(string root, SharedVolumeKey key, SharedCommandContext context, CancellationToken cancellationToken)
    {
        var output = context.Output;
        var folder = SharedVolumeFiles.VolumeFolder(root, key);
        if (!Directory.Exists(folder))
        {
            context.Error.ErrorLine($"Shared volume {key} doesn't exist ('{folder}' not found).");
            return ExitFailure;
        }

        var failures = 0;
        var ttl = Ttl(root);
        output.KeyValue("Shared volume:", key.ToString(), pad: 15);
        output.KeyValue("Folder:", folder, CliStyle.Path, 15);
        output.Line(CliSpan.Label("Files:"));
        foreach (var file in new DirectoryInfo(folder).EnumerateFileSystemInfos().OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            output.WriteLine(file is FileInfo info ? $"  {info.Name}  {info.Length} bytes" : $"  {file.Name}\\  (folder: unexpected)");
        }

        switch (SharedFileStore.ReadRecord(SharedVolumeFiles.RecordPath(root, key), key).Value)
        {
            case SharedRecordFound { Record: var record }:
                output.KeyValue("State:", record.State.ToString().ToLowerInvariant(), pad: 15);
                output.KeyValue("Size:", $"{record.SizeBytes} bytes (recorded)", pad: 15);
                output.KeyValue("Slots:", record.Slots.ToString(CultureInfo.InvariantCulture), pad: 15);
                output.KeyValue("Members:", record.Members.Count == 0 ? "(none recorded)" : string.Join(", ", record.Members), pad: 15);
                output.KeyValue("Disk ID:", record.VirtualDiskId ?? "(unknown)", pad: 15);
                output.KeyValue("Formatted:", record.Formatted ? $"yes (UUID {record.FsUuid})" : "no", pad: 15);
                if (record.Claim is { } claim)
                {
                    output.KeyValue("Format claim:", string.Create(CultureInfo.InvariantCulture,
                        $"generation {claim.Generation}, VM {claim.VmId}, {(claim.Abandoned ? claim.AbandonedAfterFailedMkfs ? "abandoned after a failed mkfs" : "abandoned" : claim.IsExpired(context.TimeProvider.GetUtcNow()) ? "expired" : "live")}, expires {Utc(claim.ExpiresUtc)}{(claim.Uuid is { } u ? $", UUID {u}" : "")}{(claim.PreviousUuid is { } p ? $", previous UUID {p}" : "")}"), pad: 15);
                }

                break;
            case SharedRecordAbsent:
                output.KeyValue("Record:", "no volume.json", CliStyle.WarningText, 15);
                break;
            case SharedRecordUnreadable unreadable:
                output.KeyValue("Record:", $"unreadable: {unreadable.Reason}", CliStyle.ErrorText, 15);
                failures++;
                break;
        }

        output.Line(CliSpan.Label("Holder leases:"));
        switch (HolderLeaseStore.List(folder, key, ttl).Value)
        {
            case HolderLeasesListed { Files.Count: 0 }:
                output.WriteLine("  none");
                break;
            case HolderLeasesListed listed:
                foreach (var file in listed.Files)
                {
                    output.WriteLine($"  {file.FileName}: {DescribeLease(file.State, context.TimeProvider.GetUtcNow())}");
                }

                break;
            case HolderLeasesUnlisted unlisted:
                output.Line(CliSpan.Plain("  "), CliSpan.ErrorText($"can't be listed: {unlisted.Reason}"));
                failures++;
                break;
        }

        output.Line(CliSpan.Label($"On {context.HostName}:"));
        switch ((await context.HyperV.GetVirtualMachinesAsync(cancellationToken).ConfigureAwait(false)).Value)
        {
            case VirtualMachineList list:
                var here = list.Machines.SelectMany(vm => vm.Disks.Where(d => SharedVolumeFiles.ParseDisk(root, d.Path)?.Key == key).Select(d => (vm, d))).ToList();
                if (here.Count == 0)
                {
                    output.WriteLine("  not attached to any VM on this host");
                }

                foreach (var (vm, disk) in here)
                {
                    output.Line(CliSpan.Plain("  "), CliSpan.Untrusted(vm.Name), CliSpan.Plain(string.Create(CultureInfo.InvariantCulture,
                        $" ({vm.Id}, {vm.State}) at SCSI {disk.ControllerNumber}:{disk.ControllerLocation}, file {Path.GetFileName(disk.Path)}")));
                }

                break;
            case HyperVError hyperVError:
                output.Line(CliSpan.Plain("  "), CliSpan.ErrorText($"can't list the VMs on this host: {hyperVError.Message}"));
                failures++;
                break;
        }

        if (key.IsHeartbeat)
        {
            output.Line(CliSpan.Label("Cluster record:"));
            switch (SharedFileStore.ReadClusterRecord(SharedVolumeFiles.ClusterRecordPath(root, key.Pool)).Value)
            {
                case ClusterRecordFound { Record: var record }:
                    output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"  cluster {record.ClusterName}, generation {record.Generation}, port {record.Port}, deadThreshold {record.DeadThreshold}, idleTimeoutMs {record.IdleTimeoutMs}, keepaliveDelayMs {record.KeepaliveDelayMs}, reconnectDelayMs {record.ReconnectDelayMs}, fence {record.FenceMethod.ToString().ToLowerInvariant()}"));
                    output.WriteLine($"  heartbeat region {record.HeartbeatRegionUuid ?? "(not set yet)"}, next node number {record.NextNodeNumber}");
                    foreach (var node in record.Nodes.OrderBy(n => n.Number))
                    {
                        output.Line(CliSpan.Plain($"  node {node.Number}: "), CliSpan.Untrusted($"{node.Hostname} (Kubernetes node {node.NodeName}, VM {node.VmId}, {node.Ip})"));
                    }

                    if (record.RebindApproved is { } approval)
                    {
                        output.Line(CliSpan.Plain("  "), CliSpan.Untrusted($"re-bind of {approval.Hostname} approved until {Utc(approval.ExpiresUtc)}", CliStyle.WarningText));
                    }

                    break;
                case SharedRecordAbsent:
                    output.WriteLine("  none yet");
                    break;
                case SharedRecordUnreadable unreadable:
                    output.Line(CliSpan.Plain("  "), CliSpan.ErrorText($"unreadable: {unreadable.Reason}"));
                    failures++;
                    break;
            }
        }

        return failures == 0 ? ExitSuccess : ExitFailure;
    }

    // ---- release-lease ----

    /// <summary>
    /// The existing release-lease refusals and compare-and-delete, on one holder lease file: refused (never overridable)
    /// while a successful listing here shows the holder VM, not off, with the disk; unless <c>--force</c>, refused when
    /// this host's VMs can't be listed, the lease's host is live (or its status file unreadable), or the failover cluster
    /// knows the VM (or can't be asked).
    /// </summary>
    private static async Task<int> ReleaseLeaseAsync(string root, SharedVolumeKey key, Guid holder, bool force, SharedCommandContext context, CancellationToken cancellationToken)
    {
        var (output, error) = (context.Output, context.Error);
        var ttl = Ttl(root);
        var path = Path.Combine(SharedVolumeFiles.VolumeFolder(root, key), SharedVolumeFiles.HolderLeaseFileName(holder));
        Lease lease;
        switch (HolderLeaseStore.Inspect(path, key, holder, ttl).Value)
        {
            case NoLease:
                output.InfoLine($"VM {holder} has no holder lease on shared volume {key}; nothing to release.");
                return ExitSuccess;
            case LeaseCorrupt corrupt:
                error.ErrorLine($"The holder lease of VM {holder} on {key} is unreadable ({corrupt.Reason}); it is never released by hand.");
                return ExitFailure;
            case LeaseContended contended:
                error.ErrorLine($"The holder lease of VM {holder} on {key} is locked right now ({contended.Reason}); run the command again.");
                return ExitFailure;
            case LeaseFound found:
                lease = found.Lease;
                break;
            default:
                return ExitFailure;
        }

        var describe = Describe(lease);
        var forced = new List<string>();
        switch ((await context.HyperV.GetVirtualMachinesAsync(cancellationToken).ConfigureAwait(false)).Value)
        {
            case VirtualMachineList list:
                if (list.Machines.FirstOrDefault(vm => vm.Id == holder) is { IsOff: false } owner
                    && owner.Disks.Any(d => SharedVolumeFiles.ParseDisk(root, d.Path)?.Key == key))
                {
                    return Refuse(context, key, describe, $"VM {owner.Name} ({owner.State}) on this host has the disk. Turn it off or detach the disk first; the agent then releases the holder lease by itself.");
                }

                break;
            case HyperVError hyperVError when !force:
                return Refuse(context, key, describe, $"This host's VMs can't be listed ({hyperVError.Message}), so Hyper-V can't confirm that VM {lease.OwnerVmName} doesn't have the disk. Check it by hand, then add {ForceFlag}.");
            case HyperVError hyperVError:
                error.WarningLine($"This host's VMs can't be listed ({hyperVError.Message}); releasing anyway ({ForceFlag}).");
                forced.Add("this host's VMs couldn't be listed");
                break;
        }

        var now = context.TimeProvider.GetUtcNow();
        if (!string.Equals(lease.HostName, context.HostName, StringComparison.OrdinalIgnoreCase))
        {
            var status = VolumeCommand.ReadHostStatus(root, lease.HostName, out var unreadable);
            if (status is null && unreadable is { } why)
            {
                if (!force)
                {
                    return Refuse(context, key, describe, $"Host {lease.HostName}'s status file can't be read ({why}), so whether that host is live can't be told. Check it, or add {ForceFlag}.");
                }

                forced.Add($"host {lease.HostName}'s status file is unreadable");
            }
            else if (status is not null && HostStatusService.IsLive(status, now))
            {
                if (!force)
                {
                    return Refuse(context, key, describe, $"Host {lease.HostName} is live (heartbeat {Utc(status.LastHeartbeatUtc)}). Release it on {lease.HostName}, or confirm that host's VM {lease.OwnerVmName} is off and add {ForceFlag}.");
                }

                forced.Add($"host {lease.HostName} is live");
            }
        }

        switch (context.ClusterVms?.Find(holder).Value)
        {
            case ClusterVmFound resource when !force:
                return Refuse(context, key, describe, $"The failover cluster has VM resource '{resource.ResourceName}' ({resource.State}) for VM {lease.OwnerVmName}: it may come back on another node. Remove it from the cluster, or add {ForceFlag}.");
            case ClusterVmFound resource:
                forced.Add($"cluster resource '{resource.ResourceName}' ({resource.State}) exists");
                break;
            case ClusterLookupFailed failed when !force:
                return Refuse(context, key, describe, $"The failover cluster couldn't be asked whether it knows VM {lease.OwnerVmName} ({failed.Reason}). Check it (Get-ClusterResource), or add {ForceFlag}.");
            case ClusterLookupFailed:
                forced.Add("the failover cluster couldn't be asked");
                break;
        }

        foreach (var reason in forced)
        {
            error.WarningLine($"{reason}; releasing anyway ({ForceFlag}).");
        }

        switch (HolderLeaseStore.ReleaseIfUnchanged(path, key, ttl, lease).Value)
        {
            case LeaseReleased:
                context.Audit?.Warning("Shared command 'release-lease' released the holder lease of VM {VmId} on {Volume} on {Host} (user {User}){Forced}: {Lease}",
                    holder, key.ToString(), context.HostName, context.User ?? "unknown",
                    forced.Count == 0 ? "" : $" with --force ({string.Join("; ", forced)})",
                    JsonSerializer.Serialize(lease, LeaseJsonContext.Default.Lease).ReplaceLineEndings(" "));
                output.SuccessLine($"Released the holder lease on {key}: {describe}.");
                output.WriteLine("Make sure that VM never resumes with the volume.");
                return ExitSuccess;
            case NoLease:
                output.InfoLine($"The holder lease was already gone; nothing released.");
                return ExitSuccess;
            case LeaseChanged changed:
                return Refuse(context, key, describe, $"The holder lease changed while it was checked (now {Describe(changed.Current)}); nothing was released. Run the command again.");
            default:
                return Refuse(context, key, describe, "The holder lease couldn't be released now (locked or unreadable); run the command again.");
        }
    }

    // ---- cluster record ----

    private static async Task<int> RebindAsync(string root, SharedVolumeKey key, string hostname, SharedCommandContext context, CancellationToken cancellationToken)
    {
        var expires = context.TimeProvider.GetUtcNow() + RebindApprovalLifetime;
        return await EditRecordAsync(root, key, context, "ocfs2-rebind", record =>
        {
            if (!record.Nodes.Any(n => string.Equals(n.Hostname, hostname, StringComparison.Ordinal)))
            {
                return (null, $"the cluster record has no node with hostname '{hostname}'.");
            }

            return (record with { RebindApproved = new SharedRebindApproval(hostname, expires) }, null);
        }, done => $"Approved re-binding node {hostname} to a new VM until {Utc(expires)}. The replacement node's OCFS2 driver re-binds the entry when it starts (its old VM must hold no heartbeat lease).", cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> ResetAsync(string root, SharedVolumeKey key, Args parsed, SharedCommandContext context, CancellationToken cancellationToken)
    {
        int? Number(string flag) => parsed.Value(flag) is { } text ? int.Parse(text, CultureInfo.InvariantCulture) : null;
        var ttl = Ttl(root);
        // The guard, checked under volume.lock (an attach takes its holder lease under the same lock): no node may still
        // be in the cluster: no holder lease on _o2hb (a node may still heartbeat) and no VM here with it attached.
        async Task<string?> NoNodeLeft(CancellationToken token)
        {
            switch (HolderLeaseStore.List(SharedVolumeFiles.VolumeFolder(root, key), key, ttl).Value)
            {
                case HolderLeasesListed { Files.Count: > 0 } listed:
                    return $"the heartbeat volume still has holder leases ({string.Join(", ", listed.Files.Select(f => f.FileName))}): every node must leave first (a VM whose leave couldn't detach the heartbeat volume must be powered off, which frees its lease).";
                case HolderLeasesUnlisted unlisted:
                    return $"the heartbeat volume's holder leases can't be listed ({unlisted.Reason}).";
            }

            return (await context.HyperV.GetVirtualMachinesAsync(token).ConfigureAwait(false)).Value switch
            {
                VirtualMachineList list when list.Machines.FirstOrDefault(m => m.Disks.Any(d => SharedVolumeFiles.ParseDisk(root, d.Path)?.Key == key)) is { } vm =>
                    $"VM {vm.Name} ({vm.State}) on this host has the heartbeat volume attached: it must leave (or be powered off) first.",
                VirtualMachineList => null,
                HyperVError hyperVError => $"this host's VMs can't be listed ({hyperVError.Message}), so whether a VM here has the heartbeat volume attached can't be told.",
                _ => "this host's VMs can't be listed.",
            };
        }

        return await EditRecordAsync(root, key, context, "ocfs2-reset-record", record =>
        {
            var reset = record with
            {
                Nodes = [],
                NextNodeNumber = 0,
                RebindApproved = null,
                DeadThreshold = Number(DeadThresholdFlag) ?? record.DeadThreshold,
                IdleTimeoutMs = Number(IdleTimeoutFlag) ?? record.IdleTimeoutMs,
                KeepaliveDelayMs = Number(KeepaliveFlag) ?? record.KeepaliveDelayMs,
                ReconnectDelayMs = Number(ReconnectFlag) ?? record.ReconnectDelayMs,
                Port = Number(PortFlag) ?? record.Port,
            };
            return SharedClusterRecordRules.Shape(reset) is { } invalid ? (null, invalid) : (reset, null);
        }, done => $"Reset the OCFS2 cluster record of pool {key.Pool}: no nodes, numbering from 0, cluster name {done.ClusterName} and heartbeat volume kept (port {done.Port}, deadThreshold {done.DeadThreshold}, idleTimeoutMs {done.IdleTimeoutMs}, keepaliveDelayMs {done.KeepaliveDelayMs}, reconnectDelayMs {done.ReconnectDelayMs}). Nodes re-join as their OCFS2 drivers start.", cancellationToken, NoNodeLeft).ConfigureAwait(false);
    }

    /// <summary>Read-modify-write of the cluster record under the heartbeat folder's <c>volume.lock</c> (the lock every agent put takes).</summary>
    private static async Task<int> EditRecordAsync(string root, SharedVolumeKey key, SharedCommandContext context, string verb,
        Func<SharedClusterRecord, (SharedClusterRecord? Changed, string? Refusal)> edit, Func<SharedClusterRecord, string> describe, CancellationToken cancellationToken,
        Func<CancellationToken, Task<string?>>? underLock = null)
    {
        var folder = SharedVolumeFiles.VolumeFolder(root, key);
        IDisposable handle;
        switch ((await SharedFileStore.LockAsync(folder, cancellationToken, context.VolumeLockTimeout).ConfigureAwait(false)).Value)
        {
            case SharedLockHeld held:
                handle = held.Handle;
                break;
            case SharedLockFolderMissing:
                return RefuseRecord(context, key, verb, $"pool {key.Pool} has no OCFS2 cluster record.");
            case SharedLockBusy busy:
                context.Error.ErrorLine($"The cluster record is busy ({busy.Reason}); run the command again.");
                return ExitFailure;
            default:
                return ExitFailure;
        }

        using var volumeLock = handle;

        // A guard that must hold while the record changes (checked under the same lock attaches take).
        if (underLock is not null && await underLock(cancellationToken).ConfigureAwait(false) is { } guardRefusal)
        {
            return RefuseRecord(context, key, verb, guardRefusal);
        }

        var path = SharedVolumeFiles.ClusterRecordPath(root, key.Pool);
        SharedClusterRecord stored;
        switch (SharedFileStore.ReadClusterRecord(path).Value)
        {
            case ClusterRecordFound found:
                stored = found.Record;
                break;
            case SharedRecordAbsent:
                return RefuseRecord(context, key, verb, $"pool {key.Pool} has no OCFS2 cluster record.");
            case SharedRecordUnreadable unreadable:
                return RefuseRecord(context, key, verb, $"the cluster record can't be read ({unreadable.Reason}).");
            default:
                return ExitFailure;
        }

        var (changed, refusal) = edit(stored);
        if (changed is null)
        {
            return RefuseRecord(context, key, verb, refusal ?? "no change");
        }

        var written = changed with { Generation = stored.Generation + 1 };
        if (SharedFileStore.WriteAtomic(path, SharedFileStore.Serialize(written)) is { } writeError)
        {
            context.Error.ErrorLine("Failed:", $"the cluster record couldn't be written ({writeError}); nothing changed.");
            return ExitFailure;
        }

        context.Audit?.Warning("Shared command '{Verb}' changed the OCFS2 cluster record of pool {Pool} on {Host} (user {User}): generation {Old} → {New}: {Record}",
            verb, key.Pool, context.HostName, context.User ?? "unknown", stored.Generation, written.Generation,
            JsonSerializer.Serialize(written, SharedJsonContext.Default.SharedClusterRecord).ReplaceLineEndings(" "));
        context.Output.SuccessLine(describe(written));
        return ExitSuccess;
    }

    private static int RefuseRecord(SharedCommandContext context, SharedVolumeKey key, string verb, string reason)
    {
        context.Error.ErrorLine("Refused:", reason);
        context.Audit?.Information("Shared command '{Verb}' refused for pool {Pool} on {Host} (user {User}): {Reason}", verb, key.Pool, context.HostName, context.User ?? "unknown", reason);
        return ExitFailure;
    }

    // ---- delete-o2hb ----

    private static async Task<int> DeleteHeartbeatAsync(string root, SharedVolumeKey key, SharedCommandContext context, CancellationToken cancellationToken)
    {
        var outcome = await SharedVolumeDeleter.DeleteAsync(root, key, async token =>
        {
            switch ((await context.HyperV.GetVirtualMachinesAsync(token).ConfigureAwait(false)).Value)
            {
                case VirtualMachineList list:
                    var vm = list.Machines.FirstOrDefault(m => m.Disks.Any(d => SharedVolumeFiles.ParseDisk(root, d.Path)?.Key == key));
                    return new SharedAttachmentCheck(vm is null ? null : $"{vm.Name} ({vm.State})", null);
                case HyperVError hyperVError:
                    return new SharedAttachmentCheck(null, $"this host's VMs can't be listed ({hyperVError.Message})");
                default:
                    return new SharedAttachmentCheck(null, "this host's VMs can't be listed");
            }
        }, cancellationToken, context.VolumeLockTimeout).ConfigureAwait(false);

        switch (outcome.Value)
        {
            case SharedDeleted { Existed: false }:
                context.Output.InfoLine($"Pool {key.Pool} has no heartbeat volume; nothing to delete.");
                return ExitSuccess;
            case SharedDeleted deleted:
                context.Audit?.Warning("Shared command 'delete-o2hb' deleted the heartbeat volume and cluster record of pool {Pool} on {Host} (user {User}): {Files}",
                    key.Pool, context.HostName, context.User ?? "unknown", string.Join(", ", deleted.RemovedFiles));
                context.Output.SuccessLine($"Deleted the heartbeat volume and OCFS2 cluster record of pool {key.Pool} ({string.Join(", ", deleted.RemovedFiles)}).");
                return ExitSuccess;
            case SharedDeleteHeld held:
                return RefuseRecord(context, key, DeleteO2hb, $"the heartbeat volume has holder leases ({string.Join(", ", held.LeaseFiles)}): every node must leave first.");
            case SharedDeleteAttachedHere attached:
                return RefuseRecord(context, key, DeleteO2hb, $"VM {attached.VmName} on this host has the heartbeat volume attached.");
            case SharedDeleteUnexpected unexpected:
                return RefuseRecord(context, key, DeleteO2hb, $"the heartbeat folder holds files the agent didn't record ({string.Join(", ", unexpected.Files)}); nothing was deleted.");
            case SharedDeleteInUse inUse:
                return RefuseRecord(context, key, DeleteO2hb, $"the heartbeat volume's disk is open ({inUse.Reason}); nothing was deleted.");
            case SharedDeleteNotReady notReady:
                return RefuseRecord(context, key, DeleteO2hb, $"{notReady.Reason}; run the command again.");
            case SharedDeleteFailed failed:
                context.Error.ErrorLine("Failed:", $"{failed.Reason}. Run the same command again to finish.");
                return ExitFailure;
            default:
                return ExitFailure;
        }
    }

    // ---- enable / disable ----

    private static async Task<int> SetEnabledAsync(string root, bool enabled, SharedCommandContext context, CancellationToken cancellationToken)
    {
        var (output, error) = (context.Output, context.Error);
        IDisposable configLock;
        switch ((await ClusterConfigEditor.AcquireLockAsync(root, context.ConfigLockTimeout, cancellationToken).ConfigureAwait(false)).Value)
        {
            case ClusterConfigLockHeld held:
                configLock = held.Handle;
                break;
            case ClusterConfigLockBusy busy:
                error.ErrorLine($"cluster.json is busy: {busy.Reason}");
                return ExitFailure;
            case ClusterConfigLockFailed failed:
                error.ErrorLine("Failed:", $"the cluster.json edit lock can't be taken: {failed.Reason}");
                return ExitFailure;
            default:
                return ExitFailure;
        }

        using var lockHandle = configLock;
        ClusterConfigEditable document;
        switch (ClusterConfigEditor.Load(root).Value)
        {
            case ClusterConfigEditable editable:
                document = editable;
                break;
            case ClusterConfigNotEditable notEditable:
                error.ErrorLine("Refused:", notEditable.Reason);
                return ExitFailure;
            default:
                return ExitFailure;
        }

        var before = document.Root.DeepClone();
        if (ClusterConfigEditor.GetOrAddObject(document.Root, SharedVolumesOptions.SectionName, out var problem) is not { } section)
        {
            error.ErrorLine("Refused:", problem ?? "the SharedVolumes section can't be edited");
            return ExitFailure;
        }

        ClusterConfigEditor.Set(section, nameof(SharedVolumesOptions.Enabled), JsonValue.Create(enabled));
        var state = enabled ? "enabled" : "disabled";
        if (JsonNode.DeepEquals(before, document.Root))
        {
            output.InfoLine($"No change: shared volumes are already {state}.");
            return ExitSuccess;
        }

        switch ((await ClusterConfigEditor.SaveAsync(document.Path, document.Root, cancellationToken).ConfigureAwait(false)).Value)
        {
            case ClusterConfigSaved:
                context.Audit?.Information("Shared command '{Verb}' changed {Path} on {Host} (user {User}): SharedVolumes.Enabled = {Enabled}",
                    enabled ? Enable : Disable, document.Path, context.HostName, context.User ?? "unknown", enabled);
                output.SuccessLine($"Shared volumes {state} (SharedVolumes.Enabled = {(enabled ? "true" : "false")}).");
                output.WriteLine(enabled
                    ? "Every agent applies it within Agent:ClusterConfigPollSeconds. Only new shared volumes and new OCFS2 cluster records need it."
                    : "Existing shared volumes keep working (attach, detach, resize, delete); only new ones are refused.");
                return ExitSuccess;
            case ClusterConfigSaveRefused invalid:
                error.ErrorLine("Refused:", "the change would make cluster.json invalid; nothing was written:");
                foreach (var message in invalid.Errors)
                {
                    error.Line(CliSpan.Plain("  "), CliSpan.Untrusted(message, CliStyle.ErrorText));
                }

                return ExitFailure;
            case ClusterConfigSaveFailed failed:
                error.ErrorLine("Failed:", failed.Reason);
                return ExitFailure;
            default:
                return ExitFailure;
        }
    }

    // ---- parsing ----

    private static Args? Parse(IReadOnlyList<string> args, out string? problem)
    {
        problem = null;
        if (args.Count == 0 || !Verbs.Contains(args[0], StringComparer.OrdinalIgnoreCase))
        {
            problem = args.Count == 0 ? "'shared' needs a verb." : $"Unknown verb '{args[0]}'.";
            return null;
        }

        var verb = Verbs.First(v => string.Equals(v, args[0], StringComparison.OrdinalIgnoreCase));
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var switches = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Count; i++)
        {
            var arg = args[i];
            if (ValueFlags.FirstOrDefault(f => string.Equals(f, arg, StringComparison.OrdinalIgnoreCase)) is { } valueFlag)
            {
                if (i + 1 >= args.Count || values.ContainsKey(valueFlag))
                {
                    problem = values.ContainsKey(valueFlag) ? $"{valueFlag} is given twice." : $"{valueFlag} needs a value.";
                    return null;
                }

                values[valueFlag] = args[++i];
            }
            else if (SwitchFlags.FirstOrDefault(f => string.Equals(f, arg, StringComparison.OrdinalIgnoreCase)) is { } switchFlag)
            {
                if (!switches.Add(switchFlag))
                {
                    problem = $"{switchFlag} is given twice.";
                    return null;
                }
            }
            else
            {
                problem = $"Unexpected argument '{arg}'.";
                return null;
            }
        }

        return new Args(verb, values, switches);
    }

    /// <summary>Which flags each verb takes and requires. Null = fine.</summary>
    private static string? CheckUsage(Args args)
    {
        string[] allowed = args.Verb switch
        {
            Show => [PoolFlag, NameFlag, O2hbFlag],
            ReleaseLease => [PoolFlag, NameFlag, O2hbFlag, HolderFlag, ConfirmFlag, ForceFlag],
            Rebind => [PoolFlag, HostnameFlag, ConfirmFlag],
            ResetRecord => [PoolFlag, ConfirmFlag, DeadThresholdFlag, IdleTimeoutFlag, KeepaliveFlag, ReconnectFlag, PortFlag],
            DeleteO2hb => [PoolFlag, ConfirmFlag],
            _ => [],
        };
        if (args.Values.Keys.Concat(args.Switches).FirstOrDefault(f => !allowed.Contains(f)) is { } extra)
        {
            return $"'{Name} {args.Verb}' doesn't take {extra}.";
        }

        if (args.Verb is Show or ReleaseLease && (args.Value(NameFlag) is null) == !args.Has(O2hbFlag))
        {
            return $"'{Name} {args.Verb}' needs exactly one of {NameFlag} <volume> or {O2hbFlag}.";
        }

        if (args.Value(NameFlag) is { } name && SharedVolumeFiles.ValidateName(name) is { } invalid)
        {
            return $"'{name}' is not a valid shared volume name: {invalid}.";
        }

        if (args.Verb == ReleaseLease && !Guid.TryParse(args.Value(HolderFlag), out _))
        {
            return $"'{Name} {ReleaseLease}' needs {HolderFlag} <VM ID> (a GUID; 'shared show' lists the holder lease files).";
        }

        if (args.Verb == Rebind && string.IsNullOrWhiteSpace(args.Value(HostnameFlag)))
        {
            return $"'{Name} {Rebind}' needs {HostnameFlag} <hostname> (the node's UTS hostname as the cluster record shows it).";
        }

        foreach (var flag in new[] { DeadThresholdFlag, IdleTimeoutFlag, KeepaliveFlag, ReconnectFlag, PortFlag })
        {
            if (args.Value(flag) is { } text && !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                return $"{flag} needs a whole number (got '{text}').";
            }
        }

        if (args.Verb is ReleaseLease or Rebind or ResetRecord or DeleteO2hb && !args.Has(ConfirmFlag))
        {
            return $"'{Name} {args.Verb}' changes shared state other nodes rely on; it is refused without {ConfirmFlag}.";
        }

        return null;
    }

    // ---- helpers ----

    private static TimeSpan Ttl(string root) =>
        ClusterSettingsLoader.Load(Path.Combine(VolumeFiles.ConfigFolderPath(root), ClusterConfigManager.FileName)).Value is ClusterSettingsLoaded loaded
            ? loaded.Settings.Leases.Ttl
            : new LeasesOptions().Ttl;

    private static int Refuse(SharedCommandContext context, SharedVolumeKey key, string describe, string reason)
    {
        context.Error.ErrorLine($"Not releasing the holder lease on {key} ({describe}): {reason}");
        context.Audit?.Information("Shared command 'release-lease' refused for {Volume} on {Host} (user {User}): {Reason}", key.ToString(), context.HostName, context.User ?? "unknown", reason);
        return ExitFailure;
    }

    private static string DescribeLease(LeaseReadResult result, DateTimeOffset now) => result.Value switch
    {
        LeaseFound { Lease: var lease } => $"{Describe(lease)}{(lease.IsPinned ? "" : lease.IsExpired(now) ? " (EXPIRED)" : " (live)")}",
        LeaseCorrupt corrupt => $"unreadable ({corrupt.Reason}); held until {Utc(corrupt.HeldUntilUtc)}",
        LeaseContended contended => $"locked ({contended.Reason})",
        _ => "gone",
    };

    private static string Describe(Lease lease) =>
        $"VM {lease.OwnerVmName} ({lease.OwnerVmId}) via host {lease.HostName}, generation {lease.Generation}, "
        + (lease.IsPinned ? $"pinned{(lease.PinnedReason is { } why ? $" ({why})" : "")}" : $"expires {Utc(lease.ExpiresUtc)}");

    private static string Utc(DateTimeOffset time) =>
        time >= Lease.PinnedExpiry ? "never" : time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static void WriteUsage(TextWriter writer)
    {
        writer.UsageLine("Usage:");
        writer.UsageLine($"  HyperVolume.Agent.exe shared {Show} [{PoolFlag} <pool>] ({NameFlag} <volume> | {O2hbFlag})");
        writer.UsageLine("      Read-only: a shared (OCFS2) volume's folder, files, volume.json, holder leases and attachments on this host;");
        writer.UsageLine($"      with {O2hbFlag} the pool's heartbeat volume and its OCFS2 cluster record.");
        writer.UsageLine($"  HyperVolume.Agent.exe shared {ReleaseLease} [{PoolFlag} <pool>] ({NameFlag} <volume> | {O2hbFlag}) {HolderFlag} <vmId> {ConfirmFlag} [{ForceFlag}]");
        writer.UsageLine("      Deletes one holder lease file whose VM or host is gone (as 'volume release-lease'). Refused while a VM on this");
        writer.UsageLine($"      host that isn't off has the disk; {ForceFlag} overrides the other refusals. Audited.");
        writer.UsageLine($"  HyperVolume.Agent.exe shared {Rebind} [{PoolFlag} <pool>] {HostnameFlag} <hostname> {ConfirmFlag}");
        writer.UsageLine("      Approves, for 1 hour, re-binding that OCFS2 node's entry to a replacement VM (same hostname and IP). Audited.");
        writer.UsageLine($"  HyperVolume.Agent.exe shared {ResetRecord} [{PoolFlag} <pool>] {ConfirmFlag} [{DeadThresholdFlag} n] [{IdleTimeoutFlag} n] [{KeepaliveFlag} n] [{ReconnectFlag} n] [{PortFlag} n]");
        writer.UsageLine("      The offline reset: with every node gone (no heartbeat holder lease), clears the nodes and numbering, keeps the");
        writer.UsageLine("      cluster name and heartbeat volume, and may set new timeouts or port. Audited.");
        writer.UsageLine($"  HyperVolume.Agent.exe shared {DeleteO2hb} [{PoolFlag} <pool>] {ConfirmFlag}");
        writer.UsageLine("      Decommissioning: deletes the heartbeat volume and the cluster record (refused while any node holds it). Audited.");
        writer.UsageLine($"  HyperVolume.Agent.exe shared {Enable} | {Disable}");
        writer.UsageLine("      Sets SharedVolumes.Enabled in the shared cluster.json (new shared volumes need it; existing ones never do). Audited.");
        writer.UsageLine($"      Omit {PoolFlag} for the default pool.");
    }
}
