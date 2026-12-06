namespace HyperVolume.Agent.Shared;

/// <summary>A pool's shared (OCFS2) usage: the sum and count of <c>volume.json</c> sizes, heartbeat volume excluded.</summary>
public sealed record SharedUsageNow(long VirtualBytes, int VolumeCount);

/// <summary>A folder or <c>volume.json</c> couldn't be read: fails only shared creates and resizes (<c>notReady</c>).</summary>
public sealed record SharedUsageUnknown(string Reason);

public union SharedUsageResult(SharedUsageNow, SharedUsageUnknown);

/// <summary>
/// Shared usage for the pool limits (plan 07 D8): every <c>volume.json</c> under <c>_shared\&lt;pool&gt;</c> of kind
/// <c>ocfs2</c> (a <c>creating</c> one included: its size is already promised), read fresh. The heartbeat volume counts
/// against nothing. The existing <c>PoolCapacity</c> is untouched; shared creates and resizes add this to it.
/// </summary>
public static class SharedPoolUsage
{
    public static SharedUsageResult Measure(string root, string pool) =>
        MeasureAsync(root, pool, (path, key, _) => Task.FromResult(SharedFileStore.ReadRecord(path, key)), CancellationToken.None).GetAwaiter().GetResult();

    /// <summary><see cref="Measure"/> for async callers (a locked record's retries never block a thread).</summary>
    public static Task<SharedUsageResult> MeasureAsync(string root, string pool, CancellationToken cancellationToken = default) =>
        MeasureAsync(root, pool, SharedFileStore.ReadRecordAsync, cancellationToken);

    private static async Task<SharedUsageResult> MeasureAsync(string root, string pool, Func<string, SharedVolumeKey, CancellationToken, Task<SharedRecordRead>> read, CancellationToken cancellationToken)
    {
        // Never through a reparse point: _shared or the pool folder being one, or unlistable, is "unknown" (fail closed).
        if (SharedVolumeFiles.IsReparsePoint(SharedVolumeFiles.SharedRoot(root))
            || SharedVolumeFiles.SafeSubfolders(SharedVolumeFiles.PoolFolder(root, pool)) is not { } folders)
        {
            return new SharedUsageUnknown($"the shared volumes of pool {pool} can't be listed (or a folder is a reparse point)");
        }

        long bytes = 0;
        var count = 0;
        foreach (var folder in folders)
        {
            var name = Path.GetFileName(folder);
            if (name == SharedVolumeFiles.HeartbeatName || SharedVolumeFiles.ValidateName(name) is not null)
            {
                continue;
            }

            switch ((await read(Path.Combine(folder, SharedVolumeFiles.RecordFileName), new SharedVolumeKey(pool, name), cancellationToken).ConfigureAwait(false)).Value)
            {
                case SharedRecordFound found:
                    bytes += found.Record.SizeBytes;
                    count++;
                    break;
                case SharedRecordUnreadable unreadable:
                    return new SharedUsageUnknown($"shared volume {pool}/{name}: {unreadable.Reason}");
            }
        }

        return new SharedUsageNow(bytes, count);
    }
}
