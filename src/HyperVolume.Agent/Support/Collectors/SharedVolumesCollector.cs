using System.Text.Json.Nodes;
using HyperVolume.Agent.Shared;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>hypervolume.shared</c> (plan 07 D15): metadata of the shared (OCFS2) volumes under <c>VhdRoot\_shared</c>, never
/// disk data. <c>hypervolume\shared.json</c> lists every pool and volume folder with its files (names and sizes), and
/// masked copies of each <c>volume.json</c>, holder lease and cluster record go under <c>hypervolume\shared\</c>. Registered
/// only when <c>_shared</c> exists (<see cref="IfPresent"/>), so the manifest of an install without the feature is unchanged.
/// </summary>
public sealed class SharedVolumesCollector : ISupportCollector
{
    public string Name => "hypervolume.shared";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout;

    /// <summary>
    /// <see cref="IfPresent"/> within the snapshot's root timeout (on a thread, as the root check: a hung CSV can't hold
    /// the snapshot up); no answer in time → not registered.
    /// </summary>
    public static async Task<IReadOnlyList<ISupportCollector>> IfPresentAsync(string? root, TimeSpan timeout, TimeProvider time)
    {
        if (root is null)
        {
            return [];
        }

        try
        {
            return await Task.Run(() => IfPresent(root), CancellationToken.None).WaitAsync(timeout, time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return [];
        }
    }

    /// <summary>The collector, only when <c>VhdRoot\_shared</c> exists (a failed stat counts as absent: nothing to add).</summary>
    public static IReadOnlyList<ISupportCollector> IfPresent(string? root)
    {
        try
        {
            return root is not null && Directory.Exists(SharedVolumeFiles.SharedRoot(root)) ? [new SharedVolumesCollector()] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        if (context.Root.Usable is not { } root)
        {
            output.Skip($"the VHDX root isn't available: {context.Root.Problem}");
            return Task.CompletedTask;
        }

        var sharedRoot = SharedVolumeFiles.SharedRoot(root);
        if (SharedVolumeFiles.IsReparsePoint(sharedRoot))
        {
            // Never followed (as every folder below): reported, not read.
            output.Json("hypervolume/shared.json", new JsonObject { ["sharedFolder"] = VolumeFiles.SharedFolder, ["reparsePoint"] = true });
            return Task.CompletedTask;
        }

        var pools = new JsonArray();
        foreach (var poolFolder in SafeDirectories(sharedRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pool = Path.GetFileName(poolFolder);
            var volumes = new JsonArray();
            foreach (var volumeFolder in SafeDirectories(poolFolder))
            {
                var name = Path.GetFileName(volumeFolder);
                var files = new JsonArray();
                foreach (var entry in SafeEntries(volumeFolder))
                {
                    files.Add(new JsonObject
                    {
                        ["name"] = entry.Name,
                        ["sizeBytes"] = entry is FileInfo file ? file.Length : null,
                        ["folder"] = entry is DirectoryInfo,
                    });

                    // Metadata only: the record, the holder leases and the cluster record (never disk.vhds or a member).
                    if (entry is FileInfo info && (info.Name.Equals(SharedVolumeFiles.RecordFileName, StringComparison.OrdinalIgnoreCase)
                        || info.Name.Equals(SharedVolumeFiles.ClusterRecordFileName, StringComparison.OrdinalIgnoreCase)
                        || SharedVolumeFiles.HolderOf(info.Name) is not null))
                    {
                        output.MaskedCopy($"hypervolume/shared/{Safe(pool)}/{Safe(name)}/{info.Name}", info.FullName, volumeFolder);
                    }
                }

                volumes.Add(new JsonObject { ["name"] = name, ["files"] = files });
            }

            pools.Add(new JsonObject { ["pool"] = pool, ["volumes"] = volumes });
        }

        output.Json("hypervolume/shared.json", new JsonObject { ["sharedFolder"] = VolumeFiles.SharedFolder, ["pools"] = pools });
        return Task.CompletedTask;
    }

    private static IEnumerable<string> SafeDirectories(string folder)
    {
        try
        {
            return [.. Directory.EnumerateDirectories(folder).Where(d => !new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint)).Order(StringComparer.Ordinal)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static IEnumerable<FileSystemInfo> SafeEntries(string folder)
    {
        try
        {
            return [.. new DirectoryInfo(folder).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Folder names under <c>_shared</c> become path segments in the snapshot: keep them to a safe character set.</summary>
    private static string Safe(string segment) =>
        new([.. segment.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_')]);
}
