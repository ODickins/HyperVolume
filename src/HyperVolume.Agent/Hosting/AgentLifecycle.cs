using HyperVolume.Agent.Configuration;

namespace HyperVolume.Agent.Hosting;

/// <summary>
/// Logs service start and stop. Events from this category (plus Fatal) also go to the Windows Event Log.
/// </summary>
public sealed class AgentLifecycle(
    ILogger<AgentLifecycle> logger,
    IHostApplicationLifetime lifetime,
    AgentOptions agent,
    SettingsLoaded settings) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        lifetime.ApplicationStarted.Register(() => logger.LogInformation(
            "HyperVolume Agent {Version} started. Settings: {SettingsPath}; VHDX root: {VhdRoot}; Hyper-V socket port: {Port}",
            AgentInfo.Version,
            settings.Path,
            agent.VhdRootOrNull ?? "(not configured)",
            agent.Port));
        lifetime.ApplicationStopped.Register(() => logger.LogInformation("HyperVolume Agent {Version} stopped", AgentInfo.Version));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
