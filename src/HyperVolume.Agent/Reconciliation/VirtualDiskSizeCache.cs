using System.Collections.Concurrent;
using HyperVolume.Agent.HyperV;

namespace HyperVolume.Agent.Reconciliation;

/// <summary>
/// Virtual disk sizes keyed by file path + last-write time, so Hyper-V is only asked again after a file changes.
/// Thread-safe: the reconciler and the request handlers each use their own instance.
/// A read that fails with a Hyper-V error (not a timeout) is retried once after <see cref="RetryDelay"/>: on a real
/// host (2026-12-04) <c>GetVirtualHardDiskSettingData</c> returned 32768 (Failed) now and then for a dynamic VHDX a
/// running VM was writing to, and read fine a moment later. A timeout isn't retried (the guard already waited); a
/// failure that persists is still reported, never replaced by an older size (usage must be exact for quotas). Only the
/// first failure of a file version (path + last-write time) is retried: a file that keeps failing unchanged (a corrupt
/// VHDX) costs no extra wait on every later read, which matters under the cross-host <c>_quota.lock</c>.
/// </summary>
public sealed class VirtualDiskSizeCache(IHyperVHost hyperV, TimeProvider? timeProvider = null)
{
    /// <summary>The pause before the one retry of a failed size read.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);

    private readonly ConcurrentDictionary<string, (DateTime LastWriteUtc, long Size)> _sizes = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, DateTime> _failedVersions = new(StringComparer.OrdinalIgnoreCase);

    public async Task<VirtualDiskSizeResult> GetAsync(string path, DateTime lastWriteUtc, CancellationToken cancellationToken)
    {
        if (_sizes.TryGetValue(path, out var cached) && cached.LastWriteUtc == lastWriteUtc)
        {
            return new VirtualDiskSize(cached.Size);
        }

        var result = await hyperV.GetVirtualDiskSizeAsync(path, cancellationToken).ConfigureAwait(false);
        if (result.Value is HyperVError { TimedOut: false }
            && !(_failedVersions.TryGetValue(path, out var failedAt) && failedAt == lastWriteUtc))
        {
            await Task.Delay(RetryDelay, _time, cancellationToken).ConfigureAwait(false);
            result = await hyperV.GetVirtualDiskSizeAsync(path, cancellationToken).ConfigureAwait(false);
        }

        if (result.Value is VirtualDiskSize size)
        {
            _sizes[path] = (lastWriteUtc, size.VirtualSizeBytes);
            _failedVersions.TryRemove(path, out _);
        }
        else if (result.Value is HyperVError { TimedOut: false })
        {
            _failedVersions[path] = lastWriteUtc;
        }

        return result;
    }

    /// <summary>Forgets files that no longer exist.</summary>
    public void Retain(IReadOnlySet<string> paths)
    {
        foreach (var path in _sizes.Keys.Where(p => !paths.Contains(p)).ToList())
        {
            _sizes.TryRemove(path, out _);
        }

        foreach (var path in _failedVersions.Keys.Where(p => !paths.Contains(p)).ToList())
        {
            _failedVersions.TryRemove(path, out _);
        }
    }
}
