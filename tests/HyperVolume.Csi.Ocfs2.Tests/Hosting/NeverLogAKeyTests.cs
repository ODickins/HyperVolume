using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Csi.Ocfs2.Hosting;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Tests.O2cb;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Ocfs2.Tests.Hosting;

/// <summary>
/// "Never log a key" for the OCFS2 driver, mirroring the existing driver's <c>NeverLogAKeyTests</c>: a source scan of
/// <c>src/HyperVolume.Csi.Ocfs2</c> (no destructuring, no request/response objects, secrets, key or token material in a
/// logging call, no interpolated templates) and a node-mode run at Trace against the fake agent, its every log line
/// scanned for any 8-character piece of the key.
/// </summary>
public sealed partial class NeverLogAKeyTests
{
    [LinuxFact]
    public void Ocfs2Source_NeverLogsMessagesOrSecrets()
    {
        var source = Path.Combine(RepoRoot(), "src", "HyperVolume.Csi.Ocfs2");
        var files = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("/bin/", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(files);

        var offending = new List<string>();
        foreach (var file in files)
        {
            var text = string.Join('\n', File.ReadLines(file).Select(l => l.TrimStart().StartsWith("//", StringComparison.Ordinal) ? string.Empty : l));
            foreach (Match m in Regex.Matches(text, @"\{@|JsonFormatter"))
            {
                offending.Add($"{file}: {m.Value}");
            }

            foreach (Match call in LogCall().Matches(text))
            {
                if (Offence(call.Groups["args"].Value) is { } offence)
                {
                    offending.Add($"{file}: {offence}: {call.Value[..Math.Min(120, call.Value.Length)]}");
                }
            }
        }

        Assert.Empty(offending);
    }

    [LinuxTheory]
    [InlineData("""logger.LogInformation("Key {Key}", key);""")]
    [InlineData("""logger.LogDebug("Got {Request}", request);""")]
    [InlineData("""logger.LogWarning("Read {Text}", File.ReadAllText(options.KeyFile));""")]
    [InlineData("""logger.LogInformation($"Stage {request}");""")]
    [InlineData("""logger.LogDebug("Token {Token}", token);""")]
    public void TheScan_CatchesTheseLines(string line) => Assert.NotNull(Offence(LogCall().Match(line).Groups["args"].Value));

    [LinuxTheory]
    [InlineData("""logger.LogInformation("Staged OCFS2 volume {VolumeId} at {StagingPath}", volumeId, stagingPath);""")]
    [InlineData("""logger.LogDebug("This node's OCFS2 Lease couldn't be published: {Reason}", failure.Reason);""")]
    public void TheScan_AllowsTheseLines(string line) => Assert.Null(Offence(LogCall().Match(line).Groups["args"].Value));

    [LinuxFact]
    public async Task NodeMode_AtTrace_NeverLogsTheKey()
    {
        const string key = "5f1c0e7a-3b9d-4c2e-8a6f-0d4b2c9e7a13";
        var dir = HostingTests.ShortDir();
        try
        {
            var model = new FakeAgentModel(TimeProvider.System);
            model.AddPool(TestIds.Pool, key);
            model.AddVm(TestIds.Vm1, "node-0", TestIds.Pool);
            await using var server = new FakeAgentServer(model, TimeProvider.System, dir);
            var socket = server.Listen(TestIds.Vm1);
            var keyFile = Path.Combine(dir, "key");
            File.WriteAllText(keyFile, key);

            var locator = new FakeLocator(model, TestIds.Vm1);
            var configfs = new FakeConfigfs();
            var host = new FakeNodeHost("vm-0", "10.0.0.1");
            var logs = new CapturingLoggerProvider();
            var options = new Ocfs2Options
            {
                Mode = Ocfs2Mode.Node, SocketPath = Path.Combine(dir, "c.sock"), KeyFile = keyFile, NodeName = "node-0", HostIp = "10.0.0.1",
                HttpPort = 0, LogLevel = LogLevel.Trace, PluginDir = Path.Combine(dir, "plugin"),
            };
            await using var app = Ocfs2App.Build(options, logging => logging.AddProvider(logs), services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAgentTransport>(new UnixSocketAgentTransport(socket)));
                services.Replace(ServiceDescriptor.Singleton<IConfigfs>(configfs));
                services.Replace(ServiceDescriptor.Singleton<INodeHost>(host));
                services.Replace(ServiceDescriptor.Singleton<IOcfs2Operations>(new FakeOperations(new FakeMounter(), locator)));
                services.Replace(ServiceDescriptor.Singleton<IBlockDeviceLocator>(locator));
                services.Replace(ServiceDescriptor.Singleton<IDeviceInspector>(new FakeInspector()));
                services.Replace(ServiceDescriptor.Singleton<HyperVolume.Csi.Ocfs2.Kubernetes.INodeLeases>(new FakeLeases()));
                services.Replace(ServiceDescriptor.Singleton(O2cbTimings.Default with
                {
                    PollInterval = TimeSpan.FromMilliseconds(100), BarrierGap = TimeSpan.Zero,
                    DeviceWait = new DeviceWaitOptions(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10)),
                }));
            });
            await app.StartAsync();
            var state = app.Services.GetRequiredService<O2cbState>();
            for (var i = 0; i < 100 && !state.IsReady; i++)
            {
                await Task.Delay(100);
            }

            Assert.True(state.IsReady, state.Reason + "\n" + string.Join("\n", logs.Lines.Where(l => !l.StartsWith("Microsoft", StringComparison.Ordinal)).Take(40)));
            await app.StopAsync();

            var everything = string.Join('\n', logs.Lines);
            Assert.NotEmpty(logs.Lines);
            for (var i = 0; i + 8 <= key.Length; i++)
            {
                Assert.DoesNotContain(key.Substring(i, 8), everything, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string? Offence(string arguments)
    {
        if (arguments.Contains("$\"", StringComparison.Ordinal) || arguments.Contains("$@\"", StringComparison.Ordinal))
        {
            return "interpolated log message";
        }

        var code = StringLiteral().Replace(arguments, "\"\"");
        return ForbiddenLogArgument().Match(code) is { Success: true } bad ? $"logs '{bad.Value}'" : null;
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "HyperVolume.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("repository root not found");
    }

    [GeneratedRegex(@"@?""(?:[^""\\]|\\.)*""")]
    private static partial Regex StringLiteral();

    [GeneratedRegex(@"\bLog(?:Trace|Debug|Information|Warning|Error|Critical)?\s*\((?<args>[^;]*)\)\s*;", RegexOptions.Singleline)]
    private static partial Regex LogCall();

    [GeneratedRegex(@"\b(?:request|response)\b(?!\.(?!ToString\b|Secrets\b)\w)|\.Secrets\b|\bsecrets?\b|\b(?:auth)?key\b|KeyFile\b|ReadAll|(?<![a-z])token|\bbearer\b|\bAuthorization\b", RegexOptions.IgnoreCase)]
    private static partial Regex ForbiddenLogArgument();

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(CapturingLoggerProvider provider, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var structured = state is IEnumerable<KeyValuePair<string, object?>> pairs ? string.Join(";", pairs.Select(p => $"{p.Key}={p.Value}")) : "";
                provider.Lines.Enqueue($"{category}: {formatter(state, exception)} | {structured} | {exception}");
            }
        }
    }
}
