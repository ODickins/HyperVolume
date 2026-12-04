using System.Globalization;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using Serilog;

namespace HyperVolume.Agent.Logs;

/// <summary>
/// What <c>logs</c> needs from outside: agent.json's path, the clock and the local time zone (for <c>--since</c> and
/// timestamps without an offset), stdout and stderr (<see cref="CliWriter"/>s in <c>Program.cs</c>), the console for
/// the pager (null = no pager: tests, or stdout/stdin redirected), the log folder (a seam for tests), and Ctrl+C.
/// </summary>
public sealed record LogsCommandContext(
    string SettingsPath,
    TimeProvider Time,
    TimeZoneInfo LocalZone,
    TextWriter Output,
    TextWriter Error,
    ILogsTerminal? Terminal,
    Func<string, ILogDirectory> OpenDirectory,
    CancellationToken Cancellation)
{
    /// <summary>The pager index's cap (<see cref="LogIndex.DefaultCap"/>; smaller in tests).</summary>
    public int IndexCap { get; init; } = LogIndex.DefaultCap;

    /// <summary>How often <c>logs tail</c> polls.</summary>
    public TimeSpan PollInterval { get; init; } = LogFollower.DefaultPollInterval;

    /// <summary>This host's short name: its block of cluster.json's <c>LogLevels</c> for <c>logs list</c>'s level line.</summary>
    public string HostName { get; init; } = Environment.MachineName;
}

/// <summary>
/// <c>HyperVolume.Agent.exe logs</c>: page, tail and list the logs in the agent's log folder (<c>Logging:Directory</c>,
/// or <c>--dir</c>). Read-only: no elevation needed, not audited. Every <c>.log</c> file in the folder is shown,
/// whatever its name (see <see cref="LogFiles"/>). Exit 0 ok (also: no log files), 1 failure (folder missing or
/// unreadable), 2 usage.
/// </summary>
public static class LogsCommand
{
    public const string Name = "logs";
    public const int ExitSuccess = 0;
    public const int ExitFailure = 1;
    public const int ExitUsage = 2;

    public static async Task<int> RunAsync(IReadOnlyList<string> args, LogsCommandContext context)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(context);
        var output = context.Output;
        var error = context.Error;
        LogsOptions options;
        switch (LogFilters.Parse(args, context.Time.GetUtcNow(), context.LocalZone).Value)
        {
            case LogsHelpRequested:
                WriteUsage(output);
                return ExitSuccess;
            case LogsUsageError usage:
                error.ErrorLine(usage.Message);
                error.WriteLine();
                WriteUsage(error);
                return ExitUsage;
            case LogsOptions parsed:
                options = parsed;
                break;
            default:
                throw new InvalidOperationException("Unexpected arguments result.");
        }

        var folder = LogFiles.ResolveFolder(options.Directory, context.SettingsPath, error);
        var directory = context.OpenDirectory(folder.Path);
        IReadOnlyList<LogFile> files;
        switch (directory.List().Value)
        {
            case LogDirectoryListed listed:
                files = LogFiles.Discover(listed.Files);
                break;
            case LogDirectoryMissing:
                error.ErrorLine($"The log folder '{folder.Path}' does not exist ({folder.Source}).");
                return ExitFailure;
            case LogDirectoryDenied:
                error.ErrorLine($"Can't read the log folder '{folder.Path}': access denied. Run elevated (as an Administrator).");
                return ExitFailure;
            case LogDirectoryUnreadable unreadable:
                error.ErrorLine($"Can't read the log folder '{folder.Path}': {unreadable.Reason}");
                return ExitFailure;
            default:
                throw new InvalidOperationException("Unexpected listing result.");
        }

