extern alias driver;

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace HyperVolume.Csi.Tests.Devices;

/// <summary>Design §7: the per-volume flock and the in-process operation table.</summary>
public sealed class VolumeLocksTests : IDisposable
{
    private const string VolumeId = "2f1c6a0e-1b2d-4c3e-8f4a-5b6c7d8e9f00/pvc-0a1b2c3d";
    private static readonly TimeSpan ShortWait = TimeSpan.FromMilliseconds(200);

    private readonly TempFolder _plugin = new();

    public void Dispose() => _plugin.Dispose();

    private VolumeLocks Locks(TimeSpan? wait = null) => new(_plugin.Path, TimeProvider.System, wait ?? ShortWait);

    [LinuxFact]
    public async Task Lock_IsAFileNamedBySha256OfTheVolumeId_UnderLocks()
    {
        var expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(VolumeId)));
        Assert.Equal(64, expected.Length);
        Assert.Equal(expected, VolumeLocks.FileNameFor(VolumeId));

        using var held = Assert.IsType<VolumeLock>((await Locks().AcquireAsync(VolumeId, CancellationToken.None)).Value);
        Assert.Equal(Path.Combine(_plugin.Path, "locks", expected), held.Path);
        Assert.True(File.Exists(held.Path));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Combine(_plugin.Path, "locks")));
    }

    [LinuxFact]
    public async Task SecondHolder_IsBusyAfterTheWait_AndGetsItOnceReleased()
    {
        var first = Assert.IsType<VolumeLock>((await Locks().AcquireAsync(VolumeId, CancellationToken.None)).Value);

        var stopwatch = Stopwatch.StartNew();
        Assert.IsType<VolumeLockBusy>((await Locks().AcquireAsync(VolumeId, CancellationToken.None)).Value);
        Assert.True(stopwatch.Elapsed >= ShortWait);

        first.Dispose();
        using var second = Assert.IsType<VolumeLock>((await Locks().AcquireAsync(VolumeId, CancellationToken.None)).Value);
        Assert.True(File.Exists(second.Path), "lock files are never deleted");
    }

    [LinuxFact]
    public async Task Release_DuringTheWait_LetsTheWaiterIn()
    {
        var first = Assert.IsType<VolumeLock>((await Locks().AcquireAsync(VolumeId, CancellationToken.None)).Value);
        var waiting = Locks(TimeSpan.FromSeconds(10)).AcquireAsync(VolumeId, CancellationToken.None);
        await Task.Delay(150);
        Assert.False(waiting.IsCompleted);
        first.Dispose();
        using var second = Assert.IsType<VolumeLock>((await waiting).Value);
    }

    [LinuxFact]
    public async Task OtherVolumes_AreIndependent()
    {
        using var a = Assert.IsType<VolumeLock>((await Locks().AcquireAsync(VolumeId, CancellationToken.None)).Value);
        using var b = Assert.IsType<VolumeLock>((await Locks().AcquireAsync(VolumeId + "x", CancellationToken.None)).Value);
        Assert.NotEqual(a.Path, b.Path);
    }

    [LinuxFact]
    public async Task AnotherProcessHoldingTheFlock_MakesItBusy()
    {
        // util-linux flock(1) takes the same flock(2) lock: what the previous pod's driver would hold.
        var path = Locks().PathFor(VolumeId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var holder = Process.Start(new ProcessStartInfo("/usr/bin/flock", ["--exclusive", path, "/usr/bin/sleep", "30"]) { UseShellExecute = false })!;
        try
        {
            // A probe that wins before flock(1) has started must let go at once: a leaked lock would hold the volume itself.
            await AgentHarness.Eventually(
                () =>
                {
                    var probe = Locks(TimeSpan.Zero).AcquireAsync(VolumeId, CancellationToken.None).Result.Value;
                    (probe as VolumeLock)?.Dispose();
                    return probe is VolumeLockBusy;
                },
                "flock(1) to take the lock");
            Assert.IsType<VolumeLockBusy>((await Locks().AcquireAsync(VolumeId, CancellationToken.None)).Value);
        }
        finally
        {
            holder.Kill(entireProcessTree: true); // sleep inherits the locked fd
            await holder.WaitForExitAsync();
        }

        // The killed sleep (which holds the inherited fd) may outlive flock(1) for a moment: wait for it, as the next pod would.
        // Generous for a busy CI runner: the wait ends as soon as the lock is free.
        using var held = Assert.IsType<VolumeLock>((await Locks(TimeSpan.FromSeconds(30)).AcquireAsync(VolumeId, CancellationToken.None)).Value);
    }

    [LinuxFact]
    public async Task UncreatableLockDirectory_IsAFailureNotAnException()
    {
        File.WriteAllText(_plugin.File("locks"), "a file where the directory should be");
        Assert.IsType<VolumeLockFailed>((await Locks().AcquireAsync(VolumeId, CancellationToken.None)).Value);
    }
}

