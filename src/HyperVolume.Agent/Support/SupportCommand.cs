using System.Globalization;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Logs;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Support;

/// <summary>Everything <see cref="SupportCommand"/> needs from the machine, so tests can supply fakes.</summary>
/// <param name="Log">The commands' audit log (snapshot, pack and clean are recorded; never key material).</param>
/// <param name="LocalZone">For <c>pack --since</c> times given without a zone.</param>
public sealed record SupportCommandContext(
    SupportEnvironment Environment,
    Func<bool> IsElevated,
    Serilog.ILogger Log,
    TextWriter Output,
    TextWriter Error,
    TimeZoneInfo LocalZone,
    string? UserName = null)
{
    public string User => UserName ?? $@"{System.Environment.UserDomainName}\{System.Environment.UserName}";
}

/// <summary>
/// <c>HyperVolume.Agent.exe support snapshot|list|pack|clean</c> (plan 05): collect a host's diagnostic snapshot, list
/// snapshots, pack them into one zip to send, delete old ones. All need elevation (key files for the scrubber, ACLs,
/// Hyper-V, event logs). Exit 0 ok, 1 failure, 2 usage. Snapshot, pack and clean are recorded in the audit log.
/// </summary>
public static class SupportCommand
{
    public const string Name = "support";
    public const string Snapshot = "snapshot";
    public const string List = "list";
    public const string Pack = "pack";
    public const string Clean = "clean";

    public const string OutFlag = "--out";
    public const string LogDaysFlag = "--log-days";
    public const string NoLogsFlag = "--no-logs";
    public const string NoEventLogFlag = "--no-eventlog";
    public const string TimeoutFlag = "--timeout";
    public const string AllVmsFlag = "--all-vms";
    public const string VolumeFlag = "--volume";
    public const string PoolFlag = "--pool";
    public const string LatestFlag = "--latest";
    public const string SinceFlag = "--since";
    public const string HostFlag = "--host";
    public const string OlderThanFlag = "--older-than";
    public const string ConfirmFlag = "--confirm";

    public const int ExitSuccess = 0;
    public const int ExitFailure = 1;
    public const int ExitUsage = 2;

    public const string NextStep = "Run this on every Hyper-V host, then 'HyperVolume.Agent.exe support pack' on any one of them and send the zip.";

    /// <param name="args">Arguments after <c>support</c>.</param>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, SupportCommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(context);
        var (output, error) = (context.Output, context.Error);
        if (args.Count == 0 || CommandLine.IsHelp(args[0]) || (args.Count > 1 && CommandLine.IsHelp(args[1])))
        {
            WriteUsage(args.Count == 0 ? error : output);
            return args.Count == 0 ? ExitUsage : ExitSuccess;
        }

        var verb = args[0].ToLowerInvariant();
        var rest = args.Skip(1).ToList();
        if (verb is not (Snapshot or List or Pack or Clean))
        {
            error.ErrorLine($"Unknown support command '{args[0]}'.");
            WriteUsage(error);
            return ExitUsage;
        }

        // Parse first (usage errors don't need elevation), then check elevation.
        object? parsed = verb switch
        {
            Snapshot => ParseSnapshot(rest, error),
            Pack => ParsePack(rest, context, error),
            Clean => ParseClean(rest, error),
            _ => rest.Count == 0 ? new object() : null,
        };
        if (parsed is null)
        {
            if (verb == List)
            {
                error.ErrorLine($"'{List}' takes no options.");
            }

            WriteUsage(error);
            return ExitUsage;
        }

        if (parsed is UsageRefused)
        {
            return ExitUsage;
        }

        if (!context.IsElevated())
        {
            error.ErrorLine("The support commands must run elevated (as an Administrator): they read the key files (to scrub keys), ACLs, Hyper-V and the event logs.");
            return ExitFailure;
        }

