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
/// <param name="HyperV">This host's VMs and disks (read-only calls only), behind the same timeout guard as the service.</param>
/// <param name="Audit">The commands' audit logger (<c>release-lease</c> is audited); null in read-only uses.</param>
/// <param name="User">Who ran the command (for the audit line).</param>
/// <param name="ClusterVms">The failover cluster's VM resources (<c>release-lease</c>); null = not asked.</param>
public sealed record VolumeCommandContext(
    string SettingsPath,
    string HostName,
    TimeProvider TimeProvider,
    Func<bool> IsElevated,
    IHyperVHost HyperV,
    TextWriter Output,
    TextWriter Error,
    Serilog.ILogger? Audit = null,
    string? User = null,
    IClusterVmLookup? ClusterVms = null);

/// <summary>A VM on this host that has the volume attached, directly or through a checkpoint chain.</summary>
public sealed record LocalAttachment(VirtualMachine Vm, AttachedVirtualDisk Disk, IReadOnlyList<string>? Chain)
{
    public bool ThroughChain => Chain is not null;
}

/// <summary>What <c>volume show</c> found, and what <see cref="VolumeCommand.Advise"/> bases its suggestion on.</summary>
/// <param name="LeaseHost">The lease host's <c>_hosts</c> status file (null when there is none or it can't be read).</param>
/// <param name="LocalVms">Every VM on this host (null when they couldn't be listed): is a pinned lease's owner still here?</param>
public sealed record VolumeFindings(
    string HostName,
    DateTimeOffset Now,
    LeaseReadResult Lease,
    IReadOnlyList<LocalAttachment>? LocalAttachments,
    IReadOnlyList<string> CheckpointChildren,
    int ReconcileIntervalSeconds,
    HostStatus? LeaseHost = null,
    IReadOnlyList<VirtualMachine>? LocalVms = null,
    VolumeKey? Volume = null)
{
    /// <summary>The lease's host has a status file with a heartbeat within <see cref="HostStatusService.StaleAfter"/>.</summary>
    public bool LeaseHostLive => LeaseHost is { } status && HostStatusService.IsLive(status, Now);
}

/// <summary>
/// <c>HyperVolume.Agent.exe volume show [--pool &lt;name&gt;] --name &lt;name&gt;</c> (and <c>volume list</c>, see
/// <c>VolumeList.cs</c>): why a volume is (or isn't) held,
/// and what to do about it. Read-only: never changes a file, a lease or a VM. Lease files are read sharing read, write
/// and delete (<see cref="LeaseStore.Inspect"/>), so the running agent is never locked out by it. <c>--pool</c> as for
/// <c>auth</c> (omitted = the default pool). Needs elevation and an available VHDX root (from the local agent.json).
/// Exit 0 ok, 1 failure, 2 usage.
/// </summary>
public static partial class VolumeCommand
{
    public const string Name = "volume";
    public const string Show = "show";
    public const string ReleaseLease = "release-lease";
    public const string PoolFlag = "--pool";
    public const string NameFlag = "--name";
    public const string ConfirmFlag = "--confirm";
    public const string ForceFlag = "--force";

    public const int ExitSuccess = 0;
    public const int ExitFailure = 1;
    public const int ExitUsage = 2;

    /// <param name="args">Arguments after <c>volume</c>.</param>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, VolumeCommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(context);
        var (output, error) = (context.Output, context.Error);
        if (CommandLine.AsksForHelp(args))
        {
            WriteUsage(output);
            return ExitSuccess;
        }

        if (args.Count > 0 && string.Equals(args[0], ListVerb, StringComparison.OrdinalIgnoreCase))
        {
            return await ListAsync(args, context, cancellationToken).ConfigureAwait(false);
        }

        if (Parse(args) is not { } parsed)
        {
            WriteUsage(error);
            return ExitUsage;
        }

