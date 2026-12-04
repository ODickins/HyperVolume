using System.IO.Compression;
using System.Text;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Support.View;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Support;

/// <summary><c>support pack</c>'s options.</summary>
/// <param name="Out"><c>--out &lt;file&gt;</c>, or null for <c>%ProgramData%\HyperVolume\support\packs\</c>.</param>
/// <param name="Since"><c>--since</c>: every snapshot from then on; null (or <c>--latest</c>) = the newest of each host.</param>
/// <param name="Hosts"><c>--host</c> (repeatable): only these hosts.</param>
public sealed record PackOptions(string? Out = null, DateTimeOffset? Since = null, IReadOnlyList<string>? Hosts = null);

/// <summary>The pack was written.</summary>
/// <param name="Included">The snapshots in it.</param>
/// <param name="ScrubbedKeys">Key occurrences the pack's own re-scrub replaced (the snapshots should have none).</param>
public sealed record PackWritten(string File, long SizeBytes, IReadOnlyList<StoredSnapshot> Included, int ScrubbedKeys, IReadOnlyList<string> Warnings);

public sealed record PackRefused(string Reason, int ExitCode, IReadOnlyList<string> Warnings);

public union PackOutcome(PackWritten, PackRefused);

/// <summary>
/// <c>support pack</c>: one zip of the chosen snapshots for sending out (owner decision 2026-12-04: built now, with
/// <c>cross-host.txt</c> and <c>held-by-host.txt</c>). Reads <c>_support</c> (when the root is available and the folder
/// trusted) and this host's local fallback (marked <c>local/</c>); never <c>.partial</c> folders, never through a reparse
/// point (each skipped with a warning). Every entry is re-scrubbed line by line, inner zips included (amendment 1). The
/// zip is created with the protected SYSTEM + Administrators DACL at creation, by default under
/// <c>%ProgramData%\HyperVolume\support\packs\</c> (never on the CSV). Inner <c>logs.zip</c> files are stored, not
/// recompressed (amendment 20).
/// </summary>
public sealed class SupportPack(SupportEnvironment environment)
{
    /// <summary>A host with a live status file but no snapshot newer than this is named in a warning.</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromHours(24);

    public async Task<PackOutcome> RunAsync(PackOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var env = environment;
        var now = env.Time.GetUtcNow();
        var warnings = new List<string>();
        var settings = SettingsLoader.Load(env.SettingsPath);
        var root = await SupportTarget.CheckRootAsync(settings, env.RootTimeout, env.Time).ConfigureAwait(false);

        // Sources: the share (trusted only) and this host's local fallback (trusted only).
        var found = new List<StoredSnapshot>();
        if (root.Usable is { } rootPath)
        {
            var share = VolumeFiles.SupportFolderPath(rootPath);
            if (Directory.Exists(share) || File.Exists(share))
            {
                found.AddRange(Read(share, SupportTargetKind.Share, warnings));
            }
        }
        else
        {
            warnings.Add($"the VHDX root can't be read ({root.Problem}): only this host's local snapshots are packed");
        }

        var local = SupportPaths.LocalFolder(env.DataDirectory);
        if (Directory.Exists(local) || File.Exists(local))
        {
            found.AddRange(Read(local, SupportTargetKind.Local, warnings));
        }

        var selected = Select(found, options);
        if (selected.Count == 0)
        {
            return new PackRefused("no complete snapshot matches (take one with 'HyperVolume.Agent.exe support snapshot' on each host)", 1, warnings);
        }

        if (root.Usable is { } r)
        {
            // Hosts left out on purpose with --host aren't "missing" (C10).
            var live = LiveHosts(r, now, warnings)
                .Where(h => options.Hosts is not { Count: > 0 } wanted || wanted.Any(w => string.Equals(SupportPaths.HostPart(w), SupportPaths.HostPart(h), StringComparison.OrdinalIgnoreCase)));
            warnings.AddRange(MissingHosts(live, selected, now));
        }

        // The output: --out (not under the root, must not exist), else the packs folder (restricted, checked).
        string file;
        if (options.Out is { } output)
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(output));
            if (parent is null || !Directory.Exists(parent))
            {
                return new PackRefused($"--out '{output}': its folder doesn't exist", 2, warnings);
            }

