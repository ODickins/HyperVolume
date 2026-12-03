extern alias driver;

using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Hosting;
using driver::HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Tests.Devices;

/// <summary>
/// <see cref="DeviceInspector"/> over a fake low-level layer: what it measures becomes exactly <see cref="FormatInputs"/>,
/// the exclusive fd stays held while blkid and wipefs run, and failures map to inputs the rules refuse.
/// </summary>
public sealed class DeviceInspectorTests : IDisposable
{
    private const long Size = 1024L * 1024 * 1024;
    private const string Dev = "/dev/sdb";
    private const string NoSignatures = "{\n   \"signatures\": [\n   ]\n}\n";

    private readonly FakeBlockDeviceIo _io = new();
    private readonly FakeExec _exec = new();
    private readonly FakeLifetime _lifetime = new();
    private readonly DeviceInspector _inspector;

    public DeviceInspectorTests()
    {
        _inspector = new DeviceInspector(_io, _exec, _lifetime);
        _exec.Answer(KnownTools.Blkid, 2);
        _exec.Answer(KnownTools.Wipefs, 0, NoSignatures);
    }

    public void Dispose() => _lifetime.Dispose();

    [LinuxFact]
    public async Task BlankDevice_GivesTheInputsForFormatNew_AndHoldsTheFdThroughTheTools()
    {
        var device = new FakeDevice(Size, EdgeCheck.Zero);
        _io.Open = _ => device;
        _exec.OnRun = tool => Assert.False(device.Disposed, $"{tool} ran after the exclusive fd was closed");

        using var inspected = Assert.IsType<DeviceInspected>((await _inspector.InspectAsync(Dev, Size, "xfs", CancellationToken.None)).Value);

        Assert.Equal(
            new FormatInputs(new DeviceSize(Size), Size, EdgeCheck.Zero, new ToolOutput(2, ""), new ToolOutput(0, NoSignatures), "xfs", false),
            inspected.Inputs);
        Assert.Equal(new FormatNew("xfs"), FormatRules.Decide(inspected.Inputs).Value);
        Assert.Equal(Size, device.EdgesReadWithSize);
        Assert.Equal(
            [(KnownTools.Blkid, new[] { "-p", "-o", "export", Dev }), (KnownTools.Wipefs, new[] { "-n", "-J", Dev })],
            _exec.Calls.ToArray());
        Assert.Equal([Dev], _io.Opened);

        Assert.False(device.Disposed);
        inspected.Dispose();
        Assert.True(device.Disposed);
    }

    [LinuxFact]
    public async Task ExistingFilesystem_GivesTheInputsForMountExisting()
    {
        _io.Open = _ => new FakeDevice(Size, EdgeCheck.HasData);
        _exec.Answer(KnownTools.Blkid, 0, "DEVNAME=/dev/sdb\nTYPE=xfs\nUSAGE=filesystem\n");
        using var inspected = Assert.IsType<DeviceInspected>((await _inspector.InspectAsync(Dev, Size, "xfs", CancellationToken.None)).Value);
        Assert.Equal(new MountExisting("xfs"), FormatRules.Decide(inspected.Inputs).Value);
    }

    [LinuxFact]
    public async Task Busy_IsDeviceBusy_AndNothingRuns()
    {
        _io.Open = _ => new DeviceBusy();
        Assert.IsType<DeviceBusy>((await _inspector.InspectAsync(Dev, Size, "xfs", CancellationToken.None)).Value);
        Assert.Empty(_exec.Calls);
    }

    [LinuxFact]
    public async Task OpenFailure_IsAnUnreadableDevice_AndNoToolRuns()
    {
        // blkid exits 2 for a device it can't open: it must never get the chance to look "blank".
        _io.Open = _ => new DeviceOpenFailed(2, "No such file or directory (errno 2)");
        using var inspected = Assert.IsType<DeviceInspected>((await _inspector.InspectAsync(Dev, Size, "xfs", CancellationToken.None)).Value);
        Assert.Equal(new DeviceUnreadable("No such file or directory (errno 2)"), inspected.Inputs.Size.Value);
        Assert.Equal(FormatRefusal.DeviceUnreadable, Assert.IsType<RefuseDevice>(FormatRules.Decide(inspected.Inputs).Value).Kind);
        Assert.Empty(_exec.Calls);
    }

