using HyperVolume.Agent.Logs;
using Serilog.Events;

namespace HyperVolume.Agent.Tests.Logs;

public sealed class LogMergeTests
{
    private static List<string> MergeMessages(params (string Name, string Text)[] files)
    {
        var streams = files
            .GroupBy(f => LogsTest.File(f.Name).Kind)
            .Select(kind => kind.SelectMany(f => LogsTest.Entries(f.Text, f.Name)))
            .ToList();
        return LogMerge.Entries(streams).Select(e => $"{e.File.LogName}|{e.Lines[0][(e.Header?.MessageStart ?? 0)..]}").ToList();
    }

    [Fact]
    public void Interleaves_ByInstant_AcrossOffsets()
    {
        // 10:30 +01:00 is 09:30 UTC: before agent's 10:00 +00:00.
        var merged = MergeMessages(
            ("agent-20261204.log", LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "a1") + LogsTest.Line("10:45:00.000 +00:00", "INF", "S", "a2")),
            ("audit-20261204.log", LogsTest.Line("10:30:00.000 +01:00", "INF", "S", "u1") + LogsTest.Line("11:30:00.000 +01:00", "INF", "S", "u2")));

        Assert.Equal(["audit-20261204|u1", "agent-20261204|a1", "audit-20261204|u2", "agent-20261204|a2"], merged);
    }

    [Fact]
    public void Ties_GoByKindName_ThenFileOrder()
    {
        var merged = MergeMessages(
            ("zeta-20261204.log", LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "z")),
            ("agent-20261204.log", LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "a")),
            ("audit-20261204.log", LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "u")));

        Assert.Equal(["agent-20261204|a", "audit-20261204|u", "zeta-20261204|z"], merged);
    }

    [Fact]
    public void AClockStepBack_WithinAFile_DoesNotReorderIt()
    {
        var merged = MergeMessages(
            ("agent-20261204.log", LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "a1") + LogsTest.Line("09:00:00.000 +00:00", "INF", "S", "a2-stepped-back") + LogsTest.Line("10:02:00.000 +00:00", "INF", "S", "a3")),
            ("audit-20261204.log", LogsTest.Line("09:30:00.000 +00:00", "INF", "S", "u1") + LogsTest.Line("10:01:00.000 +00:00", "INF", "S", "u2")));

        Assert.Equal(["audit-20261204|u1", "agent-20261204|a1", "agent-20261204|a2-stepped-back", "audit-20261204|u2", "agent-20261204|a3"], merged);
    }

    [Fact]
    public void TimestamplessEntries_StayWithTheirFile()
    {
        var merged = MergeMessages(
            ("agent-20261204.log", "preamble\n" + LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "a1")),
            ("audit-20261204.log", LogsTest.Line("09:59:00.000 +00:00", "INF", "S", "u1") + LogsTest.Line("10:01:00.000 +00:00", "INF", "S", "u2")));

        Assert.Equal(["audit-20261204|u1", "agent-20261204|preamble", "agent-20261204|a1", "audit-20261204|u2"], merged);
    }

    [Fact]
    public void AFileWithNoTimestamps_SortsAsOneBlock_AtItsLastWriteTime()
    {
        var notes = LogsTest.Entries("one\ntwo\nthree\n", "notes.log", lastWrite: new DateTime(2026, 12, 4, 10, 0, 30, DateTimeKind.Utc));
        var agent = LogsTest.Entries(LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "a1") + LogsTest.Line("10:00:31.000 +00:00", "INF", "S", "a2"));
        var other = LogsTest.Entries(LogsTest.Line("10:00:30.000 +00:00", "INF", "S", "x1") + LogsTest.Line("10:00:30.500 +00:00", "INF", "S", "x2"), "aaa-20261204.log");

        var merged = LogMerge.Entries([agent, notes, other]).Select(e => e.Lines[0][(e.Header?.MessageStart ?? 0)..]).ToList();

        // 'notes' ties with x1 at 10:00:30 and sorts after kind 'aaa', but its three lines stay together.
        Assert.Equal(["a1", "x1", "one", "two", "three", "x2", "a2"], merged);
    }
}

