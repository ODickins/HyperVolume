using HyperVolume.Transport;
using Serilog;
using Serilog.Events;

namespace HyperVolume.Agent.Configuration;

/// <summary>The <c>Agent</c> section of agent.json.</summary>
public sealed class AgentOptions
{
    public const string SectionName = "Agent";

    /// <summary>Folder (normally on a CSV) holding all VHDX files. Empty means not configured.</summary>
    public string VhdRoot { get; set; } = "";

    /// <summary>vsock port; the Hyper-V service ID is derived from it and must be registered.</summary>
    public int Port { get; set; } = HyperVSockets.DefaultPort;

    public int RootPollIntervalSeconds { get; set; } = 15;

    public string? VhdRootOrNull => string.IsNullOrWhiteSpace(VhdRoot) ? null : VhdRoot;
}

/// <summary>The <c>Logging</c> section of agent.json.</summary>
public sealed class LoggingOptions
{
    public const string SectionName = "Logging";

    public string Directory { get; set; } = Path.Combine(SettingsPaths.DataDirectory, "logs");

    public LogEventLevel MinimumLevel { get; set; } = LogEventLevel.Information;

    public RollingInterval RollingInterval { get; set; } = RollingInterval.Day;

    public int FileSizeLimitMB { get; set; } = 50;

    public int RetainedFileCount { get; set; } = 14;
}

/// <summary>The <c>Leases</c> section of agent.json.</summary>
public sealed class LeasesOptions
{
    public const string SectionName = "Leases";

    /// <summary>How long a lease stays valid without renewal.</summary>
    public int TtlSeconds { get; set; } = 120;

    /// <summary>Minimum age of a lease before it is renewed. At most a third of <see cref="TtlSeconds"/>.</summary>
    public int RenewIntervalSeconds { get; set; } = 30;

    public TimeSpan Ttl => TimeSpan.FromSeconds(TtlSeconds);

    public TimeSpan RenewInterval => TimeSpan.FromSeconds(RenewIntervalSeconds);
}

/// <summary>The <c>Reconciler</c> section of agent.json.</summary>
public sealed class ReconcilerOptions
{
    public const string SectionName = "Reconciler";

    public static readonly IReadOnlyList<string> DefaultAllowedVmNamePatterns = ["*"];

    public int IntervalSeconds { get; set; } = 10;

    /// <summary>
    /// Wildcard patterns (<c>*</c>, <c>?</c>, case-insensitive) for VM names the agent may modify.
    /// Null (section or key absent) means the default <c>["*"]</c>; an empty list allows no VM.
    /// </summary>
    /// <remarks>Null by default because the configuration binder appends to, rather than replaces, a pre-filled list.</remarks>
    public List<string>? AllowedVmNamePatterns { get; set; }

    public IReadOnlyList<string> EffectiveAllowedVmNamePatterns => AllowedVmNamePatterns ?? DefaultAllowedVmNamePatterns;
}

/// <summary>The <c>Pools:Default</c> section: the pool for VMs with no other assignment (folder <c>_default</c>).</summary>
public sealed class DefaultPoolOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Quota in GiB of virtual (maximum) disk size; null means unlimited.</summary>
    public long? QuotaGB { get; set; }
}

/// <summary>One entry of <c>Pools:Overrides</c>: a named pool with an optional quota and VM name patterns.</summary>
public sealed class PoolOverrideOptions
{
    /// <summary>Pool name as written by the admin; normalised (see <c>PoolNames.Normalise</c>) at load.</summary>
    public string? Name { get; set; }

    public long? QuotaGB { get; set; }

    /// <summary>VMs whose name matches one of these (and that have no pool tag) belong to this pool.</summary>
    public List<string>? VmNamePatterns { get; set; }
}

/// <summary>The <c>Pools</c> section of agent.json.</summary>
public sealed class PoolsOptions
{
    public const string SectionName = "Pools";

    public DefaultPoolOptions Default { get; set; } = new();

    /// <summary>A valid tag naming a pool without an override is accepted (with no quota). False: only overrides and the default pool.</summary>
    public bool AllowImplicit { get; set; } = true;

    public List<PoolOverrideOptions>? Overrides { get; set; }

    public IReadOnlyList<PoolOverrideOptions> EffectiveOverrides => Overrides ?? [];
}

/// <summary>The <c>Capacity</c> section of agent.json.</summary>
public sealed class CapacityOptions
{
    public const string SectionName = "Capacity";

    public const int MaxReservePercent = 50;

    /// <summary>
    /// Share of the VHDX root's volume (the CSV) that HyperVolume never allocates into, so it can never fill the volume
    /// the VMs' own disks live on. Whole percent, 0..<see cref="MaxReservePercent"/>.
    /// </summary>
    public int ReservePercent { get; set; } = 10;
}

/// <summary>Everything loaded from agent.json.</summary>
public sealed record AgentSettings(AgentOptions Agent, LoggingOptions Logging, LeasesOptions Leases, ReconcilerOptions Reconciler, PoolsOptions Pools, CapacityOptions Capacity)
{
    public static AgentSettings Defaults() => new(new AgentOptions(), new LoggingOptions(), new LeasesOptions(), new ReconcilerOptions(), new PoolsOptions(), new CapacityOptions());
}
