using System.Collections;
using System.Globalization;
using System.Text;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Hosting;
using HyperVolume.Csi.Ocfs2.Agent;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Csi.Ocfs2.Kubernetes;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Csi.Ocfs2.Services;
using HyperVolume.Csi.Ocfs2.Staging;
using HyperVolume.Csi.Rules;
using HyperVolume.Csi.Staging;
using HyperVolume.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace HyperVolume.Csi.Ocfs2.Hosting;

/// <summary>
/// The OCFS2 binary's host (plan 07 D1). It wires its own DI by constructing the existing public types (agent connection
/// pool, handshake client and readiness loop, mounter, inspector, locator, exec with its own tool list, volume locks)
/// directly; it never calls the existing driver's <c>Add*</c> helpers, <c>CsiApp</c> or <c>CsiMetrics</c>.
/// </summary>
public static class Ocfs2App
{
    internal static readonly TimeSpan IdleConnectionTimeout = TimeSpan.FromDays(365);

    public static WebApplication Build(Ocfs2Options options, Action<ILoggingBuilder>? configureLogging = null, Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ApplicationName = typeof(Ocfs2App).Assembly.GetName().Name });
        var binding = new UnixSocketBinding(options.SocketPath, UnixSocketTakeover.BindPathFor(options.SocketPath));
        builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.KeepAliveTimeout = IdleConnectionTimeout;
            kestrel.ListenUnixSocket(binding.BindPath, listen => listen.Protocols = HttpProtocols.Http2);
            if (options.HttpPort != 0)
            {
                kestrel.ListenAnyIP(options.HttpPort, listen => listen.Protocols = HttpProtocols.Http1);
            }
        });

        ConfigureLogging(builder.Logging, options.LogLevel);
        configureLogging?.Invoke(builder.Logging);

        var services = builder.Services;
        services.Configure<HostOptions>(host => host.ShutdownTimeout = options.ShutdownTimeout);
        services.AddSingleton(options);
        services.AddSingleton(binding);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<DetachedOperations>();
        services.AddHostedService<UnixSocketPreparation>();
        services.AddHostedService<DetachedOperationsDrain>();
        services.AddMetrics();
        services.AddSingleton(sp => new Ocfs2Metrics(sp.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));
        services.AddSingleton(sp => new Ocfs2PrometheusExporter(sp.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));
        services.AddGrpc(grpc => grpc.Interceptors.Add<Ocfs2CallLogging>());

        if (options.Mode == Ocfs2Mode.Node)
        {
            AddNodeServices(services, options);
        }

        configureServices?.Invoke(services);

        var app = builder.Build();
        app.Services.GetRequiredService<Ocfs2PrometheusExporter>();
        app.Services.GetRequiredService<Ocfs2Metrics>();
        UseHttpEndpoints(app, options.HttpPort);
        app.MapGrpcService<Ocfs2IdentityService>();
        if (options.Mode == Ocfs2Mode.Node)
        {
            app.MapGrpcService<Ocfs2ControllerService>();
            app.MapGrpcService<Ocfs2NodeService>();
        }
        else
        {
            app.MapGrpcService<Ocfs2ResizerControllerService>();
            app.MapGrpcService<Ocfs2ResizerNodeService>();
        }

        return app;
    }

    /// <summary>Node mode: the agent client (existing public types), the device layer, the o2cb manager and the node RPCs.</summary>
    internal static void AddNodeServices(IServiceCollection services, Ocfs2Options options)
    {
        AddAgent(services, options);
        services.AddSingleton<IExec>(sp => new ProcessExec(Ocfs2Tools.All, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IBlockDeviceLocator>(new SysfsBlockDeviceLocator(options.SysfsRoot));
        services.AddSingleton<IBlockDeviceIo, LinuxBlockDeviceIo>();
        services.AddSingleton<IDeviceInspector>(sp => new DeviceInspector(
            sp.GetRequiredService<IBlockDeviceIo>(), sp.GetRequiredService<IExec>(), sp.GetRequiredService<IHostApplicationLifetime>()));
        services.AddSingleton<IMounter>(sp => new Mounter(sp.GetRequiredService<IExec>()));
        services.AddSingleton<IDiskIdentityProbe>(new SysfsDiskIdentityProbe(options.SysfsRoot));
        services.AddSingleton<IVolumeHealthProbe>(new LinuxVolumeHealthProbe(options.SysfsRoot));
        services.AddSingleton(sp => new VolumeLocks(options.PluginDir, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<VolumeOperations>();
        services.AddSingleton<IOcfs2Operations, Ocfs2Operations>();
        services.AddSingleton<IConfigfs>(new LinuxConfigfs(options.ConfigfsRoot));
        services.AddSingleton<IMountScanner>(new ProcMountScanner(options.ProcRoot));
        services.AddSingleton<INodeHost, LinuxNodeHost>();
        services.AddSingleton(sp => KubernetesApi.InCluster(sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<INodeLeases>(sp => KubernetesNodeLeases.InCluster(options.Namespace, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IOcfs2Events>(sp => new Ocfs2Events(
            sp.GetRequiredService<KubernetesApi>(), options.NodeName, options.Namespace, sp.GetRequiredService<Ocfs2Metrics>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<Ocfs2Events>>()));
        services.AddSingleton<O2cbState>();
        services.AddSingleton(O2cbTimings.Default);
        services.AddSingleton(sp => new ClaimedFormat(
            sp.GetRequiredService<ISharedAgentClient>(), sp.GetRequiredService<IDeviceInspector>(), sp.GetRequiredService<IOcfs2Operations>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<ClaimedFormat>>()));
        services.AddSingleton<O2cbManager>();
        services.AddSingleton<INodeSizeReporter>(sp => sp.GetRequiredService<O2cbManager>());
        services.AddHostedService(sp => sp.GetRequiredService<O2cbManager>());
        services.AddSingleton<ClusterLeaver>();
        services.AddHostedService<LeaveOnShutdown>();
        services.AddSingleton(sp => new Ocfs2Stager(
            sp.GetRequiredService<ISharedAgentClient>(), sp.GetRequiredService<O2cbState>(), sp.GetRequiredService<INodeSizeReporter>(),
            sp.GetRequiredService<IBlockDeviceLocator>(), sp.GetRequiredService<IDeviceInspector>(), sp.GetRequiredService<IMounter>(),
            sp.GetRequiredService<IOcfs2Operations>(), sp.GetRequiredService<ClaimedFormat>(), sp.GetRequiredService<IDiskIdentityProbe>(),
            sp.GetRequiredService<VolumeOperations>(), options.DiskIdentity, DeviceWaitOptions.Default, sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IOcfs2Events>(), sp.GetRequiredService<ILogger<Ocfs2Stager>>(), options.KubeletDir));
        services.AddSingleton<Ocfs2Unstager>();
        services.AddSingleton<Ocfs2Publisher>();
        services.AddSingleton<Ocfs2Stats>();
        services.AddSingleton(GrowTimings.Default);
        services.AddSingleton<Ocfs2Expander>();
        services.AddSingleton(sp => new Ocfs2NodeInfo(
            sp.GetRequiredService<O2cbState>(), sp.GetRequiredService<AgentHandshakeCache>(), options.MaxVolumesPerNode, sp.GetRequiredService<IOcfs2Events>()));
        services.AddSingleton<Ocfs2Provisioner>();
        services.AddSingleton<INodeVolumesSource>(sp => new KubernetesNodeVolumes(options.NodeName, sp.GetRequiredService<KubernetesApi>()));
        services.AddHostedService<Ocfs2OrphanCheck>();
        services.AddSingleton<Ocfs2Readiness>();
    }

    /// <summary>The agent: the existing pool, key reader, handshake client (no metrics: <c>CsiMetrics</c> is never built here), cache and readiness loop.</summary>
    internal static void AddAgent(IServiceCollection services, Ocfs2Options options)
    {
        services.AddSingleton(options.AgentClient);
        services.AddSingleton<IAgentTransport>(new VsockAgentTransport(options.AgentPort));
        services.AddSingleton(sp => new AgentKeyReader(options.KeyFile!, sp.GetRequiredService<TimeProvider>(), options.AgentClient.InvalidKeyRetryInterval));
        services.AddSingleton(sp => new AgentConnectionPool(
            sp.GetRequiredService<IAgentTransport>(), sp.GetRequiredService<AgentKeyReader>(), sp.GetRequiredService<AgentClientOptions>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<AgentConnectionPool>>()));
        services.AddSingleton<IAgentClient>(sp => new AgentClient(sp.GetRequiredService<AgentConnectionPool>(), sp.GetRequiredService<AgentClientOptions>(), metrics: null));
        services.AddSingleton<ISharedAgentClient>(sp => new SharedAgentClient(
            sp.GetRequiredService<AgentConnectionPool>(), sp.GetRequiredService<AgentClientOptions>(), sp.GetService<Ocfs2Metrics>()));
        services.AddSingleton<AgentHandshakeCache>();
        services.AddSingleton<AgentReadinessLoop>();
        services.AddHostedService(sp => sp.GetRequiredService<AgentReadinessLoop>());
    }

    private static void UseHttpEndpoints(WebApplication app, int port)
    {
        if (port == 0)
        {
            return;
        }

        app.Use(async (context, next) =>
        {
            if (context.Connection.LocalPort != port)
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            switch (context.Request.Path.Value)
            {
                case "/readyz":
                    var reasons = context.RequestServices.GetService<Ocfs2Readiness>()?.Reasons() ?? [];
                    context.Response.StatusCode = reasons.Count == 0 ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;
                    context.Response.ContentType = "text/plain; charset=utf-8";
                    await context.Response.WriteAsync(reasons.Count == 0 ? "ok\n" : string.Concat(reasons.Select(r => r + "\n")), Encoding.UTF8).ConfigureAwait(false);
                    return;
                case "/metrics":
                    context.Response.ContentType = Ocfs2PrometheusExporter.ContentType;
                    await context.Response.WriteAsync(context.RequestServices.GetRequiredService<Ocfs2PrometheusExporter>().Render(), Encoding.UTF8).ConfigureAwait(false);
                    return;
                default:
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
            }
        });
    }

    /// <summary>Exit codes: 0 clean shutdown, --help, or (leave mode) left; 1 invalid settings, failure or a refused leave; 3 (leave mode) stayed: volumes still mounted.</summary>
    public static async Task<int> RunAsync(string[] args)
    {
        if (args is ["--help" or "-h"])
        {
            await Console.Out.WriteLineAsync(Ocfs2OptionsLoader.Usage);
            return 0;
        }

        var environment = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>().Select(e => KeyValuePair.Create((string)e.Key, (string?)e.Value));
        var loaded = Ocfs2OptionsLoader.Load(args, environment).Value;
        if (loaded is Ocfs2OptionsInvalid invalid)
        {
            foreach (var error in invalid.Errors)
            {
                await Console.Error.WriteLineAsync($"HyperVolume.Csi.Ocfs2: {error}");
            }

            await Console.Error.WriteLineAsync(Ocfs2OptionsLoader.Usage);
            return 1;
        }

        var options = (Ocfs2Options)loaded!;
        if (options.Mode == Ocfs2Mode.Leave)
        {
            return await LeaveModeAsync(options).ConfigureAwait(false);
        }

        await using var app = Build(options);
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("HyperVolume.Csi.Ocfs2");
        logger.LogInformation("HyperVolume OCFS2 driver {Version} starting in {Mode} mode on {SocketPath}, /readyz and /metrics on port {Port}",
            Ocfs2Driver.VendorVersion, options.Mode, options.SocketPath, options.HttpPort.ToString(CultureInfo.InvariantCulture));
        try
        {
            await app.RunAsync();
            return 0;
        }
        catch (Exception e)
        {
            logger.LogCritical(e, "The OCFS2 driver stopped: {Error}", e.Message);
            return 1;
        }
    }

    /// <summary><c>--mode leave</c> (plan 07 D11a): a one-shot pod pinned to the node; takes the node lock, leaves, exits.</summary>
    internal static async Task<int> LeaveModeAsync(Ocfs2Options options)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => ConfigureLogging(logging, options.LogLevel));
        services.AddSingleton(options);
        services.AddSingleton(TimeProvider.System);
        AddAgent(services, options);
        services.AddSingleton<IExec>(sp => new ProcessExec(Ocfs2Tools.All, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IConfigfs>(new LinuxConfigfs(options.ConfigfsRoot));
        services.AddSingleton<IMountScanner>(new ProcMountScanner(options.ProcRoot));
        services.AddSingleton<INodeHost, LinuxNodeHost>();
        services.AddSingleton(sp => new ClusterLeaver(
            sp.GetRequiredService<IMountScanner>(), sp.GetRequiredService<IConfigfs>(), sp.GetRequiredService<INodeHost>(),
            sp.GetRequiredService<ISharedAgentClient>(), null, sp.GetRequiredService<ILogger<ClusterLeaver>>()));
        await using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("HyperVolume.Csi.Ocfs2.Leave");
        using var nodeLock = await NodeLock.AcquireAsync(options.NodeLockPath, TimeSpan.FromSeconds(130), TimeProvider.System, logger, CancellationToken.None).ConfigureAwait(false);
        if (nodeLock is null)
        {
            logger.LogError("Another OCFS2 driver on this node holds {Lock}: it is running, so it leaves by itself on SIGTERM", options.NodeLockPath);
            return 1;
        }

        string? storageId = null;
        var handshake = await provider.GetRequiredService<IAgentClient>().HandshakeAsync(CancellationToken.None).ConfigureAwait(false);
        if (handshake.Value is HandshakeResponse { StorageId: { } id })
        {
            storageId = id.ToString("D");
        }
        else
        {
            logger.LogWarning("The agent can't be asked for the storage ID; the heartbeat volume stays attached (harmless)");
        }

        if (provider.GetRequiredService<INodeHost>() is { } host && (await host.EnsureFilesystemsAsync(CancellationToken.None).ConfigureAwait(false)).Value is HostStepFailed fs)
        {
            logger.LogWarning("configfs/dlmfs: {Reason}", fs.Reason);
        }

        // The record's cluster name (the record wins over the Helm seed), else the single cluster in configfs.
        string? clusterName = null;
        if (storageId is not null
            && Ocfs2ErrorMapping.TryGet(await provider.GetRequiredService<ISharedAgentClient>().GetClusterRecordAsync(storageId, CancellationToken.None).ConfigureAwait(false), out var recordReply, out _))
        {
            clusterName = recordReply.Record?.ClusterName;
        }

        var outcome = await provider.GetRequiredService<ClusterLeaver>().LeaveAsync(clusterName, storageId, CancellationToken.None, singleClusterFallback: true).ConfigureAwait(false);
        switch (outcome.Value)
        {
            case LeftCluster left:
                logger.LogInformation("Left: {Detail}", left.Detail);
                return 0;
            case StayedInCluster stayed:
                logger.LogWarning("Not left: {Reason}", stayed.Reason);
                return 3;
            case LeaveRefused refused:
                logger.LogError("Leave refused: {Reason}", refused.Reason);
                return 1;
            default:
                return 1;
        }
    }

    internal static void ConfigureLogging(ILoggingBuilder logging, LogLevel level)
    {
        logging.AddJsonConsole(json =>
        {
            json.UseUtcTimestamp = true;
            json.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
            json.IncludeScopes = false;
        });
        logging.SetMinimumLevel(level);
        logging.AddFilter("Grpc", level > LogLevel.Information ? level : LogLevel.Information);
        logging.AddFilter("Microsoft", level > LogLevel.Warning ? level : LogLevel.Warning);
        logging.AddFilter("Microsoft.Hosting.Lifetime", level > LogLevel.Information ? level : LogLevel.Information);
    }
}

/// <summary>/readyz: the agent answers (handshake ready) and OCFS2 is up on this node.</summary>
public sealed class Ocfs2Readiness(AgentHandshakeCache handshakes, O2cbState o2cb)
{
    public IReadOnlyList<string> Reasons()
    {
        var reasons = new List<string>();
        if (!handshakes.IsReady)
        {
            reasons.Add("agent: " + handshakes.Readiness.Reason);
        }

        if (!o2cb.IsReady)
        {
            reasons.Add("ocfs2: " + o2cb.Reason);
        }

        return reasons;
    }
}

/// <summary>
/// The OCFS2 orphan check (plan 07 D12): the existing <see cref="OrphanRules"/> predicate over the shared disks attached
/// per <c>getSharedNodeStatus</c>, except the heartbeat volume; events only, nothing is ever detached.
/// </summary>
public sealed class Ocfs2OrphanCheck(
    O2cbState o2cb, O2cbManager manager, IBlockDeviceLocator locator, IMounter mounter, VolumeLocks locks, VolumeOperations operations,
    INodeVolumesSource nodeVolumes, IOcfs2Events events, Ocfs2Metrics metrics, TimeProvider time, ILogger<Ocfs2OrphanCheck> logger) : BackgroundService
{
    public static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, time, stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(Interval, time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task<IReadOnlyList<string>> RunOnceAsync(CancellationToken ct)
    {
        if (!o2cb.IsReady || o2cb.StorageId is not { } storageId
            || (await manager.NodeStatusAsync(storageId, force: true, ct).ConfigureAwait(false)).Value is not SharedNodeStatusResponse status)
        {
            return [];
        }

        var inUse = (await nodeVolumes.GetVolumesInUseAsync(ct).ConfigureAwait(false)).Value as VolumesInUse;
        var orphans = new List<string>();
        foreach (var disk in status.SharedDisks.Where(d => d.Kind != SharedVolumeKind.O2hb && d.Name is not null))
        {
            var volumeId = Ocfs2VolumeIds.Format(storageId, disk.Name!);
            bool? mounted = null;
            if (disk.ControllerVmbusId is { } vmbus && locator.Locate(vmbus, disk.ControllerLocation).Value is BlockDevice device)
            {
                mounted = (await mounter.MountsOfAsync(device.Number, ct).ConfigureAwait(false)).Value is DeviceMounts mounts ? mounts.Entries.Count > 0 : null;
            }

            var facts = new OrphanFacts(mounted, locks.IsHeld(volumeId) || operations.IsRunning(volumeId),
                inUse is null ? null : inUse.Names.Contains(OrphanRules.VolumesInUseName(Ocfs2Driver.Name, volumeId)));
            if (OrphanRules.IsOrphan(facts))
            {
                orphans.Add(volumeId);
                events.Report(Ocfs2EventReasons.Orphan,
                    $"OCFS2 volume {volumeId} is attached to this VM (SCSI LUN {disk.ControllerLocation}) but nothing uses it; runbook §OCFS2 (stuck holder)");
            }
        }

        metrics.SetOrphans(orphans.Count);
        if (orphans.Count > 0)
        {
            logger.LogWarning("{Count} orphaned OCFS2 volume(s): {Volumes}", orphans.Count, string.Join(", ", orphans));
        }

        return orphans;
    }
}
