using HyperVolume.Csi.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Agent;

public static class AgentServiceCollectionExtensions
{
    /// <summary>
    /// The agent client, its pool, the key reader and the readiness loop. <b>Node mode only</b>: the resizer must never
    /// open vsock or read the key, so <c>CsiApp</c> doesn't call this in resizer mode. Tests replace
    /// <see cref="IAgentTransport"/> and <see cref="TimeProvider"/> after this call.
    /// </summary>
    public static IServiceCollection AddAgentClient(this IServiceCollection services, CsiOptions options)
    {
        if (options.Mode != CsiMode.Node || options.KeyFile is null)
        {
            throw new InvalidOperationException("The agent client is for node mode only, with a key file.");
        }

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options.AgentClient);
        services.AddSingleton<IAgentTransport>(new VsockAgentTransport(options.AgentPort));
        services.AddSingleton(sp => new AgentKeyReader(options.KeyFile, sp.GetRequiredService<TimeProvider>(), options.AgentClient.InvalidKeyRetryInterval));
        services.AddSingleton(sp => new AgentConnectionPool(
            sp.GetRequiredService<IAgentTransport>(),
            sp.GetRequiredService<AgentKeyReader>(),
            sp.GetRequiredService<AgentClientOptions>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<AgentConnectionPool>>()));
        services.AddSingleton<IAgentClient, AgentClient>();
        services.AddSingleton<AgentHandshakeCache>();
        services.AddSingleton<AgentReadinessLoop>();
        services.AddHostedService(sp => sp.GetRequiredService<AgentReadinessLoop>());
        return services;
    }
}
