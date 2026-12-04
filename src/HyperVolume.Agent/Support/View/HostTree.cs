using System.Globalization;
using System.Text;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Support.View;

/// <summary>
/// <c>view\tree.txt</c>: the VHDX root's folders as this host lists them, like <c>tree /f</c> with sizes and last-write
/// times (UTC), two levels below the root (deeper entries are counted, not listed). <c>_keys</c>: file names, sizes
/// and times only (never content); <c>_support</c>: folder names only. Listed entries need no stat (amendment 22):
/// <c>?</c> marks a folder that couldn't be listed (with the error). Reparse points are marked and never followed.
/// At most <see cref="DefaultCap"/> entries; the header says what the cap cut.
/// </summary>
public static class HostTree
{
    public const int DefaultCap = 20_000;

    public static string Render(string root, string host, DateTimeOffset now, int cap = DefaultCap)
    {
        ArgumentNullException.ThrowIfNull(root);
        var lines = new List<string>();
        var listed = 0;
        var cut = 0;

        void Add(int depth, string text)
        {
            if (listed >= cap)
            {
                cut++;
                return;
            }

            listed++;
            lines.Add(new string(' ', depth * 2) + text);
        }

        lines.Add(Escape(root) + "\\");
        foreach (var (entry, error) in List(root))
        {
            if (entry is null)
            {
                lines.Add($"?  (the root couldn't be listed: {error})");
                break;
            }

            Add(1, Describe(entry));
            if (entry is not DirectoryInfo folder || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            var support = string.Equals(folder.Name, VolumeFiles.SupportFolder, StringComparison.OrdinalIgnoreCase);
            foreach (var (child, childError) in List(folder.FullName))
            {
                if (child is null)
                {
                    Add(2, $"?  ({Escape(folder.Name)} couldn't be listed: {childError})");
                    break;
                }

                if (support && child is not DirectoryInfo)
                {
                    continue;
                }

                if (child is DirectoryInfo sub && !support && !sub.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    var count = Count(sub.FullName);
                    Add(2, $"{Describe(child)}  ({count})");
                }
                else
                {
                    Add(2, support ? Escape(child.Name) + "\\" + Reparse(child) : Describe(child));
                }
            }
        }

        var header = new StringBuilder();
        header.Append($"# The VHDX root as {host} listed it at {SupportText.Utc(now)}. Two levels below the root; deeper entries are counted, not listed.\n");
        header.Append("# Listed entries need no stat. '?' marks a folder that couldn't be listed (with the error); a volume known from elsewhere whose stat failed is '?' in volumes.txt.\n");
        header.Append("# Reparse points are never followed. _keys: names, sizes and times only. _support: folder names only. Sizes in bytes, times UTC.\n");
        header.Append($"# Entries listed: {listed} (cap {cap.ToString(CultureInfo.InvariantCulture)})");
        header.Append(cut > 0 ? $"; {cut} more not listed: the cap was reached.\n" : ".\n");
        return header + string.Join('\n', lines) + "\n";
    }

    private static string Describe(FileSystemInfo entry) => entry switch
    {
        DirectoryInfo => $"{Escape(entry.Name)}\\{Reparse(entry)}",
        FileInfo file => $"{Escape(file.Name)}  {Length(file)}  {Written(file)}{Reparse(entry)}",
        _ => Escape(entry.Name),
    };

    private static string Reparse(FileSystemInfo entry) => entry.Attributes.HasFlag(FileAttributes.ReparsePoint) ? "  [reparse point: not followed]" : "";

    private static string Length(FileInfo file)
    {
        try
        {
            return file.Length.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "?";
        }
    }

    private static string Written(FileSystemInfo entry)
    {
        try
        {
            return SupportText.Utc(entry.LastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "?";
        }
    }

    private static string Count(string folder)
    {
        try
        {
            var n = Directory.EnumerateFileSystemEntries(folder).Count();
            return n == 0 ? "empty" : $"{n} entries, not listed";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"? couldn't be listed: {Escape(ex.Message)}{Code(ex)}";
        }
    }

    /// <summary>A folder's entries in name order, or one (null, error) when it can't be listed.</summary>
    private static IEnumerable<(FileSystemInfo? Entry, string? Error)> List(string folder)
    {
        List<FileSystemInfo> entries;
        string? error = null;
        try
        {
            entries = [.. new DirectoryInfo(folder).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            entries = [];
            error = Escape(ex.Message) + Code(ex);
        }

        if (error is not null)
        {
            yield return (null, error);
            yield break;
        }

        foreach (var entry in entries)
        {
            yield return (entry, null);
        }
    }

    private static string Code(Exception ex) => VolumeFiles.Win32ErrorOf(ex) is { } code ? $" (error {code})" : "";

    private static string Escape(string text) => ControlChars.Escape(text);
}
