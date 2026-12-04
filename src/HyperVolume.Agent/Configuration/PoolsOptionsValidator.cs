using HyperVolume.Agent.Pools;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Configuration;

/// <summary>
/// Validates the <c>Pools</c> section. Used by <see cref="SettingsValidator"/> at load (agent and <c>configure</c>)
/// and registered as <see cref="IValidateOptions{TOptions}"/> with ValidateOnStart, so an invalid pool
/// configuration stops the agent before any background service starts. Every problem is reported together.
/// </summary>
public sealed class PoolsOptionsValidator : IValidateOptions<PoolsOptions>
{
    public const long MaxQuotaGB = 1024L * 1024L; // 1 PiB

    /// <summary>The largest VHDX, 64 TiB, in GiB.</summary>
    public const long MaxVolumeGBLimit = 64L * 1024L;

    public const int MaxVolumesLimit = 1_000_000;

    public const int MaxDescriptionLength = 200;

    public ValidateOptionsResult Validate(string? name, PoolsOptions options)
    {
        var errors = Validate(options);
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    public static IReadOnlyList<string> Validate(PoolsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        if (options.Default is { } defaultPool)
        {
            ValidateQuota("Pools:Default:QuotaGB", defaultPool.QuotaGB, errors);
            ValidateLimits("Pools:Default", defaultPool.MaxVolumeGB, defaultPool.MaxVolumes, defaultPool.Description, errors);
        }

        var valid = new List<(int Index, string Original, string Normalised)>();
        var overrides = options.EffectiveOverrides;
        for (var i = 0; i < overrides.Count; i++)
        {
            var entry = overrides[i];
            var key = $"Pools:Overrides[{i}]";
            if (entry is null)
            {
                errors.Add($"{key} is empty.");
                continue;
            }

            switch (PoolNames.Normalise(entry.Name).Value)
            {
                case ValidPoolName normalised:
                    valid.Add((i, entry.Name!, normalised.Name));
                    break;
                case InvalidPoolName invalid:
                    var original = entry.Name is null ? "(missing)" : $"'{entry.Name}'";
                    errors.Add($"{key}:Name {original} is not a valid pool name: {invalid.Reason}.");
                    break;
            }

            ValidateQuota($"{key}:QuotaGB", entry.QuotaGB, errors);
            ValidateLimits(key, entry.MaxVolumeGB, entry.MaxVolumes, entry.Description, errors);
            if (entry.VmNamePatterns?.Any(string.IsNullOrWhiteSpace) == true)
            {
                errors.Add($"{key}:VmNamePatterns must not contain empty patterns.");
            }
        }

        foreach (var duplicate in valid.GroupBy(v => v.Normalised, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            var entries = string.Join(", ", duplicate.Select(d => $"Pools:Overrides[{d.Index}]:Name '{d.Original}'"));
            var all = duplicate.Count() == 2 ? "both" : "all";
            errors.Add($"{entries} {all} normalise to pool '{duplicate.Key}'; pool names must be unique.");
        }

        return errors;
    }

    private static void ValidateQuota(string key, long? quotaGB, List<string> errors)
    {
        if (quotaGB is < 1 or > MaxQuotaGB)
        {
            errors.Add($"{key} must be null (unlimited) or between 1 and {MaxQuotaGB} (got {quotaGB}).");
        }
    }

    private static void ValidateLimits(string key, long? maxVolumeGB, int? maxVolumes, string? description, List<string> errors)
    {
        if (maxVolumeGB is < 1 or > MaxVolumeGBLimit)
        {
            errors.Add($"{key}:MaxVolumeGB must be null (no cap) or between 1 and {MaxVolumeGBLimit} (got {maxVolumeGB}).");
        }

        if (maxVolumes is < 1 or > MaxVolumesLimit)
        {
            errors.Add($"{key}:MaxVolumes must be null (no limit) or between 1 and {MaxVolumesLimit} (got {maxVolumes}).");
        }

        if (description is not null && (description.Length > MaxDescriptionLength || description.Any(char.IsControl)))
        {
            errors.Add($"{key}:Description must be at most {MaxDescriptionLength} characters with no control characters (got {description.Length}).");
        }
    }
}
