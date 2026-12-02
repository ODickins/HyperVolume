using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Protocol;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Pools;

/// <summary>
/// The configured pools, and the rule that puts a VM in exactly one of them. Priority:
/// global VM name allow-list, then a Notes tag, then the first override whose patterns match, then the default pool.
/// An invalid or conflicting tag refuses the VM rather than falling through, so a typo never lands a VM in another pool.
/// </summary>
public sealed class PoolCatalog
{
    private sealed record Override(PoolInfo Pool, VmNamePatterns Patterns);

    private readonly ReconcilerOptions _reconciler;
    private readonly PoolsOptions _options;
    private readonly VmNamePatterns _allowedVms;
    private readonly List<Override> _overrides = [];

    public PoolCatalog(IOptions<PoolsOptions> options, ReconcilerOptions reconciler)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(reconciler);
        _options = options.Value;
        _reconciler = reconciler;
        _allowedVms = new VmNamePatterns(reconciler.EffectiveAllowedVmNamePatterns);

        // Settings are validated before this runs (load + ValidateOnStart); skip anything invalid defensively.
        foreach (var entry in _options.EffectiveOverrides)
        {
            if (PoolNames.Normalise(entry?.Name).Value is ValidPoolName valid && _overrides.All(o => o.Pool.Name != valid.Name))
            {
                _overrides.Add(new Override(new PoolInfo(valid.Name, IsDefault: false, entry!.QuotaGB), new VmNamePatterns(entry.VmNamePatterns ?? [])));
            }
        }
    }

    public bool DefaultEnabled => _options.Default.Enabled;

    public bool AllowImplicit => _options.AllowImplicit;

    /// <summary>The default pool (if enabled) and every override.</summary>
    public IEnumerable<PoolInfo> ConfiguredPools =>
        (DefaultEnabled ? [PoolInfo.Default(_options.Default.QuotaGB)] : Array.Empty<PoolInfo>()).Concat(_overrides.Select(o => o.Pool));

    /// <summary>Quota and default flag for a pool folder found on disk; implicit pools have no quota.</summary>
    public PoolInfo Describe(string poolFolder) =>
        poolFolder == PoolNames.DefaultFolder
            ? PoolInfo.Default(_options.Default.QuotaGB)
            : _overrides.FirstOrDefault(o => o.Pool.Name == poolFolder)?.Pool ?? new PoolInfo(poolFolder, IsDefault: false, QuotaGB: null);

    /// <summary>Longest pool folder name that can occur, for the path-length check.</summary>
    public int LongestPoolFolderLength =>
        _options.AllowImplicit
            ? PoolNames.MaxLength
            : Math.Max(PoolNames.DefaultFolder.Length, _overrides.Select(o => o.Pool.Name.Length).DefaultIfEmpty(0).Max());

    public PoolAssignment Assign(string vmName, string? notes)
    {
        if (!_allowedVms.IsAllowed(vmName))
        {
            return new PoolRefused(PoolRefusalReason.VmNotAllowed,
                $"VM '{vmName}' doesn't match Reconciler:AllowedVmNamePatterns ({string.Join(", ", _reconciler.EffectiveAllowedVmNamePatterns)}).");
        }

        var tags = PoolTags.Find(notes);
        if (tags.Count > 0)
        {
            return AssignFromTags(tags);
        }

        if (_overrides.FirstOrDefault(o => o.Patterns.IsAllowed(vmName)) is { } matched)
        {
            return new PoolAssigned(matched.Pool, PoolSource.Pattern);
        }

        if (_options.Default.Enabled)
        {
            return new PoolAssigned(PoolInfo.Default(_options.Default.QuotaGB), PoolSource.Default);
        }

        return new PoolRefused(PoolRefusalReason.NoPool,
            $"VM '{vmName}' has no '{PoolTags.Key}<name>' tag in its Notes, matches no Pools:Overrides pattern, and the default pool is disabled.");
    }

    private PoolAssignment AssignFromTags(IReadOnlyList<string> tags)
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

        if (_overrides.FirstOrDefault(o => o.Pool.Name == name.Name) is { } configured)
        {
            return new PoolAssigned(configured.Pool, PoolSource.Tag);
        }

        return _options.AllowImplicit
            ? new PoolAssigned(new PoolInfo(name.Name, IsDefault: false, QuotaGB: null), PoolSource.Tag)
            : new PoolRefused(PoolRefusalReason.PoolNotAllowed,
                $"The VM's pool tag names pool '{name.Name}', which is not in Pools:Overrides, and Pools:AllowImplicit is false.");
    }
}
