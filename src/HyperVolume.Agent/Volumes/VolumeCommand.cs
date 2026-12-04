using System.Globalization;
using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;

namespace HyperVolume.Agent.Volumes;

/// <summary>Everything <see cref="VolumeCommand"/> needs from the machine, so tests can supply fakes.</summary>
/// <param name="HostName">This host's name (compared with a lease's host).</param>
/// <param name="IsElevated">True when running as an Administrator (elevated).</param>
/// <param name="HyperV">This host's VMs and disks (read-only calls only).</param>
public sealed record VolumeCommandContext(
    string SettingsPath,
    string HostName,
    TimeProvider TimeProvider,
    Func<bool> IsElevated,
    IHyperVHost HyperV,
    TextWriter Output,
    TextWriter Error);

/// <summary>A VM on this host that has the volume attached, directly or through a checkpoint chain.</summary>
public sealed record LocalAttachment(VirtualMachine Vm, AttachedVirtualDisk Disk, IReadOnlyList<string>? Chain)
{
    public bool ThroughChain => Chain is not null;
}

/// <summary>What <c>volume show</c> found, and what <see cref="VolumeCommand.Advise"/> bases its suggestion on.</summary>
public sealed record VolumeFindings(
    string HostName,
    DateTimeOffset Now,
    LeaseReadResult Lease,
    IReadOnlyList<LocalAttachment>? LocalAttachments,
    IReadOnlyList<string> CheckpointChildren,
    int ReconcileIntervalSeconds);

/// <summary>
/// <c>HyperVolume.Agent.exe volume show [--pool &lt;name&gt;] --name &lt;name&gt;</c>: why a volume is (or isn't) held,
/// and what to do about it. Read-only: never changes a file, a lease or a VM. Lease files are read sharing read, write
/// and delete (<see cref="LeaseStore.Inspect"/>), so the running agent is never locked out by it. <c>--pool</c> as for
/// <c>auth</c> (omitted = the default pool). Needs elevation and an available VHDX root (from the local agent.json).
/// Exit 0 ok, 1 failure, 2 usage.
/// </summary>
public static class VolumeCommand
{
    public const string Name = "volume";
    public const string Show = "show";
    public const string PoolFlag = "--pool";
    public const string NameFlag = "--name";

    public const int ExitSuccess = 0;
    public const int ExitFailure = 1;
    public const int ExitUsage = 2;

    /// <param name="args">Arguments after <c>volume</c>.</param>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, VolumeCommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(context);
        var (output, error) = (context.Output, context.Error);
        if (args.Count > 0 && CommandLine.IsHelp(args[0]))
        {
            WriteUsage(output);
            return ExitSuccess;
        }

        if (Parse(args) is not { } parsed)
        {
            WriteUsage(error);
            return ExitUsage;
        }

        var (poolArgument, name) = parsed;

        if (VolumeNames.Validate(name).Value is InvalidVolumeName invalid)
        {
            error.WriteLine($"'{name}' is not a valid volume name: {invalid.Reason}.");
            return ExitUsage;
        }

        if (CommandLine.ResolvePool(poolArgument, PoolFlag, error) is not { } pool)
        {
            return ExitUsage;
        }

        if (!context.IsElevated())
        {
            error.WriteLine("The volume commands must run elevated (as an Administrator).");
            return ExitFailure;
        }

        if (CommandLine.RequireRoot(context.SettingsPath, error) is not { } root)
        {
            return ExitFailure;
        }

        var key = new VolumeKey(pool, name);
        var diskPath = VolumeFiles.DiskPath(root, key);
        long fileSize;
        switch (VolumeFiles.Stat(diskPath).Value)
        {
            case VolumeFileNotFound:
                error.WriteLine($"Volume {key} doesn't exist ('{diskPath}' not found).");
                return ExitFailure;
            case VolumeFileStatFailed failed:
                error.WriteLine($"Can't tell whether volume {key} exists: {failed.Reason}");
                return ExitFailure;
            default:
                try
                {
                    fileSize = new FileInfo(diskPath).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    error.WriteLine($"Can't read '{diskPath}': {ex.Message}");
                    return ExitFailure;
                }

                break;
        }

        var (leases, reconciler, settingsNote) = ClusterTimings(root);
        var failures = 0;
        var hyperV = context.HyperV;
        var inspector = new CheckpointInspector(hyperV);

        var virtualSize = (await hyperV.GetVirtualDiskSizeAsync(diskPath, cancellationToken).ConfigureAwait(false)).Value switch
        {
            VirtualDiskSize size => $"{size.VirtualSizeBytes} bytes ({GiB(size.VirtualSizeBytes)})",
            HyperVError e => $"(unreadable: {e.Message})",
            _ => "(unknown)",
        };

        var lease = LeaseStore.Inspect(VolumeFiles.LeasePath(root, key), key, leases.Ttl);