    [LinuxFact]
    public async Task UnreadableSize_StopsBeforeTheEdgesAndTools_AndKeepsTheHold()
    {
        var device = new FakeDevice(new DeviceUnreadable("BLKGETSIZE64: EIO"), EdgeCheck.Zero);
        _io.Open = _ => device;
        var inspected = Assert.IsType<DeviceInspected>((await _inspector.InspectAsync(Dev, Size, "xfs", CancellationToken.None)).Value);
        Assert.Equal(FormatRefusal.DeviceUnreadable, Assert.IsType<RefuseDevice>(FormatRules.Decide(inspected.Inputs).Value).Kind);
        Assert.Null(device.EdgesReadWithSize);
        Assert.Empty(_exec.Calls);
        inspected.Dispose();
        Assert.True(device.Disposed);
    }

    [LinuxFact]
    public async Task WrongSize_IsMeasuredAsIs_AndTheRulesRefuse()
    {
        _io.Open = _ => new FakeDevice(Size - 4096, EdgeCheck.Zero);
        using var inspected = Assert.IsType<DeviceInspected>((await _inspector.InspectAsync(Dev, Size, "xfs", CancellationToken.None)).Value);
        Assert.Equal(FormatRefusal.SizeMismatch, Assert.IsType<RefuseDevice>(FormatRules.Decide(inspected.Inputs).Value).Kind);
    }

    [LinuxFact]
    public async Task ATool_ThatTimesOutOrDoesntStart_IsAnExitNoRuleAccepts()
    {
        _exec.Answer(KnownTools.Blkid, new ExecTimedOut(DeviceInspector.ToolTimeout, "", ""));
        _exec.Answer(KnownTools.Wipefs, new ExecNotStarted("wipefs wasn't found"));
        using var inspected = Assert.IsType<DeviceInspected>((await _inspector.InspectAsync(Dev, Size, "xfs", CancellationToken.None)).Value);
        Assert.Equal(new ToolOutput(-1, ""), inspected.Inputs.Blkid);
        Assert.Equal(new ToolOutput(-1, ""), inspected.Inputs.Wipefs);
        Assert.Equal(FormatRefusal.BlkidFailed, Assert.IsType<RefuseDevice>(FormatRules.Decide(inspected.Inputs).Value).Kind);

        _exec.Answer(KnownTools.Blkid, 2);
        using var again = Assert.IsType<DeviceInspected>((await _inspector.InspectAsync(Dev, Size, "xfs", CancellationToken.None)).Value);
        Assert.Equal(FormatRefusal.WipefsFailed, Assert.IsType<RefuseDevice>(FormatRules.Decide(again.Inputs).Value).Kind);
    }

    [LinuxFact]
    public async Task Shutdown_IsReportedInTheInputs()
    {
        _lifetime.StopApplication();
        using var inspected = Assert.IsType<DeviceInspected>((await _inspector.InspectAsync(Dev, Size, "xfs", CancellationToken.None)).Value);
        Assert.True(inspected.Inputs.ShutdownStarted);
        Assert.Equal(FormatRefusal.ShuttingDown, Assert.IsType<RefuseDevice>(FormatRules.Decide(inspected.Inputs).Value).Kind);
    }

    [LinuxFact]
    public async Task Cancellation_ClosesTheFd_AndThrows()
    {
        var device = new FakeDevice(Size, EdgeCheck.Zero);
        _io.Open = _ => device;
        using var cancel = new CancellationTokenSource();
        _exec.Answer(KnownTools.Wipefs, (_, token) =>
        {
            cancel.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult<ExecResult>(new ExecCompleted(0, NoSignatures, ""));
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _inspector.InspectAsync(Dev, Size, "xfs", cancel.Token));
        Assert.True(device.Disposed);
    }

    [LinuxFact]
    public void CheckBusy_OpensAndClosesAtOnce()
    {
        var device = new FakeDevice(Size, EdgeCheck.Zero);
        _io.Open = _ => device;
        var result = _inspector.CheckBusy(Dev);
        Assert.IsType<DeviceNotBusy>(result.Value);
        Assert.True(result.Passed());
        Assert.True(device.Disposed);

        _io.Open = _ => new DeviceBusy();
        Assert.False(_inspector.CheckBusy(Dev).Passed());

        _io.Open = _ => new DeviceOpenFailed(5, "EIO");
        var failed = _inspector.CheckBusy(Dev);
        Assert.Equal(new BusyCheckFailed("EIO"), failed.Value);
        Assert.False(failed.Passed());
    }

    [LinuxFact]
    public async Task FlushBuffers_RunsBlockdev()
    {
        Assert.IsType<Flushed>((await _inspector.FlushBuffersAsync(Dev, CancellationToken.None)).Value);
        var (tool, arguments) = Assert.Single(_exec.Calls);
        Assert.Equal(KnownTools.Blockdev, tool);
        Assert.Equal(["--flushbufs", Dev], arguments);

        _exec.Answer(KnownTools.Blockdev, 1, stderr: "blockdev: cannot open /dev/sdb");
        Assert.Contains("cannot open", Assert.IsType<FlushFailed>((await _inspector.FlushBuffersAsync(Dev, CancellationToken.None)).Value).Reason, StringComparison.Ordinal);
    }
}

/// <summary><see cref="Formatter"/>: pinned options, no mkfs after shutdown started, detached from the caller's cancellation.</summary>
public sealed class FormatterTests : IDisposable
{
    private const string Dev = "/dev/sdb";

