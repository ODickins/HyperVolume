namespace HyperVolume.Agent.Support;

/// <summary>A snapshot folder found in a support folder.</summary>
/// <param name="Source"><see cref="SupportTargetKind.Share"/> or <see cref="SupportTargetKind.Local"/>.</param>
/// <param name="FailedCollectors">Collectors that failed or timed out (from its manifest), or null when unknown.</param>
public sealed record StoredSnapshot(string Folder, string Source, SnapshotName Name, long SizeBytes, int? FailedCollectors);

/// <summary>A pack zip in the packs folder.</summary>
public sealed record StoredPack(string File, DateTimeOffset TimeUtc, long SizeBytes);

/// <summary>A support folder's contents. <see cref="Skipped"/> names reparse points (never followed).</summary>
public sealed record StoreListing(string Folder, bool Exists, IReadOnlyList<StoredSnapshot> Snapshots, IReadOnlyList<string> Skipped, string? Problem = null)
{
    /// <summary>Files an interrupted snapshot or pack left behind (<see cref="SupportPaths.ParseLeftover"/>).</summary>
    public IReadOnlyList<StoredLeftover> Leftovers { get; init; } = [];

    /// <summary>Everything here: snapshots and leftovers.</summary>
    public long TotalBytes => Snapshots.Sum(s => s.SizeBytes) + Leftovers.Sum(l => l.SizeBytes);
}

/// <summary>A leftover temporary file (a killed snapshot's stream, a killed pack's zip): listed and cleaned, never used.</summary>
public sealed record StoredLeftover(string File, DateTimeOffset TimeUtc, long SizeBytes);

/// <summary>What <c>support clean</c> did in one folder.</summary>
public sealed record CleanResult(IReadOnlyList<string> Deleted, IReadOnlyList<string> Warnings);

