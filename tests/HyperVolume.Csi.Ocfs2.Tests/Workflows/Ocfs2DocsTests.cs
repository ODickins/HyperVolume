using HyperVolume.Csi.Ocfs2.O2cb;

namespace HyperVolume.Csi.Ocfs2.Tests.Workflows;

/// <summary>The runbook and the test list keep the leave script's bound and the rejoin wait in step with the code.</summary>
public sealed class Ocfs2DocsTests
{
    private static readonly string Root = RepoRoot();

    [Fact]
    public void Runbook_StatesTheShutdownBound_AndTheRejoinWait()
    {
        var runbook = File.ReadAllText(Path.Combine(Root, "docs", "reference", "runbook.md"));
        Assert.Contains("**Guest shutdown time bound.**", runbook, StringComparison.Ordinal);
        Assert.Contains($"`TimeoutStopSec={LeaveScript.TimeoutStopSec}`", runbook, StringComparison.Ordinal);
        Assert.Contains($"eight scans of ≤ {LeaveScript.ScanTimeoutSec} s", runbook, StringComparison.Ordinal);
        Assert.Contains("**Re-join of an already-registered node**", runbook, StringComparison.Ordinal);
        Assert.Contains("record's **current** generation", runbook, StringComparison.Ordinal);
    }

    [Fact]
    public void TestProgress_HasTheWorstCaseShutdownTiming()
    {
        var progress = File.ReadAllText(Path.Combine(Root, "docs", "testing", "test-progress.md"));
        Assert.Contains("**(18) Worst-case guest shutdown time**", progress, StringComparison.Ordinal);
        Assert.Contains($"`TimeoutStopSec={LeaveScript.TimeoutStopSec}`", progress, StringComparison.Ordinal);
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

        throw new InvalidOperationException("HyperVolume.slnx not found above the test directory");
    }
}