    private readonly FakeExec _exec = new();
    private readonly FakeLifetime _lifetime = new();
    private readonly DetachedOperations _detached = new();
    private readonly Formatter _formatter;

    public FormatterTests() => _formatter = new Formatter(_exec, _detached, _lifetime);

    public void Dispose() => _lifetime.Dispose();

    [LinuxFact]
    public async Task Xfs_UsesThePinnedOptions_NeverForce()
    {
        Assert.Equal(new Formatted("xfs"), (await _formatter.FormatAsync(Dev, "xfs", CancellationToken.None)).Value);
        var (tool, arguments) = Assert.Single(_exec.Calls);
        Assert.Equal(KnownTools.MkfsXfs, tool);
        Assert.Equal(
            [
                "-K", "-m", "crc=1,finobt=1,reflink=1,rmapbt=0,bigtime=1,inobtcount=1,metadir=0",
                "-i", "sparse=1,nrext64=0,exchange=0", "-n", "ftype=1,parent=0", Dev,
            ],
            arguments);
        Assert.DoesNotContain("-f", arguments);
    }

    [LinuxFact]
    public async Task Ext4_UsesThePinnedOptions_NeverForce()
    {
        Assert.Equal(new Formatted("ext4"), (await _formatter.FormatAsync(Dev, "ext4", CancellationToken.None)).Value);
        var (tool, arguments) = Assert.Single(_exec.Calls);
        Assert.Equal(KnownTools.MkfsExt4, tool);
        Assert.Equal(["-b", "4096", "-E", "nodiscard", "-O", "^orphan_file,^metadata_csum_seed", Dev], arguments);
        Assert.DoesNotContain("-F", arguments);
    }

    [LinuxFact]
    public async Task UnknownFilesystem_Fails_WithoutRunningAnything()
    {
        Assert.IsType<FormatFailed>((await _formatter.FormatAsync(Dev, "btrfs", CancellationToken.None)).Value);
        Assert.Empty(_exec.Calls);
    }

    [LinuxFact]
    public async Task MkfsFailure_IsFormatFailed_WithStderr()
    {
        _exec.Answer(KnownTools.MkfsXfs, 1, stderr: "mkfs.xfs: /dev/sdb appears to contain an existing filesystem (ext4).");
        var failed = Assert.IsType<FormatFailed>((await _formatter.FormatAsync(Dev, "xfs", CancellationToken.None)).Value);
        Assert.Contains("existing filesystem", failed.Reason, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task AfterShutdownStarted_MkfsIsRefused()
    {
        _lifetime.StopApplication();
        Assert.IsType<FormatRefusedShuttingDown>((await _formatter.FormatAsync(Dev, "xfs", CancellationToken.None)).Value);
        Assert.Empty(_exec.Calls);
    }

    [LinuxFact]
    public async Task CancellingTheCaller_LeavesMkfsRunning_AndTracked()
    {
        var release = new TaskCompletionSource<ExecResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken mkfsToken = default;
        _exec.Answer(KnownTools.MkfsXfs, (_, token) =>
        {
            mkfsToken = token;
            return release.Task;
        });

        using var cancel = new CancellationTokenSource();
        var format = _formatter.FormatAsync(Dev, "xfs", cancel.Token);
        Assert.Equal(1, _detached.Count);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => format);

        Assert.False(mkfsToken.CanBeCanceled);
        Assert.Equal(1, _detached.Count);
        release.SetResult(new ExecCompleted(0, "", ""));
        await _detached.WhenIdleAsync(CancellationToken.None);
        Assert.Equal(0, _detached.Count);
    }
}
