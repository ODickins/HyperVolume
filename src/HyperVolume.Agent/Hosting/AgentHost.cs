using System.Diagnostics;
using System.Security.Principal;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Shared;
using HyperVolume.Agent.Volumes;
using HyperVolume.Agent.Sockets;
using HyperVolume.Agent.Storage;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using Serilog;

namespace HyperVolume.Agent.Hosting;

/// <summary>Runs the agent as a Windows service, or as a console app when started interactively (<c>run</c>).</summary>
public static class AgentHost
{
    /// <summary>
    /// Order: elevation → instance lock → agent.json → file logger → host. Both refusals before the lock is held are
    /// reported through <see cref="LoggingSetup.CreateStartupLogger"/> (console when interactive + Event Log, never the
    /// log file, which the running agent holds). Exit 0 after a normal stop, 1 when it can't start or fails.
    /// </summary>
    /// <param name="noColour">The global <c>--no-color</c> was given: the console log is plain (as with <c>NO_COLOR</c> or a redirected stdout).</param>
    public static async Task<int> RunAsync(bool noColour = false)
    {
        var interactive = !WindowsServiceHelpers.IsWindowsService();
        var plain = ConsoleColourSupport.PlainLogConsole(noColour, Environment.GetEnvironmentVariable, Console.IsOutputRedirected);

        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
        {
            // The agent needs admin for Hyper-V WMI and AF_HYPERV anyway; and the instance lock's DACL admits only
            // SYSTEM and Administrators, so an unelevated start couldn't tell a running agent from a blocked name.
            using var refusal = LoggingSetup.CreateStartupLogger(interactive, plain);
            refusal.Fatal(
                "HyperVolume Agent cannot start: it must run elevated (as an Administrator). Start it from an elevated prompt, or start the service: 'Start-Service {ServiceName}'.",
                AgentInfo.ServiceName);
            return 1;
        }

        InstanceLockResult instanceLock;
        try
        {
            instanceLock = AgentInstanceLock.TryAcquire(interactive ? TimeSpan.Zero : AgentInstanceLock.ServiceStartWait);
        }
        catch (Exception ex)
        {
            // Unexpected (e.g. a Win32 error creating the mutex): never start unguarded, and say why in the Event Log.
            using var failure = LoggingSetup.CreateStartupLogger(interactive, plain);
            failure.Fatal(ex, "HyperVolume Agent cannot start: the instance lock {LockName} could not be taken.", AgentInstanceLock.MutexName);
            return 1;
        }

        switch (instanceLock)
        {
            case InstanceLockAcquired acquired:
                using (acquired.Lock)
                {
                    return await RunWithLockAsync(interactive, plain, acquired.WasAbandoned).ConfigureAwait(false);
                }

            case InstanceLockHeld:
                using (var refusal = LoggingSetup.CreateStartupLogger(interactive, plain))
                {
                    refusal.Fatal(
                        "HyperVolume Agent cannot start: another agent instance is already running on this host (the {ServiceName} service, or a console started with 'run'). Stop it first, e.g. 'Stop-Service {ServiceName}'.",
                        AgentInfo.ServiceName,
                        AgentInfo.ServiceName);
                }

                return 1;

            case InstanceLockUntrusted untrusted:
                using (var refusal = LoggingSetup.CreateStartupLogger(interactive, plain))
                {
                    refusal.Fatal("HyperVolume Agent cannot start: {Reason} Find and stop that program, then start the agent.", untrusted.Reason);
                }

                return 1;

            default:
                throw new UnreachableException();
        }
    }

