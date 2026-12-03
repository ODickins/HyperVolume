extern alias driver;

using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Hosting;
using driver::HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Tests.Devices;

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

    /// <summary>
    /// Not busy once our own holds are gone. On a host running udev (a CI runner; unlike the container, where the
    /// host's udev is slower to see the device) something may still hold the new loop device for a moment after a
    /// release (the driver answers such a transient busy with Aborted, and the CO retries), so allow it a few seconds;
    /// the failure message names the holders.
    /// </summary>
    private async Task NotBusySoon(LoopDevice loop)
    {
        try
        {
            await HyperVolume.Csi.Tests.AgentHarness.Eventually(() => _inspector.CheckBusy(loop.Path).Value is DeviceNotBusy, $"{loop.Path} to be free", 5_000);
        }
        catch (Xunit.Sdk.XunitException e)
        {
            var name = System.IO.Path.GetFileName(loop.Path);
            var holders = string.Join(',', Directory.EnumerateFileSystemEntries($"/sys/class/block/{name}/holders").Select(System.IO.Path.GetFileName));
            var users = Tool.TryRun("fuser", "-v", loop.Path);
            throw new Xunit.Sdk.XunitException($"{e.Message} holders: [{holders}]; fuser: {users.Stdout} {users.Stderr}; mounts: {Tool.TryRun("findmnt", "--source", loop.Path).Stdout}");
        }
    }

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

        await NotBusySoon(loop);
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
        // Features a newer xfsprogs turns on by default that kernel 5.10 can't mount are pinned off (MkfsOptions).
        var features = Tool.Run("xfs_db", "-r", "-c", "version", loop.Path);
        foreach (var feature in new[] { "RMAPBT", "NREXT64", "EXCHANGE", "PARENT", "METADIR" })
        {
            Assert.DoesNotContain(feature, features, StringComparison.Ordinal);
        }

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
        await NotBusySoon(loop);
        Assert.IsType<Flushed>((await _inspector.FlushBuffersAsync(loop.Path, CancellationToken.None)).Value);
    }

    [RequiresRootFact]
    public async Task Ext4_FormatsAndMountsWithErrorsRemountRo()
    {
        using var loop = new LoopDevice();
        Assert.Equal(new Formatted("ext4"), (await _formatter.FormatAsync(loop.Path, "ext4", CancellationToken.None)).Value);
        var features = Tool.Run("dumpe2fs", "-h", loop.Path);
        Assert.DoesNotContain("orphan_file", features, StringComparison.Ordinal);
        Assert.DoesNotContain("metadata_csum_seed", features, StringComparison.Ordinal);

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
