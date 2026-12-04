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
            error.ErrorLine($"'{name}' is not a valid volume name: {invalid.Reason}.");
            return ExitUsage;
        }

        if (CommandLine.ResolvePool(poolArgument, PoolFlag, error) is not { } pool)
        {
            return ExitUsage;
        }

        if (!context.IsElevated())
        {
            error.ErrorLine("The volume commands must run elevated (as an Administrator).");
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
                error.ErrorLine($"Volume {key} doesn't exist ('{diskPath}' not found).");
                return ExitFailure;
            case VolumeFileStatFailed failed:
                error.ErrorLine($"Can't tell whether volume {key} exists: {failed.Reason}");
                return ExitFailure;
            default:
                try
                {
                    fileSize = new FileInfo(diskPath).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    error.ErrorLine($"Can't read '{diskPath}': {ex.Message}");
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
            VirtualDiskSize size => CliSpan.Value($"{size.VirtualSizeBytes} bytes ({GiB(size.VirtualSizeBytes)})"),
            HyperVError e => CliSpan.WarningText($"(unreadable: {e.Message})"),
            _ => CliSpan.WarningText("(unknown)"),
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
        output.KeyValue("Volume:", key.ToString(), pad: LabelPad);
        output.KeyValue("Path:", diskPath, CliStyle.Path, LabelPad);
        Field(output, "Virtual size:", virtualSize);
        output.KeyValue("File size:", $"{fileSize} bytes ({GiB(fileSize)})", pad: LabelPad);
        Field(output, "Lease:", DescribeLease(lease, now));
        if (lease.Value is LeaseContended)
        {
            failures++;
        }

        var onHost = CliSpan.Label($"On {context.HostName}:");
        if (local is null)
        {
            output.Line(onHost, CliSpan.Plain("  "), CliSpan.ErrorText($"can't list the VMs on this host: {listingProblem}"));
        }
        else if (local.Count == 0)
        {
            output.Line(onHost, CliSpan.Plain("  not attached to any VM on this host"));
        }
        else
        {
            foreach (var attachment in local)
            {
                // A VM that isn't off holds the disk: that's what stops the volume being freed.
                var style = attachment.ThroughChain || !attachment.Vm.IsOff ? CliStyle.WarningText : (CliStyle?)null;
                output.Line(
                [
                    onHost, CliSpan.Plain("  "), new CliSpan(style, "attached to VM "), CliSpan.Untrusted(attachment.Vm.Name, style ?? CliStyle.Value),
                    new CliSpan(style, $" ({attachment.Vm.Id}, {attachment.Vm.State}) at SCSI {attachment.Disk.ControllerNumber}:{attachment.Disk.ControllerLocation}"),
                    .. attachment.ThroughChain ? (CliSpan[])[CliSpan.Untrusted($" through a checkpoint chain: {string.Join(" -> ", attachment.Chain!)}", CliStyle.WarningText)] : [],
                ]);
            }
        }

        Field(output, "Checkpoints:", children.Count == 0 && local?.Any(a => a.ThroughChain) != true
            ? CliSpan.Plain("not in a checkpoint chain")
            : CliSpan.WarningText($"IN A CHECKPOINT CHAIN ({children.Count} checkpoint file(s) beside it{(children.Count > 0 ? ": " + string.Join(", ", children.Select(Path.GetFileName)) : "")})"));
        if (settingsNote is not null)
        {
            Field(output, "Settings:", CliSpan.WarningText(settingsNote));
        }

        var findings = new VolumeFindings(context.HostName, now, lease, local, children, reconciler.IntervalSeconds);
        var verdict = VolumeVerdicts.Decide(new VolumeVerdictFindings(new VolumeFileFound(), lease, local, children.Count, context.HostName, now));
        Field(output, "Verdict:", CliSpan.Untrusted(verdict.Text, CliStyle.Value));

        output.WriteLine();
        output.WriteLine(CliStyle.Heading, "Suggested fix:");
        foreach (var line in Advise(findings))
        {
            output.Line([CliSpan.Plain("  "), .. line]);
        }

        return failures == 0 ? ExitSuccess : ExitFailure;
    }

    /// <summary>
    /// What to do about the volume, from what <c>volume show</c> found: the checkpoint chain first (it needs a human),
    /// then a VM on this host that has it, then a live lease from another host (or this one), then a corrupt lease.
    /// One entry per line, as spans: the commands to run styled as commands, VM and host names as values.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<CliSpan>> Advise(VolumeFindings findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        var lines = new List<IReadOnlyList<CliSpan>>();
        var interval = findings.ReconcileIntervalSeconds;
        var local = findings.LocalAttachments ?? [];

        foreach (var chained in local.Where(a => a.ThroughChain))
        {
            lines.Add(
            [
                CliSpan.Plain("VM "), CliSpan.Untrusted(chained.Vm.Name, CliStyle.Value), CliSpan.Plain($" on host {findings.HostName} has the volume through a checkpoint chain: merge or delete its checkpoints ("),
                CliSpan.Untrusted($"Get-VMSnapshot -VMName '{chained.Vm.Name}'", CliStyle.Command), CliSpan.Plain("; "),
                CliSpan.Untrusted($"Remove-VMSnapshot -VMName '{chained.Vm.Name}' -Name <name>", CliStyle.Command), CliSpan.Plain("). "),
                CliSpan.WarningText("Never remove or delete the .avhdx by hand: that loses data."),
            ]);
        }

        if (findings.CheckpointChildren.Count > 0 && !local.Any(a => a.ThroughChain))
        {
            lines.Add([CliSpan.Plain("Checkpoint files descend from the volume, but no VM on this host has them: find the VM (another host, or a stopped backup) and merge or delete its checkpoints; "
                + "an orphaned .avhdx is merged by hand with Merge-VHD once nothing has either file open.")]);
        }

        foreach (var direct in local.Where(a => !a.ThroughChain))
        {
            lines.Add(direct.Vm.IsOff
                ? [CliSpan.Plain("VM "), CliSpan.Untrusted(direct.Vm.Name, CliStyle.Value), CliSpan.Plain($" on host {findings.HostName} is off: the agent detaches the disk within {interval} s.")]
                :
                [
                    CliSpan.Plain("Power off VM "), CliSpan.Untrusted(direct.Vm.Name, CliStyle.Value), CliSpan.Plain($" on host {findings.HostName}, or detach on host {findings.HostName} with "),
                    CliSpan.Untrusted($"Remove-VMHardDiskDrive -VMName '{direct.Vm.Name}' -ControllerType SCSI -ControllerNumber {direct.Disk.ControllerNumber} -ControllerLocation {direct.Disk.ControllerLocation}", CliStyle.Command),
                    CliSpan.Plain($"; the lease is released within {interval} s."),
                ]);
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
                        ?
                        [
                            CliSpan.Plain("The lease is held by VM "), CliSpan.Untrusted(lease.OwnerVmName, CliStyle.Value), CliSpan.Plain(" on this host; check that VM ("),
                            CliSpan.Untrusted($"Get-VMHardDiskDrive -VMName '{lease.OwnerVmName}'", CliStyle.Command), CliSpan.Plain($"). The lease expires at {expires} unless renewed."),
                        ]
                        :
                        [
                            CliSpan.Plain("VM "), CliSpan.Untrusted(lease.OwnerVmName, CliStyle.Value),
                            CliSpan.Plain($" on this host no longer has the disk: the agent releases the lease within {interval} s (it expires at {expires} at the latest); wait."),
                        ]);
                }
                else
                {
                    var host = CliSpan.Untrusted(lease.HostName, CliStyle.Value);
                    lines.Add(
                    [
                        CliSpan.Plain("Power off VM "), CliSpan.Untrusted(lease.OwnerVmName, CliStyle.Value), CliSpan.Plain(" on host "), host, CliSpan.Plain(", or detach on host "), host,
                        CliSpan.Plain(" with "), CliSpan.Command("Remove-VMHardDiskDrive"), CliSpan.Plain($"; the lease is released within {interval} s."),
                    ]);
                    lines.Add([CliSpan.Plain("If host "), host, CliSpan.Plain($" or its agent is down, the lease expires at {expires}; wait.")]);
                }

                break;
            case LeaseCorrupt corrupt when !corrupt.IsExpired(findings.Now):
                lines.Add([CliSpan.Plain($"The lease file is unreadable and counts as held until {Utc(corrupt.HeldUntilUtc)}; wait (an agent then replaces it). Don't delete it by hand while a VM may have the disk.")]);
                break;
            case LeaseContended:
                lines.Add([CliSpan.Plain("The lease file is locked right now (an agent is writing it); run the command again.")]);
                break;
            default:
                if (findings.CheckpointChildren.Count == 0)
                {
                    lines.Add(findings.LocalAttachments is null
                        ? [CliSpan.Plain("No live lease. The VMs on this host couldn't be listed, so check them by hand ("), CliSpan.Command("Get-VMHardDiskDrive"), CliSpan.Plain(").")]
                        : [CliSpan.Plain("Nothing holds the volume: no live lease, and no VM on this host has it attached.")]);
                }

                break;
        }

        return lines;
    }

    /// <summary>The lease: a live one's holder and expiry as values, an expired one dim, a corrupt or locked one as a warning, none as an unset state.</summary>
    private static IReadOnlyList<CliSpan> DescribeLease(LeaseReadResult lease, DateTimeOffset now) => lease.Value switch
    {
        LeaseFound { Lease: var l } =>
        [
            CliSpan.Plain("VM "), CliSpan.Untrusted(l.OwnerVmName, CliStyle.Value), CliSpan.Plain($" ({l.OwnerVmId}) on host "), CliSpan.Untrusted(l.HostName, CliStyle.Value), CliSpan.Plain(", "),
            l.IsExpired(now) ? CliSpan.Dim($"EXPIRED at {Utc(l.ExpiresUtc)} (no longer holds the volume)") : CliSpan.Value($"live, expires {Utc(l.ExpiresUtc)} unless renewed"),
            CliSpan.Plain(" "), CliSpan.Dim($"(renewed {Utc(l.RenewedUtc)}, generation {l.Generation})"),
        ],
        LeaseCorrupt corrupt =>
        [
            CliSpan.WarningText($"UNREADABLE ({corrupt.Reason}); counts as held until {Utc(corrupt.HeldUntilUtc)}"
                + (corrupt.IsExpired(now) ? " (passed: an agent may replace it)" : "")),
        ],
        LeaseContended contended => [CliSpan.WarningText($"can't be read right now: {contended.Reason}")],
        _ => [CliSpan.Setting("none")],
    };

    /// <summary>Where the values of <c>volume show</c>'s <c>Label:</c> lines start.</summary>
    private const int LabelPad = 15;

    /// <summary>A <c>volume show</c> line: <paramref name="label"/> (dim) padded to <see cref="LabelPad"/>, then the value spans.</summary>
    private static void Field(TextWriter output, string label, params IReadOnlyList<CliSpan> value) =>
        output.Line([CliSpan.Label(label), CliSpan.Plain(new string(' ', Math.Max(1, LabelPad - label.Length))), .. value]);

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
        writer.UsageLine("Usage:");
        writer.UsageLine($"  HyperVolume.Agent.exe volume show [{PoolFlag} <pool>] {NameFlag} <volume>");
        writer.UsageLine("      Read-only: the volume's size, lease, attachment to VMs on this host, checkpoint chain and what to do to free it.");
        writer.UsageLine($"      Omit {PoolFlag} for the default pool.");
    }
}