public sealed class VolumeOperationsTests : IDisposable
{
    private const string VolumeId = "2f1c6a0e-1b2d-4c3e-8f4a-5b6c7d8e9f00/pvc-0a1b2c3d";
    private static readonly VolumeOperationKey Stage = new("NodeStage", "/staging|xfs|rw");

    private readonly TempFolder _plugin = new();
    private readonly DetachedOperations _detached = new();
    private readonly VolumeLocks _locks;
    private readonly VolumeOperations _operations;

    public VolumeOperationsTests()
    {
        _locks = new VolumeLocks(_plugin.Path, TimeProvider.System, TimeSpan.FromMilliseconds(200));
        _operations = new VolumeOperations(_locks, _detached);
    }

    public void Dispose() => _plugin.Dispose();

    [LinuxFact]
    public async Task SameOperationAndArguments_JoinsTheRunningOne()
    {
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        Task<string> Work()
        {
            Interlocked.Increment(ref runs);
            return release.Task;
        }

        var first = _operations.RunAsync(VolumeId, Stage, Work, CancellationToken.None);
        var second = _operations.RunAsync(VolumeId, Stage with { }, Work, CancellationToken.None);
        release.SetResult("staged");

        Assert.Equal("staged", (await first).Value);
        Assert.Equal("staged", (await second).Value);
        Assert.Equal(1, runs);
    }

    [LinuxFact]
    public async Task DifferentOperation_OrDifferentArguments_IsAborted()
    {
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = _operations.RunAsync(VolumeId, Stage, () => release.Task, CancellationToken.None);
        await AgentHarness.Eventually(() => File.Exists(_locks.PathFor(VolumeId)), "the operation to take its lock");

        var unstage = await _operations.RunAsync(VolumeId, new VolumeOperationKey("NodeUnstage", "/staging"), () => Task.FromResult("unstaged"), CancellationToken.None);
        Assert.Contains("NodeStage", Assert.IsType<VolumeOperationAborted>(unstage.Value).Reason, StringComparison.Ordinal);

        var otherArgs = await _operations.RunAsync(VolumeId, Stage with { Arguments = "/staging|ext4|rw" }, () => Task.FromResult("x"), CancellationToken.None);
        Assert.IsType<VolumeOperationAborted>(otherArgs.Value);

        release.SetResult("staged");
        Assert.Equal("staged", (await running).Value);
    }

    [LinuxFact]
    public async Task AfterCompletion_TheSameOperationRunsAgain()
    {
        var runs = 0;
        Task<string> Work() => Task.FromResult($"run {Interlocked.Increment(ref runs)}");

        Assert.Equal("run 1", (await _operations.RunAsync(VolumeId, Stage, Work, CancellationToken.None)).Value);
        await AgentHarness.Eventually(() => _operations.Running == 0, "the table to empty");
        Assert.Equal("run 2", (await _operations.RunAsync(VolumeId, Stage, Work, CancellationToken.None)).Value);
        Assert.Equal(0, _operations.Running);
    }

