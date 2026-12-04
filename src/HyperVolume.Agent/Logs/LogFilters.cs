using System.Globalization;
using System.Text.RegularExpressions;
using Serilog.Events;

namespace HyperVolume.Agent.Logs;

/// <summary>
/// Which entries a view shows. <see cref="Since"/>/<see cref="Until"/> compare the entry's instant (inclusive);
/// <see cref="MinimumLevel"/> leaves out entries below it and entries without a level; <see cref="Grep"/> is a
/// case-insensitive substring over every line of the entry (plain text, not a regex).
/// </summary>
public sealed record LogFilter(DateTimeOffset? Since = null, DateTimeOffset? Until = null, LogEventLevel? MinimumLevel = null, string? Grep = null)
{
    public static LogFilter All { get; } = new();

    public bool Matches(LogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (Since is { } since && entry.SortTicks < since.UtcTicks)
        {
            return false;
        }

        if (Until is { } until && entry.SortTicks > until.UtcTicks)
        {
            return false;
        }

        if (MinimumLevel is { } minimum && (entry.Level is not { } level || level < minimum))
        {
            return false;
        }

        return Grep is null || entry.Lines.Any(line => line.Contains(Grep, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>The <c>logs</c> verbs.</summary>
public enum LogsVerb
{
    /// <summary><c>logs</c>: the merged, paged view.</summary>
    View,

    /// <summary><c>logs tail</c>.</summary>
    Tail,

    /// <summary><c>logs list</c>.</summary>
    List,
}

/// <summary>A parsed <c>logs</c> command line. <see cref="Kinds"/> null = every kind found.</summary>
public sealed record LogsOptions(
    LogsVerb Verb,
    LogFilter Filter,
    IReadOnlyList<string>? Kinds,
    bool FullSource,
    string? Directory,
    bool NoPager,
    int Count);

/// <summary><c>logs … --help</c>.</summary>
public sealed record LogsHelpRequested;

/// <summary>A usage error (exit 2).</summary>
public sealed record LogsUsageError(string Message);

public union LogsArguments(LogsOptions, LogsHelpRequested, LogsUsageError);

/// <summary>Parses the <c>logs</c> arguments (pure: the clock and the local time zone are passed in).</summary>
public static partial class LogFilters
{
    public const string Tail = "tail";
    public const string List = "list";
    public const string SinceFlag = "--since";
    public const string UntilFlag = "--until";
    public const string LevelFlag = "--level";
    public const string LogFlag = "--log";
    public const string GrepFlag = "--grep";
    public const string FullSourceFlag = "--full-source";
    public const string DirFlag = "--dir";
    public const string NoPagerFlag = "--no-pager";
    public const string CountFlag = "-n";
    public const int DefaultTailCount = 20;

    public static LogsArguments Parse(IReadOnlyList<string> args, DateTimeOffset now, TimeZoneInfo localZone)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(localZone);
        var verb = LogsVerb.View;
        var index = 0;
        if (args.Count > 0 && Cli.CommandLine.IsHelp(args[0]))
        {
            return new LogsHelpRequested();
        }

        if (args.Count > 0 && string.Equals(args[0], Tail, StringComparison.OrdinalIgnoreCase))
        {
            verb = LogsVerb.Tail;
            index = 1;
        }
        else if (args.Count > 0 && string.Equals(args[0], List, StringComparison.OrdinalIgnoreCase))
        {
            verb = LogsVerb.List;
            index = 1;
        }

        if (index < args.Count && Cli.CommandLine.IsHelp(args[index]))
        {
            return index + 1 == args.Count ? new LogsHelpRequested() : new LogsUsageError($"'{args[index]}' takes no other arguments.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        DateTimeOffset? since = null, until = null;
        LogEventLevel? level = null;
        IReadOnlyList<string>? kinds = null;
        string? grep = null, directory = null;
        bool fullSource = false, noPager = false;
        var count = DefaultTailCount;
        for (; index < args.Count; index++)
        {
            var flag = args[index].ToLowerInvariant();
            if (!Allowed(verb).Contains(flag))
            {
                return new LogsUsageError(flag.StartsWith('-')
                    ? $"Unknown option '{args[index]}' for '{VerbText(verb)}'."
                    : $"Unexpected argument '{args[index]}' for '{VerbText(verb)}'.");
            }

            if (!seen.Add(flag))
            {
                return new LogsUsageError($"{flag} is given more than once.");
            }

            if (flag is FullSourceFlag or NoPagerFlag)
            {
                fullSource |= flag == FullSourceFlag;
                noPager |= flag == NoPagerFlag;
                continue;
            }

            if (index + 1 >= args.Count)
            {
                return new LogsUsageError($"{flag} needs a value.");
            }

            var value = args[++index];
            switch (flag)
            {
                case SinceFlag or UntilFlag:
                    if (ParseTime(value, now, localZone) is not { } time)
                    {
                        return new LogsUsageError($"{flag} '{value}' is not a time: give a duration back from now (30m, 2h, 3d), a date (2026-12-04), a local date and time (2026-12-04T13:00) or a local time today (13:00).");
                    }

                    if (flag == SinceFlag)
                    {
                        since = time;
                    }
                    else
                    {
                        until = time;
                    }

                    break;
                case LevelFlag:
                    if (LogLineParser.LevelOf(value) is not { } parsed)
                    {
                        return new LogsUsageError($"{LevelFlag} '{value}' is not a level: vrb, dbg, inf, wrn, err, ftl (or verbose, debug, information, warning, error, fatal).");
                    }

                    level = parsed;
                    break;
                case LogFlag:
                    var names = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    if (names.Length == 0)
                    {
                        return new LogsUsageError($"{LogFlag} needs at least one log kind.");
                    }

                    kinds = names;
                    break;
                case GrepFlag:
                    if (value.Length == 0)
                    {
                        return new LogsUsageError($"{GrepFlag} needs some text.");
                    }

                    grep = value;
                    break;
                case DirFlag:
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        return new LogsUsageError($"{DirFlag} needs a folder.");
                    }

                    directory = value;
                    break;
                case CountFlag:
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out count))
                    {
                        return new LogsUsageError($"{CountFlag} '{value}' is not a whole number of entries (0 or more).");
                    }

                    break;
            }
        }

        if (since is { } s && until is { } u && s > u)
        {
            return new LogsUsageError($"{SinceFlag} is after {UntilFlag}: nothing could match.");
        }

        return new LogsOptions(verb, new LogFilter(since, until, level, grep), kinds, fullSource, directory, noPager, count);
    }

    /// <summary>
    /// A time: a duration back from <paramref name="now"/> (<c>30m</c>, <c>2h</c>, <c>3d</c>), a date (local midnight)
    /// a local date and time (<c>2026-12-04T13:00</c>, <c>2026-12-04 13:00</c>, optionally <c>:ss</c>), or a local time
    /// on its own (<c>13:00</c>, <c>13:00:30</c>: today, as <c>logs level --until</c> takes it). Null when it is none of
    /// these.
    /// </summary>
    public static DateTimeOffset? ParseTime(string value, DateTimeOffset now, TimeZoneInfo localZone)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(localZone);
        var trimmed = value.Trim();
        var duration = Duration().Match(trimmed);
        if (duration.Success)
        {
            if (!int.TryParse(duration.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            {
                return null;
            }

            // Ticks per unit times up to 999,999,999 can exceed TimeSpan (about 29,000 years): a usage error, not a crash.
            var unitTicks = char.ToLowerInvariant(duration.Groups["unit"].Value[0]) switch
            {
                'm' => TimeSpan.TicksPerMinute,
                'h' => TimeSpan.TicksPerHour,
                _ => TimeSpan.TicksPerDay,
            };
            if (n > (now - DateTimeOffset.MinValue).Ticks / unitTicks)
            {
                return null;
            }

            return now - TimeSpan.FromTicks(n * unitTicks);
        }

        string[] formats = ["yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm:ss"];
        if (!DateTime.TryParseExact(trimmed, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            if (!DateTime.TryParseExact(trimmed, ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var timeOfDay))
            {
                return null;
            }

            local = TimeZoneInfo.ConvertTime(now, localZone).Date + timeOfDay.TimeOfDay;
        }

        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, localZone.GetUtcOffset(local));
    }

    private static string VerbText(LogsVerb verb) => verb switch
    {
        LogsVerb.Tail => $"logs {Tail}",
        LogsVerb.List => $"logs {List}",
        _ => "logs",
    };

    private static IReadOnlySet<string> Allowed(LogsVerb verb) => verb switch
    {
        LogsVerb.List => new HashSet<string> { DirFlag },
        LogsVerb.Tail => new HashSet<string> { SinceFlag, UntilFlag, LevelFlag, LogFlag, GrepFlag, FullSourceFlag, DirFlag, CountFlag },
        _ => new HashSet<string> { SinceFlag, UntilFlag, LevelFlag, LogFlag, GrepFlag, FullSourceFlag, DirFlag, NoPagerFlag },
    };

    [GeneratedRegex(@"^(?<n>\d{1,9})(?<unit>[mhdMHD])$", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Duration();
}