        IReadOnlyList<LocalAttachment>? local = null;
        string? listingProblem = null;
        switch ((await hyperV.GetVirtualMachinesAsync(cancellationToken).ConfigureAwait(false)).Value)
        {
            case VirtualMachineList list:
                var found = new List<LocalAttachment>();
                foreach (var vm in list.Machines)
                {
                    foreach (var disk in vm.Disks)
                    {
                        if ((await inspector.BindAsync(root, disk, cancellationToken).ConfigureAwait(false)).Value is ManagedDisk managed && managed.Key == key)
                        {
                            found.Add(new LocalAttachment(vm, disk, managed.Chain));
                        }
                    }
                }

                local = found;
                break;
            case HyperVError e:
                listingProblem = e.Message;
                failures++;
                break;
        }

        var children = (await inspector.FindChildrenAsync(root, VolumeFiles.PoolPath(root, pool), cancellationToken).ConfigureAwait(false))
            .Where(c => c.Volume == key)
            .Select(c => c.Path)
            .ToList();

        var now = context.TimeProvider.GetUtcNow();
        output.WriteLine($"Volume:        {key}");
        output.WriteLine($"Path:          {diskPath}");
        output.WriteLine($"Virtual size:  {virtualSize}");
        output.WriteLine($"File size:     {fileSize} bytes ({GiB(fileSize)})");
        output.WriteLine($"Lease:         {DescribeLease(lease, now)}");
        if (lease.Value is LeaseContended)
        {
            failures++;
        }

        if (local is null)
        {
            output.WriteLine($"On {context.HostName}:  can't list the VMs on this host: {listingProblem}");
        }
        else if (local.Count == 0)
        {
            output.WriteLine($"On {context.HostName}:  not attached to any VM on this host");
        }
        else
        {
            foreach (var attachment in local)
            {
                output.WriteLine($"On {context.HostName}:  attached to VM {attachment.Vm.Name} ({attachment.Vm.Id}, {attachment.Vm.State}) at SCSI {attachment.Disk.ControllerNumber}:{attachment.Disk.ControllerLocation}"
                    + (attachment.ThroughChain ? $" through a checkpoint chain: {string.Join(" -> ", attachment.Chain!)}" : ""));
            }
        }

        output.WriteLine(children.Count == 0 && local?.Any(a => a.ThroughChain) != true
            ? "Checkpoints:   not in a checkpoint chain"
            : $"Checkpoints:   IN A CHECKPOINT CHAIN ({children.Count} checkpoint file(s) beside it{(children.Count > 0 ? ": " + string.Join(", ", children.Select(Path.GetFileName)) : "")})");
        if (settingsNote is not null)
        {
            output.WriteLine($"Settings:      {settingsNote}");
        }

        output.WriteLine();
        output.WriteLine("Suggested fix:");
        foreach (var line in Advise(new VolumeFindings(context.HostName, now, lease, local, children, reconciler.IntervalSeconds)))
        {
            output.WriteLine($"  {line}");
        }

