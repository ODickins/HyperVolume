extern alias driver;

using System.Collections.Concurrent;
using System.Net.Sockets;
using driver::HyperVolume.Csi.Configuration;
using driver::HyperVolume.Csi.Hosting;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Tests;

/// <summary>A short temporary folder (Unix socket paths are limited to 107 bytes), deleted on dispose.</summary>
public sealed class TempFolder : IDisposable
{
    public TempFolder()
    {
        var root = System.IO.Path.GetTempPath().Length <= 40 ? System.IO.Path.GetTempPath() : "/tmp/";
        Path = Directory.CreateDirectory(System.IO.Path.Combine(root, "hvcsi-" + Guid.NewGuid().ToString("N")[..10])).FullName;
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

public static class Repo
{
    public static DirectoryInfo Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(System.IO.Path.Combine(dir.FullName, "HyperVolume.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir;
    }
}

public static class Options
{
    public static CsiOptions Load(params string[] args) => Load(args, []);

    public static CsiOptions Load(string[] args, Dictionary<string, string?> environment) =>
        CsiOptionsLoader.Load(args, environment).Value switch
        {
            CsiOptions options => options,
            CsiOptionsInvalid invalid => throw new Xunit.Sdk.XunitException("Invalid options: " + string.Join(" | ", invalid.Errors)),
            _ => throw new InvalidOperationException(),
        };

    public static IReadOnlyList<string> Errors(params string[] args) => Errors(args, []);

    public static IReadOnlyList<string> Errors(string[] args, Dictionary<string, string?> environment) =>
        CsiOptionsLoader.Load(args, environment).Value switch
        {
            CsiOptionsInvalid invalid => invalid.Errors,
            _ => throw new Xunit.Sdk.XunitException("Expected the options to be invalid."),
        };
}

/// <summary>Collects every log entry: rendered message plus each structured value.</summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _entries = new();

    public IReadOnlyCollection<string> Entries => _entries;

    public string Everything => string.Join('\n', _entries);

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _entries);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(string category, ConcurrentQueue<string> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(' ', pairs.Select(p => $"{p.Key}={p.Value}"))
                : string.Empty;
            entries.Enqueue($"{logLevel} {category}: {formatter(state, exception)} [{values}] {exception}");
        }
    }
}

/// <summary>The real driver host on a temporary Unix socket, plus a gRPC channel to it.</summary>
public sealed class RunningDriver : IAsyncDisposable
{
    private RunningDriver(WebApplication app, string socketPath, CapturingLoggerProvider logs)
    {
        App = app;
        SocketPath = socketPath;
        Logs = logs;
        Channel = ChannelTo(socketPath);
    }

    public WebApplication App { get; }

    public string SocketPath { get; }

    public CapturingLoggerProvider Logs { get; }

    public GrpcChannel Channel { get; }

    public static Task<RunningDriver> StartAsync(TempFolder folder, string mode, params string[] extraArgs) =>
        StartAsync(folder, mode, configureServices: null, extraArgs);

    /// <param name="configureServices">Replaces driver services, e.g. the agent transport (node mode).</param>
    public static async Task<RunningDriver> StartAsync(TempFolder folder, string mode, Action<IServiceCollection>? configureServices, params string[] extraArgs)
    {
        var args = new List<string> { "--mode", mode, "--endpoint", $"unix://{folder.File("csi.sock")}" };
        if (mode == "node" && !extraArgs.Contains("--key-file"))
        {
            var keyFile = folder.File("authKey");
            await File.WriteAllTextAsync(keyFile, "not-a-real-key");
            args.AddRange(["--key-file", keyFile]);
        }

        // Tests run in parallel: no shared /readyz port unless a test asks for one (FreeTcpPort).
        if (!extraArgs.Contains("--http-port"))
        {
            args.AddRange(["--http-port", "0"]);
        }

        args.AddRange(extraArgs);
        var options = Options.Load([.. args]);
        var logs = new CapturingLoggerProvider();
        var app = CsiApp.Build(options, logging => logging.AddProvider(logs), configureServices);
        await app.StartAsync();
        return new RunningDriver(app, options.SocketPath, logs);
    }

    /// <summary>A TCP port nothing listens on right now (for a test's <c>--http-port</c>).</summary>
    public static int FreeTcpPort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    public static GrpcChannel ChannelTo(string socketPath)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, cancellationToken) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };

        // The host name is irrelevant over a Unix socket; http:// means h2c with prior knowledge.
        return GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler });
    }

    public async ValueTask DisposeAsync()
    {
        Channel.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
    }
}

/// <summary>
/// The driver and these tests are Linux-only (Unix sockets, SIGTERM, Linux paths). On other hosts (build.ps1 on the
/// Windows build machine runs the whole solution) the tests are skipped, not failed.
/// </summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Linux-only: the CSI driver runs in a Linux node VM.";
        }
    }
}

/// <inheritdoc cref="LinuxFactAttribute"/>
public sealed class LinuxTheoryAttribute : TheoryAttribute
{
    public LinuxTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Linux-only: the CSI driver runs in a Linux node VM.";
        }
    }
}
