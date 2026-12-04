using System.Globalization;
using System.Text.RegularExpressions;

namespace HyperVolume.Agent.Support;

/// <summary>
/// A snapshot folder's name, parsed: <c>&lt;HOST&gt;_&lt;yyyyMMddTHHmmssfffZ&gt;[-N]</c>, or the staging form
/// <c>.&lt;name&gt;.partial</c> (<see cref="Partial"/>) that a crash leaves behind.
/// </summary>
public sealed record SnapshotName(string Host, DateTimeOffset TimeUtc, int Sequence, bool Partial, string FolderName)
{
    /// <summary>The complete snapshot's name (without the staging dot and suffix).</summary>
    public string Name => Partial ? FolderName[1..^SupportPaths.PartialSuffix.Length] : FolderName;
}

/// <summary>
/// Naming of <c>support snapshot</c>'s output (amendment 21): <c>&lt;HOST&gt;_&lt;UTC&gt;</c> with the host's short name in
/// upper case and the UTC time to the millisecond, so names sort by time and never depend on the host's time zone; a
/// collision gets <c>-2</c>, <c>-3</c>. The timestamp is parsed from the last <c>_</c>. <c>support clean</c> only ever
/// deletes names <see cref="Parse"/> accepts (and pack zips <see cref="ParsePackName"/> accepts), and ages them by the
/// name's timestamp, never by last write.
/// </summary>
public static partial class SupportPaths
{
    public const string PartialSuffix = ".partial";

    /// <summary>The local fallback folder's name under <c>%ProgramData%\HyperVolume</c>.</summary>
    public const string LocalFolderName = "support";

    /// <summary><c>support pack</c>'s default output folder, inside the local fallback folder.</summary>
    public const string PacksFolderName = "packs";

    public const string PackPrefix = "hypervolume-support_";

    public const string PackExtension = ".zip";

    /// <summary>The highest <c>-N</c> a name may carry.</summary>
    public const int MaxSequence = 999;

    private const string TimeFormat = "yyyyMMdd'T'HHmmssfff'Z'";

    private const int TimeLength = 19;

    /// <summary><c>%ProgramData%\HyperVolume\support</c> (from the data directory).</summary>
    public static string LocalFolder(string dataDirectory) => Path.Combine(dataDirectory, LocalFolderName);

    /// <summary><c>%ProgramData%\HyperVolume\support\packs</c>.</summary>
    public static string PacksFolder(string dataDirectory) => Path.Combine(LocalFolder(dataDirectory), PacksFolderName);

