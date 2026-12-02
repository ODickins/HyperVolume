using System.Diagnostics;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Volumes;
using HyperVolume.Agent.Sockets;
using HyperVolume.Agent.Storage;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using Serilog;

namespace HyperVolume.Agent.Hosting;

/// <summary>Runs the agent as a Windows service, or as a console app when started interactively.</summary>
public static class AgentHost
{
    public static async Task<int> RunAsync(string[] args)
    {
        var interactive = !WindowsServiceHelpers.IsWindowsService();

        switch (SettingsLoader.Load(SettingsPaths.SettingsFile))
        {
            case SettingsLoaded loaded:
                return await RunHostAsync(args, loaded, interactive).ConfigureAwait(false);

            case SettingsInvalid invalid:
                // The only reason the agent refuses to start: running on settings it cannot read would be guessing.
                using (var bootstrap = LoggingSetup.CreateLogger(new LoggingOptions(), interactive))
                {
                    bootstrap.Fatal(
                        "HyperVolume Agent cannot start: settings file {SettingsPath} is invalid. {Errors} Fix the file or run 'HyperVolume.Agent.exe configure'.",
                        invalid.Path,
                        string.Join(" ", invalid.Errors));
                }

                return 1;

            default:
                throw new UnreachableException();
        }
    }

    private static async Task<int> RunHostAsync(string[] args, SettingsLoaded loaded, bool interactive)
    {
        await using var logger = LoggingSetup.CreateLogger(loaded.Settings.Logging, interactive);
        try
        {
            if (!loaded.FileExists)
            {
                logger.Warning("Settings file {SettingsPath} not found; running with defaults. Run 'HyperVolume.Agent.exe configure --vhd-root <path>' to create it.", loaded.Path);
            }

            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
            {
                Args = args,
                ContentRootPath = AppContext.BaseDirectory,
            });

            builder.Services.AddWindowsService(options => options.ServiceName = AgentInfo.ServiceName);
            builder.Logging.ClearProviders();
            builder.Services.AddSerilog(logger, dispose: false);
            builder.Services.Configure<HostOptions>(options =>
            {
                // A failing background service is logged, never allowed to take the agent down.
                options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
                options.ShutdownTimeout = TimeSpan.FromSeconds(15);
            });
            AddAgentServices(builder.Services, loaded);

            using var host = builder.Build();
            await host.RunAsync().ConfigureAwait(false);
            return 0;
        }
        catch (OptionsValidationException ex)
        {
            // ValidateOnStart: runs before any background service starts. Normally SettingsLoader has already caught this.
            logger.Fatal(
                "HyperVolume Agent cannot start: settings file {SettingsPath} is invalid. {Errors} Fix the file or run 'HyperVolume.Agent.exe configure'.",
                loaded.Path,
                string.Join(" ", ex.Failures));
            return 1;
        }
        catch (Exception ex)
        {
            logger.Fatal(ex, "HyperVolume Agent terminated unexpectedly");
            return 1;
        }
    }

    internal static void AddAgentServices(IServiceCollection services, SettingsLoaded loaded)
    {
        services.AddSingleton(loaded);
        services.AddSingleton(loaded.Settings.Agent);
        services.AddSingleton(loaded.Settings.Logging);

        // Cluster settings (Pools, Leases, Reconciler, Capacity) come from <VhdRoot>\_config\cluster.json through this
        // provider; ClusterConfigManager polls the file and pushes each validated version into it (IOptionsMonitor).
        services.AddClusterOptions(new ClusterConfigurationProvider());
        services.AddSingleton(ClusterConfigFiles.BesideSettings(loaded.Path));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<HostIdentity>();

        services.AddHostedService<AgentLifecycle>();

        services.AddSingleton<IVhdRootProbe, VhdRootProbe>();
        services.AddSingleton<VhdRootMonitor>();
        services.AddSingleton<IVhdRootState>(sp => sp.GetRequiredService<VhdRootMonitor>());
        services.AddHostedService(sp => sp.GetRequiredService<VhdRootMonitor>());

        services.AddSingleton<IPoolFolderCreator, RestrictedPoolFolderCreator>();
        services.AddSingleton<IPoolKeyAclVerifier, WindowsPoolKeyAclVerifier>();
        services.AddSingleton<PoolKeyStore>();
        services.AddSingleton<AuthFailureTracker>();
        services.AddSingleton<RequestAuthoriser>();
        services.AddSingleton<ClusterConfigManager>();
        services.AddSingleton<IClusterConfigState>(sp => sp.GetRequiredService<ClusterConfigManager>());
        services.AddHostedService(sp => sp.GetRequiredService<ClusterConfigManager>());
        services.AddSingleton<HostStatusService>();
        services.AddSingleton<IHostSyncState>(sp => sp.GetRequiredService<HostStatusService>());
        services.AddHostedService(sp => sp.GetRequiredService<HostStatusService>());

        services.AddSingleton<ScsiControllerResolver>();
        services.AddSingleton<IHyperVHost, CimHyperVHost>();
        services.AddSingleton<ILeaseStore, LeaseStore>();
        services.AddSingleton<VolumeLocks>();
        services.AddSingleton<PoolLocks>();
        services.AddSingleton<PoolQuotaLock>();
        services.AddSingleton<VmLocks>();
        services.AddSingleton<VirtualDiskSizeCache>();
        services.AddSingleton<PoolCatalog>();
        services.AddSingleton<PoolFolders>();
        services.AddSingleton<PoolQuota>();
        services.AddSingleton<VolumeInventory>();
        services.AddSingleton<IVolumeInventory>(sp => sp.GetRequiredService<VolumeInventory>());
        services.AddHostedService<VolumeReconciler>();

        services.AddSingleton<IDiskSpaceProbe, Win32DiskSpaceProbe>();
        services.AddSingleton<PoolCapacity>();
        services.AddSingleton<CallerPools>();

        services.AddSingleton<HandshakeHandler>();
        services.AddSingleton<VolumeRequestHandler>();
        services.AddSingleton<CheckpointInspector>();
        services.AddSingleton<PoolRequestHandler>();
        services.AddSingleton<ProtocolErrorLog>();
        services.AddSingleton<RequestDispatcher>();
        services.AddSingleton(ConnectionLimits.Default);
        services.AddSingleton<ConnectionSession>();
        services.AddSingleton<ConnectionAdmission>();
        services.AddHostedService<HyperVSocketListener>();
    }
}