        var (verb, poolArgument, name, confirm, force) = parsed;
        if (verb == ReleaseLease && !confirm)
        {
            error.ErrorLine($"'{Name} {ReleaseLease}' frees a volume a VM may still hold; it is refused without {ConfirmFlag}.");
            return ExitUsage;
        }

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
        if (verb == ReleaseLease)
        {
            return await ReleaseLeaseAsync(root, key, force, context, cancellationToken).ConfigureAwait(false);
        }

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
            HyperVError e => VhdxMetadata.ReadVirtualSize(diskPath) switch
            {
                { VirtualSizeBytes: { } fromFile } =>
                    CliSpan.Value($"{fromFile} bytes ({GiB(fromFile)}), read from the file (Hyper-V can't open it here{(e.TimedOut ? ": timed out" : ", e.g. while a VM on another host has it")})"),
                var file => CliSpan.WarningText($"(unreadable: {VhdxMetadata.WithFileProblem(e.Message, file.Problem ?? "unknown")})"),
            },
            _ => CliSpan.WarningText("(unknown)"),
        };

        var lease = LeaseStore.Inspect(VolumeFiles.LeasePath(root, key), key, leases.Ttl);

        IReadOnlyList<LocalAttachment>? local = null;
        IReadOnlyList<VirtualMachine>? machines = null;
        string? listingProblem = null;
        switch ((await hyperV.GetVirtualMachinesAsync(cancellationToken).ConfigureAwait(false)).Value)
        {
            case VirtualMachineList list:
                machines = list.Machines;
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
        var leaseHost = lease.Value is LeaseFound { Lease: var held } ? ReadHostStatus(root, held.HostName) : null;
        output.KeyValue("Volume:", key.ToString(), pad: LabelPad);
        output.KeyValue("Path:", diskPath, CliStyle.Path, LabelPad);
        Field(output, "Virtual size:", virtualSize);
        output.KeyValue("File size:", $"{fileSize} bytes ({GiB(fileSize)})", pad: LabelPad);
        Field(output, "Lease:", DescribeLease(lease, now));
        if (lease.Value is LeaseContended)
        {
            failures++;
        }

        if (leaseHost is { HyperVUnavailableSinceUtc: { } since } && HostStatusService.IsLive(leaseHost, now))
        {
            Field(output, "Lease host:", CliSpan.WarningText(
                $"{leaseHost.HostName}'s agent can't list its VMs since {Utc(since)} (Hyper-V not answering): it holds its leases and changes nothing until Hyper-V answers"));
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

        foreach (var saving in (local ?? []).Where(a => a.Vm.StopAction == VmAutomaticStopAction.Save).Select(a => a.Vm).DistinctBy(vm => vm.Id))
        {
            Field(output, "Stop action:", CliSpan.WarningText($"VM {saving.Name} is saved at a host shutdown (automatic stop action Save); node VMs should shut down. Hyper-V changes it only while the VM is off: drain the node, shut the VM down, "),
                CliSpan.Untrusted($"Set-VM -Name '{saving.Name}' -AutomaticStopAction ShutDown", CliStyle.Command),
                CliSpan.WarningText(", then start it and uncordon the node."));
        }

        Field(output, "Checkpoints:", children.Count == 0 && local?.Any(a => a.ThroughChain) != true
            ? CliSpan.Plain("not in a checkpoint chain")
            : CliSpan.WarningText($"IN A CHECKPOINT CHAIN ({children.Count} checkpoint file(s) beside it{(children.Count > 0 ? ": " + string.Join(", ", children.Select(Path.GetFileName)) : "")})"));
        if (settingsNote is not null)
        {
            Field(output, "Settings:", CliSpan.WarningText(settingsNote));
        }

        var findings = new VolumeFindings(context.HostName, now, lease, local, children, reconciler.IntervalSeconds, leaseHost, machines, key);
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
            if (direct.Vm.State == VmState.Saved)
            {
                lines.Add(
                [
                    CliSpan.Plain("VM "), CliSpan.Untrusted(direct.Vm.Name, CliStyle.Value), CliSpan.Plain($" on host {findings.HostName} is saved: its lease is pinned (no expiry), because nothing else stops another host attaching the disk while the VM's memory holds its state. Resume it ("),
                    CliSpan.Untrusted($"Start-VM -Name '{direct.Vm.Name}'", CliStyle.Command), CliSpan.Plain("), or discard its saved state ("),
                    CliSpan.Untrusted($"Remove-VMSavedState -VMName '{direct.Vm.Name}'", CliStyle.Command),
                    CliSpan.Plain($"; the VM is then off and the agent detaches the disk and releases the lease within {interval} s)."),
                ]);
                continue;
            }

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
            case LeaseFound { Lease: { IsPinned: true } pinned }:
                AdvisePinned(findings, pinned, lines);
                break;
            case LeaseFound { Lease: var lease } when !lease.IsExpired(findings.Now):
                var expires = Utc(lease.ExpiresUtc);
                AdviseHyperVUnavailable(findings, lines);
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

    /// <summary>
    /// A pinned lease (its VM is saved, or was being saved at a host shutdown): resume or turn off the VM; release it by
    /// hand (<c>volume release-lease</c>) only when the VM or its host is gone.
    /// </summary>
    private static void AdvisePinned(VolumeFindings findings, Lease pinned, List<IReadOnlyList<CliSpan>> lines)
    {
        AdviseHyperVUnavailable(findings, lines);
        var vm = CliSpan.Untrusted(pinned.OwnerVmName, CliStyle.Value);
        var release = CliSpan.Untrusted(ReleaseCommand(findings.Volume), CliStyle.Command);
        if (string.Equals(pinned.HostName, findings.HostName, StringComparison.OrdinalIgnoreCase))
        {
            switch (findings.LocalVms?.FirstOrDefault(v => v.Id == pinned.OwnerVmId))
            {
                case null when findings.LocalVms is null:
                    lines.Add([CliSpan.Plain("The lease is pinned for VM "), vm, CliSpan.Plain(" on this host, and this host's VMs couldn't be listed: check the VM ("),
                        CliSpan.Untrusted($"Get-VM -Id {pinned.OwnerVmId}", CliStyle.Command), CliSpan.Plain(").")]);
                    break;
                case null:
                    lines.Add([CliSpan.Plain("The lease is pinned for VM "), vm, CliSpan.Plain(" on this host, but that VM is no longer here (deleted, or moved: the new host's agent takes the lease over). Nothing frees a pinned lease automatically. If the VM is gone for good, release it: "), release]);
                    break;
                case { } owner:
                    lines.Add([CliSpan.Plain("VM "), vm, CliSpan.Plain($" on this host is {owner.State} but Hyper-V doesn't list the disk on it; its lease stays pinned. Resume or turn off the VM; if the disk was removed on purpose, release it: "), release]);
                    break;
            }

            return;
        }

        var host = CliSpan.Untrusted(pinned.HostName, CliStyle.Value);
        lines.Add(
        [
            CliSpan.Plain("VM "), vm, CliSpan.Plain(" on host "), host,
            CliSpan.Plain(pinned.PinnedReason == PinReasons.HostShutdownSave
                ? " was pinned for that host's shutdown (no expiry; its agent unpins it once the VM runs). If it is saved now, resume it, or discard its saved state there ("
                : " is saved: its lease is pinned (no expiry). Resume it, or discard its saved state there ("),
            CliSpan.Untrusted($"Remove-VMSavedState -VMName '{pinned.OwnerVmName}'", CliStyle.Command), CliSpan.Plain("); that host's agent then frees the volume."),
        ]);
        if (!findings.LeaseHostLive)
        {
            var heard = findings.LeaseHost is { } status ? $"last heartbeat {Utc(status.LastHeartbeatUtc)}" : "no status file";
            lines.Add([CliSpan.Plain("Host "), host, CliSpan.Plain($" has no live status ({heard}: its agent is down, or the host is gone). If it won't return, release the lease from here: "), release]);
        }
    }

    /// <summary>The lease's host can't list its VMs: its agent holds the lease and changes nothing until Hyper-V answers.</summary>
    private static void AdviseHyperVUnavailable(VolumeFindings findings, List<IReadOnlyList<CliSpan>> lines)
    {
        if (findings.LeaseHost is { HyperVUnavailableSinceUtc: { } since } status && findings.LeaseHostLive)
        {
            lines.Add(
            [
                CliSpan.Plain("Hyper-V on host "), CliSpan.Untrusted(status.HostName, CliStyle.Value), CliSpan.Plain($" isn't answering (since {Utc(since)}): its agent holds the lease and changes nothing until it does. Restart VMMS there ("),
                CliSpan.Command("Restart-Service vmms"), CliSpan.Plain("; running VMs keep running). See the runbook: Hyper-V not answering."),
            ]);
        }
    }

    /// <summary>The <c>release-lease</c> command line for <paramref name="volume"/>.</summary>
    internal static string ReleaseCommand(VolumeKey? volume) => volume is not { } key
        ? $"HyperVolume.Agent.exe {Name} {ReleaseLease} [{PoolFlag} <pool>] {NameFlag} <volume> {ConfirmFlag}"
        : $"HyperVolume.Agent.exe {Name} {ReleaseLease}{(key.Pool == Pools.PoolNames.DefaultFolder ? "" : $" {PoolFlag} {key.Pool}")} {NameFlag} {key.Name} {ConfirmFlag}";

    /// <summary>A host's <c>_hosts</c> status file, or null when there is none or it can't be read.</summary>
    internal static HostStatus? ReadHostStatus(string root, string hostName) => ReadHostStatus(root, hostName, out _);

    /// <summary>
    /// A host's <c>_hosts</c> status file; null when there is none (<paramref name="unreadable"/> null) or when it exists
    /// but can't be read or parsed (<paramref name="unreadable"/> says why).
    /// </summary>
    internal static HostStatus? ReadHostStatus(string root, string hostName, out string? unreadable)
    {
        unreadable = null;
        if (string.IsNullOrWhiteSpace(hostName) || hostName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || hostName.Contains("..", StringComparison.Ordinal))
        {
            unreadable = "the lease names an invalid host name";
            return null;
        }

        var path = HostStatusService.FileFor(root, hostName);
        if (!File.Exists(path))
        {
            return null;
        }

        var status = HostStatusService.Read(path, out var reason);
        if (status is null)
        {
            unreadable = reason ?? "it holds no host status";
        }

        return status;
    }

    /// <summary>The lease: a live one's holder and expiry as values, an expired one dim, a corrupt or locked one as a warning, none as an unset state.</summary>
    private static IReadOnlyList<CliSpan> DescribeLease(LeaseReadResult lease, DateTimeOffset now) => lease.Value switch
    {
        LeaseFound { Lease: { IsPinned: true } l } =>
        [
            CliSpan.Plain("VM "), CliSpan.Untrusted(l.OwnerVmName, CliStyle.Value), CliSpan.Plain($" ({l.OwnerVmId}) on host "), CliSpan.Untrusted(l.HostName, CliStyle.Value), CliSpan.Plain(", "),
            CliSpan.WarningText($"{(l.PinnedReason == PinReasons.HostShutdownSave ? "pinned for a host shutdown" : "held while the VM is saved")}: expires never (pinned{(l.PinnedUtc is { } at ? $" at {Utc(at)}" : "")}{(l.PinnedReason is { } why ? $", {why}" : "")})"),
            CliSpan.Plain(" "), CliSpan.Dim($"(renewed {Utc(l.RenewedUtc)}, generation {l.Generation})"),
        ],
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

    private static (string Verb, string? Pool, string Name, bool Confirm, bool Force)? Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return null;
        }

        var verb = string.Equals(args[0], Show, StringComparison.OrdinalIgnoreCase) ? Show
            : string.Equals(args[0], ReleaseLease, StringComparison.OrdinalIgnoreCase) ? ReleaseLease
            : null;
        if (verb is null)
        {
            return null;
        }

        string? pool = null;
        string? name = null;
        bool confirm = false, force = false;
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
            else if (verb == ReleaseLease && string.Equals(args[i], ConfirmFlag, StringComparison.OrdinalIgnoreCase) && !confirm)
            {
                confirm = true;
            }
            else if (verb == ReleaseLease && string.Equals(args[i], ForceFlag, StringComparison.OrdinalIgnoreCase) && !force)
            {
                force = true;
            }
            else
            {
                return null;
            }
        }

        return name is null ? null : (verb, pool, name, confirm, force);
    }

    private static void WriteUsage(TextWriter writer)
    {
        writer.UsageLine("Usage:");
        writer.UsageLine($"  HyperVolume.Agent.exe volume list [{PoolFlag} <pool>]");
        writer.UsageLine("      Read-only: every volume in the pool (every pool when omitted), with its size, lease and the VM on this host that has it.");
        writer.UsageLine($"  HyperVolume.Agent.exe volume show [{PoolFlag} <pool>] {NameFlag} <volume>");
        writer.UsageLine("      Read-only: the volume's size, lease, attachment to VMs on this host, checkpoint chain and what to do to free it.");
        writer.UsageLine($"  HyperVolume.Agent.exe volume release-lease [{PoolFlag} <pool>] {NameFlag} <volume> {ConfirmFlag} [{ForceFlag}]");
        writer.UsageLine("      Deletes the volume's lease file: the human confirmation that frees a volume whose VM or host is gone");
        writer.UsageLine("      (a pinned lease is never freed otherwise). Refused while a VM on this host that isn't off has the disk;");
        writer.UsageLine($"      {ForceFlag} overrides the other refusals (this host's VMs can't be listed, the lease's host is live, the");
        writer.UsageLine("      failover cluster knows the VM or can't be asked, or the lease host's status file can't be read). Audited.");
        writer.UsageLine($"      Omit {PoolFlag} for the default pool.");
    }
}
