using System.Text;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Logs;
using Serilog;
using Serilog.Events;

namespace HyperVolume.Agent.Tests.Logs;

public sealed class LogLineParserTests
{
    [Theory]
    [InlineData("VRB", LogEventLevel.Verbose)]
    [InlineData("DBG", LogEventLevel.Debug)]
    [InlineData("INF", LogEventLevel.Information)]
    [InlineData("WRN", LogEventLevel.Warning)]
    [InlineData("ERR", LogEventLevel.Error)]
    [InlineData("FTL", LogEventLevel.Fatal)]
    public void AgentTemplate_EveryLevel(string code, LogEventLevel level)
    {
        var line = $"2026-12-04 13:05:22.123 +01:00 [{code}] HyperVolume.Agent.Leases.LeaseStore: Lease taken";

        var header = Assert.IsType<LogHeader>(LogLineParser.ParseAgent(line));

        Assert.Equal(level, header.Level);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 13, 5, 22, 123, TimeSpan.FromHours(1)), header.Timestamp);
        Assert.Equal("HyperVolume.Agent.Leases.LeaseStore", header.Component);
        Assert.Equal("Lease taken", line[header.MessageStart..]);
        Assert.Equal($"[{code}]", line.Substring(header.LevelStart, header.LevelLength));
        Assert.True(header.IsAgent);
    }

    [Fact]
    public void AgentTemplate_EmptySourceContext()
    {
        var line = "2026-12-04 13:05:22.123 +00:00 [INF] : no source";

        var header = Assert.IsType<LogHeader>(LogLineParser.ParseAgent(line));

        Assert.Equal("", header.Component);
        Assert.Equal("no source", line[header.MessageStart..]);
    }

    [Fact]
    public void AgentTemplate_MessageWithColonSpaceAndALevelTag_IsAllMessage()
    {
        var line = "2026-12-04 13:05:22.123 +00:00 [WRN] Src: volume pvc-a: [ERR] looks bad: really";

        var header = Assert.IsType<LogHeader>(LogLineParser.ParseAgent(line));

        Assert.Equal(LogEventLevel.Warning, header.Level);
        Assert.Equal("Src", header.Component);
        Assert.Equal("volume pvc-a: [ERR] looks bad: really", line[header.MessageStart..]);
    }

    [Theory]
    [InlineData("   at HyperVolume.Agent.X.Y()")]
    [InlineData("System.InvalidOperationException: boom")]
    [InlineData("")]
    [InlineData("2026-12-04 13:05:22 [INF] Src: wrong timestamp form")]
    [InlineData("2026-13-04 13:05:22.123 +00:00 [INF] Src: month 13")]
    public void NotTheAgentTemplate(string line) => Assert.Null(LogLineParser.ParseAgent(line));

    [Fact]
    public void ContinuationLines_BelongToTheirEntry()
    {
        var entries = LogsTest.Entries(
            LogsTest.Line("10:00:00.000 +00:00", "ERR", "Src", "failed")
            + "System.Exception: boom\n   at X.Y()\n"
            + LogsTest.Line("10:00:01.000 +00:00", "INF", "Src", "next"));

        Assert.Equal(2, entries.Count);
        Assert.Equal(3, entries[0].Lines.Count);
        Assert.Equal("   at X.Y()", entries[0].Lines[2]);
        Assert.Equal(LogEventLevel.Error, entries[0].Level);
        Assert.Single(entries[1].Lines);
    }

    [Fact]
    public void LinesBeforeTheFirstHeader_FormAnEntry_SortedAtThatHeader()
    {
        var entries = LogsTest.Entries("leftover 1\nleftover 2\n" + LogsTest.Line("10:00:00.000 +00:00", "INF", "Src", "first"));

        Assert.Equal(2, entries.Count);
        Assert.Null(entries[0].Header);
        Assert.Equal(["leftover 1", "leftover 2"], entries[0].Lines);
        Assert.Equal(entries[1].SortTicks, entries[0].SortTicks);
        Assert.Equal(0, entries[0].Offset);
        Assert.Equal(entries[1].Offset, entries[0].Length);
    }

    [Fact]
    public void Bom_IsSkipped()
    {
        var bytes = (byte[])[0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(LogsTest.Line("10:00:00.000 +00:00", "INF", "Src", "first"))];

        var entry = Assert.Single(LogsTest.Entries(bytes));

        Assert.NotNull(entry.Header);
        Assert.Equal(3, entry.Offset);
    }

    [Fact]
    public void InvalidUtf8_BecomesReplacementCharacters_NeverAnException()
    {
        var bytes = (byte[])[.. Encoding.UTF8.GetBytes("2026-12-04 10:00:00.000 +00:00 [INF] Src: bad "), 0xC3, 0x28, 0xFF, (byte)'\n'];

        var entry = Assert.Single(LogsTest.Entries(bytes));

        Assert.Contains('�', entry.Lines[0]);
        Assert.NotNull(entry.Header);
    }

    [Fact]
    public void CrLfLineEndings_AreDropped()
    {
        var entry = Assert.Single(LogsTest.Entries("2026-12-04 10:00:00.000 +00:00 [INF] Src: windows\r\n   at X\r\n"));

        Assert.Equal(["2026-12-04 10:00:00.000 +00:00 [INF] Src: windows", "   at X"], entry.Lines);
    }

    [Fact]
    public void AnAgentFile_ForgedHeaderInsideAMessage_StaysOneEntry()
    {
        // Review amendment 2: an agent-format file starts entries only with the agent template; a logged value can't
        // forge an entry (a generic-looking line), and a multi-line message can't either.
        var entries = LogsTest.Entries(
            "2026-12-04 10:00:01.000 +00:00 [INF] Src: value is\n2026-12-04 10:00:00.000Z ERROR fake generic\nmore\n");

        var entry = Assert.Single(entries);
        Assert.Equal(3, entry.Lines.Count);
        Assert.Equal(LogEventLevel.Information, entry.Level);
    }

    [Fact]
    public void AnAgentFile_TheAmendmentsForgedLine_InAnyNonTemplateForm_StaysOneEntry()
    {
        // The amendment's own example: '\n2026-12-04 10:00:00.000 +00:00 [ERR] X: fake' inside a message. Rendered by
        // Serilog that is a line in the exact template, which no parser can tell from a real one; what the rule
        // guarantees is that every other line (generic timestamps included) stays a continuation in an agent file.
        var entries = LogsTest.Entries(
            "2026-12-04 10:00:01.000 +00:00 [INF] Src: a\n2026-12-04T10:00:00Z [ERR] X: fake\n2026-12-04 10:00:00 ERROR also fake\n");

        var entry = Assert.Single(entries);
        Assert.Equal(3, entry.Lines.Count);
    }

    [Theory]
    [InlineData("2026-12-04T13:05:22Z hello", 13, 5, 22, 0, 0)]
    [InlineData("2026-12-04 13:05:22Z hello", 13, 5, 22, 0, 0)]
    [InlineData("2026-12-04T13:05:22+02:00 hello", 11, 5, 22, 0, 120)]
    [InlineData("2026-12-04T13:05:22 -05:30 hello", 18, 35, 22, 0, -330)]
    [InlineData("2026-12-04T13:05:22.1Z hello", 13, 5, 22, 1_000_000, 0)]
    [InlineData("2026-12-04T13:05:22.123Z hello", 13, 5, 22, 1_230_000, 0)]
    [InlineData("2026-12-04T13:05:22.1234567Z hello", 13, 5, 22, 1_234_567, 0)]
    public void Generic_IsoTimestamps(string line, int utcHour, int utcMinute, int second, long fractionTicks, int offsetMinutes)
    {
        var header = Assert.IsType<LogHeader>(LogLineParser.ParseGeneric(line, LogsTest.PlusOne));

        Assert.Equal(new DateTime(2026, 12, 4, utcHour, utcMinute, second, DateTimeKind.Utc).AddTicks(fractionTicks), header.Timestamp.UtcDateTime);
        Assert.Equal(TimeSpan.FromMinutes(offsetMinutes), header.Timestamp.Offset);
        Assert.Null(header.Level);
        Assert.Null(header.Component);
        Assert.Equal(" hello", line[header.MessageStart..]);
    }

    [Fact]
    public void Generic_NoOffset_IsLocalTime()
    {
        var header = Assert.IsType<LogHeader>(LogLineParser.ParseGeneric("2026-12-04 13:05:22 hello", LogsTest.PlusOne));

        Assert.Equal(new DateTimeOffset(2026, 12, 4, 13, 5, 22, TimeSpan.FromHours(1)), header.Timestamp);
    }

    [Theory]
    [InlineData("2026-12-04T13:05:22Z INFO started", LogEventLevel.Information, "INFO")]
    [InlineData("2026-12-04T13:05:22Z information started", LogEventLevel.Information, "information")]
    [InlineData("2026-12-04T13:05:22Z warn started", LogEventLevel.Warning, "warn")]
    [InlineData("2026-12-04T13:05:22Z WARNING started", LogEventLevel.Warning, "WARNING")]
    [InlineData("2026-12-04T13:05:22Z [Error] started", LogEventLevel.Error, "[Error]")]
    [InlineData("2026-12-04T13:05:22Z [ERR] started", LogEventLevel.Error, "[ERR]")]
    [InlineData("2026-12-04T13:05:22Z debug started", LogEventLevel.Debug, "debug")]
    [InlineData("2026-12-04T13:05:22Z TRACE started", LogEventLevel.Verbose, "TRACE")]
    [InlineData("2026-12-04T13:05:22Z Verbose started", LogEventLevel.Verbose, "Verbose")]
    [InlineData("2026-12-04T13:05:22Z FATAL started", LogEventLevel.Fatal, "FATAL")]
    [InlineData("2026-12-04T13:05:22Z critical started", LogEventLevel.Fatal, "critical")]
    public void Generic_LevelWords(string line, LogEventLevel level, string token)
    {
        var header = Assert.IsType<LogHeader>(LogLineParser.ParseGeneric(line, LogsTest.Utc));

        Assert.Equal(level, header.Level);
        Assert.Equal(token, line.Substring(header.LevelStart, header.LevelLength));
        Assert.Equal(" started", line[header.MessageStart..]);
    }

    [Theory]
    [InlineData("2026-12-04T13:05:22Z informational x")]
    [InlineData("2026-12-04T13:05:22Z errors x")]
    public void Generic_AWordThatOnlyStartsWithALevel_IsNoLevel(string line) =>
        Assert.Null(Assert.IsType<LogHeader>(LogLineParser.ParseGeneric(line, LogsTest.Utc)).Level);

    [Theory]
    [InlineData("hello")]
    [InlineData("2026-12-04")]
    [InlineData("2026-12-04T25:00:00Z x")]
    [InlineData("2026-12-04T13:05:22123 x")]
    public void Generic_NotATimestamp(string line) => Assert.Null(LogLineParser.ParseGeneric(line, LogsTest.Utc));

    [Fact]
    public void AForeignFile_ParsesWithTheGenericLayer()
    {
        var entries = LogsTest.Entries("2026-12-04T10:00:00Z INFO one\n  detail\n2026-12-04T10:00:01Z ERROR two\n", "csi-bridge-20261204.log");

        Assert.Equal(2, entries.Count);
        Assert.Equal(["2026-12-04T10:00:00Z INFO one", "  detail"], entries[0].Lines);
        Assert.Equal(LogEventLevel.Error, entries[1].Level);
    }

    [Fact]
    public void AFileWithNoTimestamps_IsLineByLine_OneBlockAtItsLastWriteTime()
    {
        var lastWrite = new DateTime(2026, 12, 4, 9, 0, 0, DateTimeKind.Utc);

        var entries = LogsTest.Entries("alpha\nbeta\ngamma\n", "notes.log", lastWrite: lastWrite);

        Assert.Equal(3, entries.Count);
        Assert.All(entries, e => Assert.Equal(lastWrite.Ticks, e.SortTicks));
        Assert.All(entries, e => Assert.Null(e.Header));
        Assert.False(entries[0].FollowsPrevious);
        Assert.True(entries[1].FollowsPrevious);
        Assert.True(entries[2].FollowsPrevious);
    }

    /// <summary>
    /// The template the agent writes with, through a real Serilog file sink, parses back: a change to
    /// <see cref="LoggingSetup.FileTemplate"/> breaks this test, not the command.
    /// </summary>
    [Fact]
    public void RealSerilogFileSink_RoundTrips()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("roundtrip.log");
        using (var logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.File(path, outputTemplate: LoggingSetup.FileTemplate).CreateLogger())
        {
            var source = logger.ForContext(LoggerConfigurationSourceContext, "HyperVolume.Agent.Leases.LeaseStore");
            source.Verbose("v");
            source.Debug("d");
            source.Information("Lease {Name}: taken [ERR] not really", "pvc-a");
            source.Warning("w");
            source.Error(new InvalidOperationException("boom"), "failed");
            source.Fatal("f");
            logger.Information("no source");
        }

        var bytes = File.ReadAllBytes(path);
        var entries = LogsTest.Entries(bytes, "roundtrip.log", TimeZoneInfo.Local);

        Assert.Equal(7, entries.Count);
        Assert.Equal(
            [LogEventLevel.Verbose, LogEventLevel.Debug, LogEventLevel.Information, LogEventLevel.Warning, LogEventLevel.Error, LogEventLevel.Fatal, LogEventLevel.Information],
            entries.Select(e => e.Level!.Value));
        Assert.All(entries.Take(6), e => Assert.Equal("HyperVolume.Agent.Leases.LeaseStore", e.Header!.Component));
        Assert.Equal("", entries[6].Header!.Component);
        Assert.Equal("Lease pvc-a: taken [ERR] not really", entries[2].Lines[0][entries[2].Header!.MessageStart..]);
        Assert.Contains(entries[4].Lines, l => l.Contains("System.InvalidOperationException: boom", StringComparison.Ordinal));
        Assert.True(entries[4].Lines.Count >= 2);
    }

    private const string LoggerConfigurationSourceContext = Serilog.Core.Constants.SourceContextPropertyName;
}
