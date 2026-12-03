using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Configuration;
using HyperVolume.Csi.Devices;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Staging;

public static class StagingServiceCollectionExtensions
{
    /// <summary>The node service's orchestration (node mode only; needs <c>AddAgentClient</c> and <c>AddDeviceLayer</c>).</summary>
    public static IServiceCollection AddNodeStaging(this IServiceCollection services, CsiOptions options)
    {
        if (options.Mode != CsiMode.Node)
        {
            throw new InvalidOperationException("Node staging is for node mode only.");
        }

        services.AddSingleton(sp => new NodeInfoProvider(
            sp.GetRequiredService<AgentHandshakeCache>(), options.MaxVolumesHeadroom, sp.GetRequiredService<ILogger<NodeInfoProvider>>()));
        services.AddSingleton(sp => new NodePublisher(sp.GetRequiredService<IMounter>(), sp.GetRequiredService<ILogger<NodePublisher>>()));
        return services;
    }
}
