extern alias driver;

using System.Diagnostics;
using driver::HyperVolume.Csi.Devices;

namespace HyperVolume.Csi.Tests.Devices;

/// <summary><see cref="ProcessExec"/>: argument lists only (no shell), LC_ALL=C, stdin closed, timeouts and cancellation.</summary>
public sealed class ExecTests
{
    private const string Printf = "/usr/bin/printf";
    private const string Env = "/usr/bin/env";
    private const string Sleep = "/usr/bin/sleep";
    private const string False = "/usr/bin/false";
    private const string Cat = "/usr/bin/cat";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly ProcessExec _exec = new([Printf, Env, Sleep, False, Cat]);

    [LinuxFact]
    public async Task Arguments_ArePassedVerbatim_NeverThroughAShell()
    {
        string[] tricky = ["a b", "", "$(echo pwned)", "`id`", "x; rm -rf /", "'quoted'", "\"dq\"", "*", "~", "back\\slash", "new\nline"];
        var result = Completed(await _exec.RunAsync(Printf, ["[%s]", .. tricky], Timeout, CancellationToken.None));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Concat(tricky.Select(a => $"[{a}]")), result.Stdout);
    }

    [LinuxFact]
    public async Task Environment_HasLcAllC_AndNoLang()
    {
        var result = Completed(await _exec.RunAsync(Env, [], Timeout, CancellationToken.None));
        var lines = result.Stdout.Split('\n');
        Assert.Contains("LC_ALL=C", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("LANG=", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task ExitCodeAndStderr_AreCaptured()
    {
        Assert.Equal(1, Completed(await _exec.RunAsync(False, [], Timeout, CancellationToken.None)).ExitCode);

        var missing = Completed(await _exec.RunAsync(Cat, ["/nonexistent/hypervolume"], Timeout, CancellationToken.None));
        Assert.NotEqual(0, missing.ExitCode);
        Assert.Contains("No such file or directory", missing.Stderr, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task StandardInput_IsClosed_SoAToolNeverWaitsForInput()
    {
        var stopwatch = Stopwatch.StartNew();
        var result = Completed(await _exec.RunAsync(Cat, [], Timeout, CancellationToken.None));
        Assert.Equal((0, ""), (result.ExitCode, result.Stdout));
        // Under the tool timeout: a cat waiting for input would only end there (and as ExecTimedOut). Not a tighter
        // bound, which a busy CI runner's process start could exceed.
        Assert.True(stopwatch.Elapsed < Timeout, $"took {stopwatch.Elapsed}");
    }

    [LinuxFact]
    public async Task Timeout_KillsTheTool()
    {
        var stopwatch = Stopwatch.StartNew();
        var result = await _exec.RunAsync(Sleep, ["30"], TimeSpan.FromMilliseconds(200), CancellationToken.None);
        Assert.Equal(TimeSpan.FromMilliseconds(200), Assert.IsType<ExecTimedOut>(result.Value).Timeout);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10));
    }

    [LinuxFact]
    public async Task Cancellation_KillsTheTool_AndThrows()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var stopwatch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _exec.RunAsync(Sleep, ["30"], Timeout, cancel.Token));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10));
    }

    [LinuxFact]
    public async Task OnlyAllowedTools_Run()
    {
        var notAllowed = await _exec.RunAsync("/usr/bin/id", [], Timeout, CancellationToken.None);
        Assert.Contains("isn't an allowed tool", Assert.IsType<ExecNotStarted>(notAllowed.Value).Reason, StringComparison.Ordinal);

        // The production set: names only, and a shell is never one of them.
        var production = new ProcessExec();
        foreach (var shell in new[] { "sh", "bash", "/bin/sh" })
        {
            Assert.IsType<ExecNotStarted>((await production.RunAsync(shell, ["-c", "true"], Timeout, CancellationToken.None)).Value);
        }
    }

    [LinuxFact]
    public async Task AnAllowedToolThatIsntInstalled_IsNotStarted()
    {
        var exec = new ProcessExec(["hypervolume-no-such-tool", "/nonexistent/tool"]);
        Assert.Contains("wasn't found", Assert.IsType<ExecNotStarted>((await exec.RunAsync("hypervolume-no-such-tool", [], Timeout, CancellationToken.None)).Value).Reason, StringComparison.Ordinal);
        Assert.IsType<ExecNotStarted>((await exec.RunAsync("/nonexistent/tool", [], Timeout, CancellationToken.None)).Value);
    }

    [LinuxFact]
    public void ProductionTools_AreTheKnownSet()
    {
        Assert.Equal(
            ["blkid", "wipefs", "mkfs.xfs", "mkfs.ext4", "findmnt", "mount", "umount", "blockdev", "xfs_growfs", "resize2fs"],
            KnownTools.All);
        Assert.All(KnownTools.SearchPath, dir => Assert.StartsWith("/", dir, StringComparison.Ordinal));
    }

    [LinuxFact]
    public void Describe_TrimsStderr()
    {
        ExecResult failed = new ExecCompleted(32, "", "mount: wrong fs type\n");
        Assert.Equal("mount exited with 32: mount: wrong fs type", failed.Describe("mount"));
        ExecResult timedOut = new ExecTimedOut(TimeSpan.FromSeconds(30), "", "");
        Assert.Contains("30 s", timedOut.Describe("mkfs.xfs"), StringComparison.Ordinal);
    }

    private static ExecCompleted Completed(ExecResult result) => Assert.IsType<ExecCompleted>(result.Value);
}
