using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Pools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Tests;

/// <summary>The agent's DI registration validates Pools through IValidateOptions + ValidateOnStart (before any hosted service starts).</summary>
public class OptionsValidationTests
{
    private static ServiceProvider Services(PoolsOptions pools)
    {
        var settings = AgentSettings.Defaults() with { Pools = pools };
        var services = new ServiceCollection();
        services.AddLogging();
        AgentHost.AddAgentServices(services, new SettingsLoaded("agent.json", FileExists: true, settings));
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task InvalidPools_FailStartupValidation_WithEveryProblem()
    {
        using var provider = Services(new PoolsOptions
        {
            Overrides =
            [
                new PoolOverrideOptions { Name = "nul" },
                new PoolOverrideOptions { Name = "x" },
                new PoolOverrideOptions { Name = "_X" },
            ],
        });

        var ex = await Assert.ThrowsAsync<OptionsValidationException>(async () => await provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(CancellationToken.None));

        Assert.Equal(2, ex.Failures.Count());
        Assert.Contains(ex.Failures, f => f.Contains("Pools:Overrides[0]:Name 'nul'", StringComparison.Ordinal));
        Assert.Contains(ex.Failures, f => f.Contains("Pools:Overrides[1]:Name 'x'", StringComparison.Ordinal) && f.Contains("Pools:Overrides[2]:Name '_X'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DefaultPools_PassStartupValidation_AndResolve()
    {
        using var provider = Services(new PoolsOptions());

        await provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(CancellationToken.None);

        Assert.True(provider.GetRequiredService<PoolCatalog>().DefaultEnabled);
    }
}
