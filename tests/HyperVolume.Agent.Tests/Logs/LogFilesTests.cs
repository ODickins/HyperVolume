using System.Text;
using HyperVolume.Agent.Logs;

namespace HyperVolume.Agent.Tests.Logs;

public sealed class LogFilesTests
{
    [Theory]
    [InlineData("agent-2026.log", "agent", "2026", 0)]
    [InlineData("agent-202612.log", "agent", "202612", 0)]
    [InlineData("agent-20261204.log", "agent", "20261204", 0)]
    [InlineData("agent-2026120413.log", "agent", "2026120413", 0)]
    [InlineData("agent-202612041305.log", "agent", "202612041305", 0)]
    [InlineData("agent-20261204_001.log", "agent", "20261204", 1)]
    [InlineData("agent-202612041305_012.log", "agent", "202612041305", 12)]
    [InlineData("audit-20261204.log", "audit", "20261204", 0)]
    [InlineData("csi-bridge-20261204.log", "csi-bridge", "20261204", 0)]
    [InlineData("agent20261204.log", "agent", "20261204", 0)]
    [InlineData("AGENT-20261204.LOG", "AGENT", "20261204", 0)]
    public void RollingNames(string name, string kind, string period, int sequence)
    {
        var file = Assert.IsType<LogFile>(LogFiles.Classify(new LogFileStat(name, 1, DateTime.UtcNow)));

        Assert.Equal(kind, file.Kind);
        Assert.Equal(period, file.Period);
        Assert.Equal(sequence, file.Sequence);
        Assert.Equal(name[..^4], file.LogName);
    }

    [Theory]
    [InlineData("foo.log", "foo", 0)]
    [InlineData("foo_001.log", "foo", 1)]
    [InlineData("20261204.log", "20261204", 0)]
    [InlineData("v2.log", "v2", 0)]
    public void NamesWithoutAPeriod(string name, string kind, int sequence)
    {
        var file = Assert.IsType<LogFile>(LogFiles.Classify(new LogFileStat(name, 1, DateTime.UtcNow)));

        Assert.Equal(kind, file.Kind);
        Assert.Null(file.Period);
        Assert.Equal(sequence, file.Sequence);
    }

    [Theory]
    [InlineData("agent-20261204.txt")]
    [InlineData("agent.log.1")]
    [InlineData("agent.json")]
    [InlineData(".log")]
    public void NotLogFiles(string name) => Assert.Null(LogFiles.Classify(new LogFileStat(name, 1, DateTime.UtcNow)));

    [Fact]
    public void Ordering_ByKind_ThenPeriod_ThenSequence_FilesWithoutAPeriodByLastWrite()
    {
        var t = new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc);
        var files = LogFiles.Discover(
        [
            new LogFileStat("audit-20261204.log", 1, t),
            new LogFileStat("agent-20261204_001.log", 1, t),
            new LogFileStat("agent-20261204.log", 1, t),
            new LogFileStat("agent-20261203.log", 1, t.AddDays(1)),
            new LogFileStat("Agent-20261204_002.log", 1, t),
            new LogFileStat("foo_001.log", 1, t.AddHours(2)),
            new LogFileStat("foo.log", 1, t.AddHours(1)),
            new LogFileStat("readme.txt", 1, t),
        ]);

