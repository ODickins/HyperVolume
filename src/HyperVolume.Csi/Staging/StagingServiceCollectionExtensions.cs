using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Configuration;
using HyperVolume.Csi.Devices;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
        services.AddSingleton<DeviceTeardown>();
        services.TryAddSingleton(StageTimings.Default);
        services.AddSingleton(sp => new NodeStager(
            sp.GetRequiredService<IAgentClient>(),
            sp.GetRequiredService<AgentHandshakeCache>(),
            sp.GetRequiredService<IBlockDeviceLocator>(),
            sp.GetRequiredService<IDeviceInspector>(),
            sp.GetRequiredService<IFormatter>(),
            sp.GetRequiredService<IMounter>(),
            sp.GetRequiredService<IDiskIdentityProbe>(),
            sp.GetRequiredService<DeviceTeardown>(),
            sp.GetRequiredService<VolumeOperations>(),
            options.DiskIdentity,
            sp.GetRequiredService<StageTimings>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<NodeStager>>()));
        services.AddSingleton(sp => new NodeUnstager(
            sp.GetRequiredService<IAgentClient>(),
            sp.GetRequiredService<IBlockDeviceLocator>(),
            sp.GetRequiredService<IDeviceInspector>(),
            sp.GetRequiredService<IMounter>(),
            sp.GetRequiredService<DeviceTeardown>(),
            sp.GetRequiredService<VolumeOperations>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<NodeUnstager>>()));
        return services;
    }
}
