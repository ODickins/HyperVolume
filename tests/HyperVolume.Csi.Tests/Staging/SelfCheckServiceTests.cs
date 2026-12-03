extern alias driver;

using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Staging;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Tests.Staging;

/// <summary>The startup self-check is run once at startup, logged (an Error per problem) and kept for readiness.</summary>
public sealed class SelfCheckServiceTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly CapturingLoggerProvider _logs = new();

    public void Dispose() => _folder.Dispose();

    [LinuxFact]
    public async Task Failure_LogsEveryProblem_AndIsKept()
    {
        var mountInfo = _folder.File("mountinfo");
        await File.WriteAllTextAsync(mountInfo, "22 1 0:21 / /dev rw,nosuid - tmpfs tmpfs rw\n");
        var state = new SelfCheckState();
        using var loggers = LoggerFactory.Create(l => l.AddProvider(_logs));
        var sink = new FakeEventSink();
        using var metrics = new driver::HyperVolume.Csi.Hosting.CsiMetrics();
        using var events = new NodeEvents(sink, metrics, NodeEventOptions.Default, TimeProvider.System, loggers.CreateLogger<NodeEvents>());
        await events.StartAsync(CancellationToken.None);
        var service = new SelfCheckService(
            new StartupSelfCheck(mountInfo), Options.Load("--mode", "resizer", "--kubelet-dir", _folder.File("nokubelet")), state,
            loggers.CreateLogger<SelfCheckService>(), events);

        await service.StartAsync(CancellationToken.None);

        Assert.False(state.Passed);
        var failed = Assert.IsType<SelfCheckFailed>(state.Result!.Value.Value);
        Assert.Equal(2, failed.Problems.Count);
        Assert.Equal(3, _logs.Entries.Count(e => e.StartsWith("Error", StringComparison.Ordinal)));
        await AgentHarness.Eventually(() => sink.Events.Count == 1, "the SelfCheckFailed event");
        Assert.Equal(NodeEventReasons.SelfCheckFailed, sink.Events.Single().Reason);
        Assert.Contains(failed.Problems[0], sink.Events.Single().Message, StringComparison.Ordinal);
        await events.StopAsync(CancellationToken.None);
    }

    [LinuxFact]
    public void BeforeItRuns_ItHasntPassed() => Assert.False(new SelfCheckState().Passed);
}