            if (root.Path is { } configured && (SupportTarget.IsAtOrUnder(output, configured) || SupportFiles.IsAtOrUnder(parent, configured)))
            {
                return new PackRefused($"--out '{output}' is under the VHDX root: a pack is for sending out, write it elsewhere", 2, warnings);
            }

            if (File.Exists(output) || Directory.Exists(output))
            {
                return new PackRefused($"--out '{output}' already exists", 2, warnings);
            }

            file = Path.GetFullPath(output);
        }
        else
        {
            var packs = SupportPaths.PacksFolder(env.DataDirectory);
            if (SupportTarget.Ensure(local, null, env.FolderCreator, env.Acl) is { } localProblem)
            {
                return new PackRefused($"{local} can't be used: {localProblem}. Fix or remove it, or use --out <file>.", 1, warnings);
            }

            if (SupportTarget.Ensure(packs, null, env.FolderCreator, env.Acl) is { } packsProblem)
            {
                return new PackRefused($"{packs} can't be used: {packsProblem}. Fix or remove it, or use --out <file>.", 1, warnings);
            }

            file = Enumerable.Range(1, SupportPaths.MaxSequence).Select(n => Path.Combine(packs, SupportPaths.PackNameFor(now, n))).FirstOrDefault(p => !File.Exists(p))
                ?? Path.Combine(packs, SupportPaths.PackNameFor(now, SupportPaths.MaxSequence));
        }

        var needed = selected.Sum(s => s.SizeBytes) + (1024 * 1024);
        if (env.DiskSpace.Measure(Path.GetDirectoryName(file)!).Value is DiskSpace space && space.FreeBytes < needed)
        {
            return new PackRefused($"not enough free space for the pack: about {SupportText.Size(needed)} needed, {SupportText.Size(space.FreeBytes)} free; use --out <file> on another drive, --host or --since to pack less", 1, warnings);
        }

        // The same keys as a snapshot, with the same limit and the same warnings (S2): never silently unscrubbed.
        var keys = await SupportSnapshot.LoadKeysAsync(env, root).ConfigureAwait(false);
        warnings.AddRange(keys.Warnings());
        var scrubber = keys.Scrubber;
        var hits = 0;
        var views = new List<HostSnapshotView>();
        var report = new StringBuilder();

        // Written under a temporary name and renamed at the end (C3), so a failure or Ctrl+C never leaves a half zip.
        var temp = Path.Combine(Path.GetDirectoryName(file)!, SupportPaths.PackTempNameFor(Path.GetFileName(file)));
        var done = false;
        try
        {
            using (var stream = env.FileCreator.CreateNew(temp))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false))
            {
                foreach (var snapshot in selected)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var prefix = (snapshot.Source == SupportTargetKind.Local ? "local/" : "") + snapshot.Name.Name;
                    hits += AddFolder(zip, new DirectoryInfo(snapshot.Folder), prefix, scrubber, warnings, cancellationToken);
                    views.Add(new HostSnapshotView(snapshot.Name.Host, prefix,
                        ReadJson<VolumesDocument>(Path.Combine(snapshot.Folder, "view", VolumesDocument.FileName)),
                        ReadJson<HeldByDocument>(Path.Combine(snapshot.Folder, "view", HeldByDocument.FileName))));
                }

                cancellationToken.ThrowIfCancellationRequested();

                // One view per host for the comparison: the newest of each.
                var comparable = views.GroupBy(v => v.Host, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.OrderByDescending(v => v.Volumes?.ObservedAtUtc ?? DateTimeOffset.MinValue).First())
                    .OrderBy(v => v.Host, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                hits += AddText(zip, "cross-host.txt", SupportPackViews.CrossHost(comparable), scrubber);
                hits += AddText(zip, "held-by-host.txt", SupportPackViews.HeldByHost(comparable), scrubber);

                report.Append($"HyperVolume support pack written on {environment.HostName} at {SupportText.Utc(now)}\n\nSNAPSHOTS ({selected.Count})\n");
                foreach (var s in selected)
                {
                    report.Append($"  {(s.Source == SupportTargetKind.Local ? "local/" : "")}{s.Name.Name}  ({s.Name.Host}, {SupportText.Utc(s.Name.TimeUtc)}, {SupportText.Size(s.SizeBytes)}{(s.FailedCollectors is > 0 ? $", {s.FailedCollectors} collector(s) failed or timed out" : "")})\n");
                }

                report.Append($"\nWARNINGS ({warnings.Count})\n").Append(warnings.Count == 0 ? "  none\n" : string.Concat(warnings.Select(w => $"  {w}\n")));
                report.Append($"\nPool keys searched for while packing: {scrubber.KeyCount}; occurrences scrubbed: {hits}\n");
                hits += AddText(zip, "pack.txt", report.ToString(), scrubber);
            }

            File.Move(temp, file, overwrite: false);
            done = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new PackRefused($"the pack couldn't be written to {file}: {scrubber.Scrub(ex.Message).Text}", 1, [.. warnings.Select(w => scrubber.Scrub(w).Text)]);
        }
        finally
        {
            if (!done)
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        return new PackWritten(file, new FileInfo(file).Length, selected, hits, [.. warnings.Select(w => scrubber.Scrub(w).Text)]);
    }

    /// <summary>
    /// The snapshots to pack: complete ones only; <c>--host</c> filters; <c>--since</c> keeps every one from then on;
    /// otherwise the newest of each host in each source (so this host's local fallback comes too, marked).
    /// </summary>
    public static IReadOnlyList<StoredSnapshot> Select(IEnumerable<StoredSnapshot> found, PackOptions options)
    {
        ArgumentNullException.ThrowIfNull(found);
        ArgumentNullException.ThrowIfNull(options);
        var complete = found.Where(s => !s.Name.Partial)
            .Where(s => options.Hosts is not { Count: > 0 } hosts || hosts.Any(h => string.Equals(h, s.Name.Host, StringComparison.OrdinalIgnoreCase)));
        var chosen = options.Since is { } since
            ? complete.Where(s => s.Name.TimeUtc >= since)
            : complete.GroupBy(s => (Host: s.Name.Host.ToUpperInvariant(), s.Source)).Select(g => g.OrderByDescending(s => s.Name.TimeUtc).ThenByDescending(s => s.Name.Sequence).First());
        return [.. chosen.OrderBy(s => s.Name.Host, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Source, StringComparer.Ordinal).ThenBy(s => s.Name.TimeUtc)];
    }

    /// <summary>Hosts live per the 15-minute rule that have no snapshot newer than <see cref="FreshFor"/> in the pack.</summary>
    public static IEnumerable<string> MissingHosts(IEnumerable<string> liveHosts, IReadOnlyList<StoredSnapshot> selected, DateTimeOffset now) =>
        liveHosts
            .Where(h => !selected.Any(s => string.Equals(s.Name.Host, SupportPaths.HostPart(h), StringComparison.OrdinalIgnoreCase) && now - s.Name.TimeUtc <= FreshFor))
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(h => $"host {h} is live but has no snapshot from the last {FreshFor.TotalHours:0} h in this pack: run 'HyperVolume.Agent.exe support snapshot' on {h}");

    /// <summary>Hosts whose status file is live; <c>_hosts</c> and its files are never read through a reparse point (S3).</summary>
    private static List<string> LiveHosts(string root, DateTimeOffset now, List<string> warnings)
    {
        var folder = VolumeFiles.HostsFolderPath(root);
        var live = new List<string>();
        if (SupportFiles.FolderProblem(folder) is { } problem)
        {
            warnings.Add($"{VolumeFiles.HostsFolder} isn't read ({problem}): missing hosts can't be named");
            return live;
        }

        IReadOnlyList<string> files;
        try
        {
            files = Directory.Exists(folder) ? [.. Directory.EnumerateFiles(folder, "*.json")] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            files = [];
        }

        foreach (var file in files)
        {
            if (SupportFiles.ReadShared(file, folder, [VolumeFiles.KeysFolderPath(root)]).Content is { } content
                && HostStatusService.Parse(content, out _) is { } status && HostStatusService.IsLive(status, now))
            {
                live.Add(string.IsNullOrWhiteSpace(status.HostName) ? Path.GetFileNameWithoutExtension(file) : status.HostName);
            }
        }

        return live;
    }

    private IEnumerable<StoredSnapshot> Read(string folder, string source, List<string> warnings)
    {
        if (SupportTarget.Untrusted(folder, environment.Acl) is { } untrusted)
        {
            warnings.Add($"{folder} is not used: {untrusted}");
            return [];
        }

        var listing = SupportStore.List(folder, source);
        warnings.AddRange(listing.Skipped.Select(s => $"{s} is a reparse point: not followed, not packed"));
        if (listing.Problem is { } problem)
        {
            warnings.Add($"{folder} can't be listed: {problem}");
        }

        return listing.Snapshots;
    }

    /// <summary>Adds a snapshot folder's files under <paramref name="prefix"/>, never through a reparse point; returns key hits.</summary>
    private static int AddFolder(ZipArchive zip, DirectoryInfo folder, string prefix, KeyScrubber scrubber, List<string> warnings, CancellationToken cancellationToken)
    {
        var hits = 0;
        foreach (var entry in folder.EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Names are scrubbed too (S6): a key could be a file's name.
            var (entryName, nameHits) = scrubber.Scrub(entry.Name);
            hits += nameHits;
            var name = $"{prefix}/{entryName}";
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                warnings.Add($"{entry.FullName} is a reparse point: not followed, not packed");
                continue;
            }

            if (entry is DirectoryInfo sub)
            {
                hits += AddFolder(zip, sub, name, scrubber, warnings, cancellationToken);
            }
            else if (entry.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                hits += AddZip(zip, (FileInfo)entry, name, scrubber, warnings);
            }
            else
            {
                using var source = new FileStream(entry.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                var target = zip.CreateEntry(name, CompressionLevel.Optimal);
                using var writer = target.Open();
                hits += CopyScrubbed(source, writer, scrubber);
            }
        }

        return hits;
    }

    /// <summary>An inner zip (<c>logs.zip</c>), every entry re-scrubbed line by line; stored, not recompressed.</summary>
    private static int AddZip(ZipArchive zip, FileInfo file, string name, KeyScrubber scrubber, List<string> warnings)
    {
        var hits = 0;
        try
        {
            using var source = new ZipArchive(new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read), ZipArchiveMode.Read, leaveOpen: false);
            var target = zip.CreateEntry(name, CompressionLevel.NoCompression);
            using var targetStream = target.Open();
            using var inner = new ZipArchive(targetStream, ZipArchiveMode.Create, leaveOpen: true);
            foreach (var entry in source.Entries)
            {
                if (entry.FullName.Length == 0 || entry.FullName.EndsWith('/') || entry.FullName.Contains("..", StringComparison.Ordinal)
                    || entry.FullName.Contains('\\', StringComparison.Ordinal) || entry.FullName.StartsWith('/')
                    || entry.FullName.Contains(':', StringComparison.Ordinal) || entry.FullName.Contains('\0', StringComparison.Ordinal))
                {
                    warnings.Add($"{file.FullName}: entry '{entry.FullName}' skipped (not a plain file name)");
                    continue;
                }

                var (entryName, nameHits) = scrubber.Scrub(entry.FullName);
                hits += nameHits;
                var copy = inner.CreateEntry(entryName, CompressionLevel.Optimal);
                copy.LastWriteTime = entry.LastWriteTime;
                using var reader = entry.Open();
                using var writer = copy.Open();
                hits += CopyScrubbed(reader, writer, scrubber);
            }
        }
        catch (InvalidDataException ex)
        {
            warnings.Add($"{file.FullName} isn't a valid zip ({ex.Message}): not packed");
        }

        return hits;
    }

    private static int AddText(ZipArchive zip, string name, string text, KeyScrubber scrubber)
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(text));
        using var writer = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        return CopyScrubbed(source, writer, scrubber);
    }

    /// <summary>Copies text line by line through the scrubber (lines end in <c>\n</c>); returns key hits.</summary>
    private static int CopyScrubbed(Stream source, Stream target, KeyScrubber scrubber)
    {
        var hits = 0;
        using var reader = new StreamReader(source, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        using var writer = new StreamWriter(target, new UTF8Encoding(false), leaveOpen: true);
        while (reader.ReadLine() is { } line)
        {
            var (clean, found) = scrubber.Scrub(line);
            hits += found;
            writer.Write(clean);
            writer.Write('\n');
        }

        return hits;
    }

    private static T? ReadJson<T>(string path)
        where T : class
    {
        try
        {
            var info = new FileInfo(path);
            return !info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) ? null : SupportJson.Deserialize<T>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
        {
            return null;
        }
    }
}
