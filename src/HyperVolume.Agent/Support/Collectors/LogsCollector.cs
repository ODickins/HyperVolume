using System.IO.Compression;
using System.Text;
using HyperVolume.Agent.Logs;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>logs</c> → <c>logs.zip</c>: every log file plan 03's discovery finds in agent.json's <c>Logging:Directory</c>
/// (agent, audit, any future component; no name is hard-coded), last written within <c>--log-days</c> if given, read
/// sharing read, write and delete while the service writes them, and streamed into the zip line by line through the
/// key scrubber. Cooperative: the time limit is checked between lines; a file cut short ends with a marker line, the zip
/// is closed properly and the file is noted. Also gathers the lines naming each <c>--volume</c> (for
/// <c>view\volume-&lt;name&gt;.txt</c>). Only the logs folder: nothing else beside agent.json (decision 9).
/// </summary>
public sealed class LogsCollector : ISupportCollector
{
    public const string ZipName = "logs.zip";

    public const string CutShortMarker = "[support snapshot: this file was cut short here: the logs collector ran out of time]";

    /// <summary>At least 5 minutes, or the time to read every byte at <see cref="BytesPerSecond"/> (amendment 3).</summary>
    public static readonly TimeSpan MinimumTimeout = TimeSpan.FromMinutes(5);

    public const long BytesPerSecond = 20L * 1024 * 1024;

    /// <summary>At most this many lines per <c>--volume</c>.</summary>
    public const int MaxVolumeLines = 5000;

    private readonly Func<string, ILogDirectory> _directory;

    public LogsCollector(Func<string, ILogDirectory>? directory = null) => _directory = directory ?? (path => new FileSystemLogDirectory(path));

    public string Name => "logs";

    public TimeSpan Timeout(SupportContext context)
    {
        var bytes = Select(context).Sum(f => f.Length);
        var scaled = TimeSpan.FromSeconds(Math.Ceiling(bytes / (double)BytesPerSecond));
        return HyperVolumePoolsCollector.Max(HyperVolumePoolsCollector.Max(scaled, MinimumTimeout), context.Options.CollectorTimeout);
    }

    /// <summary>The files the collector would take (for the size estimate and the budget).</summary>
    public IReadOnlyList<LogFile> Select(SupportContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Options.NoLogs || _directory(context.AgentSettings.Logging.Directory).List().Value is not LogDirectoryListed listed)
        {
            return [];
        }

        var since = context.Options.LogDays is { } days ? context.Time.GetUtcNow().UtcDateTime - TimeSpan.FromDays(days) : DateTime.MinValue;
        return [.. LogFiles.Discover(listed.Files).Where(f => f.LastWriteUtc >= since)];
    }

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        if (context.Options.NoLogs)
        {
            output.Skip("--no-logs");
            return Task.CompletedTask;
        }

        var folder = _directory(context.AgentSettings.Logging.Directory);
        switch (folder.List().Value)
        {
            case LogDirectoryMissing:
                output.Skip($"the log folder '{folder.Path}' doesn't exist");
                return Task.CompletedTask;
            case LogDirectoryDenied denied:
                throw new UnauthorizedAccessException($"the log folder '{folder.Path}' can't be listed: {denied.Reason}");
            case LogDirectoryUnreadable unreadable:
                throw new IOException($"the log folder '{folder.Path}' can't be listed: {unreadable.Reason}");
        }

        var files = Select(context);
        var targets = context.Options.TargetVolumes.Select(v => (Key: v, Needle: v.ToString(), Name: v.Name)).ToList();
        var lines = targets.ToDictionary(t => t.Key.ToString(), _ => new List<string>(), StringComparer.Ordinal);
        var hits = 0;
        var cut = false;
        using (var zipStream = output.CreateFile(ZipName))
        using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: false))
        {
            foreach (var file in files)
            {
                if (cut || cancellationToken.IsCancellationRequested)
                {
                    cut = true;
                    output.Note($"{file.Name} not collected: the logs collector ran out of time");
                    continue;
                }

                if (IsReparsePoint(Path.Combine(folder.Path, file.Name)))
                {
                    output.Note($"{file.Name} is a reparse point (link): not followed, not collected");
                    continue;
                }

                // The entry's name is scrubbed too (S6).
                var (entryName, nameHits) = context.Scrubber.Scrub(file.Name);
                hits += nameHits;
                var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
                entry.LastWriteTime = new DateTimeOffset(DateTime.SpecifyKind(file.LastWriteUtc, DateTimeKind.Utc));
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                try
                {
                    using var reader = new StreamReader(folder.OpenRead(file.Name), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    var count = 0;
                    while (reader.ReadLine() is { } line)
                    {
                        if ((++count & 0x3FF) == 0 && cancellationToken.IsCancellationRequested)
                        {
                            writer.Write(CutShortMarker + "\n");
                            output.Note($"{file.Name} was cut short: the logs collector ran out of time");
                            cut = true;
                            break;
                        }

                        var (clean, found) = context.Scrubber.Scrub(line);
                        hits += found;
                        writer.Write(clean);
                        writer.Write('\n');
                        foreach (var target in targets)
                        {
                            if ((clean.Contains(target.Needle, StringComparison.OrdinalIgnoreCase) || clean.Contains(target.Name, StringComparison.OrdinalIgnoreCase))
                                && lines[target.Needle] is { Count: < MaxVolumeLines } list)
                            {
                                list.Add($"{file.Name}: {clean}");
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Deleted by retention while listed, or locked: noted, the rest goes on.
                    writer.Write($"[support snapshot: couldn't read this file: {ex.Message}]\n");
                    output.Note($"{file.Name}: {ex.Message}");
                }
            }
        }

        output.RecordScrubbed(ZipName, hits);
        output.Fact(new VolumeLogLinesFact(lines.ToDictionary(l => l.Key, l => (IReadOnlyList<string>)l.Value, StringComparer.Ordinal)));
        if (cut)
        {
            // The zip is complete and closed; the orchestrator records the timeout and keeps it (amendment 3).
            cancellationToken.ThrowIfCancellationRequested();
        }

        return Task.CompletedTask;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The name of a targeted volume's file: <c>volume-&lt;name&gt;.txt</c> (default pool) or <c>volume-&lt;pool&gt;_&lt;name&gt;.txt</c>.</summary>
    public static string VolumeFileName(VolumeKey key) =>
        key.Pool == Pools.PoolNames.DefaultFolder ? $"volume-{key.Name}.txt" : $"volume-{key.Pool}_{key.Name}.txt";
}