    /// <summary>
    /// The host part of a name: the machine name upper-cased, any character outside <c>[A-Za-z0-9-]</c> replaced by
    /// <c>-</c> and cut to 63 characters, so it always parses back.
    /// </summary>
    public static string HostPart(string machineName)
    {
        ArgumentException.ThrowIfNullOrEmpty(machineName);
        var chars = machineName.ToUpperInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '-').Take(63).ToArray();
        return new string(chars);
    }

    public static string Timestamp(DateTimeOffset utc) => utc.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

    /// <summary>A snapshot's name: <c>&lt;host&gt;_&lt;UTC&gt;</c>, plus <c>-&lt;sequence&gt;</c> from 2 on.</summary>
    public static string NameFor(string host, DateTimeOffset utc, int sequence = 1) =>
        $"{host}_{Timestamp(utc)}{(sequence > 1 ? "-" + sequence.ToString(CultureInfo.InvariantCulture) : "")}";

    /// <summary>The staging folder a snapshot is collected into: <c>.&lt;name&gt;.partial</c>.</summary>
    public static string PartialNameFor(string name) => "." + name + PartialSuffix;

    /// <summary>A pack zip's file name: <c>hypervolume-support_&lt;UTC&gt;[-N].zip</c>.</summary>
    public static string PackNameFor(DateTimeOffset utc, int sequence = 1) =>
        $"{PackPrefix}{Timestamp(utc)}{(sequence > 1 ? "-" + sequence.ToString(CultureInfo.InvariantCulture) : "")}{PackExtension}";

    /// <summary>A snapshot folder's name (complete or <c>.partial</c>), or null when it is anything else.</summary>
    public static SnapshotName? Parse(string folderName)
    {
        ArgumentNullException.ThrowIfNull(folderName);
        var partial = folderName.StartsWith('.') && folderName.EndsWith(PartialSuffix, StringComparison.Ordinal);
        var name = partial ? folderName[1..^PartialSuffix.Length] : folderName;
        var cut = name.LastIndexOf('_');
        if (cut <= 0 || !IsValidHostName(name[..cut]) || ParseTime(name[(cut + 1)..]) is not { } parsed)
        {
            return null;
        }

        return new SnapshotName(name[..cut], parsed.Time, parsed.Sequence, partial, folderName);
    }

    /// <summary>True when <paramref name="folderName"/> is a snapshot folder's name (complete or <c>.partial</c>).</summary>
    public static bool IsSnapshotFolder(string folderName) => Parse(folderName) is not null;

    /// <summary>A pack zip's timestamp from its file name, or null when the name isn't a pack's.</summary>
    public static DateTimeOffset? ParsePackName(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        if (!fileName.StartsWith(PackPrefix, StringComparison.Ordinal) || !fileName.EndsWith(PackExtension, StringComparison.Ordinal))
        {
            return null;
        }

        return ParseTime(fileName[PackPrefix.Length..^PackExtension.Length])?.Time;
    }

    private const string TempExtension = ".tmp";

    /// <summary>
    /// A file a collector streams beside the staging folder <paramref name="stagingFolderName"/> (<c>.&lt;name&gt;.partial</c>)
    /// until it is moved in: <c>.&lt;staging&gt;.&lt;32 hex&gt;.tmp</c>. A kill leaves it behind; <see cref="ParseLeftover"/> knows it.
    /// </summary>
    public static string StreamTempNameFor(string stagingFolderName) => $".{stagingFolderName}.{Guid.NewGuid():N}{TempExtension}";

    /// <summary>A pack zip while it is written: <c>.&lt;pack name&gt;.partial</c>.</summary>
    public static string PackTempNameFor(string packFileName) => "." + packFileName + PartialSuffix;

    /// <summary>
    /// The time in a leftover file's name: a stream temp of an interrupted snapshot, or an interrupted pack zip. Null for
    /// anything else (so <c>clean</c> never touches it).
    /// </summary>
    public static DateTimeOffset? ParseLeftover(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        if (fileName.StartsWith("..", StringComparison.Ordinal) && fileName.EndsWith(TempExtension, StringComparison.Ordinal))
        {
            var stem = fileName[1..^TempExtension.Length];
            var dot = stem.LastIndexOf('.');
            var guid = dot < 0 ? "" : stem[(dot + 1)..];
            return guid.Length == 32 && guid.All(char.IsAsciiHexDigitLower) && Parse(stem[..dot]) is { Partial: true } staging ? staging.TimeUtc : null;
        }

        if (fileName.StartsWith('.') && fileName.EndsWith(PartialSuffix, StringComparison.Ordinal))
        {
            return ParsePackName(fileName[1..^PartialSuffix.Length]);
        }

        return null;
    }

    /// <summary>A host name as <c>support pack --host</c> takes it and as it appears in a snapshot's name.</summary>
    public static bool IsValidHostName(string name) => name is not null && HostName().IsMatch(name);

    private static (DateTimeOffset Time, int Sequence)? ParseTime(string text)
    {
        if (text.Length < TimeLength)
        {
            return null;
        }

        var sequence = 1;
        if (text.Length > TimeLength)
        {
            var suffix = text[TimeLength..];
            if (suffix.Length < 2 || suffix[0] != '-' || suffix[1] == '0'
                || !int.TryParse(suffix[1..], NumberStyles.None, CultureInfo.InvariantCulture, out sequence) || sequence < 2 || sequence > MaxSequence)
            {
                return null;
            }
        }

        return DateTime.TryParseExact(text[..TimeLength], TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time)
            ? (new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)), sequence)
            : null;
    }

    [GeneratedRegex("^[A-Za-z0-9-]{1,63}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex HostName();
}