    [LinuxFact]
    public async Task CallerCancellation_StopsOnlyTheWait_TheOperationIsTrackedAndFinishes()
    {
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = false;
        async Task<string> Work()
        {
            var result = await release.Task;
            finished = true;
            return result;
        }

        using var cancel = new CancellationTokenSource();
        var call = _operations.RunAsync(VolumeId, Stage, Work, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        Assert.Equal(1, _detached.Count);
        Assert.Equal(1, _operations.Running);

        // kubelet's retry joins the work the first call started.
        var retry = _operations.RunAsync(VolumeId, Stage, () => Task.FromResult("would run twice"), CancellationToken.None);
        release.SetResult("staged");
        Assert.Equal("staged", (await retry).Value);
        Assert.True(finished);
        await _detached.WhenIdleAsync(CancellationToken.None);
        Assert.Equal(0, _operations.Running);
    }

    [LinuxFact]
    public async Task TheOperationHoldsTheFlock_WhileItRuns()
    {
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = _operations.RunAsync(VolumeId, Stage, async () =>
        {
            inside.SetResult();
            return await release.Task;
        }, CancellationToken.None);
        await inside.Task;

        // Another process (here: another VolumeLocks on the same plugin dir) can't take it.
        var otherProcess = new VolumeLocks(_plugin.Path, TimeProvider.System, TimeSpan.FromMilliseconds(100));
        Assert.IsType<VolumeLockBusy>((await otherProcess.AcquireAsync(VolumeId, CancellationToken.None)).Value);

        release.SetResult("staged");
        await running;
        await _detached.WhenIdleAsync(CancellationToken.None);
        using var after = Assert.IsType<VolumeLock>((await otherProcess.AcquireAsync(VolumeId, CancellationToken.None)).Value);
    }

    [LinuxFact]
    public async Task FlockHeldElsewhere_IsAborted_AndTheWorkNeverRuns()
    {
        var otherProcess = new VolumeLocks(_plugin.Path, TimeProvider.System);
        using var held = Assert.IsType<VolumeLock>((await otherProcess.AcquireAsync(VolumeId, CancellationToken.None)).Value);

        var ran = false;
        var result = await _operations.RunAsync(VolumeId, Stage, () =>
        {
            ran = true;
            return Task.FromResult("x");
        }, CancellationToken.None);

        Assert.Contains("another driver process", Assert.IsType<VolumeOperationAborted>(result.Value).Reason, StringComparison.Ordinal);
        Assert.False(ran);
        await AgentHarness.Eventually(() => _operations.Running == 0, "the table to empty");
    }

    [LinuxFact]
    public async Task DifferentVolumes_RunConcurrently()
    {
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var a = _operations.RunAsync(VolumeId, Stage, () => release.Task, CancellationToken.None);
        var b = _operations.RunAsync(VolumeId + "-other", Stage, () => release.Task, CancellationToken.None);
        await AgentHarness.Eventually(() => _operations.Running == 2, "both to run");
        release.SetResult("staged");
        Assert.Equal("staged", (await a).Value);
        Assert.Equal("staged", (await b).Value);
    }

    [LinuxFact]
    public async Task LockFiles_AreNeverDeleted()
    {
        for (var i = 0; i < 3; i++)
        {
            await _operations.RunAsync($"{VolumeId}-{i}", Stage, () => Task.FromResult("ok"), CancellationToken.None);
        }

        await _detached.WhenIdleAsync(CancellationToken.None);
        Assert.Equal(3, Directory.GetFiles(_locks.Directory).Length);
    }

    [LinuxFact]
    public void NoSourceDeletesALockFile()
    {
        // The rule is structural: nothing in the driver deletes files under the locks directory.
        var source = File.ReadAllText(Path.Combine(Repo.Root().FullName, "src", "HyperVolume.Csi", "Devices", "VolumeLocks.cs"));
        Assert.DoesNotContain("File.Delete", source, StringComparison.Ordinal);
        Assert.DoesNotContain("unlink", source, StringComparison.Ordinal);
    }
}

/// <summary>The device layer is registered in node mode only (the resizer never touches devices).</summary>
public sealed class DeviceWiringTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly TempFolder _resizerFolder = new();

    public void Dispose()
    {
        _folder.Dispose();
        _resizerFolder.Dispose();
    }

    [LinuxFact]
    public async Task NodeMode_ResolvesEverySeam_ResizerModeHasNone()
    {
        await using (var node = await RunningDriver.StartAsync(_folder, "node", "--plugin-dir", _folder.File("plugin")))
        {
            var services = node.App.Services;
            Assert.IsType<ProcessExec>(services.GetRequiredService<IExec>());
            Assert.Equal("/sys", Assert.IsType<SysfsBlockDeviceLocator>(services.GetRequiredService<IBlockDeviceLocator>()).SysfsRoot);
            Assert.IsType<DeviceInspector>(services.GetRequiredService<IDeviceInspector>());
            Assert.IsType<Formatter>(services.GetRequiredService<IFormatter>());
            Assert.IsType<Mounter>(services.GetRequiredService<IMounter>());
            Assert.Equal(Path.Combine(_folder.File("plugin"), "locks"), services.GetRequiredService<VolumeLocks>().Directory);
            Assert.NotNull(services.GetRequiredService<VolumeOperations>());
            Assert.NotNull(services.GetRequiredService<StartupSelfCheck>());
            Assert.False(Directory.Exists(_folder.File("plugin")), "nothing is created at startup");
        }

        await using var resizer = await RunningDriver.StartAsync(_resizerFolder, "resizer");
        Assert.Null(resizer.App.Services.GetService<IExec>());
        Assert.Null(resizer.App.Services.GetService<IMounter>());
        Assert.Null(resizer.App.Services.GetService<VolumeLocks>());
    }
}
