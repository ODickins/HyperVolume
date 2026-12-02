extern alias driver;

using System.Diagnostics;
using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Hosting;
using driver::HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Tests.Devices;

/// <summary>A loop device over a sparse temp file (root only). Detached, with anything mounted from it, on dispose.</summary>
public sealed class LoopDevice : IDisposable
{
    public const long DefaultSize = 512L * 1024 * 1024;

    private readonly TempFolder _folder = new();

    public LoopDevice(long size = DefaultSize, Action<FileStream>? prepare = null)
    {
        BackingFile = _folder.File("hvcsi-loop.img");
        using (var file = new FileStream(BackingFile, FileMode.CreateNew))
        {
            file.SetLength(size);
            prepare?.Invoke(file);
        }

        Size = size;
        Path = Tool.Run("losetup", "--find", "--show", BackingFile).Trim();
        Number = SysfsBlockDeviceLocator.ParseDeviceNumber(File.ReadAllText($"/sys/class/block/{System.IO.Path.GetFileName(Path)}/dev"))!.Value;
    }

    public string BackingFile { get; }

    public string Path { get; }

    public long Size { get; }

    public DeviceNumber Number { get; }

    public string Directory(string name) => System.IO.Directory.CreateDirectory(_folder.File(name)).FullName;

    public void Dispose()
    {
        foreach (var target in File.ReadAllLines("/proc/self/mountinfo")
                     .Select(l => l.Split(' '))
                     .Where(f => f.Length > 4 && f[4].StartsWith(_folder.Path, StringComparison.Ordinal))
                     .Select(f => f[4])
                     .Reverse())
        {
            Tool.TryRun("umount", "--lazy", target);
        }

        Tool.TryRun("losetup", "--detach", Path);
        _folder.Dispose();
    }
}

public static class Tool
{
    public static string Run(string tool, params string[] arguments)
    {
        var (exit, stdout, stderr) = TryRun(tool, arguments);
        Assert.True(exit == 0, $"{tool} {string.Join(' ', arguments)} exited with {exit}: {stderr}");
        return stdout;
    }

    public static (int Exit, string Stdout, string Stderr) TryRun(string tool, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(tool, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }
}

/// <summary>
/// The real device layer against loop devices: O_EXCL busy semantics, BLKGETSIZE64, O_DIRECT edge reads, blkid/wipefs
/// on a held device, the pinned mkfs and mount options, bind + ro, and the host-namespace view. Needs root; run with
/// <c>tools/run-root-tests.sh</c> (a privileged container with xfsprogs, e2fsprogs, util-linux).
/// </summary>
[Trait("Category", RequiresRootFactAttribute.Category)]
public sealed class RootDeviceTests : IDisposable
{
    private readonly FakeLifetime _lifetime = new();
    private readonly DetachedOperations _detached = new();
    private readonly ProcessExec _exec = new();
    private readonly DeviceInspector _inspector;
    private readonly Formatter _formatter;
    private readonly Mounter _mounter;

    public RootDeviceTests()
    {
        _inspector = new DeviceInspector(new LinuxBlockDeviceIo(), _exec, _lifetime);
        _formatter = new Formatter(_exec, _detached, _lifetime);
        _mounter = new Mounter(_exec);
    }

    public void Dispose() => _lifetime.Dispose();

    [RequiresRootFact]
    public async Task BlankDevice_IsBlankByEveryCheck_ThenFormatsXfs_ThenMountsExisting()
    {
        using var loop = new LoopDevice();

        using (var inspected = await Inspect(loop, "xfs"))
        {
            Assert.Equal(new DeviceSize(loop.Size), inspected.Inputs.Size.Value);
            Assert.Equal(EdgeCheck.Zero, inspected.Inputs.Edges);
            Assert.Equal(2, inspected.Inputs.Blkid.ExitCode);
            Assert.Equal(0, inspected.Inputs.Wipefs.ExitCode);
            Assert.Equal(new FormatNew("xfs"), FormatRules.Decide(inspected.Inputs).Value);

            // The held O_EXCL fd keeps everything else out, including a second exclusive open.
            Assert.IsType<DeviceBusy>(_inspector.CheckBusy(loop.Path).Value);
        }

        Assert.IsType<DeviceNotBusy>(_inspector.CheckBusy(loop.Path).Value);
        Assert.Equal(new Formatted("xfs"), (await _formatter.FormatAsync(loop.Path, "xfs", CancellationToken.None)).Value);

        using var after = await Inspect(loop, "xfs");
        Assert.Equal(new MountExisting("xfs"), FormatRules.Decide(after.Inputs).Value);
        Assert.Contains("TYPE=xfs", after.Inputs.Blkid.Stdout, StringComparison.Ordinal);
    }

