using HyperVolume.Transport;
using Serilog;
using Serilog.Events;

namespace HyperVolume.Agent.Configuration;

/// <summary>The <c>Agent</c> section of agent.json (local bootstrap settings).</summary>
public sealed class AgentOptions
{
    public const string SectionName = "Agent";

    /// <summary>Folder (normally on a CSV) holding all VHDX files. Empty means not configured.</summary>
    public string VhdRoot { get; set; } = "";

    /// <summary>vsock port; the Hyper-V service ID is derived from it and must be registered.</summary>
    public int Port { get; set; } = HyperVSockets.DefaultPort;

    public int RootPollIntervalSeconds { get; set; } = 15;

    /// <summary>How often <c>&lt;VhdRoot&gt;\_config\cluster.json</c> is checked for changes.</summary>
    public int ClusterConfigPollSeconds { get; set; } = 30;

    public const int DefaultMaxConnectionsPerVm = 16;

    /// <summary>
    /// Open connections one VM may hold at once (1..<see cref="Sockets.ConnectionAdmission.MaxConcurrentConnections"/>,
    /// the host-wide limit), so one VM can't take every connection slot on the host; at most
    /// <see cref="Sockets.ConnectionAdmission.MaxUnauthorisedPerVm"/> of them without a recent authorised request.
    /// </summary>
    public int MaxConnectionsPerVm { get; set; } = DefaultMaxConnectionsPerVm;

    public string? VhdRootOrNull => string.IsNullOrWhiteSpace(VhdRoot) ? null : VhdRoot;
}

/// <summary>The <c>Logging</c> section of agent.json (local bootstrap settings).</summary>
public sealed class LoggingOptions
{
    public const string SectionName = "Logging";

    public string Directory { get; set; } = Path.Combine(SettingsPaths.DataDirectory, "logs");

    public LogEventLevel MinimumLevel { get; set; } = LogEventLevel.Information;

    public RollingInterval RollingInterval { get; set; } = RollingInterval.Day;

    public int FileSizeLimitMB { get; set; } = 50;

    public int RetainedFileCount { get; set; } = 14;
}

/// <summary>The <c>Leases</c> section of cluster.json.</summary>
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

/// <summary>The <c>Reconciler</c> section of cluster.json.</summary>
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

    /// <inheritdoc cref="PoolOverrideOptions.MaxVolumeGB"/>
    public long? MaxVolumeGB { get; set; }

    /// <inheritdoc cref="PoolOverrideOptions.MaxVolumes"/>
    public int? MaxVolumes { get; set; }

    /// <inheritdoc cref="PoolOverrideOptions.Suspended"/>
    public bool Suspended { get; set; }

    /// <inheritdoc cref="PoolOverrideOptions.Description"/>
    public string? Description { get; set; }
}

/// <summary>One entry of <c>Pools:Overrides</c>: a named pool with an optional quota and VM name patterns.</summary>
public sealed class PoolOverrideOptions
{
    /// <summary>Pool name as written by the admin; normalised (see <c>PoolNames.Normalise</c>) at load.</summary>
    public string? Name { get; set; }

    public long? QuotaGB { get; set; }

    /// <summary>Largest virtual size in GiB one volume may have (create, and resize's new size); null means no cap.</summary>
    public long? MaxVolumeGB { get; set; }

    /// <summary>Most volumes the pool may hold (checked on create); null means no limit.</summary>
    public int? MaxVolumes { get; set; }

    /// <summary>
    /// True: creating and growing volumes is refused (<c>poolSuspended</c>); attach, detach, delete, get and list still
    /// work. For draining a pool or maintenance.
    /// </summary>
    public bool Suspended { get; set; }

    /// <summary>Free text for administrators, shown by <c>pool list</c> only (never sent to a VM).</summary>
    public string? Description { get; set; }

    /// <summary>VMs whose name matches one of these (and that have no pool tag) belong to this pool.</summary>
    public List<string>? VmNamePatterns { get; set; }
}

/// <summary>The <c>Pools</c> section of cluster.json.</summary>
public sealed class PoolsOptions
{
    public const string SectionName = "Pools";

    public DefaultPoolOptions Default { get; set; } = new();

    /// <summary>A valid tag naming a pool without an override is accepted (with no quota). False: only overrides and the default pool.</summary>
    public bool AllowImplicit { get; set; } = true;

    public List<PoolOverrideOptions>? Overrides { get; set; }

    public IReadOnlyList<PoolOverrideOptions> EffectiveOverrides => Overrides ?? [];
}

/// <summary>The <c>Capacity</c> section of cluster.json.</summary>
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

/// <summary>
/// Local bootstrap settings from <c>%ProgramData%\HyperVolume\agent.json</c>: what the agent needs before the CSV is
/// reachable. Changing them needs a service restart.
/// </summary>
public sealed record AgentSettings(AgentOptions Agent, LoggingOptions Logging)
{
    public static AgentSettings Defaults() => new(new AgentOptions(), new LoggingOptions());
}

/// <summary>
/// Shared cluster settings from <c>&lt;VhdRoot&gt;\_config\cluster.json</c>: everything that must match on every host
/// of the cluster. Applied live (see <c>ClusterConfigManager</c>).
/// </summary>
public sealed record ClusterSettings(int SchemaVersion, LeasesOptions Leases, ReconcilerOptions Reconciler, PoolsOptions Pools, CapacityOptions Capacity)
{
    /// <summary>The newest <c>schemaVersion</c> this agent understands.</summary>
    public const int CurrentSchemaVersion = 1;

    public const string SchemaVersionKey = "schemaVersion";

    /// <summary>The top-level sections of cluster.json (also the cluster-scoped sections an old agent.json may still contain).</summary>
    public static readonly IReadOnlyList<string> SectionNames =
        [PoolsOptions.SectionName, LeasesOptions.SectionName, ReconcilerOptions.SectionName, CapacityOptions.SectionName];

    public static ClusterSettings Defaults() =>
        new(CurrentSchemaVersion, new LeasesOptions(), new ReconcilerOptions(), new PoolsOptions(), new CapacityOptions());
}