        return failures == 0 ? ExitSuccess : ExitFailure;
    }

    /// <summary>
    /// What to do about the volume, from what <c>volume show</c> found: the checkpoint chain first (it needs a human),
    /// then a VM on this host that has it, then a live lease from another host (or this one), then a corrupt lease.
    /// </summary>
    public static IReadOnlyList<string> Advise(VolumeFindings findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        var lines = new List<string>();
        var interval = findings.ReconcileIntervalSeconds;
        var local = findings.LocalAttachments ?? [];

        foreach (var chained in local.Where(a => a.ThroughChain))
        {
            lines.Add($"VM {chained.Vm.Name} on host {findings.HostName} has the volume through a checkpoint chain: merge or delete its checkpoints "
                + $"(Get-VMSnapshot -VMName '{chained.Vm.Name}'; Remove-VMSnapshot -VMName '{chained.Vm.Name}' -Name <name>). Never remove or delete the .avhdx by hand: that loses data.");
        }

        if (findings.CheckpointChildren.Count > 0 && !local.Any(a => a.ThroughChain))
        {
            lines.Add("Checkpoint files descend from the volume, but no VM on this host has them: find the VM (another host, or a stopped backup) and merge or delete its checkpoints; "
                + "an orphaned .avhdx is merged by hand with Merge-VHD once nothing has either file open.");
        }

        foreach (var direct in local.Where(a => !a.ThroughChain))
        {
            lines.Add(direct.Vm.IsOff
                ? $"VM {direct.Vm.Name} on host {findings.HostName} is off: the agent detaches the disk within {interval} s."
                : $"Power off VM {direct.Vm.Name} on host {findings.HostName}, or detach on host {findings.HostName} with "
                    + $"Remove-VMHardDiskDrive -VMName '{direct.Vm.Name}' -ControllerType SCSI -ControllerNumber {direct.Disk.ControllerNumber} -ControllerLocation {direct.Disk.ControllerLocation}; "
                    + $"the lease is released within {interval} s.");
        }

        if (local.Count > 0)
        {
            return lines;
        }

        switch (findings.Lease.Value)
        {
            case LeaseFound { Lease: var lease } when !lease.IsExpired(findings.Now):
                var expires = Utc(lease.ExpiresUtc);
                if (string.Equals(lease.HostName, findings.HostName, StringComparison.OrdinalIgnoreCase))
                {
                    lines.Add(findings.LocalAttachments is null
                        ? $"The lease is held by VM {lease.OwnerVmName} on this host; check that VM (Get-VMHardDiskDrive -VMName '{lease.OwnerVmName}'). The lease expires at {expires} unless renewed."
                        : $"VM {lease.OwnerVmName} on this host no longer has the disk: the agent releases the lease within {interval} s (it expires at {expires} at the latest); wait.");
                }
                else
                {
                    lines.Add($"Power off VM {lease.OwnerVmName} on host {lease.HostName}, or detach on host {lease.HostName} with Remove-VMHardDiskDrive; the lease is released within {interval} s.");
                    lines.Add($"If host {lease.HostName} or its agent is down, the lease expires at {expires}; wait.");
                }

                break;
            case LeaseCorrupt corrupt when !corrupt.IsExpired(findings.Now):
                lines.Add($"The lease file is unreadable and counts as held until {Utc(corrupt.HeldUntilUtc)}; wait (an agent then replaces it). Don't delete it by hand while a VM may have the disk.");
                break;
            case LeaseContended:
                lines.Add("The lease file is locked right now (an agent is writing it); run the command again.");
                break;
            default:
                if (findings.CheckpointChildren.Count == 0)
                {
                    lines.Add(findings.LocalAttachments is null
                        ? "No live lease. The VMs on this host couldn't be listed, so check them by hand (Get-VMHardDiskDrive)."
                        : "Nothing holds the volume: no live lease, and no VM on this host has it attached.");
                }

                break;
        }

        return lines;
    }

    private static string DescribeLease(LeaseReadResult lease, DateTimeOffset now) => lease.Value switch
    {
        LeaseFound { Lease: var l } => $"VM {l.OwnerVmName} ({l.OwnerVmId}) on host {l.HostName}, "
            + (l.IsExpired(now) ? $"EXPIRED at {Utc(l.ExpiresUtc)} (no longer holds the volume)" : $"live, expires {Utc(l.ExpiresUtc)} unless renewed")
            + $" (renewed {Utc(l.RenewedUtc)}, generation {l.Generation})",
        LeaseCorrupt corrupt => $"UNREADABLE ({corrupt.Reason}); counts as held until {Utc(corrupt.HeldUntilUtc)}"
            + (corrupt.IsExpired(now) ? " (passed: an agent may replace it)" : ""),
        LeaseContended contended => $"can't be read right now: {contended.Reason}",
        _ => "none",
    };

    /// <summary>TTL and reconcile interval from the shared cluster.json; the defaults (with a note) when it can't be read.</summary>
    private static (LeasesOptions Leases, ReconcilerOptions Reconciler, string? Note) ClusterTimings(string root)
    {
        var path = ClusterConfigManager.SharedPath(root);
        return ClusterSettingsLoader.Load(path).Value switch
        {
            ClusterSettingsLoaded loaded => (loaded.Settings.Leases, loaded.Settings.Reconciler, null),
            ClusterSettingsInvalid invalid => (new LeasesOptions(), new ReconcilerOptions(),
                $"'{path}' couldn't be used ({string.Join(" ", invalid.Errors)}); timings below assume the defaults."),
            _ => (new LeasesOptions(), new ReconcilerOptions(), null),
        };
    }

    private static string Utc(DateTimeOffset time) => time.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture);

    private static string GiB(long bytes) => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):0.00} GiB");

    private static (string? Pool, string Name)? Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0 || !string.Equals(args[0], Show, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? pool = null;
        string? name = null;
        for (var i = 1; i < args.Count; i++)
        {
            if (string.Equals(args[i], PoolFlag, StringComparison.OrdinalIgnoreCase) && pool is null && i + 1 < args.Count)
            {
                pool = args[++i];
            }
            else if (string.Equals(args[i], NameFlag, StringComparison.OrdinalIgnoreCase) && name is null && i + 1 < args.Count)
            {
                name = args[++i];
            }
            else
            {
                return null;
            }
        }

        return name is null ? null : (pool, name);
    }

    private static void WriteUsage(TextWriter writer)
    {
        writer.WriteLine("Usage:");
        writer.WriteLine($"  HyperVolume.Agent.exe volume show [{PoolFlag} <pool>] {NameFlag} <volume>");
        writer.WriteLine("      Read-only: the volume's size, lease, attachment to VMs on this host, checkpoint chain and what to do to free it.");
        writer.WriteLine($"      Omit {PoolFlag} for the default pool.");
    }
}
