using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;

namespace HyperVolume.Agent.Volumes;

/// <summary>
/// <c>HyperVolume.Agent.exe volume list [--pool &lt;name&gt;]</c>: every volume in one pool (or in every pool folder on
/// the storage when <c>--pool</c> is omitted, the default pool first), one line each: virtual size, file size, lease and
/// the VM on this host that has it. Read-only, like <c>volume show</c>: lease files are read sharing read, write and
/// delete, sizes come from Hyper-V or, when it can't open the file (a VM on another host has it), from the file itself.
/// A lease file with no <c>.vhdx</c> beside it is listed too, as such. <c>volume show</c> gives one volume's details.
/// </summary>
public static partial class VolumeCommand
{
    public const string ListVerb = "list";

    private static async Task<int> ListAsync(IReadOnlyList<string> args, VolumeCommandContext context, CancellationToken cancellationToken)
    {
        var (output, error) = (context.Output, context.Error);
        string? poolArgument = null;
        for (var i = 1; i < args.Count; i++)
        {
            if (string.Equals(args[i], PoolFlag, StringComparison.OrdinalIgnoreCase) && poolArgument is null && i + 1 < args.Count)
            {
                poolArgument = args[++i];
            }
            else
            {
                WriteUsage(error);
                return ExitUsage;
            }
        }

        string? onlyPool = null;
        if (poolArgument is not null)
        {
            if (CommandLine.ResolvePool(poolArgument, PoolFlag, error) is not { } resolved)
            {
                return ExitUsage;
            }

            onlyPool = resolved;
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

        IReadOnlyList<string> pools;
        try
        {
            pools = onlyPool is not null
                ? [onlyPool]
                : Directory.EnumerateDirectories(root)
                    .Select(d => VolumeFiles.PoolFolderOrNull(Path.GetFileName(d)))
                    .OfType<string>()
                    .OrderBy(p => p == PoolNames.DefaultFolder ? 0 : 1)
                    .ThenBy(p => p, StringComparer.Ordinal)
                    .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error.ErrorLine($"Can't list the pool folders under '{root}': {ex.Message}");
            return ExitFailure;
        }

        var (leaseOptions, _, settingsNote) = ClusterTimings(root);
        var hyperV = context.HyperV;
        var failures = 0;

        // Which VM on this host has each volume (directly or through a checkpoint chain).
        var here = new Dictionary<VolumeKey, List<LocalAttachment>>();
        string? listingProblem = null;
        switch ((await hyperV.GetVirtualMachinesAsync(cancellationToken).ConfigureAwait(false)).Value)
        {
            case VirtualMachineList list:
                var inspector = new CheckpointInspector(hyperV);
                foreach (var vm in list.Machines)
                {
                    foreach (var disk in vm.Disks)
                    {
                        if ((await inspector.BindAsync(root, disk, cancellationToken).ConfigureAwait(false)).Value is ManagedDisk managed)
                        {
                            if (!here.TryGetValue(managed.Key, out var attachments))
                            {
                                here[managed.Key] = attachments = [];
                            }

                            attachments.Add(new LocalAttachment(vm, disk, managed.Chain));
                        }
                    }
                }

                break;
            case HyperVError e:
                listingProblem = e.Message;
                failures++;
                break;
        }

        if (settingsNote is not null)
        {
            output.WarningLine(settingsNote);
        }

        if (listingProblem is not null)
        {
            output.Line(CliSpan.ErrorText($"Can't list the VMs on this host ({listingProblem}): the '{OnHostHeader(context.HostName)}' column shows '?'."));
        }

        if (pools.Count == 0)
        {
            output.WriteLine($"No pool folders under '{root}' yet (no volumes).");
            return failures == 0 ? ExitSuccess : ExitFailure;
        }

        var sizes = new VirtualDiskSizeCache(hyperV);
        var now = context.TimeProvider.GetUtcNow();
        var first = true;
        foreach (var pool in pools)
        {
            if (!first)
            {
                output.WriteLine();
            }

            first = false;
            var poolPath = VolumeFiles.PoolPath(root, pool);
            var heading = pool == PoolNames.DefaultFolder ? $"{pool} (default pool)" : pool;
            if (!Directory.Exists(poolPath))
            {
                output.Line(CliSpan.Heading(heading), CliSpan.Plain("  no folder yet (no volumes)"));
                continue;
            }

            List<string> disks, leases;
            try
            {
                var files = Directory.EnumerateFiles(poolPath).Select(Path.GetFileName).OfType<string>().Select(VolumeFiles.Parse).ToList();
                disks = files.Where(f => f is { Kind: VolumeFileKind.Disk, Name: not null }).Select(f => f.Name!).ToList();
                leases = files.Where(f => f is { Kind: VolumeFileKind.Lease, Name: not null }).Select(f => f.Name!).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                output.Line(CliSpan.Heading(heading), CliSpan.Plain("  "), CliSpan.ErrorText($"can't list '{poolPath}': {ex.Message}"));
                failures++;
                continue;
            }

            var names = disks.Union(leases, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var diskSet = disks.ToHashSet(StringComparer.Ordinal);
            var rows = new List<IReadOnlyList<CliSpan>[]>();
            long totalVirtual = 0;
            var unknownSizes = 0;
            foreach (var name in names)
            {
                var key = new VolumeKey(pool, name);
                IReadOnlyList<CliSpan> size, file;
                if (diskSet.Contains(name))
                {
                    var diskPath = VolumeFiles.DiskPath(root, key);
                    long fileBytes;
                    DateTime lastWrite;
                    try
                    {
                        var info = new FileInfo(diskPath);
                        fileBytes = info.Length;
                        lastWrite = info.LastWriteTimeUtc;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        fileBytes = -1;
                        lastWrite = default;
                    }

                    file = fileBytes < 0 ? [CliSpan.WarningText("?")] : [CliSpan.Plain(GiB(fileBytes))];
                    switch ((await sizes.GetAsync(diskPath, lastWrite, cancellationToken).ConfigureAwait(false)).Value)
                    {
                        case VirtualDiskSize virtualSize:
                            size = [CliSpan.Value(GiB(virtualSize.VirtualSizeBytes))];
                            totalVirtual += virtualSize.VirtualSizeBytes;
                            break;
                        default:
                            size = [CliSpan.WarningText("unknown")];
                            unknownSizes++;
                            break;
                    }
                }
                else
                {
                    size = [CliSpan.WarningText("no .vhdx")];
                    file = [CliSpan.Dim("-")];
                }

                var lease = LeaseStore.Inspect(VolumeFiles.LeasePath(root, key), key, leaseOptions.Ttl);
                IReadOnlyList<CliSpan> onHost = listingProblem is not null ? [CliSpan.WarningText("?")]
                    : here.TryGetValue(key, out var attached) ? DescribeHere(attached)
                    : [CliSpan.Dim("-")];
                var (heldBy, leaseHost, leaseState) = LeaseColumns(lease, now);
                rows.Add([[CliSpan.Untrusted(name, CliStyle.Value)], size, file, heldBy, leaseHost, leaseState, onHost]);
            }

            var volumes = disks.Count;
            output.Line(
                CliSpan.Heading(heading),
                CliSpan.Plain($"  {volumes} volume(s)"),
                volumes == 0 ? CliSpan.Plain("") : CliSpan.Plain($", {GiB(totalVirtual)} of virtual size"),
                unknownSizes > 0 ? CliSpan.WarningText($" ({unknownSizes} size(s) unknown)") : CliSpan.Plain(""));
            if (rows.Count > 0)
            {
                WriteTable(output, ["NAME", "SIZE", "FILE", "HELD BY", "HOST", "LEASE", OnHostHeader(context.HostName)], rows);
            }
        }

        output.WriteLine();
        output.Line(
            CliSpan.Dim("SIZE is the virtual (maximum) size, FILE what the .vhdx takes on disk. One volume's details: "),
            CliSpan.Command($"HyperVolume.Agent.exe volume show [{PoolFlag} <pool>] {NameFlag} <volume>"));
        return failures == 0 ? ExitSuccess : ExitFailure;
    }

    private static string OnHostHeader(string hostName) => $"ON {hostName.ToUpperInvariant()}";

    /// <summary>
    /// The lease in three columns: HELD BY (the lease's VM), HOST (the host that wrote it) and LEASE (its state: live,
    /// pinned (VM saved), pinned (host shutdown), expired, unreadable, busy (try again) or none). VM and host are "-"
    /// when there is no readable lease.
    /// </summary>
    private static (IReadOnlyList<CliSpan> HeldBy, IReadOnlyList<CliSpan> Host, IReadOnlyList<CliSpan> State) LeaseColumns(LeaseReadResult lease, DateTimeOffset now)
    {
        IReadOnlyList<CliSpan> none = [CliSpan.Dim("-")];
        return lease.Value switch
        {
            LeaseFound { Lease: { IsPinned: true } l } =>
                ([CliSpan.Untrusted(l.OwnerVmName, CliStyle.Value)], [CliSpan.Untrusted(l.HostName, CliStyle.Value)],
                    [CliSpan.WarningText(l.PinnedReason == PinReasons.HostShutdownSave ? "pinned (host shutdown)" : "pinned (VM saved)")]),
            LeaseFound { Lease: var l } when l.IsExpired(now) =>
                ([CliSpan.Untrusted(l.OwnerVmName, CliStyle.Dim)], [CliSpan.Untrusted(l.HostName, CliStyle.Dim)], [CliSpan.Dim("expired")]),
            LeaseFound { Lease: var l } =>
                ([CliSpan.Untrusted(l.OwnerVmName, CliStyle.Value)], [CliSpan.Untrusted(l.HostName, CliStyle.Value)], [CliSpan.Plain("live")]),
            LeaseCorrupt => (none, none, [CliSpan.WarningText("unreadable")]),
            LeaseContended => (none, none, [CliSpan.WarningText("busy (try again)")]),
            _ => (none, none, [CliSpan.Setting("none")]),
        };
    }

    private static IReadOnlyList<CliSpan> DescribeHere(IReadOnlyList<LocalAttachment> attachments)
    {
        var spans = new List<CliSpan>();
        foreach (var attachment in attachments)
        {
            if (spans.Count > 0)
            {
                spans.Add(CliSpan.Plain(", "));
            }

            var style = attachment.ThroughChain || !attachment.Vm.IsOff ? (CliStyle?)null : CliStyle.Dim;
            spans.Add(CliSpan.Untrusted(attachment.Vm.Name, style ?? CliStyle.Value));
            spans.Add(new CliSpan(style, $" ({attachment.Vm.State})"));
            if (attachment.ThroughChain)
            {
                spans.Add(CliSpan.WarningText(" via checkpoints"));
            }
        }

        return spans;
    }

    /// <summary>Left-aligned columns two spaces apart; the last column isn't padded.</summary>
    private static void WriteTable(TextWriter output, IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<CliSpan>[]> rows)
    {
        var widths = headers.Select((h, c) => Math.Max(h.Length, rows.Max(r => CliSpan.TextOf(r[c]).Length))).ToArray();
        var header = new List<CliSpan> { CliSpan.Plain("  ") };
        for (var c = 0; c < headers.Count; c++)
        {
            header.Add(CliSpan.Label(c == headers.Count - 1 ? headers[c] : headers[c].PadRight(widths[c] + 2)));
        }

        output.Line([.. header]);
        foreach (var row in rows)
        {
            var line = new List<CliSpan> { CliSpan.Plain("  ") };
            for (var c = 0; c < row.Length; c++)
            {
                line.AddRange(row[c]);
                if (c < row.Length - 1)
                {
                    line.Add(CliSpan.Plain(new string(' ', widths[c] - CliSpan.TextOf(row[c]).Length + 2)));
                }
            }

            output.Line([.. line]);
        }
    }
}
