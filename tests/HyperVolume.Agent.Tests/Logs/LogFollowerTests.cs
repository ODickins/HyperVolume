using HyperVolume.Agent.Logs;
using Serilog.Events;

namespace HyperVolume.Agent.Tests.Logs;

/// <summary><c>logs tail</c>'s follower over an in-memory folder and a manual clock.</summary>
public sealed class LogFollowerTests
{
    private readonly FakeLogDirectory _dir = new();
    private readonly ManualTimeProvider _clock = ManualTimeProvider.AtDefaultStart();
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();

    private LogFollower Follower(LogFilter? filter = null, IReadOnlyList<string>? kinds = null) =>
        new(_dir, kinds, filter ?? LogFilter.All, LogRenderOptions.Default, LogsTest.Utc, _clock, _output, _error);

    private IReadOnlyList<LogFile> Files() => LogFiles.Discover(Assert.IsType<LogDirectoryListed>(_dir.List().Value).Files);

    /// <summary>What was printed since the last call, as lines.</summary>
    private List<string> Printed()
    {
        var text = _output.ToString();
        _output.GetStringBuilder().Clear();
        return text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    private static string L(string time, string message, string level = "INF") => LogsTest.Line(time + ".000 +00:00", level, "S", message);

    [Fact]
    public void Start_PrintsTheLastNEntries_Merged()
    {
        _dir.Write("agent-20261204.log", L("10:00:00", "a1") + L("10:00:02", "a2") + L("10:00:04", "a3"));
        _dir.Write("audit-20261204.log", L("10:00:01", "u1") + L("10:00:03", "u2"));
        var follower = Follower();

        follower.Start(Files(), 3);

        Assert.Equal(
        [
            "agent-20261204: 2026-12-04 10:00:02.000 +00:00 [INF] S: a2",
            "audit-20261204: 2026-12-04 10:00:03.000 +00:00 [INF] S: u2",
            "agent-20261204: 2026-12-04 10:00:04.000 +00:00 [INF] S: a3",
        ], Printed());
    }

    [Fact]
    public void Appends_AreFollowed_AndEachPollIsMergedAcrossFiles()
    {
        _dir.Write("agent-20261204.log", L("10:00:00", "a1"));
        _dir.Write("audit-20261204.log", "");
        var follower = Follower();
        follower.Start(Files(), 0);
        Assert.Empty(Printed());

        _dir.Append("agent-20261204.log", L("10:00:03", "a2"));
        _dir.Append("audit-20261204.log", L("10:00:02", "u1") + L("10:00:04", "u2"));
        follower.Poll();

        Assert.Equal(["u1", "a2", "u2"], Printed().Select(l => l[^2..]));
        Assert.Equal(0, follower.Poll());
        Assert.Equal(0, _dir.OpenStreams);
    }

    [Fact]
    public void ADailyRoll_AndASizeRoll_AreFollowedFromTheStart()
    {
        _dir.Write("agent-20261204.log", L("23:59:59", "last of day"));
        var follower = Follower();
        follower.Start(Files(), 0);

        _dir.Write("agent-20261204_001.log", L("23:59:59", "size roll"));
        _dir.Write("agent-20261205.log", "2026-12-05 00:00:01.000 +00:00 [INF] S: new day\n");
        follower.Poll();

        Assert.Equal(["size roll", "new day"], Printed().Select(l => l[(l.LastIndexOf(": ", StringComparison.Ordinal) + 2)..]));
    }

    [Fact]
    public void Truncation_RestartsTheFile_WithANotice()
    {
        _dir.Write("agent-20261204.log", L("10:00:00", "a1") + L("10:00:01", "a2"));
        var follower = Follower();
        follower.Start(Files(), 0);

        _dir.Write("agent-20261204.log", L("11:00:00", "b1"));
        follower.Poll();

        var printed = Printed();
        Assert.Equal(2, printed.Count);
        Assert.Contains("got shorter", printed[0], StringComparison.Ordinal);
        Assert.StartsWith("agent-20261204: ", printed[0], StringComparison.Ordinal);
        Assert.EndsWith("b1", printed[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Deletion_IsDroppedSilently()
    {
        _dir.Write("agent-20261203.log", L("10:00:00", "old"));
        _dir.Write("agent-20261204.log", L("10:00:00", "new"));
        var follower = Follower();
        follower.Start(Files(), 0);

        _dir.Delete("agent-20261203.log");
        _dir.Append("agent-20261204.log", L("10:00:01", "more"));
        follower.Poll();

        Assert.Equal(["more"], Printed().Select(l => l[^4..]));
        Assert.Empty(_error.ToString());
    }

    [Fact]
    public void APartialLine_IsHeld_ThenCompleted_OrPrintedAfterTwoSeconds()
    {
        _dir.Write("agent-20261204.log", "");
        var follower = Follower();
        follower.Start(Files(), 0);

        _dir.Append("agent-20261204.log", "2026-12-04 10:00:00.000 +00:00 [INF] S: hal");
        follower.Poll();
        Assert.Empty(Printed());

        _dir.Append("agent-20261204.log", "f\n2026-12-04 10:00:01.000 +00:00 [INF] S: stuck");
        follower.Poll();
        Assert.Equal(["half"], Printed().Select(l => l[^4..]));

        _clock.Advance(TimeSpan.FromSeconds(1));
        follower.Poll();
        Assert.Empty(Printed());

        _clock.Advance(TimeSpan.FromSeconds(1));
        follower.Poll();
        Assert.Equal(["stuck"], Printed().Select(l => l[^5..]));
    }

    [Fact]
    public void AnEntryStraddlingPolls_PrintsItsContinuationLines_AsTheyArrive()
    {
        _dir.Write("agent-20261204.log", "");
        var follower = Follower();
        follower.Start(Files(), 0);

        _dir.Append("agent-20261204.log", L("10:00:00", "failed", "ERR") + "System.Exception: boom\n");
        follower.Poll();
        Assert.Equal(2, Printed().Count);

        _dir.Append("audit-20261204.log", L("09:00:00", "older audit"));
        _dir.Append("agent-20261204.log", "   at X.Y()\n");
        follower.Poll();

        var printed = Printed();
        Assert.Equal(2, printed.Count);
        Assert.StartsWith("agent-20261204: ", printed[0], StringComparison.Ordinal);
        Assert.EndsWith("   at X.Y()", printed[0], StringComparison.Ordinal);
        Assert.EndsWith("older audit", printed[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Filters_Apply_AndContinuationsFollowTheirEntry()
    {
        _dir.Write("agent-20261204.log", L("10:00:00", "fine") + "detail\n");
        var follower = Follower(new LogFilter(MinimumLevel: LogEventLevel.Warning));
        follower.Start(Files(), 10);
        Assert.Empty(Printed());

        _dir.Append("agent-20261204.log", "more detail\n" + L("10:00:01", "careful", "WRN"));
        follower.Poll();

        Assert.Equal(["careful"], Printed().Select(l => l[^7..]));
    }

    [Fact]
    public void OnlyTheSelectedKinds_EvenWhenANewKindAppears()
    {
        _dir.Write("agent-20261204.log", "");
        var follower = Follower(kinds: ["agent"]);
        follower.Start(Files(), 0);

        _dir.Write("csi-bridge-20261204.log", "2026-12-04T10:00:00Z INFO bridge\n");
        _dir.Append("agent-20261204.log", L("10:00:01", "agent"));
        follower.Poll();

        Assert.Equal(["agent"], Printed().Select(l => l[^5..]));
    }

    [Fact]
    public void ADeniedFile_IsReportedOnce_AndTheRestFollowed()
    {
        _dir.Write("agent-20261204.log", L("10:00:00", "a"));
        _dir.Write("audit-20261204.log", L("10:00:00", "u"));
        _dir.Denied.Add("audit-20261204.log");
        var follower = Follower();
        follower.Start(Files(), 5);
        follower.Poll();
        _dir.Append("audit-20261204.log", L("10:00:01", "u2"));
        follower.Poll();

        Assert.Single(Printed());
        var warnings = _error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("run elevated", Assert.Single(warnings), StringComparison.OrdinalIgnoreCase);
    }
}
