using HyperVolume.Agent.Configuration;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Pools;

/// <summary>
/// A pool. <see cref="Name"/> is its folder name under the VHDX root (<c>_default</c> for the default pool). The limits
/// come from cluster.json (<c>Pools:Default</c> or the pool's override); an implicit pool has none.
/// </summary>
/// <param name="QuotaGB">Sum of virtual sizes allowed, GiB; null = unlimited.</param>
/// <param name="MaxVolumeGB">Largest virtual size of one volume, GiB; null = no cap.</param>
/// <param name="MaxVolumes">Most volumes in the pool; null = no limit.</param>
/// <param name="Suspended">Creating and growing volumes is refused.</param>
public sealed record PoolInfo(string Name, bool IsDefault, long? QuotaGB, long? MaxVolumeGB = null, int? MaxVolumes = null, bool Suspended = false)
{
    public static PoolInfo Default(long? quotaGB) => new(PoolNames.DefaultFolder, IsDefault: true, quotaGB);

    public static PoolInfo DefaultFrom(DefaultPoolOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new(PoolNames.DefaultFolder, IsDefault: true, options.QuotaGB, options.MaxVolumeGB, options.MaxVolumes, options.Suspended);
    }

    /// <summary>A configured pool from its override entry (<paramref name="name"/> already normalised).</summary>
    public static PoolInfo Override(string name, PoolOverrideOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new(name, IsDefault: false, options.QuotaGB, options.MaxVolumeGB, options.MaxVolumes, options.Suspended);
    }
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
