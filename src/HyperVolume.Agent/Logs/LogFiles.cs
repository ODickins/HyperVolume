using System.Text.RegularExpressions;
using HyperVolume.Agent.Configuration;

namespace HyperVolume.Agent.Logs;

/// <summary>A <c>.log</c> file in the log folder, as listed.</summary>
public sealed record LogFileStat(string Name, long Length, DateTime LastWriteUtc);

/// <summary>
/// A log file and what its name says: <see cref="LogName"/> is the name without <c>.log</c>; <see cref="Kind"/> is
/// that stem without Serilog's rolling suffix (the period, <see cref="Period"/>, and the size-roll
/// <see cref="Sequence"/>, 0 without one). No kind is known in advance: whatever is in the folder is shown.
/// </summary>
public sealed record LogFile(string Name, string LogName, string Kind, string? Period, int Sequence, long Length, DateTime LastWriteUtc);

/// <summary>The folder's <c>.log</c> files.</summary>
public sealed record LogDirectoryListed(IReadOnlyList<LogFileStat> Files);

/// <summary>The folder doesn't exist.</summary>
public sealed record LogDirectoryMissing;

/// <summary>The folder can't be listed: access denied.</summary>
public sealed record LogDirectoryDenied(string Reason);

/// <summary>The folder can't be listed for another reason.</summary>
public sealed record LogDirectoryUnreadable(string Reason);

public union LogDirectoryListing(LogDirectoryListed, LogDirectoryMissing, LogDirectoryDenied, LogDirectoryUnreadable);

/// <summary>
/// The log folder, as the <c>logs</c> command sees it: list it, open a file in it. A seam so tests can drive rolls,
/// truncation and deletion (<see cref="FileSystemLogDirectory"/> is the real one).
/// </summary>
public interface ILogDirectory
{
    string Path { get; }

    /// <summary>Every regular file directly in the folder whose extension is <c>.log</c> (any case). Never throws.</summary>
    LogDirectoryListing List();

    /// <summary>
    /// Opens a file for reading, sharing read, write and delete (the service's sink holds its file open for writing;
    /// retention may delete a file while it is read). Throws <see cref="FileNotFoundException"/> (gone),
    /// <see cref="UnauthorizedAccessException"/> (denied) or <see cref="IOException"/>.
    /// </summary>
    Stream OpenRead(string name);
}

/// <summary>The real log folder.</summary>
public sealed class FileSystemLogDirectory(string path) : ILogDirectory
{
    public string Path { get; } = path;

    public LogDirectoryListing List()
    {
        try
        {
            var folder = new DirectoryInfo(Path);
            if (!folder.Exists)
            {
                return new LogDirectoryMissing();
            }

            var files = new List<LogFileStat>();
            foreach (var file in folder.EnumerateFiles())
            {
                if (!LogFiles.HasLogExtension(file.Name))
                {
                    continue;
                }

                try
                {
                    files.Add(new LogFileStat(file.Name, file.Length, file.LastWriteTimeUtc));
                }
                catch (FileNotFoundException)
                {
                    // Deleted by retention while listing.
                }
            }

            return new LogDirectoryListed(files);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new LogDirectoryDenied(ex.Message);
        }
        catch (DirectoryNotFoundException)
        {
            return new LogDirectoryMissing();
        }
        catch (IOException ex)
        {
            return new LogDirectoryUnreadable(ex.Message);
        }
    }

    public Stream OpenRead(string name) => LogFiles.OpenShared(System.IO.Path.Combine(Path, name));
}

/// <summary>Where the log folder came from (<see cref="Source"/>: <c>from …</c> or <c>default; …</c>, for <c>logs list</c>), and the agent's logging settings (null with <c>--dir</c>).</summary>
public sealed record LogFolder(string Path, string Source, LoggingOptions? Settings, bool SettingsFromFile);

/// <summary>
/// File discovery for the <c>logs</c> command. <strong>No log name is hard-coded</strong> (owner decision 2026-12-04):
/// every <c>.log</c> file in the folder is a log, and its kind comes from its name, so a component that starts logging
/// into the folder later shows up with no change here.
/// </summary>
public static partial class LogFiles
{
    public const string Extension = ".log";

