using System.Collections;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Configuration;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Provisioning;
using HyperVolume.Csi.Services;
using HyperVolume.Csi.Staging;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace HyperVolume.Csi.Hosting;

/// <summary>Builds and runs the driver: one gRPC server on a Unix socket; the mode decides which services are mapped.</summary>
public static class CsiApp
{
    /// <summary>How long Kestrel keeps an idle connection: long enough that a sidecar's connection never idles out.</summary>
    internal static readonly TimeSpan IdleConnectionTimeout = TimeSpan.FromDays(365);

    /// <param name="configureLogging">Tests add a capturing provider here; production passes nothing.</param>
    /// <param name="configureServices">Tests replace services here (the agent transport, the clock); production passes nothing.</param>
    public static WebApplication Build(CsiOptions options, Action<ILoggingBuilder>? configureLogging = null, Action<IServiceCollection>? configureServices = null)
    {
        // Empty builder: no appsettings.json, no ASPNETCORE_* variables, no default URLs. Settings come only from
        // CsiOptionsLoader, and the only endpoint is the CSI socket.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ApplicationName = typeof(CsiApp).Assembly.GetName().Name });

        var binding = new UnixSocketBinding(options.SocketPath, UnixSocketTakeover.BindPathFor(options.SocketPath));
        builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;

            // Don't close idle connections. The CSI sidecars (provisioner, resizer) hold one gRPC connection for their
            // whole life and exit when it goes away; Kestrel's default (130 s) closed it after every quiet spell, so the
            // first volume operation afterwards restarted the sidecar ("Lost connection to CSI driver, exiting") and
            // waited out its back-off. A long finite value, not Timeout.InfiniteTimeSpan: Kestrel stores that as
            // TimeSpan.MaxValue and its HTTP/2 idle check then fires on the next heartbeat (seen on real hosts: closed
            // ~1 s after the last stream). Server-wide, so the HTTP/1 /readyz and /metrics port keeps idle
            // connections too; its clients (kubelet probes, Prometheus) close or reuse theirs.
            kestrel.Limits.KeepAliveTimeout = IdleConnectionTimeout;
            kestrel.ListenUnixSocket(binding.BindPath, listen => listen.Protocols = HttpProtocols.Http2);
            if (options.HttpPort != 0)
            {
                // /readyz and /metrics (HttpEndpoints), on the pod network; HTTP/1.1 for kubelet probes and Prometheus.
                kestrel.ListenAnyIP(options.HttpPort, listen => listen.Protocols = HttpProtocols.Http1);
            }
        });

        ConfigureLogging(builder.Logging, options.LogLevel);
        configureLogging?.Invoke(builder.Logging);

        builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = options.ShutdownTimeout);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(binding);
        builder.Services.AddSingleton<DetachedOperations>();
        builder.Services.AddHostedService<UnixSocketPreparation>();
        builder.Services.AddHostedService<DetachedOperationsDrain>();
        builder.Services.AddMetrics();
        builder.Services.AddSingleton(sp => new CsiMetrics(sp.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));
        builder.Services.AddSingleton(sp => new PrometheusExporter(sp.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));
        builder.Services.AddGrpc(grpc => grpc.Interceptors.Add<CallLoggingInterceptor>());

        // Node mode only: the resizer never opens vsock or reads the key file.
        if (options.Mode == CsiMode.Node)
        {
            builder.Services.AddAgentClient(options);
            builder.Services.AddDeviceLayer(options);
            builder.Services.AddNodeStaging(options);
            builder.Services.AddVolumeProvisioning(options);
        }

        configureServices?.Invoke(builder.Services);

        var app = builder.Build();

        // The exporter listens from the start, so nothing recorded before the first scrape is missed.
        app.Services.GetRequiredService<PrometheusExporter>();
        app.UseHttpEndpoints(options.HttpPort);
        app.MapGrpcService<IdentityService>();
        switch (options.Mode)
        {
            case CsiMode.Node:
                app.MapGrpcService<ControllerService>();
                app.MapGrpcService<NodeService>();
                break;
            case CsiMode.Resizer:
                app.MapGrpcService<ResizerControllerService>();
                app.MapGrpcService<ResizerNodeService>();
                break;
        }

        return app;
    }

    /// <summary>Exit codes: 0 after a clean shutdown (SIGTERM) or <c>--help</c>, 1 for invalid settings or a failed start.</summary>
    public static async Task<int> RunAsync(string[] args)
    {
        if (args is ["--help" or "-h"])
        {
            await Console.Out.WriteLineAsync(CsiOptionsLoader.Usage);
            return 0;
        }

        var environment = Environment.GetEnvironmentVariables()
            .Cast<DictionaryEntry>()
            .Select(e => KeyValuePair.Create((string)e.Key, (string?)e.Value));

        var loaded = CsiOptionsLoader.Load(args, environment).Value;
        if (loaded is CsiOptionsInvalid invalid)
        {
            foreach (var error in invalid.Errors)
            {
                await Console.Error.WriteLineAsync($"HyperVolume.Csi: {error}");
            }

            await Console.Error.WriteLineAsync(CsiOptionsLoader.Usage);
            return 1;
        }

        var options = (CsiOptions)loaded!;

        await using var app = Build(options);
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("HyperVolume.Csi");
        logger.LogInformation(
            "HyperVolume CSI {Version} starting in {Mode} mode on {SocketPath}, /readyz and /metrics: {Http}",
            PluginInfo.VendorVersion, options.Mode, options.SocketPath, options.HttpPort == 0 ? "off (--http-port 0)" : "port " + options.HttpPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (options.KeyFileIgnored)
        {
            logger.LogWarning("--key-file is ignored in resizer mode (the resizer never talks to the agent)");
        }

        try
        {
            await app.RunAsync();
            return 0;
        }
        catch (Exception e)
        {
            logger.LogCritical(e, "The CSI driver stopped: {Error}", e.Message);
            return 1;
        }
    }

    private static void ConfigureLogging(ILoggingBuilder logging, LogLevel level)
    {
        logging.AddJsonConsole(json =>
        {
            json.UseUtcTimestamp = true;
            json.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
            json.IncludeScopes = false;
        });
        logging.SetMinimumLevel(level);

        // Framework categories stay quiet whatever --log-level says: gRPC and Kestrel debug output adds nothing about
        // the driver, and nothing below Information may ever describe a request's contents.
        logging.AddFilter("Grpc", Max(level, LogLevel.Information));
        logging.AddFilter("Microsoft", Max(level, LogLevel.Warning));
        logging.AddFilter("Microsoft.Hosting.Lifetime", Max(level, LogLevel.Information));
    }

    private static LogLevel Max(LogLevel a, LogLevel b) => a > b ? a : b;
}
