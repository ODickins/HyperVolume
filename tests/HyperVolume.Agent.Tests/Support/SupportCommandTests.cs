using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Support;
using HyperVolume.Agent.Support.Collectors;
using HyperVolume.Agent.Volumes;
using Serilog;

namespace HyperVolume.Agent.Tests.Support;

/// <summary><c>HyperVolume.Agent.exe support …</c>: parsing, refusals, output and the audit log.</summary>
public sealed class SupportCommandTests : IDisposable
{
    private readonly SupportFixture _f = new();
    private readonly ListLogSink _audit = new();

    public void Dispose() => _f.Dispose();

    private async Task<CliRun> Support(bool elevated = true, IReadOnlyList<ISupportCollector>? collectors = null, params string[] args)
    {
        var capture = new CliCapture(CliMode.Plain);
        using var log = new LoggerConfiguration().WriteTo.Sink(_audit).CreateLogger();
        var code = await SupportCommand.RunAsync(args, new SupportCommandContext(_f.Environment(collectors ?? []), () => elevated, log, capture.Output, capture.Error, TimeZoneInfo.Utc, @"CONTOSO\admin1"));
        return capture.Result(code, _f.TempPath);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("help")]
    [InlineData("/?")]
    public async Task Help_IsUsageOnStdout(string form)
    {
        var run = await Support(args: [form]);
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("support snapshot [--out <folder>]", run.Output, StringComparison.Ordinal);
        Assert.Contains("[--volume <name> [--pool <pool>]]...", run.Output, StringComparison.Ordinal);
        Assert.Contains(SupportCommand.NextStep, run.Output, StringComparison.Ordinal);
        Assert.Equal("", run.Error);
    }

    [Fact]
    public async Task VerbHelp_IsUsageToo() => Assert.Equal(0, (await Support(args: ["snapshot", "--help"])).ExitCode);

    [Theory]
    [InlineData]
    [InlineData("frobnicate")]
    [InlineData("snapshot", "--bogus")]
    [InlineData("snapshot", "--pool", "prod")]
    [InlineData("list", "--x")]
    [InlineData("clean")]
    [InlineData("clean", "--confirm")]
    [InlineData("pack", "--out")]
    public async Task UsageErrors_Exit2(params string[] args)
    {
        var run = await Support(args: args);
        Assert.Equal(SupportCommand.ExitUsage, run.ExitCode);
        Assert.Contains("Usage", run.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("'PVC' is not a valid volume name", "snapshot", "--volume", "PVC")]
    [InlineData("would address the ordinary pool", "snapshot", "--volume", "pvc-a", "--pool", "_default")]
    [InlineData("--log-days takes a whole number", "snapshot", "--log-days", "0")]
    [InlineData("--timeout takes a whole number", "snapshot", "--timeout", "x")]
    [InlineData("is not a host name", "pack", "--host", "bad_name")]
    [InlineData("can't be combined", "pack", "--latest", "--since", "1d")]
    [InlineData("is not a time", "pack", "--since", "yesterday")]
    [InlineData("--older-than takes a whole number", "clean", "--older-than", "-1", "--confirm")]
    [InlineData("add --confirm to do it", "clean", "--older-than", "7")]
    public async Task OptionErrors_Exit2_WithTheReason(string reason, params string[] args)
    {
        var run = await Support(args: args);
        Assert.Equal(SupportCommand.ExitUsage, run.ExitCode);
        Assert.Contains(reason, run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NotElevated_Exit1()
    {
        var run = await Support(elevated: false, args: ["snapshot"]);
        Assert.Equal(SupportCommand.ExitFailure, run.ExitCode);
        Assert.Contains("must run elevated", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Snapshot_PrintsTheFolder_FailuresInYellow_TheNextStep_AndIsAudited()
    {
        var run = await Support(collectors: [new TestCollector("broken", (_, _, _) => throw new InvalidOperationException("no WMI"))], args: ["snapshot"]);
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("Snapshot written: <temp>/root/_support/HV01_20261204T104102000Z", Golden.Normalise(run.Output, run.TempPath), StringComparison.Ordinal);
        Assert.Contains("1 collectors: 0 ok, 0 skipped, 1 failed, 0 timed out", run.Output, StringComparison.Ordinal);
        Assert.Contains("broken failed: InvalidOperationException: no WMI", run.Output, StringComparison.Ordinal);
        Assert.Contains(SupportCommand.NextStep, run.Output, StringComparison.Ordinal);
        var audit = Assert.Single(_audit.Events);
        Assert.Contains("Support snapshot written", audit.RenderMessage(), StringComparison.Ordinal);
        Assert.Contains("CONTOSO\\admin1", audit.RenderMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Snapshot_Fallback_IsAWarning()
    {
        File.Delete(Path.Combine(_f.Root, ".hypervolume"));
        var run = await Support(args: ["snapshot"]);
        Assert.Equal(0, run.ExitCode);
        Assert.StartsWith("WARNING: written to the local folder, not the share:", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Snapshot_Refused_IsFailedOnStderr()
    {
        _f.DiskSpace.FreeBytes = 0;
        var run = await Support(args: ["snapshot"]);
        Assert.Equal(1, run.ExitCode);
        Assert.StartsWith("FAILED: no snapshot was written: not enough space", run.Error, StringComparison.Ordinal);
        Assert.Contains("Support snapshot refused", Assert.Single(_audit.Events).RenderMessage(), StringComparison.Ordinal); // C14
    }

    [Fact]
    public async Task List_ShowsTheShareTheLocalFolderAndThePacks()
    {
        await Support(args: ["snapshot"]);
        Directory.CreateDirectory(Path.Combine(VolumeFiles.SupportFolderPath(_f.Root), ".HV02_20261203T000000000Z.partial"));
        var run = await Support(args: ["list"]);
        Assert.Equal(0, run.ExitCode);
        var output = Golden.Normalise(run.Output, run.TempPath);
        Assert.Contains("<temp>/root/_support (share): 2 snapshot(s)", output, StringComparison.Ordinal);
        Assert.Contains("INCOMPLETE (.partial)", output, StringComparison.Ordinal);
        Assert.Contains("(local): no snapshots yet", output, StringComparison.Ordinal);
        Assert.Contains("(packs): 0 pack(s)", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Clean_DeletesOldSnapshots_AndIsAudited()
    {
        await Support(args: ["snapshot"]);
        _f.Time.StepWallClock(TimeSpan.FromDays(10));
        var run = await Support(args: ["clean", "--older-than", "7", "--confirm"]);
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("Deleted <temp>/root/_support/HV01_20261204T104102000Z", Golden.Normalise(run.Output, run.TempPath), StringComparison.Ordinal);
        Assert.Contains(_audit.Events, e => e.RenderMessage().Contains("Support clean deleted 1 item(s)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pack_PrintsTheZip_AndIsAudited()
    {
        await Support(args: ["snapshot"]);
        var run = await Support(args: ["pack"]);
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("Pack written: <temp>/data/support/packs/hypervolume-support_20261204T104102000Z.zip", Golden.Normalise(run.Output, run.TempPath), StringComparison.Ordinal);
        Assert.Contains("readable by SYSTEM and Administrators only", run.Output, StringComparison.Ordinal);
        Assert.Contains(_audit.Events, e => e.RenderMessage().Contains("Support pack written", StringComparison.Ordinal));
    }

    [Fact]
    public void TheHelpSummary_ListsSupport() =>
        Assert.Contains(SupportCommand.Name, AgentCommandLine.Commands);
}