    /// <summary>True for a file name ending in <c>.log</c> (any case).</summary>
    public static bool HasLogExtension(string name) =>
        name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) && name.Length > Extension.Length;

    /// <summary>
    /// The folder: <paramref name="directoryOption"/> (<c>--dir</c>) if given, else agent.json's
    /// <c>Logging:Directory</c>. An invalid agent.json gives the defaults and one line on <paramref name="error"/>;
    /// it never fails the command.
    /// </summary>
    public static LogFolder ResolveFolder(string? directoryOption, string settingsPath, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (directoryOption is not null)
        {
            return new LogFolder(directoryOption, "from --dir", null, SettingsFromFile: false);
        }

        switch (SettingsLoader.Load(settingsPath).Value)
        {
            case SettingsLoaded { FileExists: true } loaded:
                return new LogFolder(loaded.Settings.Logging.Directory, $"from {loaded.Path}", loaded.Settings.Logging, SettingsFromFile: true);
            case SettingsLoaded loaded:
                return new LogFolder(loaded.Settings.Logging.Directory, $"default; {loaded.Path} not found", loaded.Settings.Logging, SettingsFromFile: false);
            case SettingsInvalid invalid:
            {
                var defaults = new LoggingOptions();
                error.WriteLine($"Note: '{invalid.Path}' is invalid, so the default log folder is used ({string.Join(" ", invalid.Errors)})");
                return new LogFolder(defaults.Directory, $"default; {invalid.Path} is invalid", defaults, SettingsFromFile: false);
            }

            default:
                throw new InvalidOperationException("Unexpected settings result.");
        }
    }

    /// <summary>
    /// The log files among <paramref name="files"/>, grouped by kind (ordinal, ignoring case), each kind's files in
    /// order: by period, then sequence; files without a period after them, by last-write time.
    /// </summary>
    public static IReadOnlyList<LogFile> Discover(IEnumerable<LogFileStat> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var found = files.Select(Classify).OfType<LogFile>().ToList();
        found.Sort(Compare);
        return found;
    }

    /// <summary>The kinds in <paramref name="files"/>, in order, each as first found.</summary>
    public static IReadOnlyList<string> Kinds(IEnumerable<LogFile> files) =>
        files.Select(f => f.Kind).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>What a file's name says, or null when it isn't a <c>.log</c> file.</summary>
    public static LogFile? Classify(LogFileStat stat)
    {
        ArgumentNullException.ThrowIfNull(stat);
        if (!HasLogExtension(stat.Name))
        {
            return null;
        }

        var stem = stat.Name[..^Extension.Length];
        if (Match(WithPeriod(), stem) is { } withPeriod)
        {
            return new LogFile(stat.Name, stem, withPeriod.Groups["kind"].Value, withPeriod.Groups["period"].Value, SequenceOf(withPeriod), stat.Length, stat.LastWriteUtc);
        }

        if (Match(WithoutPeriod(), stem) is { } withoutPeriod)
        {
            return new LogFile(stat.Name, stem, withoutPeriod.Groups["kind"].Value, null, SequenceOf(withoutPeriod), stat.Length, stat.LastWriteUtc);
        }

        return new LogFile(stat.Name, stem, stem, null, 0, stat.Length, stat.LastWriteUtc);
    }

    /// <summary>
    /// Opens <paramref name="path"/> for reading with <c>FileShare.ReadWrite | FileShare.Delete</c>: never blocks the
    /// service's writer, and lets retention delete the file while it is read. Unbuffered (callers buffer).
    /// </summary>
    public static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0, FileOptions.SequentialScan);

    /// <summary>
    /// A total order: kind (ignoring case); within a kind, files with a period first, by period, then sequence; then
    /// files without one by last-write time, then sequence; ties by name (ordinal).
    /// </summary>
    private static int Compare(LogFile a, LogFile b)
    {
        var kind = string.Compare(a.Kind, b.Kind, StringComparison.OrdinalIgnoreCase);
        if (kind != 0)
        {
            return kind;
        }

        var dated = (b.Period is not null).CompareTo(a.Period is not null);
        if (dated != 0)
        {
            return dated;
        }

        var order = a.Period is not null
            ? string.CompareOrdinal(a.Period, b.Period)
            : a.LastWriteUtc.CompareTo(b.LastWriteUtc);
        if (order != 0)
        {
            return order;
        }

        return a.Sequence != b.Sequence ? a.Sequence.CompareTo(b.Sequence) : string.CompareOrdinal(a.Name, b.Name);
    }

    private static int SequenceOf(Match match) =>
        match.Groups["seq"] is { Success: true } seq && int.TryParse(seq.Value, out var n) ? n : 0;

    private static Match? Match(Regex regex, string stem)
    {
        try
        {
            var match = regex.Match(stem);
            return match.Success && match.Groups["kind"].Length > 0 ? match : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    // <kind>[-]<period>[_NNN]; period = yyyy, yyyyMM, yyyyMMdd, yyyyMMddHH or yyyyMMddHHmm (every RollingInterval).
    // Without the '-' the kind must not end in a digit, or '20261204' would split into kind '20' + period '261204'.
    [GeneratedRegex(@"^(?<kind>.+?)(?:-|(?<![0-9]))(?<period>\d{4}(?:\d{2}(?:\d{2}(?:\d{2}(?:\d{2})?)?)?)?)(?:_(?<seq>\d{3,}))?$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex WithPeriod();

    // <kind>[_NNN] (RollingInterval.Infinite, or no rolling at all).
    [GeneratedRegex(@"^(?<kind>.+?)(?:_(?<seq>\d{3,}))?$", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex WithoutPeriod();
}
