using HyperVolume.Agent.Reconciliation;

namespace HyperVolume.Agent.Pools;

/// <summary>The allocation fits. <see cref="RemainingBytes"/> is what's left afterwards, or null for an unlimited pool.</summary>
public sealed record AllocationAllowed(long? RemainingBytes);

public sealed record QuotaExceeded(long QuotaBytes, long UsedBytes, long RequestedBytes)
{
    /// <summary>What's left of the quota before this request (never negative).</summary>
    public long RemainingBytes => Math.Max(0, QuotaBytes - UsedBytes);
}

/// <summary>The pool has a quota but its usage isn't fully known (no inventory yet, or a disk's size couldn't be read).</summary>
public sealed record QuotaUsageUnknown(string Reason);

public union QuotaCheckResult(AllocationAllowed, QuotaExceeded, QuotaUsageUnknown);

/// <summary>
/// Pool quotas count virtual (maximum) disk size, in GiB. <see cref="CanAllocate"/> checks against the last inventory;
/// create/resize requests enforce quotas against live usage in <see cref="Handlers.VolumeRequestHandler"/>.
/// </summary>
public sealed class PoolQuota(IVolumeInventory inventory)
{
    public const long BytesPerGB = 1024L * 1024L * 1024L;

    public QuotaCheckResult CanAllocate(PoolInfo pool, long sizeBytes)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentOutOfRangeException.ThrowIfNegative(sizeBytes);
        if (pool.QuotaGB is not { } quotaGB)
        {
            return new AllocationAllowed(null);
        }

        if (inventory.Current is not { } snapshot)
        {
            return new QuotaUsageUnknown("the agent has not finished its first inventory");
        }

        var usage = snapshot.Pools.TryGetValue(pool.Name, out var found) ? found : PoolUsage.Empty(pool.Name);
        if (usage.UnknownVirtualSizes > 0)
        {
            return new QuotaUsageUnknown($"the virtual size of {usage.UnknownVirtualSizes} disk(s) in pool '{pool.Name}' could not be read");
        }

        return Check(quotaGB * BytesPerGB, usage.VirtualBytes, sizeBytes);
    }

    public static QuotaCheckResult Check(long quotaBytes, long usedBytes, long requestedBytes)
    {
        var remaining = quotaBytes - usedBytes - requestedBytes;
        return remaining >= 0
            ? new AllocationAllowed(remaining)
            : new QuotaExceeded(quotaBytes, usedBytes, requestedBytes);
    }
}
