using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Configuration;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Hosting;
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
        services.AddSingleton(sp => new KubeletPathGuard(options.KubeletDir, sp.GetRequiredService<ILogger<KubeletPathGuard>>(), sp.GetRequiredService<NodeEvents>()));
        services.AddSingleton(sp => new NodePublisher(
            sp.GetRequiredService<IMounter>(), options.KubeletDir, sp.GetRequiredService<ILogger<NodePublisher>>(), sp.GetRequiredService<KubeletPathGuard>()));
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
            sp.GetRequiredService<ILogger<NodeStager>>(),
            sp.GetRequiredService<NodeEvents>(),
            sp.GetRequiredService<KubeletPathGuard>()));
        services.AddSingleton(sp => new NodeUnstager(
            sp.GetRequiredService<IAgentClient>(),
            sp.GetRequiredService<IBlockDeviceLocator>(),
            sp.GetRequiredService<IDeviceInspector>(),
            sp.GetRequiredService<IMounter>(),
            sp.GetRequiredService<DeviceTeardown>(),
            sp.GetRequiredService<VolumeOperations>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<NodeUnstager>>()));

        services.TryAddSingleton(ExpandTimings.Default);
        services.AddSingleton(sp => new NodeExpander(
            sp.GetRequiredService<IAgentClient>(),
            sp.GetRequiredService<IBlockDeviceLocator>(),
            sp.GetRequiredService<IMounter>(),
            sp.GetRequiredService<IFilesystemGrower>(),
            sp.GetRequiredService<VolumeOperations>(),
            sp.GetRequiredService<ExpandTimings>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<NodeExpander>>(),
            sp.GetRequiredService<IExpansionRefusals>()));
        services.TryAddSingleton<IExpansionRefusals>(sp => new ExpansionRefusalEvents(sp.GetRequiredService<NodeEvents>()));

        services.AddSingleton(sp => new VolumeStatsProvider(
            sp.GetRequiredService<IMounter>(),
            sp.GetRequiredService<IVolumeHealthProbe>(),
            sp.GetRequiredService<IBlockDeviceLocator>(),
            sp.GetRequiredService<AgentHandshakeCache>(),
            sp.GetRequiredService<ILogger<VolumeStatsProvider>>()));

        // Startup self-check (design §3) and the orphan report (§12; report only).
        // Node events (design §12): throttled, sent in the background; the watcher turns handshakes into events.
        services.TryAddSingleton(NodeEventOptions.Default);
        // One in-cluster API client (decided once at startup) for the Node events (and their Node UID).
        services.TryAddSingleton(sp => KubernetesApi.InCluster(sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<INodeEventSink>(sp => new KubernetesNodeEvents(options.NodeName, sp.GetRequiredService<KubernetesApi>()));
        services.AddSingleton(sp => new NodeEvents(
            sp.GetRequiredService<INodeEventSink>(),
            sp.GetRequiredService<CsiMetrics>(),
            sp.GetRequiredService<NodeEventOptions>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<NodeEvents>>()));
        services.AddHostedService(sp => sp.GetRequiredService<NodeEvents>());
        services.AddHostedService(sp => new NodeConditionWatcher(
            sp.GetRequiredService<AgentHandshakeCache>(), sp.GetRequiredService<NodeEvents>(), sp.GetRequiredService<ILogger<NodeConditionWatcher>>()));

        services.AddSingleton<SelfCheckState>();
        services.AddHostedService(sp => new SelfCheckService(
            sp.GetRequiredService<StartupSelfCheck>(), options, sp.GetRequiredService<SelfCheckState>(), sp.GetRequiredService<ILogger<SelfCheckService>>(),
            sp.GetRequiredService<NodeEvents>()));
        services.AddSingleton(sp => new NodeReadiness(
            sp.GetRequiredService<AgentHandshakeCache>(), sp.GetRequiredService<SelfCheckState>(), options.MaxVolumesHeadroom,
            sp.GetRequiredService<KubeletPathGuard>()));
        services.AddSingleton<IReadinessCheck>(sp => sp.GetRequiredService<NodeReadiness>());
        services.AddHostedService<NodeStateMetrics>();
        services.TryAddSingleton(OrphanCheckOptions.Default);
        services.AddSingleton(sp => new OrphanCheck(
            sp.GetRequiredService<AgentHandshakeCache>(),
            sp.GetRequiredService<IAgentClient>(),
            sp.GetRequiredService<IBlockDeviceLocator>(),
            sp.GetRequiredService<IMounter>(),
            sp.GetRequiredService<VolumeLocks>(),
            sp.GetRequiredService<VolumeOperations>(),
            sp.GetRequiredService<CsiMetrics>(),
            sp.GetRequiredService<OrphanCheckOptions>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<OrphanCheck>>(),
            sp.GetRequiredService<NodeEvents>()));
        services.AddHostedService(sp => sp.GetRequiredService<OrphanCheck>());
        return services;
    }
}
