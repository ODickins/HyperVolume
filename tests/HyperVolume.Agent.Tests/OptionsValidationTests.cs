using System.Text;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Pools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// The agent's DI wiring: cluster sections reach <see cref="IOptionsMonitor{TOptions}"/> through
/// <see cref="ClusterConfigurationProvider"/>, so applying a new cluster.json rebinds them and fires OnChange.
/// </summary>
public class OptionsValidationTests
{
    private static ServiceProvider Services()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        AgentHost.AddAgentServices(services, new SettingsLoaded("agent.json", FileExists: true, AgentSettings.Defaults()));
        return services.BuildServiceProvider();
    }

    private static IReadOnlyDictionary<string, string?> Data(string clusterJson) =>
        Assert.IsType<ClusterSettingsLoaded>(ClusterSettingsLoader.FromJson("cluster.json", Encoding.UTF8.GetBytes(clusterJson)).Value).Data;

    [Fact]
    public void AllRequestServices_Resolve()
    {
        using var provider = Services();

        Assert.NotNull(provider.GetRequiredService<HandshakeHandler>());
        Assert.NotNull(provider.GetRequiredService<VolumeRequestHandler>());
        Assert.NotNull(provider.GetRequiredService<IClusterConfigState>());
        Assert.NotNull(provider.GetRequiredService<IHostSyncState>());
        Assert.Same(provider.GetRequiredService<ClusterConfigManager>(), provider.GetRequiredService<IClusterConfigState>());
    }

    [Fact]
    public void AppliedClusterData_ReachesOptionsMonitors_AndRaisesOnChange()
    {
        using var provider = Services();
        var pools = provider.GetRequiredService<IOptionsMonitor<PoolsOptions>>();
        var leases = provider.GetRequiredService<IOptionsMonitor<LeasesOptions>>();
        var catalog = provider.GetRequiredService<PoolCatalog>();
        var changes = 0;
        using var subscription = pools.OnChange((_, _) => Interlocked.Increment(ref changes));
        Assert.True(catalog.DefaultEnabled);

        provider.GetRequiredService<ClusterConfigurationProvider>().Apply(Data("""
            { "schemaVersion": 1,
              "Leases": { "TtlSeconds": 300, "RenewIntervalSeconds": 60 },
              "Pools": { "Default": { "Enabled": false }, "Overrides": [ { "Name": "prod", "VmNamePatterns": [ "prod-*" ] } ] } }
            """));

        Assert.True(changes >= 1);
        Assert.Equal(300, leases.CurrentValue.TtlSeconds);
        Assert.False(pools.CurrentValue.Default.Enabled);
        Assert.False(catalog.DefaultEnabled);
        Assert.Equal("prod", Assert.IsType<PoolAssigned>(catalog.Assign("prod-1", null).Value).Pool.Name);
    }

    [Fact]
    public void EmptyAllowedVmNamePatterns_SurvivesBinding_AsNoVmAllowed()
    {
        using var provider = Services();

        provider.GetRequiredService<ClusterConfigurationProvider>().Apply(Data("""{ "schemaVersion": 1, "Reconciler": { "AllowedVmNamePatterns": [] } }"""));

        Assert.Empty(provider.GetRequiredService<IOptionsMonitor<ReconcilerOptions>>().CurrentValue.EffectiveAllowedVmNamePatterns);
    }

    [Fact]
    public void InvalidPools_NeverBind_DefenceInDepth()
    {
        using var provider = Services();

        // The manager validates before applying; if invalid data ever reached the provider, the options validator still refuses it.
        provider.GetRequiredService<ClusterConfigurationProvider>().Apply(new Dictionary<string, string?> { ["Pools:Overrides:0:Name"] = "nul" });

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptionsMonitor<PoolsOptions>>().CurrentValue);
    }
}
