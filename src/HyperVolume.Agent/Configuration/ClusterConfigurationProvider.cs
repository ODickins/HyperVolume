using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Configuration;

/// <summary>
/// Supplies the cluster settings (cluster.json) to the options system. It never reads files itself: only
/// <c>ClusterConfigManager</c> pushes data in, and only data that already parsed and validated in full. Each
/// <see cref="Apply"/> swaps the whole data set at once and raises the configuration reload token, which makes every
/// <see cref="IOptionsMonitor{TOptions}"/> of a cluster section rebind and fire <c>OnChange</c>.
/// </summary>
public sealed class ClusterConfigurationProvider : ConfigurationProvider
{
    public void Apply(IReadOnlyDictionary<string, string?> data)
    {
        ArgumentNullException.ThrowIfNull(data);
        Data = new Dictionary<string, string?>(data, StringComparer.OrdinalIgnoreCase);
        OnReload();
    }
}

public sealed class ClusterConfigurationSource(ClusterConfigurationProvider provider) : IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) => provider;
}

/// <summary>Wires the cluster sections to <see cref="IOptionsMonitor{TOptions}"/> through <see cref="ClusterConfigurationProvider"/>.</summary>
public static class ClusterOptions
{
    public static IServiceCollection AddClusterOptions(this IServiceCollection services, ClusterConfigurationProvider provider)
    {
        var configuration = new ConfigurationBuilder().Add(new ClusterConfigurationSource(provider)).Build();
        services.AddSingleton(provider);
        services.Configure<LeasesOptions>(configuration.GetSection(LeasesOptions.SectionName));
        services.Configure<ReconcilerOptions>(configuration.GetSection(ReconcilerOptions.SectionName));
        services.PostConfigure<ReconcilerOptions>(options => ClusterSettingsLoader.FixEmptyPatterns(configuration, options));
        services.Configure<PoolsOptions>(configuration.GetSection(PoolsOptions.SectionName));
        services.Configure<CapacityOptions>(configuration.GetSection(CapacityOptions.SectionName));

        // Bound as strings and parsed by LogLevelController (validated like the rest before the manager applies them).
        // The binder drops an empty object, so an empty Sources/Hosts and an absent one mean the same: no fix-up needed.
        services.Configure<LogLevelsOptions>(configuration.GetSection(LogLevelsOptions.SectionName));

        // Plan 07: the shared-volume opt-in (absent = disabled).
        services.Configure<SharedVolumesOptions>(configuration.GetSection(SharedVolumesOptions.SectionName));

        // Defence in depth: the manager validates before applying, so this never fails in practice.
        services.AddSingleton<IValidateOptions<PoolsOptions>, PoolsOptionsValidator>();
        return services;
    }
}
