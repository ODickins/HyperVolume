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
    public static SharedUsageResult Measure(string root, string pool)
    {
        IEnumerable<string> folders;
        try
        {
            folders = [.. Directory.EnumerateDirectories(SharedVolumeFiles.PoolFolder(root, pool))];
        }
        catch (DirectoryNotFoundException)
        {
            return new SharedUsageNow(0, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SharedUsageUnknown($"the shared volumes of pool {pool} can't be listed: {ex.Message}");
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

            switch (SharedFileStore.ReadRecord(Path.Combine(folder, SharedVolumeFiles.RecordFileName), new SharedVolumeKey(pool, name)).Value)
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
