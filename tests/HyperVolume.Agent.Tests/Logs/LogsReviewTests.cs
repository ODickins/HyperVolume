using System.Text;
using System.Text.Json;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Logs;
using Serilog.Events;

namespace HyperVolume.Agent.Tests.Logs;

/// <summary>Hardening from the plan 03 review: bad timestamps, Ctrl+C while reading, stale sizes, tail start-up, pagers.</summary>
public sealed class LogsReviewTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private readonly TempDirectory _temp = new();

    public LogsReviewTests()
    {
        Directory.CreateDirectory(Logs);
        File.WriteAllText(SettingsPath, $$"""{ "Logging": { "Directory": {{JsonSerializer.Serialize(Logs)}} } }""");
    }

    public void Dispose() => _temp.Dispose();

    private string Logs => _temp.Combine("logs");

    private string SettingsPath => _temp.Combine("agent.json");

    private async Task<CliRun> Exec(ILogsTerminal? terminal, ILogDirectory? directory, CancellationToken cancellation, TimeProvider? time, params string[] args)
    {
        var capture = new CliCapture(CliMode.Bare);
        var context = new LogsCommandContext(SettingsPath, time ?? new ManualTimeProvider(Now), LogsTest.Utc, capture.Output, capture.Error, terminal,
            path => directory ?? new FileSystemLogDirectory(path), cancellation);
        var code = await LogsCommand.RunAsync(args, context);
        return capture.Result(code, _temp.Path);
    }

    [Theory]
    [InlineData("0001-01-01T00:00:00+05:00 x")]
    [InlineData("9999-12-31 23:59:59-05:00 x")]
    [InlineData("0001-01-01 00:00:00 x")]
    public void Generic_TimestampsOutsideDateTimeOffset_AreNotTimestamps(string line) =>
        Assert.Null(LogLineParser.ParseGeneric(line, LogsTest.PlusOne));

    [Theory]
    [InlineData("0001-01-01 00:00:00.000 +05:00 [INF] S: x")]
    [InlineData("9999-12-31 23:59:59.000 -05:00 [INF] S: x")]
    public void Agent_TimestampsOutsideDateTimeOffset_AreNotHeaders(string line) => Assert.Null(LogLineParser.ParseAgent(line));

    [Fact]
    public async Task OutOfRangeTimestamps_NeverCrashTheViewListOrTail()
    {
        File.WriteAllText(Path.Combine(Logs, "odd-20261204.log"),
            "0001-01-01T00:00:00+05:00 x\n2026-12-04T10:00:00Z INFO fine\n9999-12-31 23:59:59-05:00 y\n");

        var view = await Exec(null, null, CancellationToken.None, null);
        var list = await Exec(null, null, CancellationToken.None, null, "list");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var tail = await Exec(null, null, cancelled.Token, null, "tail");

        Assert.Equal([0, 0, 0], new[] { view.ExitCode, list.ExitCode, tail.ExitCode });
        Assert.Equal(3, view.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains("2026-12-04 10:00:00      2026-12-04 10:00:00", list.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Tail_OneBrokenFile_NeverEndsIt()
    {
        var dir = new FakeLogDirectory();
        dir.Write("agent-20261204.log", "");
        dir.Write("audit-20261204.log", "");
        var output = new StringWriter();
        var error = new StringWriter();
        var follower = new LogFollower(dir, null, LogFilter.All, LogRenderOptions.Default, LogsTest.Utc, ManualTimeProvider.AtDefaultStart(), output, error);
        follower.Start(LogFiles.Discover(Assert.IsType<LogDirectoryListed>(dir.List().Value).Files), 0);

        dir.Broken.Add("audit-20261204.log");
        dir.Append("agent-20261204.log", LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "still here"));
        follower.Poll();

        Assert.EndsWith("still here" + Environment.NewLine, output.ToString(), StringComparison.Ordinal);
        Assert.Contains("unexpected", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CtrlC_WhileIndexing_ClearsTheProgressLine_AndExitsZero_EvenWithANarrowGrep()
    {
        // Over 2 MB that matches nothing: only reading can notice Ctrl+C.
        var line = LogsTest.Line("10:00:00.000 +00:00", "INF", "S", new string('x', 200));
        File.WriteAllText(Path.Combine(Logs, "agent-20261204.log"), string.Concat(Enumerable.Repeat(line, 12_000)));
        using var ctrlC = new CancellationTokenSource();
        var terminal = new FakeTerminal(LogsPagerMode.Full) { OnProgress = ctrlC.Cancel };

        var run = await Exec(terminal, null, ctrlC.Token, new SteppingClock(Now), "--grep", "never-matches");

        Assert.Equal(LogsCommand.ExitSuccess, run.ExitCode);
        Assert.Equal("", run.Error);
        Assert.Equal(0, terminal.AlternateScreenEntered);
        Assert.StartsWith("Reading 1 files... 1.0 MB", terminal.ProgressLines[0], StringComparison.Ordinal);
        Assert.Null(terminal.ProgressLines[^1]);
        Assert.Equal(2, terminal.ProgressLines.Count);
    }

    [Fact]
    public async Task CtrlC_WhileStreaming_ExitsZero()
    {
        File.WriteAllText(Path.Combine(Logs, "agent-20261204.log"), LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "a"));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var run = await Exec(null, null, cancelled.Token, null);

        Assert.Equal(LogsCommand.ExitSuccess, run.ExitCode);
        Assert.Equal("", run.Output);
    }

    [Fact]
    public void Tail_AFileUnreadableAtStart_StartsAtItsEnd_NotFromTheBeginning()
    {
        var dir = new FakeLogDirectory();
        dir.Write("agent-20261204.log", LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "old one") + LogsTest.Line("10:00:01.000 +00:00", "INF", "S", "old two"));
        dir.Denied.Add("agent-20261204.log");
        var output = new StringWriter();
        var follower = new LogFollower(dir, null, LogFilter.All, LogRenderOptions.Default, LogsTest.Utc, ManualTimeProvider.AtDefaultStart(), output, new StringWriter());
        follower.Start(LogFiles.Discover(Assert.IsType<LogDirectoryListed>(dir.List().Value).Files), 5);
        follower.Poll();

        dir.Denied.Clear();
        follower.Poll();
        dir.Append("agent-20261204.log", LogsTest.Line("10:00:02.000 +00:00", "INF", "S", "new"));
        follower.Poll();

        Assert.Equal("agent-20261204: 2026-12-04 10:00:02.000 +00:00 [INF] S: new" + Environment.NewLine, output.ToString());
    }

    [Theory]
    [InlineData("21:41", 21, 41, 0)]
    [InlineData("08:05:30", 8, 5, 30)]
    public void ATimeOnItsOwn_IsTodayLocal(string value, int hour, int minute, int second)
    {
        var plusOne = TimeZoneInfo.CreateCustomTimeZone("plus-one", TimeSpan.FromHours(1), "plus-one", "plus-one");
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, hour, minute, second, TimeSpan.FromHours(1)), LogFilters.ParseTime(value, now, plusOne));
    }

    [Theory]
    [InlineData("25:00")]
    [InlineData("21:4")]
    [InlineData("9pm")]
    public void ABadTimeOfDay_IsNoTime(string value) => Assert.Null(LogFilters.ParseTime(value, Now, LogsTest.Utc));

    [Theory]
    [InlineData("999999999d")]
    [InlineData("999999999h")]
    public async Task HugeDurations_AreUsageErrors(string value)
    {
        Assert.Null(LogFilters.ParseTime(value, Now, LogsTest.Utc));
        var run = await Exec(null, null, CancellationToken.None, null, "--since", value);
        Assert.Equal(LogsCommand.ExitUsage, run.ExitCode);
    }

    [Fact]
    public async Task AStaleListedSize_IsNotUsed_TheHandlesLengthIs()
    {
        var dir = new FakeLogDirectory();
        dir.Write("agent-20261204.log", LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "a") + LogsTest.Line("10:00:01.000 +00:00", "INF", "S", "b"));
        dir.ListedLength["agent-20261204.log"] = 10;

        var view = await Exec(null, dir, CancellationToken.None, null);
        var list = await Exec(null, dir, CancellationToken.None, null, "list", "--dir", "/logs");

        Assert.Equal(2, view.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains($"{LogsCommand.Size(LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "a").Length * 2)}    2026-12-04 10:00:00      2026-12-04 10:00:01", list.Output, StringComparison.Ordinal);

        var output = new StringWriter();
        var follower = new LogFollower(dir, null, LogFilter.All, LogRenderOptions.Default, LogsTest.Utc, ManualTimeProvider.AtDefaultStart(), output, new StringWriter());
        follower.Start(LogFiles.Discover(Assert.IsType<LogDirectoryListed>(dir.List().Value).Files), 0);
        dir.Append("agent-20261204.log", LogsTest.Line("10:00:02.000 +00:00", "INF", "S", "c"));
        dir.ListedLength["agent-20261204.log"] = 10;
        follower.Poll();

        Assert.Equal("agent-20261204: 2026-12-04 10:00:02.000 +00:00 [INF] S: c" + Environment.NewLine, output.ToString());
    }

    [Fact]
    public void Tail_ALargeDelta_IsReadInChunks_WithNothingLostAtTheJoins()
    {
        var dir = new FakeLogDirectory();
        dir.Write("agent-20261204.log", "");
        var output = new StringWriter();
        var follower = new LogFollower(dir, null, LogFilter.All, LogRenderOptions.Default, LogsTest.Utc, ManualTimeProvider.AtDefaultStart(), output, new StringWriter());
        follower.Start(LogFiles.Discover(Assert.IsType<LogDirectoryListed>(dir.List().Value).Files), 0);

        var text = new StringBuilder();
        for (var i = 0; i < 30_000; i++)
        {
            text.Append(LogsTest.Line("10:00:00.000 +00:00", "INF", "S", $"n{i:D6} " + new string('y', 37)));
        }

        Assert.True(text.Length > 2 * 1024 * 1024);
        dir.Append("agent-20261204.log", text.ToString());
        var perPoll = Enumerable.Range(0, 4).Select(_ => follower.Poll()).ToList();

        // At most MaxLinesPerPoll per poll; the rest carried to the next poll.
        Assert.Equal([LogFollower.MaxLinesPerPoll, LogFollower.MaxLinesPerPoll, LogFollower.MaxLinesPerPoll, 0], perPoll);
        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(30_000, lines.Length);
        Assert.All(lines.Select((l, i) => (l, i)), x => Assert.Contains($"n{x.i:D6} ", x.l, StringComparison.Ordinal));
    }

    [Fact]
    public void Tail_ByteCapPerPoll_SplitsALongLineAcrossPolls_WithoutLosingOrDoublingIt()
    {
        var dir = new FakeLogDirectory();
        dir.Write("agent-20261204.log", "");
        var output = new StringWriter();
        var clock = ManualTimeProvider.AtDefaultStart();
        var follower = new LogFollower(dir, null, LogFilter.All, LogRenderOptions.Default, LogsTest.Utc, clock, output, new StringWriter());
        follower.Start(LogFiles.Discover(Assert.IsType<LogDirectoryListed>(dir.List().Value).Files), 0);

        var text = new StringBuilder();
        for (var i = 0; i < 9000; i++)
        {
            text.Append(LogsTest.Line("10:00:00.000 +00:00", "INF", "S", $"n{i:D5} " + new string('z', 1000)));
        }

        dir.Append("agent-20261204.log", text.ToString());
        Assert.True(text.Length > LogFollower.MaxBytesPerPoll);
        follower.Poll();
        var first = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length;
        clock.Advance(TimeSpan.FromSeconds(5));
        follower.Poll();

        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.True(first < 9000);
        Assert.Equal(9000, lines.Length);
        Assert.All(lines.Select((l, i) => (l, i)), x => Assert.EndsWith($"n{x.i:D5} " + new string('z', 1000), x.l, StringComparison.Ordinal));
    }

    [Fact]
    public void Tail_CtrlCDuringTheFirstRead_StopsAtOnce()
    {
        var dir = new FakeLogDirectory();
        dir.Write("agent-20261204.log", LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "a"));
        using var ctrlC = new CancellationTokenSource();
        ctrlC.Cancel();
        var output = new StringWriter();
        var follower = new LogFollower(dir, null, LogFilter.All, LogRenderOptions.Default, LogsTest.Utc, ManualTimeProvider.AtDefaultStart(), output, new StringWriter());

        Assert.Throws<OperationCanceledException>(() =>
            follower.Start(LogFiles.Discover(Assert.IsType<LogDirectoryListed>(dir.List().Value).Files), 5, new LogReadProgress(ctrlC.Token)));
        Assert.Equal("", output.ToString());
    }

    [Fact]
    public async Task Pager_ShowsAnEntryExactlyAsPlainOutputDoes_InAGenericFile()
    {
        File.WriteAllText(Path.Combine(Logs, "bridge-20261204.log"),
            "2026-12-04T10:00:00Z INFO one\n2026-12-04 10:00:01.000 +00:00 [ERR] HyperVolume.Agent.X: template-looking\n");
        var terminal = new FakeTerminal(LogsPagerMode.Full) { Width = 200 };

        var plain = await Exec(null, null, CancellationToken.None, null);
        await Exec(terminal, null, CancellationToken.None, null);

        var expected = "bridge-20261204: 2026-12-04 10:00:01.000 +00:00 [ERR] HyperVolume.Agent.X: template-looking";
        Assert.Contains(expected, plain.Output, StringComparison.Ordinal);
        Assert.Contains(expected, Golden.StripSgr(terminal.Written.ToString()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MorePager_CtrlCBetweenPrompts_CancelsTheRead()
    {
        File.WriteAllText(Path.Combine(Logs, "agent-20261204.log"), LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "a"));
        using var ctrlC = new CancellationTokenSource();
        await ctrlC.CancelAsync();
        var terminal = new FakeTerminal(LogsPagerMode.More);

        var run = await Exec(terminal, null, ctrlC.Token, null);

        Assert.Equal(LogsCommand.ExitSuccess, run.ExitCode);
        Assert.Equal(0, terminal.CtrlCCaptured);
        Assert.Equal("", terminal.Written.ToString());
    }

    [Fact]
    public async Task Pager_HighlightsTheGrepTerm()
    {
        File.WriteAllText(Path.Combine(Logs, "agent-20261204.log"), LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "lease taken"));
        var terminal = new FakeTerminal(LogsPagerMode.Full);

        await Exec(terminal, null, CancellationToken.None, null, "--grep", "TAKEN");

        Assert.Contains(Golden.Styled(CliStyle.LogMatch, "taken"), terminal.Written.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pager_Status_EscapesKindNames()
    {
        var dir = new FakeLogDirectory();
        dir.Write("a\u009bb-20261204.log", LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "x"));
        var terminal = new FakeTerminal(LogsPagerMode.Full);

        await Exec(terminal, dir, CancellationToken.None, null);

        var screen = terminal.Written.ToString();
        Assert.DoesNotContain('\u009b', screen);
        Assert.Contains("a\\u009Bb  2026-12-04", screen, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pager_SearchMatchesTheEntryText_NotTheLogNamePrefix()
    {
        File.WriteAllText(Path.Combine(Logs, "agent-20261204.log"), LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "a") + LogsTest.Line("10:00:01.000 +00:00", "INF", "S", "b"));
        var terminal = new FakeTerminal(LogsPagerMode.Full, [FakeTerminal.Key('/', ConsoleKey.Oem2), .. "20261204".Select(c => FakeTerminal.Key(c, ConsoleKey.D0)), FakeTerminal.Key('\r', ConsoleKey.Enter)]) { Width = 160 };

        await Exec(terminal, null, CancellationToken.None, null);

        Assert.Contains("Not found: 20261204", terminal.Written.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MorePager_CtrlC_Quits_AndIsReadAsAKey()
    {
        File.WriteAllText(Path.Combine(Logs, "agent-20261204.log"), string.Concat(Enumerable.Range(0, 10).Select(i => LogsTest.Line($"10:00:0{i}.000 +00:00", "INF", "S", $"e{i}"))));
        var terminal = new FakeTerminal(LogsPagerMode.More, FakeTerminal.CtrlC, FakeTerminal.Key(' ', ConsoleKey.Spacebar)) { Height = 3 };

        var run = await Exec(terminal, null, CancellationToken.None, null);

        Assert.Equal(LogsCommand.ExitSuccess, run.ExitCode);
        Assert.Equal(1, terminal.CtrlCCaptured);
        Assert.DoesNotContain("e2", terminal.Written.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Search_CanBeInterrupted()
    {
        var source = new ManyEntries(5000);
        var state = new PagerState(source, 80, 10);
        var asked = 0;

        Assert.False(state.Search("never", () => ++asked >= 2));

        Assert.Equal("Search stopped: never", state.Message);
        Assert.Equal(2, asked);
    }

    [Fact]
    public void AGenericFile_KeepsTheGenericLayer_AfterATemplateLookingLine()
    {
        var entries = LogsTest.Entries(
            "2026-12-04T10:00:00Z INFO one\n2026-12-04 10:00:01.000 +00:00 [ERR] X: template-looking\n2026-12-04T10:00:02Z WARN three\n", "bridge-20261204.log");

        Assert.Equal(3, entries.Count);
        Assert.Equal([LogEventLevel.Information, LogEventLevel.Error, LogEventLevel.Warning], entries.Select(e => e.Level!.Value));
        Assert.All(entries, e => Assert.False(e.Header!.IsAgent));
    }

    private sealed class ManyEntries(int count) : IPagerLines
    {
        public int Count => count;

        public IReadOnlyList<string> Lines(int entry) => [$"entry {entry}"];
    }
}