/// <summary>
/// Reading and cleaning support folders. Only direct children whose names are snapshot names (<see cref="SupportPaths.Parse"/>)
/// or pack names (<see cref="SupportPaths.ParsePackName"/>) are ever looked at or deleted; anything else is left alone.
/// Never follows a reparse point (amendment 1): one is skipped with a warning, not listed, sized, read or deleted
/// through. Ages come from the name's timestamp, never from last-write times (amendment 21).
/// </summary>
public static class SupportStore
{
    private static readonly EnumerationOptions NoReparse = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
    };

    /// <summary>The snapshots (complete and <c>.partial</c>) directly in <paramref name="folder"/>, newest first.</summary>
    public static StoreListing List(string folder, string source)
    {
        ArgumentNullException.ThrowIfNull(folder);
        var snapshots = new List<StoredSnapshot>();
        var skipped = new List<string>();
        IReadOnlyList<DirectoryInfo> children;
        try
        {
            if (!Directory.Exists(folder))
            {
                return new StoreListing(folder, false, [], []);
            }

            if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
            {
                return new StoreListing(folder, true, [], [folder], "it is a reparse point: not followed");
            }

            children = [.. new DirectoryInfo(folder).EnumerateDirectories()];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new StoreListing(folder, true, [], [], ex.Message);
        }

        foreach (var child in children)
        {
            if (SupportPaths.Parse(child.Name) is not { } name)
            {
                continue;
            }

            if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                skipped.Add(child.FullName);
                continue;
            }

            snapshots.Add(new StoredSnapshot(child.FullName, source, name, SizeOf(child.FullName), name.Partial ? null : FailedCollectors(child.FullName)));
        }

        return new StoreListing(folder, true, [.. snapshots.OrderByDescending(s => s.Name.TimeUtc).ThenByDescending(s => s.Name.Sequence)], skipped)
        {
            Leftovers = ListLeftovers(folder),
        };
    }

    /// <summary>The leftover temporary files directly in <paramref name="folder"/>, newest first (reparse points skipped).</summary>
    public static IReadOnlyList<StoredLeftover> ListLeftovers(string folder)
    {
        try
        {
            return !Directory.Exists(folder) || SupportFiles.IsReparsePoint(folder) ? [] : [.. new DirectoryInfo(folder).EnumerateFiles()
                .Where(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .Select(f => SupportPaths.ParseLeftover(f.Name) is { } time ? new StoredLeftover(f.FullName, time, f.Length) : null)
                .OfType<StoredLeftover>()
                .OrderByDescending(l => l.TimeUtc)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The pack zips directly in <paramref name="folder"/>, newest first (reparse points skipped).</summary>
    public static IReadOnlyList<StoredPack> ListPacks(string folder)
    {
        try
        {
            return !Directory.Exists(folder) || File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) ? [] : [.. new DirectoryInfo(folder).EnumerateFiles()
                .Where(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .Select(f => SupportPaths.ParsePackName(f.Name) is { } time ? new StoredPack(f.FullName, time, f.Length) : null)
                .OfType<StoredPack>()
                .OrderByDescending(p => p.TimeUtc)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>A folder's total size, not following reparse points.</summary>
    public static long SizeOf(string folder)
    {
        try
        {
            return new DirectoryInfo(folder).EnumerateFiles("*", NoReparse).Sum(f => f.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Deletes the snapshot folders (and <c>.partial</c> ones) directly in <paramref name="folder"/> whose name's
    /// timestamp is before <paramref name="cutoff"/>, and, with <paramref name="packs"/>, the pack zips there. Nothing
    /// else, nothing outside it; a reparse point (the folder itself or anything in it) is left, with a warning.
    /// </summary>
    /// <param name="now">Now: a <c>.partial</c> younger than <see cref="PartialGrace"/> is never deleted (it may be a snapshot in progress, C11).</param>
    public static CleanResult Clean(string folder, DateTimeOffset cutoff, DateTimeOffset now, bool packs = false)
    {
        ArgumentNullException.ThrowIfNull(folder);
        var deleted = new List<string>();
        var warnings = new List<string>();
        IReadOnlyList<FileSystemInfo> children;
        try
        {
            if (!Directory.Exists(folder))
            {
                return new CleanResult([], []);
            }

            if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
            {
                return new CleanResult([], [$"{folder} is a reparse point: not followed, nothing deleted"]);
            }

            children = [.. new DirectoryInfo(folder).EnumerateFileSystemInfos()];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CleanResult([], [$"{folder} can't be listed: {ex.Message}"]);
        }

        foreach (var child in children.OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            // A leftover temporary file is junk once it is past the grace (whatever --older-than says): never useful.
            if (child is FileInfo && SupportPaths.ParseLeftover(child.Name) is { } leftover)
            {
                if (now - leftover < PartialGrace)
                {
                    warnings.Add($"{child.FullName} is a temporary file less than {PartialGrace.TotalHours:0} hour old (perhaps still being written): left");
                }
                else if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    warnings.Add($"{child.FullName} is a reparse point: not followed and not deleted");
                }
                else
                {
                    try
                    {
                        child.Delete();
                        deleted.Add(child.FullName);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        warnings.Add($"{child.FullName} couldn't be deleted: {ex.Message}");
                    }
                }

                continue;
            }

            var snapshot = child is DirectoryInfo ? SupportPaths.Parse(child.Name) : null;
            var time = snapshot?.TimeUtc ?? (packs && child is FileInfo ? SupportPaths.ParsePackName(child.Name) : null);
            if (time is not { } stamp || stamp >= cutoff)
            {
                continue;
            }

            if (snapshot is { Partial: true } && now - stamp < PartialGrace)
            {
                warnings.Add($"{child.FullName} is incomplete but less than {PartialGrace.TotalHours:0} hour old (perhaps still being written): left");
                continue;
            }

            if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                warnings.Add($"{child.FullName} is a reparse point: not followed and not deleted");
                continue;
            }

            try
            {
                if (child is DirectoryInfo directory)
                {
                    if (DeleteTree(directory, warnings))
                    {
                        deleted.Add(child.FullName);
                    }
                }
                else
                {
                    child.Delete();
                    deleted.Add(child.FullName);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"{child.FullName} couldn't be deleted: {ex.Message}");
            }
        }

        return new CleanResult(deleted, warnings);
    }

    /// <summary>A <c>.partial</c> snapshot younger than this is never deleted by <c>clean</c>, whatever <c>--older-than</c> says.</summary>
    public static readonly TimeSpan PartialGrace = TimeSpan.FromHours(1);

    /// <summary>Deletes a folder this process made (a cancelled snapshot's staging folder), never through a reparse point.</summary>
    internal static void DeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder) && !SupportFiles.IsReparsePoint(folder))
            {
                DeleteTree(new DirectoryInfo(folder), []);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Deletes a folder's files and subfolders, never through a reparse point; false when something was left.</summary>
    private static bool DeleteTree(DirectoryInfo directory, List<string> warnings)
    {
        var complete = true;
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                warnings.Add($"{entry.FullName} is a reparse point: not followed and not deleted, so {directory.FullName} stays");
                complete = false;
            }
            else if (entry is DirectoryInfo sub)
            {
                complete &= DeleteTree(sub, warnings);
            }
            else
            {
                entry.Attributes = FileAttributes.Normal;
                entry.Delete();
            }
        }

        if (complete)
        {
            directory.Delete();
        }

        return complete;
    }

    private static int? FailedCollectors(string snapshot)
    {
        var path = Path.Combine(snapshot, SupportManifest.FileName);
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length > 16 * 1024 * 1024)
            {
                return null;
            }

            return SupportJson.Deserialize<SupportManifest>(File.ReadAllText(path))?.Collectors
                .Count(c => c.Status is CollectorStatus.Failed or CollectorStatus.TimedOut);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
