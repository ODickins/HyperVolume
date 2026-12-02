using HyperVolume.Agent.HyperV;

namespace HyperVolume.Agent.Reconciliation;

/// <summary>
/// Virtual disk sizes keyed by file path + last-write time, so Hyper-V is only asked again after a file changes.
/// Used only from inside a reconcile cycle (one at a time), so it needs no locking.
/// </summary>
internal sealed class VirtualDiskSizeCache(IHyperVHost hyperV)
{
    private readonly Dictionary<string, (DateTime LastWriteUtc, long Size)> _sizes = new(StringComparer.OrdinalIgnoreCase);

    public async Task<VirtualDiskSizeResult> GetAsync(string path, DateTime lastWriteUtc, CancellationToken cancellationToken)
    {
        if (_sizes.TryGetValue(path, out var cached) && cached.LastWriteUtc == lastWriteUtc)
        {
            return new VirtualDiskSize(cached.Size);
        }

        var result = await hyperV.GetVirtualDiskSizeAsync(path, cancellationToken).ConfigureAwait(false);
        if (result.Value is VirtualDiskSize size)
        {
            _sizes[path] = (lastWriteUtc, size.VirtualSizeBytes);
        }

        return result;
    }

    /// <summary>Forgets files that no longer exist.</summary>
    public void Retain(IReadOnlySet<string> paths)
    {
        foreach (var path in _sizes.Keys.Where(p => !paths.Contains(p)).ToList())
        {
            _sizes.Remove(path);
        }
    }
}