public sealed class LogFiltersTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private static LogsOptions Options(params string[] args) => Assert.IsType<LogsOptions>(LogFilters.Parse(args, Now, LogsTest.PlusOne).Value);

    private static string Usage(params string[] args) => Assert.IsType<LogsUsageError>(LogFilters.Parse(args, Now, LogsTest.PlusOne).Value).Message;

    [Theory]
    [InlineData("30m", 11, 30)]
    [InlineData("2h", 10, 0)]
    [InlineData("3d", 12, 0)]
    public void Since_Durations(string value, int hour, int minute)
    {
        var since = Options("--since", value).Filter.Since!.Value;
        Assert.Equal(hour, since.UtcDateTime.Hour);
        Assert.Equal(minute, since.UtcDateTime.Minute);
        Assert.Equal(value == "3d" ? 1 : 4, since.UtcDateTime.Day);
    }

    [Theory]
    [InlineData("2026-12-04", "2026-12-04T00:00:00+01:00")]
    [InlineData("2026-12-04T13:00", "2026-12-04T13:00:00+01:00")]
    [InlineData("2026-12-04 13:00", "2026-12-04T13:00:00+01:00")]
    [InlineData("2026-12-04T13:00:15", "2026-12-04T13:00:15+01:00")]
    public void Until_DatesAndLocalTimes(string value, string expected) =>
        Assert.Equal(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), Options("--until", value).Filter.Until);

    [Theory]
    [InlineData("yesterday")]
    [InlineData("30")]
    [InlineData("30x")]
    [InlineData("2026-13-01")]
    [InlineData("-2h")]
    public void InvalidTimes_AreUsageErrors(string value) => Assert.Contains("is not a time", Usage("--since", value), StringComparison.Ordinal);

    [Fact]
    public void SinceAfterUntil_IsAUsageError() => Assert.Contains("after", Usage("--since", "1h", "--until", "2h"), StringComparison.Ordinal);

    [Theory]
    [InlineData("vrb", LogEventLevel.Verbose)]
    [InlineData("Verbose", LogEventLevel.Verbose)]
    [InlineData("dbg", LogEventLevel.Debug)]
    [InlineData("DEBUG", LogEventLevel.Debug)]
    [InlineData("inf", LogEventLevel.Information)]
    [InlineData("information", LogEventLevel.Information)]
    [InlineData("WRN", LogEventLevel.Warning)]
    [InlineData("warning", LogEventLevel.Warning)]
    [InlineData("err", LogEventLevel.Error)]
    [InlineData("Error", LogEventLevel.Error)]
    [InlineData("ftl", LogEventLevel.Fatal)]
    [InlineData("fatal", LogEventLevel.Fatal)]
    public void Level_NamesAndAbbreviations(string value, LogEventLevel level) => Assert.Equal(level, Options("--level", value).Filter.MinimumLevel);

    [Fact]
    public void Level_Unknown_IsAUsageError() => Assert.Contains("not a level", Usage("--level", "loud"), StringComparison.Ordinal);

    [Fact]
    public void Verbs_AndTheirOptions()
    {
        Assert.Equal(LogsVerb.View, Options().Verb);
        Assert.Equal(LogsVerb.Tail, Options("tail").Verb);
        Assert.Equal(LogFilters.DefaultTailCount, Options("tail").Count);
        Assert.Equal(5, Options("tail", "-n", "5").Count);
        Assert.Equal(LogsVerb.List, Options("list", "--dir", "x").Verb);
        Assert.True(Options("--no-pager", "--full-source").NoPager);
        Assert.Equal(["agent", "audit"], Options("--log", "agent, audit").Kinds);
        Assert.IsType<LogsHelpRequested>(LogFilters.Parse(["--help"], Now, LogsTest.Utc).Value);
        Assert.IsType<LogsHelpRequested>(LogFilters.Parse(["tail", "-h"], Now, LogsTest.Utc).Value);
        Assert.Contains("Unknown option", Usage("list", "--level", "err"), StringComparison.Ordinal);
        Assert.Contains("Unknown option", Usage("-n", "5"), StringComparison.Ordinal);
        Assert.Contains("Unknown option", Usage("tail", "--no-pager"), StringComparison.Ordinal);
        Assert.Contains("needs a value", Usage("--grep"), StringComparison.Ordinal);
        Assert.Contains("more than once", Usage("--grep", "a", "--grep", "b"), StringComparison.Ordinal);
        Assert.Contains("not a whole number", Usage("tail", "-n", "-1"), StringComparison.Ordinal);
    }

    [Fact]
    public void Grep_MatchesAContinuationLine_CaseInsensitive()
    {
        var entries = LogsTest.Entries(LogsTest.Line("10:00:00.000 +00:00", "ERR", "S", "failed") + "   at Volume.PVC-A.Attach()\n" + LogsTest.Line("10:00:01.000 +00:00", "INF", "S", "ok"));
        var filter = new LogFilter(Grep: "pvc-a");

        Assert.Equal([true, false], entries.Select(filter.Matches));
    }

    [Fact]
    public void Level_LeavesOutLowerLevelsAndEntriesWithoutOne()
    {
        var entries = LogsTest.Entries("preamble\n" + LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "i") + LogsTest.Line("10:00:01.000 +00:00", "WRN", "S", "w") + LogsTest.Line("10:00:02.000 +00:00", "FTL", "S", "f"));
        var filter = new LogFilter(MinimumLevel: LogEventLevel.Warning);

        Assert.Equal([false, false, true, true], entries.Select(filter.Matches));
    }

    [Fact]
    public void SinceUntil_AreInclusive_OnTheEntrysInstant()
    {
        var entries = LogsTest.Entries(LogsTest.Line("10:00:00.000 +00:00", "INF", "S", "a") + LogsTest.Line("11:00:00.000 +01:00", "INF", "S", "b") + LogsTest.Line("10:30:00.000 +00:00", "INF", "S", "c"));
        var filter = new LogFilter(Since: new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero), Until: new DateTimeOffset(2026, 12, 4, 10, 15, 0, TimeSpan.Zero));

        Assert.Equal([true, true, false], entries.Select(filter.Matches));
    }
}
