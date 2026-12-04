using System.Globalization;
using System.Text.RegularExpressions;
using Serilog.Events;

namespace HyperVolume.Agent.Logs;

/// <summary>
/// How a file's entries start, decided per file (never per line) by its <strong>first</strong> header line and then
/// kept: in an <see cref="Agent"/> file only the agent's template starts entries, so a multi-line message or a logged
/// value that begins with another timestamp form can't forge a separate, re-sorted entry with a fake level; in a
/// <see cref="Generic"/> file the generic layer keeps applying (one template-looking line doesn't change the file).
/// </summary>
public enum LogFormat
{
    /// <summary>No header line seen yet.</summary>
    Unknown,

    /// <summary>The agent's template (<c>LoggingSetup.FileTemplate</c>): timestamp, level, component, message.</summary>
    Agent,

    /// <summary>A generic layout: an ISO timestamp, optionally a level, then the message (another component's file).</summary>
    Generic,
}

/// <summary>
/// The first line of a log entry, as positions in that line: the timestamp (<c>[0, TimestampLength)</c>), the level
/// token if any (<c>[LevelStart, LevelStart + LevelLength)</c>), the component (agent template only; empty allowed) and
/// where the message starts.
/// </summary>
public sealed record LogHeader(
    DateTimeOffset Timestamp,
    int TimestampLength,
    LogEventLevel? Level,
    int LevelStart,
    int LevelLength,
    string? Component,
    int MessageStart,
    bool IsAgent);

/// <summary>
/// Parses log lines (pure; no I/O). Layered and never failing: (1) the agent's template; (2) a generic header (an ISO
/// timestamp, optionally a level token), in files whose first header isn't the agent's template; (3) anything else
/// continues the previous entry of its file. Regular expressions are anchored, culture-invariant and have a match timeout (a timeout
/// counts as no match).
/// </summary>
public static partial class LogLineParser
{
    private const string AgentTimestampFormat = "yyyy-MM-dd HH:mm:ss.fff zzz";

    /// <summary>
    /// The header of <paramref name="line"/>, or null for a continuation line, under the file's current
    /// <paramref name="format"/>; <paramref name="newFormat"/> is the file's format after this line (the first header
    /// decides it: <see cref="LogFormat.Agent"/> or <see cref="LogFormat.Generic"/>, kept for the rest of the file).
    /// </summary>
    public static LogHeader? Parse(string line, LogFormat format, TimeZoneInfo localZone, out LogFormat newFormat)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(localZone);
        newFormat = format;
        if (format != LogFormat.Generic && ParseAgent(line) is { } agent)
        {
            newFormat = LogFormat.Agent;
            return agent;
        }

        if (format == LogFormat.Agent)
        {
            return null;
        }

        if (ParseGeneric(line, localZone) is { } generic)
        {
            newFormat = LogFormat.Generic;
            return generic;
        }

