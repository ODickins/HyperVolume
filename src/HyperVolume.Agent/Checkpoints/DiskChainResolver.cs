using System.Collections.Concurrent;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Checkpoints;

/// <summary>A disk and its ancestors: <c>Paths[0]</c> is the file asked about, <c>Paths[^1]</c> the root (not differencing).</summary>
public sealed record DiskChain(IReadOnlyList<string> Paths)
{
    public string Root => Paths[^1];

    /// <summary>The file is a differencing disk (at least one parent).</summary>
    public bool IsChained => Paths.Count > 1;
}

/// <summary>The walk stopped early: a file couldn't be read, the chain loops, or it is deeper than the limit.</summary>
public sealed record DiskChainBroken(IReadOnlyList<string> Paths, string Reason);

public union DiskChainResult(DiskChain, DiskChainBroken);

/// <summary>
/// Walks a differencing disk's parents through Hyper-V (<c>GetVirtualHardDiskSettingData</c> → <c>ParentPath</c>) to the
/// root. Each file's answer is cached by path + last-write time, so steady-state reconcile cycles don't re-ask WMI.
/// Read-only.
/// </summary>
public sealed class DiskChainResolver(IHyperVHost hyperV)
{
    public const int MaxDepth = 16;

    private readonly ConcurrentDictionary<string, (DateTime LastWriteUtc, VirtualDiskInfo Info)> _cache = new(StringComparer.OrdinalIgnoreCase);

    public async Task<DiskChainResult> ResolveAsync(string path, CancellationToken cancellationToken)
    {
        var current = VolumeFiles.NormalisePath(path) ?? path;
        var paths = new List<string> { current };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current };
        while (true)
        {
            switch ((await InfoAsync(current, cancellationToken).ConfigureAwait(false)).Value)
            {
                case VirtualDiskInfo { IsDifferencing: false }:
                    return new DiskChain(paths);
                case VirtualDiskInfo info:
                    var parent = ResolveParent(current, info.ParentPath!);
                    if (!seen.Add(parent))
                    {
                        return new DiskChainBroken(paths, $"the chain loops back to {parent}");
                    }

                    paths.Add(parent);
                    if (paths.Count > MaxDepth + 1)
                    {
                        return new DiskChainBroken(paths, $"the chain is deeper than {MaxDepth} levels");
                    }

                    current = parent;
                    break;
                case HyperVError error:
                    return new DiskChainBroken(paths, $"{current}: {error.Message}");
                default:
                    return new DiskChainBroken(paths, $"{current}: no result");
            }
        }
    }

    /// <summary>Drops cache entries for files not in <paramref name="paths"/>.</summary>
    public void Retain(IReadOnlySet<string> paths)
    {
        foreach (var key in _cache.Keys.Where(k => !paths.Contains(k)))
        {
            _cache.TryRemove(key, out _);
        }
    }

    private async Task<VirtualDiskInfoResult> InfoAsync(string path, CancellationToken cancellationToken)
    {
        DateTime? lastWrite = null;
        try
        {
            if (File.Exists(path))
            {
                lastWrite = File.GetLastWriteTimeUtc(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        if (lastWrite is { } stamp && _cache.TryGetValue(path, out var cached) && cached.LastWriteUtc == stamp)
        {
            return cached.Info;
        }

        var result = await hyperV.GetVirtualDiskInfoAsync(path, cancellationToken).ConfigureAwait(false);
        if (result.Value is VirtualDiskInfo info && lastWrite is { } written)
        {
            _cache[path] = (written, info);
        }

        return result;
    }

    /// <summary>ParentPath is normally absolute; a relative one is relative to the child's folder.</summary>
    private static string ResolveParent(string child, string parentPath)
    {
        if (VolumeFiles.NormalisePath(parentPath) is { } absolute)
        {
            return absolute;
        }

        var folder = Path.GetDirectoryName(child) ?? "";
        return VolumeFiles.NormalisePath(Path.Combine(folder, parentPath)) ?? parentPath;
    }
}
