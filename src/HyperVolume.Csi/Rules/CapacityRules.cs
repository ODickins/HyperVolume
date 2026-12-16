using Csi.V1;

namespace HyperVolume.Csi.Rules;

/// <summary>What GetCapacity answers: <c>available_capacity</c> and <c>maximum_volume_size</c>, in bytes.</summary>
public sealed record CapacityAnswer(long AvailableBytes, long MaximumVolumeBytes)
{
    /// <summary>A segment or capability this node can't provision for: nothing available, nothing creatable.</summary>
    public static CapacityAnswer None { get; } = new(0, 0);
}

/// <summary>The request is for this node's storage: ask the agent.</summary>
public sealed record CapacityForThisNode;

/// <summary>The request names another segment, or a capability this driver can't provide: answer <see cref="CapacityAnswer.None"/>.</summary>
public sealed record CapacityElsewhere(string Reason);

public union CapacityScope(CapacityForThisNode, CapacityElsewhere);

/// <summary>
/// Design §5, GetCapacity (Stage 13, capacity tracking). external-provisioner (<c>--enable-capacity</c>,
/// <c>--node-deployment</c>) asks each node's driver for its own topology segment (the one NodeGetInfo reported) per
/// StorageClass, with the class's raw parameters and no capabilities, and publishes the answer as a
/// <c>CSIStorageCapacity</c> object the scheduler reads.
/// <list type="bullet">
/// <item><c>available_capacity</c> = the agent's <c>allocatableBytes</c> (the pool's quota left, if any, and the CSV's
/// space beyond the reserve).</item>
/// <item><c>maximum_volume_size</c> = 0 when nothing is allocatable; else the quota left when the pool has one, else
/// 64 TiB; never above 64 TiB. The scheduler compares a claim with <c>maximumVolumeSize</c> when it is set, not with the
/// capacity: VHDXs are dynamic and the agent allows overcommit while any space beyond the reserve is left, so a claim
/// larger than the free space must still schedule, and only an exhausted pool or CSV (or a claim over the quota left)
/// must not.</item>
/// </list>
/// Parameters are ignored (capacity doesn't depend on them; CreateVolume refuses unknown ones with a clear error,
/// whereas refusing here would only leave the class without capacity, its pods unschedulable with no reason given).
/// </summary>
public static class CapacityRules
{
    public static CapacityScope Scope(Topology? accessibleTopology, IReadOnlyCollection<VolumeCapability>? capabilities, string storageId)
    {
        if (accessibleTopology is { Segments.Count: > 0 } topology)
        {
            if (!topology.Segments.TryGetValue(CreateVolumeRules.TopologyKey, out var segment))
            {
                return new CapacityElsewhere($"the topology has no {CreateVolumeRules.TopologyKey} key");
            }

            if (!string.Equals(segment, storageId, StringComparison.OrdinalIgnoreCase))
            {
                return new CapacityElsewhere($"the topology names storage {segment}, not this node's {storageId}");
            }
        }

        if (capabilities is { Count: > 0 } && CapabilityRules.CheckAll(capabilities).Value is UnsupportedCapability unsupported)
        {
            return new CapacityElsewhere($"unsupported capability: {unsupported.Reason}");
        }

        return new CapacityForThisNode();
    }

    public static CapacityAnswer Answer(long allocatableBytes, long? quotaBytes, long usedVirtualBytes)
    {
        var available = Math.Max(0, allocatableBytes);
        if (available == 0)
        {
            return CapacityAnswer.None;
        }

        var maximum = quotaBytes is { } quota ? Math.Max(0, quota - usedVirtualBytes) : Sizes.AgentMaximumBytes;
        return new CapacityAnswer(available, Math.Min(maximum, Sizes.AgentMaximumBytes));
    }
}
