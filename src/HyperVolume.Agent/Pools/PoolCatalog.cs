using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Protocol;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Pools;

/// <summary>
/// The configured pools, and the rule that puts a VM in exactly one of them. Priority:
/// global VM name allow-list, then a Notes tag, then the first override whose patterns match, then the default pool.
/// An invalid or conflicting tag refuses the VM rather than falling through, so a typo never lands a VM in another pool.
/// Reads <c>Pools</c> and <c>Reconciler</c> live: a cluster.json change applies from the next call (the reconciler
/// reassigns every VM each cycle; a VM that changes pool keeps its disks, see the cross-pool rules).
/// </summary>
public sealed class PoolCatalog(IOptionsMonitor<PoolsOptions> poolsOptions, IOptionsMonitor<ReconcilerOptions> reconcilerOptions)
{
    private sealed record Override(PoolInfo Pool, VmNamePatterns Patterns);

    /// <summary>One consistent view of the settings, rebuilt when either options object changes.</summary>
    private sealed class Snapshot
    {
        public Snapshot(PoolsOptions options, ReconcilerOptions reconciler)
        {
            Options = options;
            Reconciler = reconciler;
            AllowedVms = new VmNamePatterns(reconciler.EffectiveAllowedVmNamePatterns);

            // Settings are validated before they are applied; skip anything invalid defensively.
            foreach (var entry in options.EffectiveOverrides)
            {
                if (PoolNames.Normalise(entry?.Name).Value is ValidPoolName valid && Overrides.All(o => o.Pool.Name != valid.Name))
                {
                    Overrides.Add(new Override(new PoolInfo(valid.Name, IsDefault: false, entry!.QuotaGB), new VmNamePatterns(entry.VmNamePatterns ?? [])));
                }
            }
        }

        public PoolsOptions Options { get; }

        public ReconcilerOptions Reconciler { get; }

        public VmNamePatterns AllowedVms { get; }

        public List<Override> Overrides { get; } = [];
    }

    private volatile Snapshot? _snapshot;

    private Snapshot Current
    {
        get
        {
            var options = poolsOptions.CurrentValue;
            var reconciler = reconcilerOptions.CurrentValue;
            var snapshot = _snapshot;
            if (snapshot is null || !ReferenceEquals(snapshot.Options, options) || !ReferenceEquals(snapshot.Reconciler, reconciler))
            {
                _snapshot = snapshot = new Snapshot(options, reconciler);
            }

            return snapshot;
        }
    }

    public bool DefaultEnabled => Current.Options.Default.Enabled;

    public bool AllowImplicit => Current.Options.AllowImplicit;

    /// <summary>The default pool (if enabled) and every override.</summary>
    public IEnumerable<PoolInfo> ConfiguredPools
    {
        get
        {
            var s = Current;
            return (s.Options.Default.Enabled ? [PoolInfo.Default(s.Options.Default.QuotaGB)] : Array.Empty<PoolInfo>()).Concat(s.Overrides.Select(o => o.Pool));
        }
    }

    /// <summary>Quota and default flag for a pool folder found on disk; implicit pools have no quota.</summary>
    public PoolInfo Describe(string poolFolder)
    {
        var s = Current;
        return poolFolder == PoolNames.DefaultFolder
            ? PoolInfo.Default(s.Options.Default.QuotaGB)
            : s.Overrides.FirstOrDefault(o => o.Pool.Name == poolFolder)?.Pool ?? new PoolInfo(poolFolder, IsDefault: false, QuotaGB: null);
    }

    /// <summary>Longest pool folder name that can occur, for the path-length check.</summary>
    public int LongestPoolFolderLength
    {
        get
        {
            var s = Current;
            return s.Options.AllowImplicit
                ? PoolNames.MaxLength
                : Math.Max(PoolNames.DefaultFolder.Length, s.Overrides.Select(o => o.Pool.Name.Length).DefaultIfEmpty(0).Max());
        }
    }

    public PoolAssignment Assign(string vmName, string? notes)
    {
        var s = Current;
        if (!s.AllowedVms.IsAllowed(vmName))
        {
            return new PoolRefused(PoolRefusalReason.VmNotAllowed,
                $"VM '{vmName}' doesn't match Reconciler:AllowedVmNamePatterns ({string.Join(", ", s.Reconciler.EffectiveAllowedVmNamePatterns)}).");
        }

        var tags = PoolTags.Find(notes);
        if (tags.Count > 0)
        {
            return AssignFromTags(s, tags);
        }

        if (s.Overrides.FirstOrDefault(o => o.Patterns.IsAllowed(vmName)) is { } matched)
        {
            return new PoolAssigned(matched.Pool, PoolSource.Pattern);
        }

        if (s.Options.Default.Enabled)
        {
            return new PoolAssigned(PoolInfo.Default(s.Options.Default.QuotaGB), PoolSource.Default);
        }

        return new PoolRefused(PoolRefusalReason.NoPool,
            $"VM '{vmName}' has no '{PoolTags.Key}<name>' tag in its Notes, matches no Pools:Overrides pattern, and the default pool is disabled.");
    }

    private static PoolAssignment AssignFromTags(Snapshot s, IReadOnlyList<string> tags)
    {
        var results = tags.Select(tag => (Tag: tag, Result: PoolNames.Normalise(tag))).ToList();
        var distinct = results
            .Select(r => r.Result.Value is ValidPoolName valid ? valid.Name : "\0" + r.Tag.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Count();
        if (distinct > 1)
        {
            return new PoolRefused(PoolRefusalReason.ConflictingTags,
                $"The VM's Notes contain {tags.Count} pool tags with different values ({string.Join(", ", tags.Select(t => $"'{t}'"))}); keep exactly one.");
        }

        var (tag, result) = results[0];
        if (result.Value is not ValidPoolName name)
        {
            var reason = result.Value is InvalidPoolName invalid ? invalid.Reason : "unknown";
            return new PoolRefused(PoolRefusalReason.InvalidPoolName, $"The VM's pool tag '{PoolTags.Key}{tag}' is not a valid pool name: {reason}.");
        }

        if (s.Overrides.FirstOrDefault(o => o.Pool.Name == name.Name) is { } configured)
        {
            return new PoolAssigned(configured.Pool, PoolSource.Tag);
        }

        return s.Options.AllowImplicit
            ? new PoolAssigned(new PoolInfo(name.Name, IsDefault: false, QuotaGB: null), PoolSource.Tag)
            : new PoolRefused(PoolRefusalReason.PoolNotAllowed,
                $"The VM's pool tag names pool '{name.Name}', which is not in Pools:Overrides, and Pools:AllowImplicit is false.");
    }
}