        return null;
    }

    /// <summary>The agent template's header, or null.</summary>
    public static LogHeader? ParseAgent(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        Match match;
        try
        {
            match = AgentHeader().Match(line);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        if (!match.Success
            || !DateTimeOffset.TryParseExact(match.Groups["ts"].Value, AgentTimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
        {
            return null;
        }

        var level = match.Groups["lvl"];
        return new LogHeader(
            timestamp,
            match.Groups["ts"].Length,
            LevelOf(level.Value),
            level.Index - 1,
            level.Length + 2,
            match.Groups["src"].Value,
            match.Length,
            IsAgent: true);
    }

    /// <summary>
    /// A generic header: <c>yyyy-MM-dd[ T]HH:mm:ss[.fraction][ ][Z|±hh:mm]</c> (no offset = <paramref name="localZone"/>),
    /// optionally followed by a level token (<c>[INF]</c>-style, or a word such as <c>INFO</c>, <c>warning</c>,
    /// <c>[Error]</c>); the rest is the message. Null when the line doesn't start with such a timestamp.
    /// </summary>
    public static LogHeader? ParseGeneric(string line, TimeZoneInfo localZone)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(localZone);
        Match match;
        try
        {
            match = GenericHeader().Match(line);
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        if (!match.Success || TimestampOf(match, localZone) is not { } timestamp)
        {
            return null;
        }

        var tsLength = match.Groups["ts"].Length;
        var level = match.Groups["lvl"];
        if (!level.Success)
        {
            return new LogHeader(timestamp, tsLength, null, tsLength, 0, null, tsLength, IsAgent: false);
        }

        return new LogHeader(timestamp, tsLength, LevelOf(level.Value.Trim('[', ']')), level.Index, level.Length, null, level.Index + level.Length, IsAgent: false);
    }

    /// <summary>A level by its three-letter code or its name (any case), or null.</summary>
    public static LogEventLevel? LevelOf(string token) => token.ToUpperInvariant() switch
    {
        "VRB" or "VERBOSE" or "TRACE" => LogEventLevel.Verbose,
        "DBG" or "DEBUG" => LogEventLevel.Debug,
        "INF" or "INFO" or "INFORMATION" => LogEventLevel.Information,
        "WRN" or "WARN" or "WARNING" => LogEventLevel.Warning,
        "ERR" or "ERROR" => LogEventLevel.Error,
        "FTL" or "FATAL" or "CRITICAL" => LogEventLevel.Fatal,
        _ => null,
    };

    private static DateTimeOffset? TimestampOf(Match match, TimeZoneInfo localZone)
    {
        var date = match.Groups["date"].Value;
        var time = match.Groups["time"].Value;
        var year = int.Parse(date.AsSpan(0, 4), CultureInfo.InvariantCulture);
        var month = int.Parse(date.AsSpan(5, 2), CultureInfo.InvariantCulture);
        var day = int.Parse(date.AsSpan(8, 2), CultureInfo.InvariantCulture);
        var hour = int.Parse(time.AsSpan(0, 2), CultureInfo.InvariantCulture);
        var minute = int.Parse(time.AsSpan(3, 2), CultureInfo.InvariantCulture);
        var second = int.Parse(time.AsSpan(6, 2), CultureInfo.InvariantCulture);
        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(Math.Clamp(year, 1, 9999), month)
            || year < 1 || hour > 23 || minute > 59 || second > 59)
        {
            return null;
        }

        var ticks = 0L;
        if (match.Groups["frac"] is { Success: true } fraction)
        {
            ticks = long.Parse(fraction.Value.PadRight(7, '0'), CultureInfo.InvariantCulture);
        }

        var local = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified).AddTicks(ticks);
        var zone = match.Groups["zone"];
        if (!zone.Success)
        {
            return At(local, localZone.GetUtcOffset(local));
        }

        if (zone.Value is "Z" or "z")
        {
            return At(local, TimeSpan.Zero);
        }

        var hours = int.Parse(zone.Value.AsSpan(1, 2), CultureInfo.InvariantCulture);
        var minutes = int.Parse(zone.Value.AsSpan(4, 2), CultureInfo.InvariantCulture);
        if (hours > 14 || minutes > 59)
        {
            return null;
        }

        var offset = new TimeSpan(hours, minutes, 0);
        return At(local, zone.Value[0] == '-' ? -offset : offset);
    }

    /// <summary>
    /// The instant, or null when it falls outside what <see cref="DateTimeOffset"/> can hold (UTC before year 1 or after
    /// 9999, e.g. <c>0001-01-01T00:00:00+05:00</c>): such a line has no usable timestamp, never an exception.
    /// </summary>
    private static DateTimeOffset? At(DateTime local, TimeSpan offset)
    {
        var utcTicks = local.Ticks - offset.Ticks;
        return utcTicks < DateTime.MinValue.Ticks || utcTicks > DateTime.MaxValue.Ticks ? null : new DateTimeOffset(local, offset);
    }

    // The agent's template: {Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}
    [GeneratedRegex(@"^(?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2}) \[(?<lvl>VRB|DBG|INF|WRN|ERR|FTL)\] (?<src>[^:\s]*): ",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex AgentHeader();

    [GeneratedRegex(
        @"^(?<ts>(?<date>\d{4}-\d{2}-\d{2})[T ](?<time>\d{2}:\d{2}:\d{2})(?:\.(?<frac>\d{1,7}))?(?: ?(?<zone>Z|[+-]\d{2}:\d{2}))?)(?![\d.:])"
        + @"(?:\s+(?<lvl>\[(?i:VRB|DBG|INF|WRN|ERR|FTL|VERBOSE|TRACE|DEBUG|INFO|INFORMATION|WARN|WARNING|ERROR|FATAL|CRITICAL)\]"
        + @"|(?i:VERBOSE|TRACE|DEBUG|INFORMATION|INFO|WARNING|WARN|ERROR|FATAL|CRITICAL)(?![\w-])))?",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex GenericHeader();
}