        var found = LogFiles.Kinds(files);
        IReadOnlyList<string>? kinds = null;
        if (options.Kinds is { } wanted)
        {
            var unknown = wanted.Where(k => !found.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList();
            if (unknown.Count > 0)
            {
                error.ErrorLine($"Unknown log kind{(unknown.Count == 1 ? "" : "s")} {string.Join(", ", unknown.Select(k => $"'{k}'"))}.");
                error.WriteLine(found.Count == 0
                    ? $"There are no log files in '{folder.Path}'."
                    : $"Kinds found in '{folder.Path}': {string.Join(", ", found)}.");
                return ExitUsage;
            }

            kinds = found.Where(k => wanted.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList();
        }

        switch (options.Verb)
        {
            case LogsVerb.List:
                WriteList(folder, directory, files, context);
                return ExitSuccess;
            case LogsVerb.Tail:
                return await TailAsync(options, kinds, folder, directory, files, context).ConfigureAwait(false);
            default:
                return View(options, kinds, folder, directory, files, context);
        }
    }

    /// <summary>Bytes as KB/MB/GB with one decimal.</summary>
    public static string Size(long bytes)
    {
        const double K = 1024;
        return bytes switch
        {
            < 1024L * 1024 => string.Format(CultureInfo.InvariantCulture, "{0:0.0} KB", bytes / K),
            < 1024L * 1024 * 1024 => string.Format(CultureInfo.InvariantCulture, "{0:0.0} MB", bytes / K / K),
            _ => string.Format(CultureInfo.InvariantCulture, "{0:0.0} GB", bytes / K / K / K),
        };
    }

    private static IEnumerable<LogEntry> Merged(IReadOnlyList<LogFile> selected, ILogDirectory directory, TimeZoneInfo zone, List<LogFileReader> readers, LogReadProgress progress)
    {
        foreach (var (file, i) in selected.Select((f, i) => (f, i)))
        {
            // Snapshot = each file's length as its handle reports it when opened (not the listing's size).
            readers.Add(new LogFileReader(file, i, () => directory.OpenRead(file.Name), zone, end: null, progress: progress));
        }

        var streams = readers.GroupBy(r => r.File.Kind, StringComparer.OrdinalIgnoreCase)
            .Select(kind => kind.SelectMany(r => r.Entries()))
            .ToList();
        return LogMerge.Entries(streams);
    }

    private static void ReportProblems(IEnumerable<LogFileReader> readers, TextWriter error)
    {
        foreach (var problem in readers.Select(r => r.Problem).OfType<LogFileProblem>())
        {
            error.WarningLine(problem.Denied
                ? $"Can't read {problem.File.Name}: access denied. Run elevated (as an Administrator) to include it."
                : $"Can't read {problem.File.Name}: {problem.Reason}");
        }
    }

    private static int View(LogsOptions options, IReadOnlyList<string>? kinds, LogFolder folder, ILogDirectory directory, IReadOnlyList<LogFile> files, LogsCommandContext context)
    {
        var selected = files.Where(f => kinds is null || kinds.Contains(f.Kind, StringComparer.OrdinalIgnoreCase)).ToList();
        if (selected.Count == 0)
        {
            context.Error.InfoLine($"No log files in '{folder.Path}'.");
            return ExitSuccess;
        }

        var readers = new List<LogFileReader>();
        var terminal = context.Terminal;
        var cancellation = context.Cancellation;
        var started = context.Time.GetTimestamp();
        var progressShown = false;
        var progress = new LogReadProgress(cancellation, bytes =>
        {
            // Bytes read (every line, matching or not), shown once indexing takes more than a second.
            if (terminal is not null && context.Time.GetElapsedTime(started) >= TimeSpan.FromSeconds(1))
            {
                progressShown = true;
                terminal.Progress(string.Format(CultureInfo.InvariantCulture, "Reading {0} files... {1}", selected.Count, Size(bytes)));
            }
        });
        var entries = Merged(selected, directory, context.LocalZone, readers, progress).Where(options.Filter.Matches);
        IReadOnlyList<string>? grep = options.Filter.Grep is { } text ? [text] : null;
        var render = new LogRenderOptions(options.FullSource, grep);
        var mode = options.NoPager ? LogsPagerMode.None : terminal?.PagerMode ?? LogsPagerMode.None;
        try
        {
            switch (mode)
            {
                case LogsPagerMode.More when terminal is not null:
                    Pager.RunMore(terminal, entries.SelectMany(e => LogRenderer.Render(e, render)), cancellation);
                    ReportProblems(readers, context.Error);
                    return ExitSuccess;

                case LogsPagerMode.Full when terminal is not null:
                {
                    var index = LogIndex.Build(selected, entries, context.IndexCap, i => readers[i].Format);
                    ClearProgress();
                    ReportProblems(readers, context.Error);
                    WriteDropped(index, context);
                    if (index.Entries.Count == 0)
                    {
                        context.Error.InfoLine("No entries match.");
                        return ExitSuccess;
                    }

                    using var source = new LogIndexSource(index, directory, context.LocalZone, options.FullSource);
                    Pager.Run(terminal, source, string.Join("+", LogFiles.Kinds(selected)), grep);
                    return ExitSuccess;
                }

                default:
                {
                    var any = false;
                    foreach (var entry in entries)
                    {
                        any = true;
                        foreach (var line in LogRenderer.Render(entry, render))
                        {
                            context.Output.Line(line);
                        }
                    }

                    context.Output.Flush();
                    ReportProblems(readers, context.Error);
                    if (!any)
                    {
                        context.Error.InfoLine("No entries match.");
                    }

                    return ExitSuccess;
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Ctrl+C while reading: stop quietly (the readers check it for every line read).
            ClearProgress();
            context.Output.Flush();
            return ExitSuccess;
        }

        void ClearProgress()
        {
            if (progressShown)
            {
                progressShown = false;
                terminal?.Progress(null);
            }
        }
    }

    private static void WriteDropped(LogIndex index, LogsCommandContext context)
    {
        if (index.Dropped > 0)
        {
            context.Error.InfoLine(string.Format(CultureInfo.InvariantCulture,
                "Showing the newest {0:N0} entries; {1:N0} older ones were left out. Narrow the view with --since (e.g. --since 2h) or --log.",
                index.Entries.Count, index.Dropped));
        }
    }

    private static async Task<int> TailAsync(LogsOptions options, IReadOnlyList<string>? kinds, LogFolder folder, ILogDirectory directory, IReadOnlyList<LogFile> files, LogsCommandContext context)
    {
        if (!files.Any(f => kinds is null || kinds.Contains(f.Kind, StringComparer.OrdinalIgnoreCase)))
        {
            context.Error.InfoLine($"No log files in '{folder.Path}' yet; waiting for some (Ctrl+C stops).");
        }

        var render = new LogRenderOptions(options.FullSource, options.Filter.Grep is { } grep ? [grep] : null);
        var follower = new LogFollower(directory, kinds, options.Filter, render, context.LocalZone, context.Time, context.Output, context.Error);
        try
        {
            follower.Start(files, options.Count, new LogReadProgress(context.Cancellation));
        }
        catch (OperationCanceledException) when (context.Cancellation.IsCancellationRequested)
        {
            // Ctrl+C during the first read of large files.
            return ExitSuccess;
        }

        await follower.RunAsync(context.PollInterval, context.Cancellation).ConfigureAwait(false);
        return ExitSuccess;
    }

    private static void WriteList(LogFolder folder, ILogDirectory directory, IReadOnlyList<LogFile> files, LogsCommandContext context)
    {
        var output = context.Output;
        output.Line(CliSpan.Label("Log folder:"), CliSpan.Plain(" "), CliSpan.Styled(CliStyle.Path, folder.Path), CliSpan.Plain("  "), CliSpan.Dim($"({folder.Source})"));
        output.WriteLine();
        if (files.Count == 0)
        {
            output.WriteLine("  No log files.");
        }

        // Each file's size and first/last entry, read through an open handle (a listed size can be stale on NTFS while
        // the service holds the file open).
        var details = files.ToDictionary(f => f.Name, f => Details(f, directory, context.LocalZone), StringComparer.OrdinalIgnoreCase);
        var nameWidth = files.Count == 0 ? 0 : files.Max(f => f.LogName.Length) + 2;
        foreach (var kind in files.GroupBy(f => f.Kind, StringComparer.OrdinalIgnoreCase))
        {
            var count = kind.Count();
            output.Line(
                CliSpan.Plain("  "),
                CliSpan.Untrusted(kind.First().Kind, CliStyle.LogKind(kind.Key)),
                CliSpan.Dim($" ({count} file{(count == 1 ? "" : "s")}, {Size(kind.Sum(f => details[f.Name].Length))})"));
            foreach (var file in kind)
            {
                var (length, spans) = details[file.Name];
                output.Line([CliSpan.Plain("    "), CliSpan.Untrusted(file.LogName.PadRight(nameWidth)), CliSpan.Plain(Size(length).PadLeft(9) + "    "), .. spans]);
            }
        }

        if (folder.Settings is { } settings)
        {
            var origin = folder.SettingsFromFile ? "agent.json" : "default";
            var (levels, note) = ServiceLevels(settings, context);
            var roll = settings.RollingInterval == RollingInterval.Infinite
                ? $"at {settings.FileSizeLimitMB} MB"
                : $"{settings.RollingInterval} or {settings.FileSizeLimitMB} MB";
            output.WriteLine();
            output.Line(CliSpan.Plain("  "), CliSpan.Info($"Log level: {LogLevelPolicy.Describe(levels, origin)}. Retention: {settings.RetainedFileCount} files per log. Roll: {roll}."));
            if (note is not null)
            {
                output.Line(CliSpan.Plain("  "), CliSpan.Dim(note));
            }
        }
    }

    /// <summary>
    /// The service's effective level on this host: agent.json's, unless the shared cluster.json's <c>LogLevels</c> sets
    /// one (read from the file, as every agent applies it). With no VHDX root or no cluster.json, agent.json's; with a
    /// cluster.json that can't be read or is invalid, agent.json's and a note.
    /// </summary>
    private static (EffectiveLevels Levels, string? Note) ServiceLevels(LoggingOptions logging, LogsCommandContext context)
    {
        var bootstrap = LogLevelPolicy.Bootstrap(logging.MinimumLevel);
        if (SettingsLoader.Load(context.SettingsPath).Value is not SettingsLoaded { Settings.Agent.VhdRootOrNull: { } root })
        {
            return (bootstrap, null);
        }

        var path = ClusterConfigManager.SharedPath(root);
        try
        {
            if (!File.Exists(path))
            {
                return (bootstrap, null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (bootstrap, null);
        }

        return ClusterSettingsLoader.Load(path).Value switch
        {
            ClusterSettingsLoaded loaded => (LogLevelPolicy.Resolve(logging.MinimumLevel, ResolvedLogLevels.FromValidated(loaded.Settings.LogLevels), context.HostName, context.Time.GetUtcNow()), null),
            _ => (bootstrap, $"cluster.json ({path}) can't be read or is invalid, so its LogLevels aren't shown; run elevated, or 'config validate' it."),
        };
    }

    /// <summary>
    /// A file's length (from its handle; the listed size if it can't be opened) and its first and last entry times, or why
    /// they aren't known.
    /// </summary>
    private static (long Length, CliSpan[] Spans) Details(LogFile file, ILogDirectory directory, TimeZoneInfo zone)
    {
        const string TimeFormat = "yyyy-MM-dd HH:mm:ss";
        Stream stream;
        try
        {
            stream = directory.OpenRead(file.Name);
        }
        catch (UnauthorizedAccessException)
        {
            return (file.Length, [CliSpan.WarningText("run elevated (as an Administrator) to read it")]);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (file.Length, [CliSpan.Dim("(deleted while listing)")]);
        }
        catch (IOException ex)
        {
            return (file.Length, [CliSpan.WarningText($"can't be read: {ex.Message}")]);
        }

        using (stream)
        {
            var length = stream.Length;
            var reader = new LogLineReader(stream, 0, length, completeLinesOnly: false);
            LogHeader? first = null;
            var format = LogFormat.Unknown;
            while (first is null && reader.TryRead(out var text, out _, out _))
            {
                first = LogLineParser.Parse(text, LogFormat.Unknown, zone, out format);
            }

            if (first is null)
            {
                return (length, [CliSpan.Dim("(no timestamps)")]);
            }

            var last = LogFileReader.LastHeader(stream, length, format, zone) ?? first;
            return (length,
            [
                CliSpan.Plain(first.Timestamp.ToString(TimeFormat, CultureInfo.InvariantCulture)),
                CliSpan.Plain("      "),
                CliSpan.Plain(last.Timestamp.ToString(TimeFormat, CultureInfo.InvariantCulture)),
            ]);
        }
    }

    private static void WriteUsage(TextWriter writer)
    {
        writer.UsageLine("Usage:");
        writer.UsageLine("  HyperVolume.Agent.exe logs [filters] [--no-pager]");
        writer.UsageLine("      Every log in the agent's log folder, merged by time, in a pager that opens at the newest entries.");
        writer.UsageLine("      Keys: Space/PgDn page down, b/PgUp page up, Enter/j line down, k line up, g oldest, G newest,");
        writer.UsageLine("      / search, n next match, q quit. Redirected or with --no-pager: every entry, plain, to stdout.");
        writer.UsageLine($"  HyperVolume.Agent.exe logs tail [{LogFilters.CountFlag} N] [filters]");
        writer.UsageLine($"      The last N entries (default {LogFilters.DefaultTailCount}), then every log followed live (Ctrl+C stops).");
        writer.UsageLine("      New lines are merged by time within each half-second poll; a line flushed late can appear after a");
        writer.UsageLine("      newer one. Lines that continue an entry follow that entry's filter result.");
        writer.UsageLine("  HyperVolume.Agent.exe logs list");
        writer.UsageLine("      The log folder and every log file (kind, size, first and last entry), and the service's log level.");
        writer.UsageLine($"  HyperVolume.Agent.exe logs {LogLevelCommand.Verb} [<level> | {LogLevelCommand.Reset}] [options]");
        writer.UsageLine("      Show or set the service log level for the cluster or one host, applied live (no restart). Needs");
        writer.UsageLine($"      elevation and is audited; see 'logs {LogLevelCommand.Verb} --help'.");
        writer.UsageLine("");
        writer.UsageLine("Filters (logs and logs tail):");
        writer.UsageLine($"  {LogFilters.SinceFlag} <t>, {LogFilters.UntilFlag} <t>   30m, 2h, 3d back from now; a date (2026-12-04); a local time (2026-12-04T13:00, or 13:00 for today).");
        writer.UsageLine($"  {LogFilters.LevelFlag} <level>          Minimum level: vrb, dbg, inf, wrn, err, ftl (or the full names). Entries without a level are left out.");
        writer.UsageLine($"  {LogFilters.LogFlag} <kind>[,<kind>]    Only these logs, by the kinds found in the folder (e.g. agent, audit). Default: all.");
        writer.UsageLine($"  {LogFilters.GrepFlag} <text>            Entries containing this text anywhere (case-insensitive; plain text, not a regex).");
        writer.UsageLine($"  {LogFilters.FullSourceFlag}             The full source name (default: its last part, e.g. LeaseStore).");
        writer.UsageLine($"  {LogFilters.DirFlag} <folder>           Read this folder instead of agent.json's Logging:Directory (also for logs list).");
        writer.UsageLine("");
        writer.UsageLine("Every line starts with its log file's name. Read-only: no elevation needed (if a file can't be read, run");
        writer.UsageLine("elevated), and nothing is written to the audit log.");
    }
}