    [RequiresRootFact]
    public async Task PinnedXfsOptions_AreWhatTheFilesystemGets()
    {
        using var loop = new LoopDevice();
        Assert.IsType<Formatted>((await _formatter.FormatAsync(loop.Path, "xfs", CancellationToken.None)).Value);
        var geometry = Tool.Run("xfs_db", "-r", "-c", "version", loop.Path);
        Assert.Contains("CRC", geometry, StringComparison.Ordinal);
        Assert.Contains("REFLINK", geometry, StringComparison.Ordinal);
        Assert.DoesNotContain("RMAPBT", geometry, StringComparison.Ordinal);
        Assert.DoesNotContain("NREXT64", geometry, StringComparison.Ordinal);
    }

    [RequiresRootFact]
    public async Task Mounted_IsBusy_VisibleInTheHostView_AndBindRoIsReadOnly()
    {
        using var loop = new LoopDevice();
        Assert.IsType<Formatted>((await _formatter.FormatAsync(loop.Path, "xfs", CancellationToken.None)).Value);
        var staging = loop.Directory("staging");
        var target = loop.Directory("target");

        Assert.IsType<MountDone>((await _mounter.MountAsync(loop.Path, staging, "xfs", [], CancellationToken.None)).Value);
        Assert.IsType<MountPoint>((await _mounter.IsMountPointAsync(staging, CancellationToken.None)).Value);
        Assert.Equal(new StagingObservation(true, loop.Number), (await _mounter.ObserveStagingAsync(staging, CancellationToken.None)).Value);

        // Busy while mounted: both the plain check and the inspector.
        Assert.IsType<DeviceBusy>(_inspector.CheckBusy(loop.Path).Value);
        Assert.IsType<DeviceBusy>((await _inspector.InspectAsync(loop.Path, loop.Size, "xfs", CancellationToken.None)).Value);

        Assert.IsType<MountDone>((await _mounter.BindMountAsync(staging, target, readOnly: true, CancellationToken.None)).Value);
        File.WriteAllText(Path.Combine(staging, "data"), "written through staging");
        Assert.Equal("written through staging", File.ReadAllText(Path.Combine(target, "data")));
        var readOnly = Assert.ThrowsAny<IOException>(() => File.WriteAllText(Path.Combine(target, "nope"), "x"));
        Assert.Contains("Read-only", readOnly.Message, StringComparison.OrdinalIgnoreCase);

        var mounts = Assert.IsType<DeviceMounts>((await _mounter.MountsOfAsync(loop.Number, CancellationToken.None)).Value);
        Assert.Equal(2, mounts.Entries.Count);
        Assert.Contains(mounts.Entries, e => e.Target == HostPaths.Resolve(target) && e.Options.Split(',').Contains("ro"));

        Assert.IsType<MountDone>((await _mounter.UnmountAsync(target, CancellationToken.None)).Value);
        Assert.IsType<MountDone>((await _mounter.UnmountAsync(staging, CancellationToken.None)).Value);
        Assert.IsType<MountDone>((await _mounter.UnmountAsync(staging, CancellationToken.None)).Value);
        Assert.IsType<NotAMountPoint>((await _mounter.IsMountPointAsync(staging, CancellationToken.None)).Value);
        Assert.IsType<DeviceNotBusy>(_inspector.CheckBusy(loop.Path).Value);
        Assert.IsType<Flushed>((await _inspector.FlushBuffersAsync(loop.Path, CancellationToken.None)).Value);
    }