    private static async Task<int> RunWithLockAsync(bool interactive, bool plain, bool lockWasAbandoned)
    {
        switch (SettingsLoader.Load(SettingsPaths.SettingsFile))
        {
            case SettingsLoaded loaded:
                return await RunHostAsync(loaded, interactive, plain, lockWasAbandoned).ConfigureAwait(false);

            case SettingsInvalid invalid:
                // The only reason the agent refuses to start: running on settings it cannot read would be guessing.
                // The instance lock is held, so no other agent has the log file open.
                var defaults = new LoggingOptions();
                using (var bootstrap = LoggingSetup.CreateLogger(defaults, LogLevelState.ForBootstrap(defaults.MinimumLevel), interactive, plain))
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

    private static async Task<int> RunHostAsync(SettingsLoaded loaded, bool interactive, bool plain, bool lockWasAbandoned)
    {
        // The logger exists (at agent.json's level) before the host and cluster.json; LogLevelController applies
        // cluster.json's LogLevels to these levels live.
        var levels = LogLevelState.ForBootstrap(loaded.Settings.Logging.MinimumLevel);
        await using var logger = LoggingSetup.CreateLogger(loaded.Settings.Logging, levels, interactive, plain);
        try
        {
            if (lockWasAbandoned)
            {
                logger.Warning("The previous agent instance ended without releasing the instance lock {LockName}; this instance now holds it.", AgentInstanceLock.MutexName);
            }

            if (!loaded.FileExists)
            {
                logger.Warning("Settings file {SettingsPath} not found; running with defaults. Run 'HyperVolume.Agent.exe configure --vhd-root <path>' to create it.", loaded.Path);
            }

            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
            {
                Args = [], // nothing from the command line becomes host configuration
                ContentRootPath = AppContext.BaseDirectory,
            });

            builder.Services.AddWindowsService(options => options.ServiceName = AgentInfo.ServiceName);
            if (!interactive)
            {
                // WindowsServiceLifetime + PRESHUTDOWN: pin the leases of VMs Hyper-V saves at a host shutdown.
                builder.Services.AddSingleton<IHostLifetime, AgentServiceLifetime>();
            }

            builder.Logging.ClearProviders();
            builder.Services.AddSerilog(logger, dispose: false);
            builder.Services.Configure<HostOptions>(options =>
            {
                // A failing background service is logged, never allowed to take the agent down.
                options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
                options.ShutdownTimeout = TimeSpan.FromSeconds(15);
            });
            AddAgentServices(builder.Services, loaded, levels);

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

    /// <param name="levels">The service logger's live levels (null: agent.json's level, for tests).</param>
    internal static void AddAgentServices(IServiceCollection services, SettingsLoaded loaded, LogLevelState? levels = null)
    {
        services.AddSingleton(loaded);
        services.AddSingleton(loaded.Settings.Agent);
        services.AddSingleton(loaded.Settings.Logging);
        services.AddSingleton(levels ?? LogLevelState.ForBootstrap(loaded.Settings.Logging.MinimumLevel));

        // Cluster settings (Pools, Leases, Reconciler, Capacity, LogLevels) come from <VhdRoot>\_config\cluster.json through this
        // provider; ClusterConfigManager polls the file and pushes each validated version into it (IOptionsMonitor).
        services.AddClusterOptions(new ClusterConfigurationProvider());
        services.AddSingleton(ClusterConfigFiles.BesideSettings(loaded.Path));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<HostIdentity>();

        services.AddHostedService<AgentLifecycle>();
        services.AddHostedService<LogLevelController>();

        services.AddSingleton<IVhdRootProbe, VhdRootProbe>();
        services.AddSingleton<VhdRootMonitor>();
        services.AddSingleton<IVhdRootState>(sp => sp.GetRequiredService<VhdRootMonitor>());
        services.AddHostedService(sp => sp.GetRequiredService<VhdRootMonitor>());

        services.AddSingleton<IPoolFolderCreator, RestrictedPoolFolderCreator>();
        services.AddSingleton<IPoolKeyAclVerifier, WindowsPoolKeyAclVerifier>();
        services.AddSingleton<PoolKeyStore>();
        services.AddSingleton<RequestAuthoriser>();
        services.AddSingleton<ClusterConfigManager>();
        services.AddSingleton<IClusterConfigState>(sp => sp.GetRequiredService<ClusterConfigManager>());
        services.AddHostedService(sp => sp.GetRequiredService<ClusterConfigManager>());
        services.AddSingleton<HostStatusService>();
        services.AddSingleton<IHostSyncState>(sp => sp.GetRequiredService<HostStatusService>());
        services.AddHostedService(sp => sp.GetRequiredService<HostStatusService>());

        services.AddSingleton<ScsiControllerResolver>();
        // Every Hyper-V call is bounded (Agent:HyperVTimeoutSeconds): CIM operation timeouts inside, the guard outside.
        services.AddSingleton<CimHyperVHost>();
        services.AddSingleton(sp => new GuardedHyperVHost(
            sp.GetRequiredService<CimHyperVHost>(), sp.GetRequiredService<AgentOptions>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<GuardedHyperVHost>>()));
        services.AddSingleton<IHyperVHost>(sp => sp.GetRequiredService<GuardedHyperVHost>());
        services.AddSingleton<ILeaseStore, LeaseStore>();
        services.AddSingleton<VolumeLocks>();
        services.AddSingleton<PoolLocks>();
        services.AddSingleton<PoolQuotaLock>();
        services.AddSingleton<VmLocks>();
        services.AddSingleton<VirtualDiskSizeCache>();
        services.AddSingleton<PoolCatalog>();
        services.AddSingleton<LivePoolSettings>();
        services.AddSingleton<PoolFolders>();
        services.AddSingleton<PoolQuota>();
        services.AddSingleton<VolumeInventory>();
        services.AddSingleton<IVolumeInventory>(sp => sp.GetRequiredService<VolumeInventory>());
        services.AddSingleton<LeaseHoldState>();
        services.AddSingleton<ShutdownLeasePinner>();
        services.AddHostedService<VolumeReconciler>();

        services.AddSingleton<IDiskSpaceProbe, Win32DiskSpaceProbe>();
        services.AddSingleton<PoolCapacity>();
        services.AddSingleton<CallerPools>();

        services.AddSingleton<HandshakeHandler>();
        services.AddSingleton<VolumeRequestHandler>();
        services.AddSingleton<CheckpointInspector>();
        services.AddSingleton<PoolRequestHandler>();
        AddSharedVolumeServices(services);
        services.AddSingleton<ProtocolErrorLog>();
        services.AddSingleton<RequestDispatcher>();
        services.AddSingleton(ConnectionLimits.Default);
        services.AddSingleton<ConnectionSession>();
        services.AddSingleton<ConnectionAdmission>();
        services.AddHostedService<HyperVSocketListener>();
    }

    /// <summary>
    /// Plan 07 (shared OCFS2 volumes): new services only. VHD Set calls go through their own guard
    /// (<see cref="GuardedSharedDiskHost"/>), the shared VM listing through a second <see cref="GuardedHyperVHost"/> over its
    /// own <see cref="CimHyperVHost"/>, created lazily (an agent without <c>_shared</c> never creates it). The shared
    /// reconciler is idle without <c>VhdRoot\_shared</c>.
    /// </summary>
    private static void AddSharedVolumeServices(IServiceCollection services)
    {
        services.AddSingleton<CimSharedDiskHost>();
        services.AddSingleton<PendingSharedAttaches>();
        services.AddSingleton<ISharedDiskHost>(sp => new GuardedSharedDiskHost(
            sp.GetRequiredService<CimSharedDiskHost>(), sp.GetRequiredService<IVhdRootState>(), sp.GetRequiredService<AgentOptions>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<GuardedSharedDiskHost>>(), sp.GetRequiredService<PendingSharedAttaches>()));
        services.AddSingleton(sp => new SharedHyperVListing(() => new GuardedHyperVHost(
            new CimHyperVHost(sp.GetRequiredService<ILogger<CimHyperVHost>>(), sp.GetRequiredService<ScsiControllerResolver>(), sp.GetRequiredService<AgentOptions>()),
            sp.GetRequiredService<AgentOptions>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<GuardedHyperVHost>>())));
        services.AddSingleton<IClusterVmSettingsLookup>(sp => new WindowsClusterVmSettingsLookup(sp.GetRequiredService<AgentOptions>().HyperVTimeout));
        services.AddSingleton<IClusterVmLookup>(sp => new WindowsClusterVmLookup(sp.GetRequiredService<AgentOptions>().HyperVTimeout));
        services.AddSingleton<HolderLeaseStore>();
        services.AddSingleton<SharedVolumeLocks>();
        services.AddSingleton<SharedVolumeInventory>();
        services.AddSingleton<SharedVolumeService>();
        services.AddSingleton(sp => new SharedVolumeRequestHandler(sp.GetRequiredService<SharedVolumeService>()));
        services.AddHostedService<SharedVolumeReconciler>();
    }
}
