using System.Text;
using System.Text.Json;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Logs;
using Serilog.Events;

namespace HyperVolume.Agent.Tests.Logs;

/// <summary><c>logs</c> end to end over a real temp folder: redirected output, colour, escaping, list, the pager's index cap.</summary>
public sealed class LogsCommandTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private readonly TempDirectory _temp = new();

    public LogsCommandTests()
    {
        Directory.CreateDirectory(Logs);
        File.WriteAllText(SettingsPath, $$"""{ "Logging": { "Directory": {{JsonSerializer.Serialize(Logs)}} } }""");
    }

    public void Dispose() => _temp.Dispose();

    private string Logs => _temp.Combine("logs");

    private string SettingsPath => _temp.Combine("agent.json");

    private void Write(string name, string text, DateTime? lastWriteUtc = null)
    {
        var path = Path.Combine(Logs, name);
        File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.SetLastWriteTimeUtc(path, lastWriteUtc ?? new DateTime(2026, 12, 4, 11, 0, 0, DateTimeKind.Utc));
    }

    /// <summary>Runs <c>logs</c>; <paramref name="ctrlC"/> = Ctrl+C already pressed (ends <c>logs tail</c> after its first output).</summary>
    private async Task<CliRun> Exec(CliMode mode, ILogsTerminal? terminal, int cap, bool ctrlC, params string[] args)
    {
        var capture = new CliCapture(mode);
        using var cancel = new CancellationTokenSource();
        var time = new ManualTimeProvider(Now);
        Task pressCtrlC = Task.CompletedTask;
        if (ctrlC)
        {
            await cancel.CancelAsync();
        }
        else if (args.Length > 0 && args[0] == LogFilters.Tail)
        {
            // Ctrl+C once the first read and its output are done: when the follower waits for its first poll (a timer on
            // the manual clock, which never moves here). Not after a fixed time, which a busy CI runner can take before
            // the first read even starts (then nothing is printed). The 30 s cap only keeps a regression from hanging.
            time = new ManualTimeProvider(Now) { ControlsTimers = true };
            var polling = time;
            pressCtrlC = Task.Run(async () =>
            {
                SpinWait.SpinUntil(() => polling.PendingTimers > 0, TimeSpan.FromSeconds(30));
                await cancel.CancelAsync();
            });
        }

        var context = new LogsCommandContext(SettingsPath, time, LogsTest.Utc, capture.Output, capture.Error, terminal,
            path => new FileSystemLogDirectory(path), cancel.Token)
        {
            IndexCap = cap,
        };
        var code = await LogsCommand.RunAsync(args, context);
        await pressCtrlC;
        capture.Output.Flush();
        capture.Error.Flush();
        return capture.Result(code, _temp.Path);
    }

    private Task<CliRun> View(CliMode mode, params string[] args) => Exec(mode, null, LogIndex.DefaultCap, ctrlC: false, args);

    private Task<CliRun> Paged(ILogsTerminal terminal, int cap = LogIndex.DefaultCap, params string[] args) => Exec(CliMode.Bare, terminal, cap, ctrlC: false, args);

    private void WriteStandardLogs()
    {
        Write("agent-20261204.log",
            "2026-12-04 10:00:00.000 +00:00 [INF] HyperVolume.Agent.Hosting.AgentHost: Agent started\n"
            + "2026-12-04 10:00:02.500 +00:00 [ERR] HyperVolume.Agent.Leases.LeaseStore: Lease pvc-a: failed\n"
            + "System.IO.IOException: busy\n"
            + "   at HyperVolume.Agent.Leases.LeaseStore.Write()\n");
        Write("audit-20261204.log",
            "2026-12-04 11:00:01.000 +01:00 [INF] HyperVolume.Agent.Pools.PoolCommand: pool list by admin\n"
            + "2026-12-04 10:00:03.000 +00:00 [WRN] : no source\n");
    }

    private static readonly string Indent = new(' ', "2026-12-04 10:00:02.500 +00:00 [ERR] LeaseStore: ".Length);

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task Redirected_WritesEveryEntry_Merged_EachLinePrefixedWithItsLogName(CliMode mode)
    {
        WriteStandardLogs();

        Golden.Equal(await View(mode), LogsCommand.ExitSuccess, $"""
            agent-20261204: 2026-12-04 10:00:00.000 +00:00 [INF] AgentHost: Agent started
            audit-20261204: 2026-12-04 11:00:01.000 +01:00 [INF] PoolCommand: pool list by admin
            agent-20261204: 2026-12-04 10:00:02.500 +00:00 [ERR] LeaseStore: Lease pvc-a: failed
            agent-20261204: {Indent}System.IO.IOException: busy
            agent-20261204: {Indent}   at HyperVolume.Agent.Leases.LeaseStore.Write()
            audit-20261204: 2026-12-04 10:00:03.000 +00:00 [WRN] : no source
            """, "");
    }

    [Fact]
    public async Task FullSource_KeepsTheWholeSourceContext()
    {
        WriteStandardLogs();

        var run = await View(CliMode.Bare, "--full-source", "--level", "err");

        Golden.Equal(run, LogsCommand.ExitSuccess, $"""
            agent-20261204: 2026-12-04 10:00:02.500 +00:00 [ERR] HyperVolume.Agent.Leases.LeaseStore: Lease pvc-a: failed
            agent-20261204: {new string(' ', Indent.Length + "HyperVolume.Agent.Leases.".Length)}System.IO.IOException: busy
            agent-20261204: {new string(' ', Indent.Length + "HyperVolume.Agent.Leases.".Length)}   at HyperVolume.Agent.Leases.LeaseStore.Write()
            """, "");
    }

    [Fact]
    public async Task Colour_StylesByMeaning_AndStripsToThePlainText()
    {
        WriteStandardLogs();

        var colour = await View(CliMode.Colour, "--grep", "pvc-A");
        var plain = await View(CliMode.Plain, "--grep", "pvc-A");

        Assert.Equal(plain.Output, Golden.StripSgr(colour.Output));
        Assert.Contains(Golden.Styled(CliStyle.LogKind("agent"), "agent-20261204:"), colour.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.LogLevel(LogEventLevel.Error), "[ERR]"), colour.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Dim, "2026-12-04 10:00:02.500 +00:00"), colour.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.LogComponent, "LeaseStore"), colour.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.ErrorText, "Lease "), colour.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.LogMatch, "pvc-a"), colour.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.ErrorText, "System.IO.IOException: busy"), colour.Output, StringComparison.Ordinal);
        Assert.Contains(CliStyle.LogKind("agent").Sgr, new[] { "95", "35", "36", "97" });
        Assert.Contains(CliStyle.LogKind("audit").Sgr, new[] { "95", "35", "36", "97" });
    }

    [Fact]
    public async Task ControlCharactersInLogText_AreEscaped_InBothModes()
    {
        Write("agent-20261204.log", "2026-12-04 10:00:00.000 +00:00 [INF] S: VM \u001b[2Jevil\u0007 name\n\u001b]0;title\u0007\n");

        foreach (var mode in new[] { CliMode.Bare, CliMode.Plain, CliMode.Colour })
        {
            var run = await View(mode);
            var text = Golden.StripSgr(run.Output);
            Assert.DoesNotContain('\u001b', text);
            Assert.DoesNotContain('\u0007', text);
            Assert.Contains("VM \\u001B[2Jevil\\u0007 name", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AKindNobodyPlannedFor_IsListed_Merged_Coloured_AndSelectable()
    {
        WriteStandardLogs();
        Write("csi-bridge-20261204.log", "2026-12-04T10:00:01.500Z WARN bridge slow\n  detail line\n");

        var merged = await View(CliMode.Bare);
        var lines = merged.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("csi-bridge-20261204: 2026-12-04T10:00:01.500Z WARN bridge slow", lines[2]);
        Assert.Equal($"csi-bridge-20261204: {new string(' ', "2026-12-04T10:00:01.500Z WARN".Length)}  detail line", lines[3]);

        var only = await View(CliMode.Colour, "--log", "CSI-BRIDGE");
        Assert.Equal(2, Golden.StripSgr(only.Output).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains(Golden.Styled(CliStyle.LogKind("csi-bridge"), "csi-bridge-20261204:"), only.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Warning, "WARN"), only.Output, StringComparison.Ordinal);

        var list = await View(CliMode.Bare, "list");
        Assert.Contains("  csi-bridge (1 file, ", list.Output, StringComparison.Ordinal);
        Assert.Contains("2026-12-04 10:00:01      2026-12-04 10:00:01", list.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownKind_IsAUsageError_ListingTheKindsFound()
    {
        WriteStandardLogs();

        var run = await View(CliMode.Bare, "--log", "agent,nope");

        Assert.Equal(LogsCommand.ExitUsage, run.ExitCode);
        Assert.Contains("Unknown log kind 'nope'.", run.Error, StringComparison.Ordinal);
        Assert.Contains("Kinds found in '<temp>/logs': agent, audit.", Golden.Normalise(run.Error, run.TempPath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--since", "soon")]
    [InlineData("--until", "2026-12-40")]
    [InlineData("--level", "loud")]
    [InlineData("--bogus")]
    public async Task InvalidArguments_AreUsageErrors(params string[] args)
    {
        var run = await View(CliMode.Bare, args);

        Assert.Equal(LogsCommand.ExitUsage, run.ExitCode);
        Assert.Contains("Usage:", run.Error, StringComparison.Ordinal);
        Assert.Empty(run.Output);
    }

    [Fact]
    public async Task Help_IsUsageOnStdout()
    {
        var run = await View(CliMode.Bare, "--help");

        Assert.Equal(LogsCommand.ExitSuccess, run.ExitCode);
        Assert.Contains("HyperVolume.Agent.exe logs tail", run.Output, StringComparison.Ordinal);
        Assert.Contains("no elevation needed", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoLogFiles_IsOk_WithAMessage()
    {
        var view = await View(CliMode.Bare);
        Assert.Equal(LogsCommand.ExitSuccess, view.ExitCode);
        Assert.Contains("No log files", view.Error, StringComparison.Ordinal);

        Golden.Equal(await View(CliMode.Bare, "list"), LogsCommand.ExitSuccess, """
            Log folder: <temp>/logs  (from <temp>/agent.json)

              No log files.

              Log level: Information (agent.json). Retention: 14 files per log. Roll: Day or 50 MB.
            """, "");
    }

    [Fact]
    public async Task MissingFolder_IsAFailure()
    {
        Directory.Delete(Logs);

        var run = await View(CliMode.Bare, "list");

        Assert.Equal(LogsCommand.ExitFailure, run.ExitCode);
        Assert.Contains("does not exist", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidAgentJson_UsesTheDefaults_WithOneLine()
    {
        File.WriteAllText(SettingsPath, "{ not json");

        var run = await View(CliMode.Bare, "list");

        var lines = run.Error.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("Note: ", lines[0], StringComparison.Ordinal);
        Assert.Contains("default log folder", lines[0], StringComparison.Ordinal);
        if (Directory.Exists(new LoggingOptions().Directory))
        {
            Assert.Equal(LogsCommand.ExitSuccess, run.ExitCode);
        }
        else
        {
            Assert.Equal(LogsCommand.ExitFailure, run.ExitCode);
            Assert.Contains(new LoggingOptions().Directory, lines[1], StringComparison.Ordinal);
            Assert.Equal(2, lines.Length);
        }
    }

    [Fact]
    public async Task Dir_ReadsAnotherFolder()
    {
        var other = _temp.Combine("copied");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "agent-20261201.log"), "2026-12-01 08:00:00.000 +00:00 [INF] S: from elsewhere\n");

        var run = await View(CliMode.Bare, "--dir", other);

        Assert.Equal("agent-20261201: 2026-12-01 08:00:00.000 +00:00 [INF] S: from elsewhere" + Environment.NewLine, run.Output);
        var list = await View(CliMode.Bare, "list", "--dir", other);
        Assert.Contains("(from --dir)", list.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Log level", list.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_SizesAndFirstAndLastEntries()
    {
        WriteStandardLogs();
        Write("notes.log", "no timestamps here\n");
        var big = new StringBuilder();
        big.Append("2026-12-03 00:00:01.000 +00:00 [INF] S: first\n");
        big.Append("2026-12-03 23:59:58.000 +00:00 [ERR] S: last header\n");
        // 70 KB of continuation lines after the last header: the backward scan has to look past the last 64 KB.
        for (var i = 0; i < 1000; i++)
        {
            big.Append("   at Some.Frame.Number").Append(i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture)).Append(new string('.', 45)).Append('\n');
        }

        Write("agent-20261203.log", big.ToString());
        Assert.True(big.Length > 64 * 1024);

        var run = await View(CliMode.Colour, "list");
        var text = Golden.Normalise(run.Output, run.TempPath);

        Assert.Equal(LogsCommand.ExitSuccess, run.ExitCode);
        Assert.Contains("Log folder: <temp>/logs  (from <temp>/agent.json)", text, StringComparison.Ordinal);
        Assert.Contains($"  agent (2 files, {LogsCommand.Size(big.Length + new FileInfo(Path.Combine(Logs, "agent-20261204.log")).Length)})", text, StringComparison.Ordinal);
        Assert.Matches(@"    agent-20261203 +\d+\.\d KB    2026-12-03 00:00:01      2026-12-03 23:59:58", text);
        Assert.Matches(@"    agent-20261204 +\d+\.\d KB    2026-12-04 10:00:00      2026-12-04 10:00:02", text);
        Assert.Matches(@"    audit-20261204 +\d+\.\d KB    2026-12-04 11:00:01      2026-12-04 10:00:03", text);
        Assert.Contains("  notes (1 file, ", text, StringComparison.Ordinal);
        Assert.Matches(@"    notes +\d+\.\d KB    \(no timestamps\)", text);
        Assert.EndsWith("  Log level: Information (agent.json). Retention: 14 files per log. Roll: Day or 50 MB." + Environment.NewLine, text, StringComparison.Ordinal);
        var kindOrder = new[] { "  agent (", "  audit (", "  notes (" }.Select(k => text.IndexOf(k, StringComparison.Ordinal)).ToList();
        Assert.Equal(kindOrder.Order(), kindOrder);
    }

    [Fact]
    public void LastHeader_ScansBackAcrossThe64KbBoundary()
    {
        var text = "2026-12-04 10:00:00.000 +00:00 [INF] S: a\n" + "2026-12-04 10:00:05.000 +00:00 [INF] S: b\n" + string.Concat(Enumerable.Repeat(new string('x', 99) + "\n", 700));
        var bytes = Encoding.UTF8.GetBytes(text);

        var last = LogFileReader.LastHeader(new MemoryStream(bytes), bytes.Length, LogFormat.Agent, LogsTest.Utc);

        Assert.Equal(new DateTimeOffset(2026, 12, 4, 10, 0, 5, TimeSpan.Zero), last!.Timestamp);
    }

    [Theory]
    [InlineData(0, "0.0 KB")]
    [InlineData(4300, "4.2 KB")]
    [InlineData(3_250_586, "3.1 MB")]
    [InlineData(13_002_342, "12.4 MB")]
    [InlineData(5_368_709_120, "5.0 GB")]
    public void Sizes(long bytes, string expected) => Assert.Equal(expected, LogsCommand.Size(bytes));

    [Fact]
    public async Task Tail_PrintsTheLastN_ThenStopsCleanlyOnCtrlC()
    {
        WriteStandardLogs();

        var run = await Exec(CliMode.Bare, null, LogIndex.DefaultCap, ctrlC: false, "tail", "-n", "2");

        Assert.Equal(LogsCommand.ExitSuccess, run.ExitCode);
        var lines = run.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        Assert.EndsWith("Lease pvc-a: failed", lines[0], StringComparison.Ordinal);
        Assert.EndsWith(": no source", lines[3], StringComparison.Ordinal);
    }

    [Fact]
    public void Index_KeepsTheNewest_UpToItsCap()
    {
        var text = string.Concat(Enumerable.Range(0, 25).Select(i => LogsTest.Line($"10:00:{i:D2}.000 +00:00", "INF", "S", $"e{i}")));
        var entries = LogsTest.Entries(text);

        var index = LogIndex.Build([entries[0].File], entries, cap: 10);

        Assert.Equal(15, index.Dropped);
        Assert.Equal(10, index.Entries.Count);
        Assert.Equal(entries[15].Offset, index.Entries[0].Offset);
        Assert.Equal(entries[24].SortTicks, index.Entries[^1].UtcTicks);
    }

    [Fact]
    public async Task Pager_IndexCapNotice_ThenOpensAtTheNewest()
    {
        Write("agent-20261204.log", string.Concat(Enumerable.Range(0, 25).Select(i => LogsTest.Line($"10:00:{i:D2}.000 +00:00", "INF", "S", $"entry {i}"))));
        var terminal = new FakeTerminal(LogsPagerMode.Full) { Height = 6 };

        var run = await Paged(terminal, 10);

        Assert.Equal(LogsCommand.ExitSuccess, run.ExitCode);
        Assert.Contains("Showing the newest 10 entries; 15 older ones were left out. Narrow the view with --since", run.Error, StringComparison.Ordinal);
        Assert.Empty(run.Output);
        Assert.Equal(1, terminal.AlternateScreenEntered);
        Assert.False(terminal.InAlternateScreen);
        var screen = terminal.Written.ToString();
        Assert.Contains("entry 24", screen, StringComparison.Ordinal);
        Assert.Contains("entry 20", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("entry 19", screen, StringComparison.Ordinal);
        Assert.Contains("line 10 / 10  (100%)", screen, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pager_SearchHighlights_AndOldestJump()
    {
        Write("agent-20261204.log", string.Concat(Enumerable.Range(0, 30).Select(i => LogsTest.Line($"10:00:{i:D2}.000 +00:00", "INF", "S", i == 3 ? "lease taken" : $"entry {i}"))));
        var terminal = new FakeTerminal(LogsPagerMode.Full,
            FakeTerminal.Key('g'), FakeTerminal.Key('/', ConsoleKey.Oem2), FakeTerminal.Key('L', ConsoleKey.L), FakeTerminal.Key('e'), FakeTerminal.Key('a'),
            FakeTerminal.Key('\r', ConsoleKey.Enter), FakeTerminal.Key('q'))
        { Height = 6 };

        var run = await Paged(terminal);

        Assert.Equal(LogsCommand.ExitSuccess, run.ExitCode);
        var screen = terminal.Written.ToString();
        Assert.Contains("entry 0", screen, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.LogMatch, "lea") + "se taken", screen, StringComparison.Ordinal);
        Assert.Contains("\u001b[7m", screen, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MorePager_StopsEveryScreen_AndQuits()
    {
        WriteStandardLogs();
        var terminal = new FakeTerminal(LogsPagerMode.More, FakeTerminal.Key('q')) { Height = 3, Width = 120 };

        var run = await Paged(terminal);

        var screen = terminal.Written.ToString();
        Assert.Equal(LogsCommand.ExitSuccess, run.ExitCode);
        Assert.Contains("Agent started", screen, StringComparison.Ordinal);
        Assert.Contains("pool list by admin", screen, StringComparison.Ordinal);
        Assert.Contains("-- More --", screen, StringComparison.Ordinal);
        Assert.DoesNotContain("Lease pvc-a", screen, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', screen);
    }

    [Fact]
    public async Task NoPager_OnAConsole_Streams()
    {
        WriteStandardLogs();
        var terminal = new FakeTerminal(LogsPagerMode.Full);

        var run = await View(CliMode.Bare, "--no-pager");
        var pagerRun = await Paged(terminal, LogIndex.DefaultCap, "--no-pager");

        Assert.Equal(0, terminal.AlternateScreenEntered);
        Assert.Equal(6, run.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal(run.Output, pagerRun.Output);
    }
}