    [RequiresRootFact]
    public async Task Ext4_FormatsAndMountsWithErrorsRemountRo()
    {
        using var loop = new LoopDevice();
        Assert.Equal(new Formatted("ext4"), (await _formatter.FormatAsync(loop.Path, "ext4", CancellationToken.None)).Value);
        Assert.DoesNotContain("orphan_file", Tool.Run("dumpe2fs", "-h", loop.Path), StringComparison.Ordinal);

        var staging = loop.Directory("staging");
        Assert.IsType<MountDone>((await _mounter.MountAsync(loop.Path, staging, "ext4", [], CancellationToken.None)).Value);
        var mounted = Assert.IsType<MountPoint>((await _mounter.IsMountPointAsync(staging, CancellationToken.None)).Value);
        Assert.Contains("errors=remount-ro", mounted.Top.Options, StringComparison.Ordinal);
        Assert.IsType<MountDone>((await _mounter.UnmountAsync(staging, CancellationToken.None)).Value);
    }

    [RequiresRootFact]
    public async Task AnotherFilesystem_IsWrongFsType_AndMkfsXfsRefusesItWithoutForce()
    {
        using var loop = new LoopDevice();
        Assert.IsType<Formatted>((await _formatter.FormatAsync(loop.Path, "ext4", CancellationToken.None)).Value);

        using (var inspected = await Inspect(loop, "xfs"))
        {
            Assert.Equal(FormatRefusal.WrongFsType, Assert.IsType<RefuseDevice>(FormatRules.Decide(inspected.Inputs).Value).Kind);
        }

        // Defence in depth: even if the rules were bypassed, mkfs without -f won't overwrite a filesystem.
        Assert.IsType<FormatFailed>((await _formatter.FormatAsync(loop.Path, "xfs", CancellationToken.None)).Value);
    }

    [RequiresRootFact]
    public async Task DataInTheLastMib_WithNoSignature_IsUnknownData()
    {
        using var loop = new LoopDevice(prepare: file =>
        {
            file.Seek(LoopDevice.DefaultSize - 4096, SeekOrigin.Begin);
            file.Write(Enumerable.Repeat((byte)0x5a, 512).ToArray());
        });
        using var inspected = await Inspect(loop, "xfs");
        Assert.Equal(EdgeCheck.HasData, inspected.Inputs.Edges);
        Assert.Equal(FormatRefusal.UnknownData, Assert.IsType<RefuseDevice>(FormatRules.Decide(inspected.Inputs).Value).Kind);
    }

    [RequiresRootFact]
    public async Task DataInTheFirstMib_WithNoSignature_IsUnknownData()
    {
        using var loop = new LoopDevice(prepare: file =>
        {
            file.Seek(256 * 1024, SeekOrigin.Begin);
            file.Write([1, 2, 3, 4]);
        });
        using var inspected = await Inspect(loop, "xfs");
        Assert.Equal(EdgeCheck.HasData, inspected.Inputs.Edges);
    }

    [RequiresRootFact]
    public async Task WrongExpectedSize_IsSizeMismatch()
    {
        using var loop = new LoopDevice();
        using var inspected = Assert.IsType<DeviceInspected>((await _inspector.InspectAsync(loop.Path, loop.Size * 2, "xfs", CancellationToken.None)).Value);
        Assert.Equal(FormatRefusal.SizeMismatch, Assert.IsType<RefuseDevice>(FormatRules.Decide(inspected.Inputs).Value).Kind);
    }

    [RequiresRootFact]
    public async Task MissingDevice_IsUnreadable_NeverBlank()
    {
        using var inspected = Assert.IsType<DeviceInspected>((await _inspector.InspectAsync("/dev/hvcsi-no-such-device", LoopDevice.DefaultSize, "xfs", CancellationToken.None)).Value);
        Assert.Equal(FormatRefusal.DeviceUnreadable, Assert.IsType<RefuseDevice>(FormatRules.Decide(inspected.Inputs).Value).Kind);
        Assert.IsType<BusyCheckFailed>(_inspector.CheckBusy("/dev/hvcsi-no-such-device").Value);
    }

    private async Task<DeviceInspected> Inspect(LoopDevice loop, string fsType) =>
        Assert.IsType<DeviceInspected>((await _inspector.InspectAsync(loop.Path, loop.Size, fsType, CancellationToken.None)).Value);
}