        return parsed switch
        {
            SupportOptions options => await RunSnapshotAsync(options, context, cancellationToken).ConfigureAwait(false),
            PackOptions options => await RunPackAsync(options, context, cancellationToken).ConfigureAwait(false),
            CleanOptions options => await RunCleanAsync(options, context).ConfigureAwait(false),
            _ => await RunListAsync(context).ConfigureAwait(false),
        };
    }

    private static async Task<int> RunSnapshotAsync(SupportOptions options, SupportCommandContext context, CancellationToken cancellationToken)
    {
        var (output, error) = (context.Output, context.Error);
        SnapshotOutcome outcome;
        try
        {
            outcome = await new SupportSnapshot(context.Environment).RunAsync(options, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Ctrl+C (C1): the partial folder was removed; no stack trace.
            error.Line(CliSpan.Error("Cancelled:"), CliSpan.Plain(" "), CliSpan.ErrorText("no snapshot was written (its partial folder was removed)."));
            context.Log.Warning("Support snapshot cancelled on {Host} (user {User}); nothing was written", context.Environment.HostName, context.User);
            return ExitFailure;
        }

        switch (outcome.Value)
        {
            case SnapshotRefused refused:
                context.Log.Warning("Support snapshot refused on {Host} (user {User}): {Reason}", context.Environment.HostName, context.User, refused.Reason);
                foreach (var warning in refused.Warnings)
                {
                    error.Line(CliSpan.Warning("WARNING:"), CliSpan.Plain(" "), CliSpan.Untrusted(warning, CliStyle.WarningText));
                }

                error.Line(CliSpan.Error("FAILED:"), CliSpan.Plain(" "), CliSpan.Untrusted($"no snapshot was written: {refused.Reason}", CliStyle.ErrorText));
                return refused.ExitCode;

            case SnapshotLeftPartial partial:
                context.Log.Warning("Support snapshot left incomplete in {Folder} on {Host} (user {User}): {Reason}", partial.Folder, context.Environment.HostName, context.User, partial.Reason);
                error.Line(CliSpan.Error("FAILED:"), CliSpan.Plain(" "), CliSpan.Untrusted($"the snapshot was collected but couldn't be renamed from '{partial.Folder}': {partial.Reason}. It stays marked incomplete; 'support clean' removes it.", CliStyle.ErrorText));
                return ExitFailure;

            case SnapshotWritten written:
                if (written.FallbackReason is { } reason)
                {
                    output.Line(CliSpan.Warning("WARNING:"), CliSpan.Plain(" "), CliSpan.Untrusted($"written to the local folder, not the share: {reason}", CliStyle.WarningText));
                }

                output.Line(CliSpan.Success("Snapshot written:"), CliSpan.Plain(" "), CliSpan.Untrusted(written.Folder, CliStyle.Path));
                var counts = written.Collectors.GroupBy(c => c.Status).ToDictionary(g => g.Key, g => g.Count());
                output.Line(CliSpan.Plain($"  {SupportText.Size(written.SizeBytes)}; {written.Collectors.Count} collectors: {counts.GetValueOrDefault(CollectorStatus.Ok)} ok, {counts.GetValueOrDefault(CollectorStatus.Skipped)} skipped, "),
                    counts.GetValueOrDefault(CollectorStatus.Failed) + counts.GetValueOrDefault(CollectorStatus.TimedOut) > 0
                        ? CliSpan.WarningText($"{counts.GetValueOrDefault(CollectorStatus.Failed)} failed, {counts.GetValueOrDefault(CollectorStatus.TimedOut)} timed out")
                        : CliSpan.Plain("0 failed, 0 timed out"));
                foreach (var c in written.Collectors.Where(c => c.Status is CollectorStatus.Failed or CollectorStatus.TimedOut))
                {
                    output.Line(CliSpan.Plain("    "), CliSpan.WarningText($"{c.Name} {c.Status}: "), CliSpan.Untrusted(c.Error ?? "", CliStyle.WarningText));
                }

                if (written.ScrubbedKeys > 0)
                {
                    output.Line(CliSpan.Warning("WARNING:"), CliSpan.Plain(" "), CliSpan.WarningText(
                        $"{written.ScrubbedKeys} pool key occurrence(s) were found and replaced in: {string.Join(", ", written.ScrubbedFiles.Select(f => f.Path))}. A key was written somewhere it never should be: please report it."));
                }

                foreach (var warning in written.Warnings)
                {
                    output.Line(CliSpan.Warning("WARNING:"), CliSpan.Plain(" "), CliSpan.Untrusted(warning, CliStyle.WarningText));
                }

                output.InfoLine(NextStep);
                context.Log.Information(
                    "Support snapshot written to {Folder} on {Host} (user {User}); collectors failed or timed out: {Failed}; key occurrences scrubbed: {Scrubbed}",
                    written.Folder, context.Environment.HostName, context.User,
                    string.Join(", ", written.Collectors.Where(c => c.Status is CollectorStatus.Failed or CollectorStatus.TimedOut).Select(c => c.Name)) is { Length: > 0 } f ? f : "none",
                    written.ScrubbedKeys);
                return ExitSuccess;

            default:
                return ExitFailure;
        }
    }

    private static Task<int> RunListAsync(SupportCommandContext context)
    {
        var env = context.Environment;
        var output = context.Output;
        var settings = SettingsLoader.Load(env.SettingsPath);
        return RunListAsync(context, settings, env, output);
    }

    private static async Task<int> RunListAsync(SupportCommandContext context, SettingsLoadResult settings, SupportEnvironment env, TextWriter output)
    {
        var root = await SupportTarget.CheckRootAsync(settings, env.RootTimeout, env.Time).ConfigureAwait(false);
        if (root.Usable is { } path)
        {
            ListFolder(context, VolumeFiles.SupportFolderPath(path), SupportTargetKind.Share);
        }
        else
        {
            output.Line(CliSpan.Warning("WARNING:"), CliSpan.Plain(" "), CliSpan.Untrusted($"the share isn't listed: the VHDX root can't be used ({root.Problem})", CliStyle.WarningText));
        }

        ListFolder(context, SupportPaths.LocalFolder(env.DataDirectory), SupportTargetKind.Local);
        var packsFolder = SupportPaths.PacksFolder(env.DataDirectory);
        var packs = SupportStore.ListPacks(packsFolder);
        var packLeftovers = SupportStore.ListLeftovers(packsFolder);
        output.WriteLine();
        output.Line(CliSpan.Heading($"{packsFolder}"), CliSpan.Plain($" (packs): {packs.Count} pack(s), {SupportText.Size(packs.Sum(p => p.SizeBytes) + packLeftovers.Sum(l => l.SizeBytes))}"));
        if (packs.Count > 0)
        {
            output.Write(SupportText.Table(["FILE", "TIME (UTC)", "SIZE"], packs.Select(p => (IReadOnlyList<string>)
                ["  " + Path.GetFileName(p.File), SupportText.Utc(p.TimeUtc), SupportText.Size(p.SizeBytes)])));
        }

        WriteLeftovers(output, packLeftovers);

        return ExitSuccess;
    }

    private static void ListFolder(SupportCommandContext context, string folder, string source)
    {
        var output = context.Output;
        output.WriteLine();
        if (!Directory.Exists(folder) && !File.Exists(folder))
        {
            output.Line(CliSpan.Heading(folder), CliSpan.Plain($" ({source}): "), CliSpan.Setting("no snapshots yet"));
            return;
        }

        if (SupportTarget.Untrusted(folder, context.Environment.Acl) is { } untrusted)
        {
            output.Line(CliSpan.Warning("WARNING:"), CliSpan.Plain(" "), CliSpan.Untrusted($"{folder} can't be trusted ({untrusted}): snapshot and pack won't use it; fix or remove it", CliStyle.WarningText));
            if (untrusted.Contains("reparse point", StringComparison.Ordinal))
            {
                return;
            }
        }

        var listing = SupportStore.List(folder, source);
        output.Line(CliSpan.Heading(folder), CliSpan.Plain($" ({source}): {listing.Snapshots.Count} snapshot(s), {SupportText.Size(listing.TotalBytes)}"));
        foreach (var skipped in listing.Skipped)
        {
            output.Line(CliSpan.Warning("WARNING:"), CliSpan.Plain(" "), CliSpan.Untrusted($"{skipped} is a reparse point: not followed", CliStyle.WarningText));
        }

        if (listing.Snapshots.Count > 0)
        {
            output.Write(SupportText.Table(["  HOST", "TIME (UTC)", "SIZE", "STATE", "FAILED COLLECTORS"], listing.Snapshots.Select(s => (IReadOnlyList<string>)
            [
                "  " + s.Name.Host,
                SupportText.Utc(s.Name.TimeUtc) + (s.Name.Sequence > 1 ? $" -{s.Name.Sequence}" : ""),
                SupportText.Size(s.SizeBytes),
                s.Name.Partial ? "INCOMPLETE (.partial)" : "complete",
                s.FailedCollectors?.ToString(CultureInfo.InvariantCulture) ?? "-",
            ])));
        }

        WriteLeftovers(output, listing.Leftovers);
    }

    /// <summary>Temporary files an interrupted snapshot or pack left (a kill or crash); 'clean' removes them after an hour.</summary>
    private static void WriteLeftovers(TextWriter output, IReadOnlyList<StoredLeftover> leftovers)
    {
        if (leftovers.Count == 0)
        {
            return;
        }

        output.Line(CliSpan.WarningText($"  {leftovers.Count} leftover file(s) from an interrupted snapshot or pack (removed by 'support clean' once an hour old):"));
        output.Write(SupportText.Table(["    FILE", "TIME (UTC)", "SIZE"], leftovers.Select(l => (IReadOnlyList<string>)
            ["    " + Path.GetFileName(l.File), SupportText.Utc(l.TimeUtc), SupportText.Size(l.SizeBytes)])));
    }

    private static async Task<int> RunPackAsync(PackOptions options, SupportCommandContext context, CancellationToken cancellationToken)
    {
        var (output, error) = (context.Output, context.Error);
        PackOutcome outcome;
        try
        {
            outcome = await new SupportPack(context.Environment).RunAsync(options, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            error.Line(CliSpan.Error("Cancelled:"), CliSpan.Plain(" "), CliSpan.ErrorText("no pack was written (its partial zip was removed)."));
            context.Log.Warning("Support pack cancelled on {Host} (user {User}); nothing was written", context.Environment.HostName, context.User);
            return ExitFailure;
        }

        switch (outcome.Value)
        {
            case PackRefused refused:
                context.Log.Warning("Support pack refused on {Host} (user {User}): {Reason}", context.Environment.HostName, context.User, refused.Reason);
                foreach (var warning in refused.Warnings)
                {
                    error.Line(CliSpan.Warning("WARNING:"), CliSpan.Plain(" "), CliSpan.Untrusted(warning, CliStyle.WarningText));
                }

                error.Line(CliSpan.Error("FAILED:"), CliSpan.Plain(" "), CliSpan.Untrusted($"no pack was written: {refused.Reason}", CliStyle.ErrorText));
                return refused.ExitCode;
            case PackWritten written:
                output.Line(CliSpan.Success("Pack written:"), CliSpan.Plain(" "), CliSpan.Untrusted(written.File, CliStyle.Path), CliSpan.Plain($" ({SupportText.Size(written.SizeBytes)})"));
                foreach (var s in written.Included)
                {
                    output.Line(CliSpan.Plain("  "), CliSpan.Untrusted(s.Name.Host, CliStyle.Value), CliSpan.Plain($"  {SupportText.Utc(s.Name.TimeUtc)}  {s.Source}"),
                        s.FailedCollectors is > 0 ? CliSpan.WarningText($"  ({s.FailedCollectors} collector(s) failed or timed out)") : CliSpan.Plain(""));
                }

                foreach (var warning in written.Warnings)
                {
                    output.Line(CliSpan.Warning("WARNING:"), CliSpan.Plain(" "), CliSpan.Untrusted(warning, CliStyle.WarningText));
                }

                if (written.ScrubbedKeys > 0)
                {
                    output.Line(CliSpan.Warning("WARNING:"), CliSpan.Plain(" "), CliSpan.WarningText($"{written.ScrubbedKeys} pool key occurrence(s) were found and replaced while packing: please report it."));
                }

                output.InfoLine("The zip is readable by SYSTEM and Administrators only; it holds host, VM and pool names, paths and logs (see README.txt in each snapshot), never a pool key.");
                context.Log.Information("Support pack written to {File} on {Host} (user {User}): {Snapshots}",
                    written.File, context.Environment.HostName, context.User, string.Join(", ", written.Included.Select(s => s.Name.Name)));
                return ExitSuccess;
            default:
                return ExitFailure;
        }
    }

    private static async Task<int> RunCleanAsync(CleanOptions options, SupportCommandContext context)
    {
        var env = context.Environment;
        var (output, error) = (context.Output, context.Error);
        var cutoff = env.Time.GetUtcNow() - TimeSpan.FromDays(options.OlderThanDays);
        var root = await SupportTarget.CheckRootAsync(SettingsLoader.Load(env.SettingsPath), env.RootTimeout, env.Time).ConfigureAwait(false);
        var folders = new List<(string Folder, bool Packs)>();
        if (root.Usable is { } path)
        {
            folders.Add((VolumeFiles.SupportFolderPath(path), false));
        }
        else
        {
            output.Line(CliSpan.Warning("WARNING:"), CliSpan.Plain(" "), CliSpan.Untrusted($"the share isn't cleaned: the VHDX root can't be used ({root.Problem})", CliStyle.WarningText));
        }

        folders.Add((SupportPaths.LocalFolder(env.DataDirectory), false));
        folders.Add((SupportPaths.PacksFolder(env.DataDirectory), true));

        var deleted = new List<string>();
        foreach (var (folder, packs) in folders)
        {
            if (!Directory.Exists(folder) && !File.Exists(folder))
            {
                continue;
            }

            if (SupportTarget.Untrusted(folder, env.Acl) is { } untrusted)
            {
                output.Line(CliSpan.Warning("WARNING:"), CliSpan.Plain(" "), CliSpan.Untrusted($"{folder} isn't cleaned: it can't be trusted ({untrusted})", CliStyle.WarningText));
                continue;
            }

            var result = SupportStore.Clean(folder, cutoff, env.Time.GetUtcNow(), packs);
            foreach (var item in result.Deleted)
            {
                output.Line(CliSpan.Success("Deleted"), CliSpan.Plain(" "), CliSpan.Untrusted(item, CliStyle.Path));
            }

            foreach (var warning in result.Warnings)
            {
                error.Line(CliSpan.Warning("WARNING:"), CliSpan.Plain(" "), CliSpan.Untrusted(warning, CliStyle.WarningText));
            }

            deleted.AddRange(result.Deleted);
        }

        if (deleted.Count == 0)
        {
            output.InfoLine($"Nothing older than {options.OlderThanDays} day(s) to delete.");
        }
        else
        {
            context.Log.Information("Support clean deleted {Count} item(s) older than {Days} day(s) on {Host} (user {User}): {Items}",
                deleted.Count, options.OlderThanDays, env.HostName, context.User, string.Join(", ", deleted));
        }

        return ExitSuccess;
    }

    /// <summary>A usage error already written to stderr (exit 2, no usage text after it).</summary>
    private sealed record UsageRefused;

    private sealed record CleanOptions(int OlderThanDays);

    private static object? ParseSnapshot(List<string> args, TextWriter error)
    {
        string? outFolder = null;
        int? logDays = null;
        int? timeout = null;
        bool noLogs = false, noEventLog = false, allVms = false;
        var volumes = new List<(string Name, string? Pool)>();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i].ToLowerInvariant();
            var hasValue = i + 1 < args.Count;
            switch (arg)
            {
                case OutFlag when outFolder is null && hasValue:
                    outFolder = args[++i];
                    break;
                case LogDaysFlag when logDays is null && hasValue:
                    if (Number(args[++i], 1, 3650) is not { } days)
                    {
                        error.ErrorLine($"{LogDaysFlag} takes a whole number of days from 1 to 3650 (got '{args[i]}').");
                        return new UsageRefused();
                    }

                    logDays = days;
                    break;
                case TimeoutFlag when timeout is null && hasValue:
                    if (Number(args[++i], 1, 3600) is not { } seconds)
                    {
                        error.ErrorLine($"{TimeoutFlag} takes a whole number of seconds from 1 to 3600 (got '{args[i]}').");
                        return new UsageRefused();
                    }

                    timeout = seconds;
                    break;
                case NoLogsFlag when !noLogs:
                    noLogs = true;
                    break;
                case NoEventLogFlag when !noEventLog:
                    noEventLog = true;
                    break;
                case AllVmsFlag when !allVms:
                    allVms = true;
                    break;
                case VolumeFlag when hasValue:
                    volumes.Add((args[++i], null));
                    break;
                case PoolFlag when hasValue && volumes.Count > 0 && volumes[^1].Pool is null && args[i - 2].Equals(VolumeFlag, StringComparison.OrdinalIgnoreCase):
                    volumes[^1] = (volumes[^1].Name, args[++i]);
                    break;
                default:
                    return null;
            }
        }

        var keys = new List<VolumeKey>();
        foreach (var (name, poolArgument) in volumes)
        {
            if (VolumeNames.Validate(name).Value is InvalidVolumeName invalid)
            {
                error.ErrorLine($"'{name}' is not a valid volume name: {invalid.Reason}.");
                return new UsageRefused();
            }

            if (CommandLine.ResolvePool(poolArgument, PoolFlag, error) is not { } pool)
            {
                return new UsageRefused();
            }

            if (!keys.Contains(new VolumeKey(pool, name)))
            {
                keys.Add(new VolumeKey(pool, name));
            }
        }

        return new SupportOptions(outFolder, logDays, noLogs, noEventLog, timeout is { } t ? TimeSpan.FromSeconds(t) : null, allVms, keys);
    }

    private static object? ParsePack(List<string> args, SupportCommandContext context, TextWriter error)
    {
        string? outFile = null;
        string? since = null;
        var latest = false;
        var hosts = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var hasValue = i + 1 < args.Count;
            switch (args[i].ToLowerInvariant())
            {
                case OutFlag when outFile is null && hasValue:
                    outFile = args[++i];
                    break;
                case SinceFlag when since is null && hasValue:
                    since = args[++i];
                    break;
                case LatestFlag when !latest:
                    latest = true;
                    break;
                case HostFlag when hasValue:
                    var host = args[++i];
                    if (!SupportPaths.IsValidHostName(host))
                    {
                        error.ErrorLine($"'{host}' is not a host name ({HostFlag} takes 1 to 63 letters, digits and '-').");
                        return new UsageRefused();
                    }

                    hosts.Add(host);
                    break;
                default:
                    return null;
            }
        }

        if (latest && since is not null)
        {
            error.ErrorLine($"{LatestFlag} and {SinceFlag} can't be combined.");
            return new UsageRefused();
        }

        DateTimeOffset? sinceTime = null;
        if (since is not null)
        {
            if (LogFilters.ParseTime(since, context.Environment.Time.GetUtcNow(), context.LocalZone) is not { } parsed)
            {
                error.ErrorLine($"{SinceFlag} '{since}' is not a time: use a duration back from now (30m, 2h, 3d), a date (2026-12-04), a local date and time (2026-12-04T13:00) or a local time today (13:00).");
                return new UsageRefused();
            }

            sinceTime = parsed;
        }

        return new PackOptions(outFile, sinceTime, hosts);
    }

    private static object? ParseClean(List<string> args, TextWriter error)
    {
        int? days = null;
        var confirm = false;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case OlderThanFlag when days is null && i + 1 < args.Count:
                    if (Number(args[++i], 0, 3650) is not { } n)
                    {
                        error.ErrorLine($"{OlderThanFlag} takes a whole number of days from 0 to 3650 (got '{args[i]}').");
                        return new UsageRefused();
                    }

                    days = n;
                    break;
                case ConfirmFlag when !confirm:
                    confirm = true;
                    break;
                default:
                    return null;
            }
        }

        if (days is null)
        {
            return null;
        }

        if (!confirm)
        {
            error.ErrorLine("Refused:", $"'support clean' deletes snapshots and packs older than {days} day(s); add {ConfirmFlag} to do it.");
            return new UsageRefused();
        }

        return new CleanOptions(days.Value);
    }

    private static int? Number(string text, int min, int max) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max ? n : null;

    private static void WriteUsage(TextWriter writer)
    {
        writer.UsageLine("Usage:");
        writer.UsageLine($"  HyperVolume.Agent.exe support snapshot [{OutFlag} <folder>] [{LogDaysFlag} <n>] [{NoLogsFlag}] [{NoEventLogFlag}] [{TimeoutFlag} <s>] [{AllVmsFlag}] [{VolumeFlag} <name> [{PoolFlag} <pool>]]...");
        writer.UsageLine("      Collect this host's environment, settings (secrets masked) and logs into <VhdRoot>\\_support\\<HOST>_<UTC>\\");
        writer.UsageLine("      (%ProgramData%\\HyperVolume\\support\\ when the VHDX root can't be used). Changes nothing else on the host.");
        writer.UsageLine($"      {VolumeFlag} puts a volume first in summary.txt, with its agent log lines (omit {PoolFlag} for the default pool).");
        writer.UsageLine($"      {AllVmsFlag}: detail for every VM on the host, not only HyperVolume's. {LogDaysFlag}: logs and events of the last <n> days.");
        writer.UsageLine("  HyperVolume.Agent.exe support list");
        writer.UsageLine("      Every snapshot on the share and in the local folder (complete or not), and the packs, newest first.");
        writer.UsageLine($"  HyperVolume.Agent.exe support pack [{OutFlag} <file>] [{LatestFlag} | {SinceFlag} <time>] [{HostFlag} <name>]...");
        writer.UsageLine("      One zip of the newest snapshot of every host (or every one since <time>), to send. Written to");
        writer.UsageLine("      %ProgramData%\\HyperVolume\\support\\packs\\ unless --out; readable by SYSTEM and Administrators only.");
        writer.UsageLine($"  HyperVolume.Agent.exe support clean {OlderThanFlag} <days> {ConfirmFlag}");
        writer.UsageLine("      Delete snapshots and packs older than <days> days (by the time in their names); nothing else.");
        writer.UsageLine("  All need an elevated prompt. Pool keys are never collected, and any key found is replaced.");
        writer.WriteLine(NextStep);
    }
}
