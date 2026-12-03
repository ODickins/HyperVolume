using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Storage;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Agent.Tests;

public sealed class VhdRootProbeTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void MissingFolder_IsUnavailable()
    {
        var result = new VhdRootProbe().Probe(_temp.Combine("missing"));

        Assert.Contains("does not exist", Assert.IsType<VhdRootUnavailable>(result.Value).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void FolderWithoutMarker_IsUnavailable()
    {
        var result = new VhdRootProbe().Probe(_temp.Path);

        Assert.Contains(VhdRootMarker.FileName, Assert.IsType<VhdRootUnavailable>(result.Value).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void MarkedWritableFolder_IsReady_AndLeavesNoProbeFiles()
    {
        File.WriteAllText(VhdRootMarker.PathFor(_temp.Path), "");

        var result = new VhdRootProbe().Probe(_temp.Path);

        Assert.Equal(_temp.Path, Assert.IsType<VhdRootReady>(result.Value).Path);
        Assert.Equal([VhdRootMarker.PathFor(_temp.Path)], Directory.GetFiles(_temp.Path));
    }

    [Fact]
    public void Unavailable_MapsToVhdRootUnavailableError()
    {
        var error = new VhdRootUnavailable(@"C:\x", "offline").ToProtocolError();

        Assert.Equal(ErrorCode.VhdRootUnavailable, error.Code);
        Assert.Equal(VhdRootUnavailable.WireMessage, error.Message);
        Assert.DoesNotContain("offline", error.Message, StringComparison.Ordinal); // the reason is for the agent log
        Assert.DoesNotContain(@"C:\x", error.Message, StringComparison.Ordinal);
    }
}

public class VhdRootMonitorTests
{
    private sealed class ScriptedProbe(params bool[] availability) : IVhdRootProbe
    {
        private int _index;

        public VhdRootCheck Probe(string root) =>
            availability[Math.Min(_index++, availability.Length - 1)]
                ? new VhdRootReady(root)
                : new VhdRootUnavailable(root, $"down #{_index}");
    }

    private static (VhdRootMonitor Monitor, ListLogger<VhdRootMonitor> Log) Create(string vhdRoot, params bool[] availability)
    {
        var log = new ListLogger<VhdRootMonitor>();
        var monitor = new VhdRootMonitor(new AgentOptions { VhdRoot = vhdRoot }, new ScriptedProbe(availability), TimeProvider.System, log);
        return (monitor, log);
    }

    private static async Task CheckTimes(VhdRootMonitor monitor, int times)
    {
        for (var i = 0; i < times; i++)
        {
            await monitor.CheckAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void BeforeFirstCheck_IsUnavailable()
    {
        var (monitor, _) = Create(@"C:\root", true);

        Assert.False(monitor.IsAvailable);
        Assert.Null(monitor.LastChecked);
        Assert.IsType<VhdRootUnavailable>(monitor.RequireAvailable().Value);
    }

    [Fact]
    public async Task AvailableAtStartup_LogsOneInformationLine()
    {
        var (monitor, log) = Create(@"C:\root", true);

        await CheckTimes(monitor, 5);

        Assert.True(monitor.IsAvailable);
        Assert.NotNull(monitor.LastChecked);
        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
    }

    [Fact]
    public async Task LongOutage_LogsOnlyTransitions()
    {
        var (monitor, log) = Create(@"C:\root", true, false, false, false, false, true, true);

        await CheckTimes(monitor, 7);

        Assert.Equal(
            [LogLevel.Information, LogLevel.Warning, LogLevel.Information],
            log.Entries.Select(e => e.Level));
        Assert.Contains("became unavailable", log.Entries[1].Message, StringComparison.Ordinal);
        Assert.Contains("available again", log.Entries[2].Message, StringComparison.Ordinal);
        Assert.True(monitor.IsAvailable);
    }

    [Fact]
    public async Task UnavailableAtStartup_LogsOneWarning()
    {
        var (monitor, log) = Create(@"C:\root", false);

        await CheckTimes(monitor, 3);

        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.IsType<VhdRootUnavailable>(monitor.Current.Value);
    }

    [Fact]
    public async Task NotConfigured_IsUnavailableWithoutProbing()
    {
        var (monitor, log) = Create("", true);

        await CheckTimes(monitor, 2);

        Assert.Null(monitor.Path);
        Assert.Contains("not configured", Assert.IsType<VhdRootUnavailable>(monitor.Current.Value).Reason, StringComparison.Ordinal);
        Assert.Single(log.Entries);
    }

    [Fact]
    public async Task ThrowingProbe_IsUnavailableNotFatal()
    {
        var monitor = new VhdRootMonitor(new AgentOptions { VhdRoot = @"C:\root" }, new ThrowingProbe(), TimeProvider.System, new ListLogger<VhdRootMonitor>());

        await monitor.CheckAsync(CancellationToken.None);

        Assert.Contains("boom", Assert.IsType<VhdRootUnavailable>(monitor.Current.Value).Reason, StringComparison.Ordinal);
    }

    private sealed class ThrowingProbe : IVhdRootProbe
    {
        public VhdRootCheck Probe(string root) => throw new InvalidOperationException("boom");
    }
}
