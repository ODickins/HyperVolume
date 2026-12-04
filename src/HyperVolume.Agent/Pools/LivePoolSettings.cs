using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;

namespace HyperVolume.Agent.Pools;

/// <summary>
/// The settings no longer give the caller the pool it was assigned: assigned by a name pattern to an override that is
/// gone, to the default pool now disabled, or by a tag to an unconfigured pool while <c>Pools:AllowImplicit</c> is off.
/// The reconciler reassigns the VM at its next cycle; until then create and resize answer <c>notReady</c>.
/// </summary>
public sealed record PoolNoLongerAvailable(string Reason);

public union LivePoolResult(PoolInfo, PoolNoLongerAvailable);

/// <summary>
/// A pool's limits as the cluster settings say right now, for create and resize. Called while the pool's cross-host
/// <see cref="PoolQuotaLock"/> is held: <c>pool</c> commands write every limit change under that same lock, so a
/// changed quota, cap, count or suspension applies to the very next create or resize on every host, with no
/// <c>ClusterConfigPollSeconds</c> window in which another host still uses the old value.
/// <para>
/// The caller's assignment comes from the inventory, which is up to <c>Reconciler:IntervalSeconds</c> old. So whichever
/// settings are used (the file just read, or the applied ones once this host's poll has applied it) are checked against
/// the assignment's <see cref="PoolSource"/> (<see cref="Evaluate"/>): a pool the settings no longer give the caller is
/// <see cref="PoolNoLongerAvailable"/>, never an unlimited implicit pool.
/// </para>
/// <para>
/// Cheap: one small file read. If its hash is the applied one, the applied settings (<see cref="PoolCatalog.Options"/>)
/// answer; otherwise the file is validated in full with the agent's own rules
/// (<see cref="ClusterSettingsLoader.FromJson"/>) and only its <c>Pools</c> section is used, for this one decision. It
/// is never applied here: the poll still applies it, logs it and keeps the last-known-good copy. A read or validation
/// failure, or anything unexpected, falls back to the applied settings and never fails the request (the poll reports
/// invalid content).
/// </para>
/// </summary>
public sealed class LivePoolSettings(PoolCatalog catalog, IClusterConfigState clusterConfig, ILogger<LivePoolSettings> logger)
{
    /// <summary>Reads the shared file. Tests replace it to inject failures.</summary>
    internal Func<string, byte[]> ReadFile { get; init; } = ReadShared;

    /// <param name="root">The VHDX root (the pool folder's parent).</param>
    /// <param name="poolFolder">The caller's pool folder (its assignment from the inventory).</param>
    /// <param name="source">How that assignment was made.</param>
    public LivePoolResult Describe(string root, string poolFolder, PoolSource source)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(poolFolder);
        var path = ClusterConfigManager.SharedPath(root);
        PoolsOptions options;
        var fresh = false;
        try
        {
            options = Read(path, poolFolder, out fresh) ?? catalog.Options;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Defensive: a new file must never turn every create and resize into internalError.
            logger.LogWarning(ex, "Unexpected error re-reading {Path} for pool {Pool}'s limits; using the applied settings", path, poolFolder);
            options = catalog.Options;
        }

        var result = Evaluate(options, poolFolder, source);
        if (result.Value is PoolNoLongerAvailable gone)
        {
            logger.LogDebug("{Settings} no longer give this VM pool {Pool} ({Reason}); create/resize answered notReady until the next reconcile",
                fresh ? $"{path} (changed, not yet applied)" : "The applied cluster settings", poolFolder, gone.Reason);
        }

        return result;
    }

    /// <summary>
    /// The caller's pool under <paramref name="options"/>, given how it was assigned: configured (the default pool
    /// while enabled, or an override) → its limits; otherwise a tag-assigned VM gets an implicit pool while
    /// <c>AllowImplicit</c>, and everything else is <see cref="PoolNoLongerAvailable"/>.
    /// </summary>
    public static LivePoolResult Evaluate(PoolsOptions options, string poolFolder, PoolSource source)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (PoolCatalog.DescribeConfigured(options, poolFolder) is { } configured)
        {
            return configured;
        }

        return source switch
        {
            PoolSource.Tag when options.AllowImplicit => new PoolInfo(poolFolder, IsDefault: false, QuotaGB: null),
            PoolSource.Tag => new PoolNoLongerAvailable($"pool '{poolFolder}' isn't configured and Pools:AllowImplicit is false"),
            _ when poolFolder == PoolNames.DefaultFolder => new PoolNoLongerAvailable("the default pool is disabled (Pools:Default:Enabled is false)"),
            _ => new PoolNoLongerAvailable($"pool '{poolFolder}' is no longer in Pools:Overrides"),
        };
    }

    /// <summary>The changed file's <c>Pools</c>, or null to use the applied settings (same hash, unreadable, invalid).</summary>
    private PoolsOptions? Read(string path, string poolFolder, out bool fresh)
    {
        fresh = false;
        byte[] content;
        try
        {
            content = ReadFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("Could not re-read {Path} for pool {Pool}'s limits ({Error}); using the applied settings", path, poolFolder, ex.Message);
            return null;
        }

        if (ClusterSettingsLoader.HashOf(content) == clusterConfig.Current.Hash)
        {
            return null;
        }

        switch (ClusterSettingsLoader.FromJson(path, content).Value)
        {
            case ClusterSettingsLoaded loaded:
                fresh = true;
                logger.LogDebug("{Path} changed since it was applied; using its Pools section for pool {Pool}", path, poolFolder);
                return loaded.Settings.Pools;
            case ClusterSettingsInvalid invalid:
                logger.LogDebug("{Path} changed since it was applied but is invalid ({Errors}); using the applied settings for pool {Pool}",
                    path, string.Join(" ", invalid.Errors), poolFolder);
                return null;
            default:
                return null;
        }
    }

    /// <summary>Shares read, write and delete, so <c>pool</c> commands can replace the file while it is being read.</summary>
    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