        Assert.Equal(
            ["agent-20261203", "agent-20261204", "agent-20261204_001", "Agent-20261204_002", "audit-20261204", "foo", "foo_001"],
            files.Select(f => f.LogName));
        Assert.Equal(["agent", "audit", "foo"], LogFiles.Kinds(files));
    }

    [Fact]
    public void TheRealFolder_ListsOnlyLogFilesDirectlyInIt()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(temp.Combine("agent-20261204.log"), "x");
        File.WriteAllText(temp.Combine("upper.LOG"), "x");
        File.WriteAllText(temp.Combine("agent.json"), "{}");
        Directory.CreateDirectory(temp.Combine("sub.log"));
        Directory.CreateDirectory(temp.Combine("sub"));
        File.WriteAllText(temp.Combine("sub", "nested-20261204.log"), "x");

        var listed = Assert.IsType<LogDirectoryListed>(new FileSystemLogDirectory(temp.Path).List().Value);

        Assert.Equal(["agent-20261204.log", "upper.LOG"], listed.Files.Select(f => f.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AMissingFolder_IsMissing() =>
        Assert.IsType<LogDirectoryMissing>(new FileSystemLogDirectory(Path.Combine(Path.GetTempPath(), "hypervolume-tests", Guid.NewGuid().ToString("N"))).List().Value);

    /// <summary>
    /// No log name is hard-coded under <c>Logs/</c> (owner decision 2026-12-04): the command discovers what is in the
    /// folder, so a component added later needs no change there.
    /// </summary>
    [Fact]
    public void SourceScan_NoLogNameUnderLogs()
    {
        var folder = Path.Combine(RepoRoot(), "src", "HyperVolume.Agent", "Logs");
        var files = Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            Assert.False(text.Contains("agent-", StringComparison.OrdinalIgnoreCase), $"{file} names a log ('agent-').");
            Assert.False(text.Contains("audit-", StringComparison.OrdinalIgnoreCase), $"{file} names a log ('audit-').");
        }
    }

    /// <summary>The service's sink holds its file open for writing (sharing read only); reading must still work.</summary>
    [WindowsOnlyFact]
    public void AFileHeldOpenForWriting_CanBeRead()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("agent-20261204.log");
        using var writer = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        writer.Write(Encoding.UTF8.GetBytes(LogsTest.Line("10:00:00.000 +00:00", "INF", "Src", "held")));
        writer.Flush();

        var directory = new FileSystemLogDirectory(temp.Path);
        var listed = Assert.IsType<LogDirectoryListed>(directory.List().Value);
        var file = Assert.Single(LogFiles.Discover(listed.Files));
        // No end: the reader sizes the file from its open handle, as the commands do. The listing's length is 0 here on
        // NTFS while the writer holds the file (the directory entry's size is updated lazily; seen on Windows CI).
        var entries = new LogFileReader(file, 0, () => directory.OpenRead(file.Name), LogsTest.Utc).Entries().ToList();

        Assert.Equal("held", entries.Single().Lines[0][^4..]);
    }

    /// <summary>
    /// The other order: our shared read handle is open (the pager keeps one) when the service opens the file to write,
    /// as Serilog does on a roll or a restart (<c>FileAccess.Write</c>, <c>FileShare.Read</c>): the writer must not fail.
    /// </summary>
    [WindowsOnlyFact]
    public void AWriterCanOpenTheFile_WhileWeHoldItOpen()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("agent-20261204.log");
        File.WriteAllText(path, LogsTest.Line("10:00:00.000 +00:00", "INF", "Src", "first"));
        using var reader = new FileSystemLogDirectory(temp.Path).OpenRead("agent-20261204.log");

        using (var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            writer.Write(Encoding.UTF8.GetBytes(LogsTest.Line("10:00:01.000 +00:00", "INF", "Src", "second")));
        }

        Assert.True(reader.Length > 0);
    }

    [Fact]
    public void Ordering_IsATotalOrder_WithDatedAndUndatedFilesOfOneKind()
    {
        var t = new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc);
        LogFileStat[] stats =
        [
            new("x.log", 1, t.AddDays(-5)),
            new("x-20261203.log", 1, t.AddDays(2)),
            new("x-20261204.log", 1, t),
            new("x_001.log", 1, t.AddDays(-1)),
            new("x-20261204_001.log", 1, t.AddDays(-9)),
        ];
        string[] expected = ["x-20261203", "x-20261204", "x-20261204_001", "x", "x_001"];

        for (var shift = 0; shift < stats.Length; shift++)
        {
            var shuffled = stats.Skip(shift).Concat(stats.Take(shift)).Reverse().ToArray();
            Assert.Equal(expected, LogFiles.Discover(shuffled).Select(f => f.LogName));
        }
    }

    internal static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Directory.Build.props")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
