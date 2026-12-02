using HyperVolume.Protocol;

namespace HyperVolume.Agent.Pools;

/// <summary>A pool. <see cref="Name"/> is its folder name under the VHDX root (<c>_default</c> for the default pool).</summary>
public sealed record PoolInfo(string Name, bool IsDefault, long? QuotaGB)
{
    public static PoolInfo Default(long? quotaGB) => new(PoolNames.DefaultFolder, IsDefault: true, quotaGB);
}

public enum PoolSource
{
    /// <summary><c>hypervolume:pool=&lt;name&gt;</c> in the VM's Notes.</summary>
    Tag,

    /// <summary>The VM name matched an override's <c>VmNamePatterns</c>.</summary>
    Pattern,

    /// <summary>No tag and no pattern: the default pool.</summary>
    Default,
}

public sealed record PoolAssigned(PoolInfo Pool, PoolSource Source);

public sealed record PoolRefused(PoolRefusalReason Reason, string Message);

/// <summary>Which pool a VM belongs to, or why it has none. A refused VM is denied every operation.</summary>
public union PoolAssignment(PoolAssigned, PoolRefused);
