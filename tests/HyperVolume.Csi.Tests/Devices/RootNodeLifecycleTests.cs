extern alias driver;

using driver::HyperVolume.Csi.Agent;
using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Hosting;
using driver::HyperVolume.Csi.Provisioning;
using driver::HyperVolume.Csi.Rules;
using driver::HyperVolume.Csi.Staging;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Tests.Staging;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using static HyperVolume.Csi.Tests.AgentHarness;

namespace HyperVolume.Csi.Tests.Devices;

/// <summary>
/// CreateVolume → NodeStage → NodePublish → NodeUnpublish → NodeUnstage → DeleteVolume with the real inspector (O_EXCL, BLKGETSIZE64, O_DIRECT,
/// blkid, wipefs), the real mkfs.xfs, mount, bind, ro remount and umount, the real flock, and the fake agent, on a loop
/// device standing in for the hot-added disk. Needs root: <c>tools/run-root-tests.sh</c>.
/// </summary>
[Trait("Category", RequiresRootFactAttribute.Category)]
public sealed class RootNodeLifecycleTests : IAsyncLifetime
{
    private AgentHarness _agent = null!;
    private readonly TempFolder _folder = new();
    private readonly FakeLifetime _lifetime = new();
    private readonly DetachedOperations _detached = new();
    private LoopLocator _locator = null!;
    private NodeStager _stager = null!;
    private NodeUnstager _unstager = null!;
    private NodePublisher _publisher = null!;
    private Mounter _mounter = null!;
    private VolumeProvisioner _provisioner = null!;
    private NodeExpander _expander = null!;

    public async Task InitializeAsync()
    {
        _agent = AgentHarness.Start();
        _locator = new LoopLocator((vmbusId, lun) => AttachmentAt(_agent.Model, VmA, vmbusId, lun));
        var exec = new ProcessExec();
        var inspector = new DeviceInspector(new LinuxBlockDeviceIo(), exec, _lifetime);
        _mounter = new Mounter(exec);
        var locks = new VolumeLocks(Directory.CreateDirectory(_folder.File("plugin")).FullName, TimeProvider.System);
        var operations = new VolumeOperations(locks, _detached);
        var teardown = new DeviceTeardown(inspector, _locator);
        _stager = new NodeStager(
            _agent.Client, new AgentHandshakeCache(), _locator, inspector, new Formatter(exec, _detached, _lifetime), _mounter,
            new FakeIdentityProbe(new FakeGuest(_agent.Model, VmA, new FakeMounter())), teardown, operations, DiskIdentityPolicy.Warn,
            StageTimings.Default, TimeProvider.System, NullLogger<NodeStager>.Instance);
        _unstager = new NodeUnstager(_agent.Client, _locator, inspector, _mounter, teardown, operations, TimeProvider.System, NullLogger<NodeUnstager>.Instance);
        _publisher = new NodePublisher(_mounter, _folder.Path, NullLogger<NodePublisher>.Instance);
        _expander = new NodeExpander(
            _agent.Client, _locator, _mounter, new FilesystemGrower(exec), operations, ExpandTimings.Default, TimeProvider.System, NullLogger<NodeExpander>.Instance);
        var cache = new AgentHandshakeCache();
        cache.Record(await _agent.Client.HandshakeAsync(), DateTimeOffset.UtcNow);
        _provisioner = new VolumeProvisioner(_agent.Client, cache, NullLogger<VolumeProvisioner>.Instance);
    }

    public async Task DisposeAsync()
    {
        foreach (var target in File.ReadAllLines("/proc/self/mountinfo").Select(l => l.Split(' ')).Where(f => f.Length > 4 && f[4].StartsWith(_folder.Path, StringComparison.Ordinal)).Select(f => f[4]).Reverse())
        {
            Tool.TryRun("umount", "--lazy", target);
        }

        _locator.Dispose();
        await _agent.DisposeAsync();
        _lifetime.Dispose();
        _folder.Dispose();
    }

    /// <summary>The fake agent's attachment to <paramref name="vmId"/> at that controller + LUN, read from the model.</summary>
    internal static LoopTarget? AttachmentAt(FakeAgentModel model, Guid vmId, Guid vmbusId, int lun)
    {
        lock (model.Gate)
        {
            var vm = model.Vms[vmId];
            var volume = model.Volumes.Values.FirstOrDefault(v => v.AttachedTo == vmId && v.ControllerLocation == lun && vm.ControllerVmbusId(v.ControllerNumber) == vmbusId);
            return volume is null ? null : new LoopTarget(volume.Name, volume.SizeBytes);
        }
    }

    [RequiresRootFact]
    public async Task Create_Stage_Publish_Unpublish_Unstage_Delete_OnARealLoopDevice()
    {
        var capability = NodePublisherTests.Capability(flags: "noatime");

        // Create (fake agent): 512 MiB, the ID the node RPCs use.
        var created = Assert.IsType<ProvisionedVolume>((await _provisioner.CreateAsync(
            new CreateRequest("pvc-root", 512L * 1024 * 1024, 0, [capability], [], [], false, null), CancellationToken.None)).Value);
        var volumeId = created.VolumeId;
        Assert.Equal($"{_agent.Model.StorageId:D}/pvc-root", volumeId);
        var staging = Directory.CreateDirectory(_folder.File("staging")).FullName;
        var target = _folder.File("pods/uid/mount");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        // Stage: attach (fake agent), loop device found, blank → mkfs.xfs, mounted with noatime.
        Assert.Equal(CsiStatus.Ok, await _stager.StageAsync(new StageRequest(volumeId, staging, capability), CancellationToken.None));
        var loop = _locator.LoopOf("pvc-root")!;
        Assert.Contains("TYPE=\"xfs\"", Tool.Run("blkid", loop.Path), StringComparison.Ordinal);
        var staged = Assert.IsType<MountPoint>((await _mounter.IsMountPointAsync(staging, CancellationToken.None)).Value);
        Assert.Equal(loop.Number, staged.Top.Device);
        Assert.Contains("noatime", staged.Top.Options.Split(','));
        await File.WriteAllTextAsync(Path.Combine(staging, "data.txt"), "hello");

        // Stage again: already staged (no handshake cached → attach answers alreadyAttached, same device) → OK, no mkfs.
        Assert.Equal(CsiStatus.Ok, await _stager.StageAsync(new StageRequest(volumeId, staging, capability), CancellationToken.None));
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(staging, "data.txt")));

        // Publish read-only; idempotent; writes fail.
        Assert.Equal(CsiStatus.Ok, await _publisher.PublishAsync(new PublishRequest(volumeId, staging, target, capability, Readonly: true), CancellationToken.None));
        Assert.Equal(CsiStatus.Ok, await _publisher.PublishAsync(new PublishRequest(volumeId, staging, target, capability, Readonly: true), CancellationToken.None));
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(target, "data.txt")));
        Assert.ThrowsAny<SystemException>(() => File.WriteAllText(Path.Combine(target, "nope.txt"), "x")); // EROFS

        // Unpublish: unmounted and the target removed; staging untouched.
        Assert.Equal(CsiStatus.Ok, await _publisher.UnpublishAsync(volumeId, target, CancellationToken.None));
        Assert.False(Directory.Exists(target));
        Assert.IsType<MountPoint>((await _mounter.IsMountPointAsync(staging, CancellationToken.None)).Value);

        // Unstage: unmount, O_EXCL busy check passes, flush, "device/delete" (loop detached), detachVolume.
        Assert.Equal(CsiStatus.Ok, await _unstager.UnstageAsync(volumeId, staging, CancellationToken.None));
        Assert.IsType<NotAMountPoint>((await _mounter.IsMountPointAsync(staging, CancellationToken.None)).Value);
        Assert.Null(_agent.Model.Volume(PoolName, "pvc-root")!.AttachedTo);
        // losetup --detach of a device something (udev's probe) still has open only sets autoclear; the kernel lets go on
        // the last close, so give it a moment.
        await Eventually(
            () => !Tool.Run("losetup", "--list", "--noheadings", "--output", "BACK-FILE").Contains(loop.BackingFile, StringComparison.Ordinal),
            "the loop device to be detached");
        Assert.Single(_agent.Received(DetachVolumeRequest.TypeName));

        // Delete: the VHDX is gone; again → OK.
        Assert.Equal(CsiStatus.Ok, await _provisioner.DeleteAsync(volumeId, CancellationToken.None));
        Assert.Null(_agent.Model.Volume(PoolName, "pvc-root"));
        Assert.Equal(CsiStatus.Ok, await _provisioner.DeleteAsync(volumeId, CancellationToken.None));
    }

    [RequiresRootFact]
    public async Task Ext4_Create_Stage_Unstage_Restage_KeepsTheData()
    {
        var capability = NodePublisherTests.Capability(fsType: "ext4", flags: "data=ordered");
        var created = Assert.IsType<ProvisionedVolume>((await _provisioner.CreateAsync(
            new CreateRequest("pvc-ext4", 64L * 1024 * 1024, 0, [capability], [], [], false, null), CancellationToken.None)).Value);
        var staging = Directory.CreateDirectory(_folder.File("staging-ext4")).FullName;

        Assert.Equal(CsiStatus.Ok, await _stager.StageAsync(new StageRequest(created.VolumeId, staging, capability), CancellationToken.None));
        var loop = _locator.LoopOf("pvc-ext4")!;
        Assert.Contains("TYPE=\"ext4\"", Tool.Run("blkid", loop.Path), StringComparison.Ordinal);
        Assert.Contains("Block size:               4096", Tool.Run("dumpe2fs", "-h", loop.Path), StringComparison.Ordinal);
        var staged = Assert.IsType<MountPoint>((await _mounter.IsMountPointAsync(staging, CancellationToken.None)).Value);
        Assert.Equal("ext4", staged.Top.FsType);
        Assert.Contains("errors=remount-ro", staged.Top.Options, StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Combine(staging, "data.txt"), "ext4");
        // fsync: ext4 allocates the file's block at writeback (delayed allocation), which otherwise can land between the
        // two free-space reads below (seen in CI: off by exactly one 4 KiB block).
        using (var written = new FileStream(Path.Combine(staging, "data.txt"), FileMode.Open, FileAccess.ReadWrite))
        {
            written.Flush(flushToDisk: true);
        }

        // NodeGetVolumeStats' statvfs (the real P/Invoke) and the device check. The free space is read on both sides of
        // the probe: the filesystem may still settle (journal), so the probe's figure must be one of the two.
        var probe = new LinuxVolumeHealthProbe();
        var freeBefore = new DriveInfo(staging).AvailableFreeSpace;
        var usage = Assert.IsType<FilesystemUsage>(probe.Stat(staging).Value);
        var freeAfter = new DriveInfo(staging).AvailableFreeSpace;
        Assert.Equal(new DriveInfo(staging).TotalSize, usage.TotalBytes);
        Assert.Contains(usage.AvailableBytes, new[] { freeBefore, freeAfter });
        Assert.True(usage.UsedBytes > 0 && usage.TotalInodes > usage.FreeInodes && usage.UsedInodes > 0);
        Assert.False(usage.ReadOnly);
        Assert.True(probe.DeviceExists(loop.Number));
        Assert.False(probe.DeviceExists(new DeviceNumber(4095, 4095)));

        Assert.Equal(CsiStatus.Ok, await _unstager.UnstageAsync(created.VolumeId, staging, CancellationToken.None));
        Assert.IsType<NotAMountPoint>((await _mounter.IsMountPointAsync(staging, CancellationToken.None)).Value);

        // Restage: the existing ext4 is mounted, never formatted again.
        Assert.Equal(CsiStatus.Ok, await _stager.StageAsync(new StageRequest(created.VolumeId, staging, capability), CancellationToken.None));
        Assert.Equal("ext4", await File.ReadAllTextAsync(Path.Combine(staging, "data.txt")));

        // The same volume asked for as xfs: wrong filesystem, refused (and detached: nothing mounted it this time).
        Assert.Equal(CsiStatus.Ok, await _unstager.UnstageAsync(created.VolumeId, staging, CancellationToken.None));
        var wrong = await _stager.StageAsync(new StageRequest(created.VolumeId, staging, NodePublisherTests.Capability()), CancellationToken.None);
        Assert.Equal(Grpc.Core.StatusCode.FailedPrecondition, wrong.Code);
        Assert.Null(_agent.Model.Volume(PoolName, "pvc-ext4")!.AttachedTo);
        Assert.Equal(CsiStatus.Ok, await _provisioner.DeleteAsync(created.VolumeId, CancellationToken.None));
    }

    [RequiresRootTheory]
    [InlineData("xfs", 320)]
    [InlineData("ext4", 64)]
    public async Task Expand_Online_GrowsTheDeviceAndTheFilesystem_ThroughAReadOnlyPublish_KeepingTheData(string fsType, int mib)
    {
        const long MiB = 1024 * 1024;
        var name = $"pvc-grow-{fsType}";
        var capability = NodePublisherTests.Capability(fsType: fsType);
        var created = Assert.IsType<ProvisionedVolume>((await _provisioner.CreateAsync(
            new CreateRequest(name, mib * MiB, 0, [capability], [], [], false, null), CancellationToken.None)).Value);
        var staging = Directory.CreateDirectory(_folder.File($"staging-{fsType}")).FullName;
        var target = _folder.File($"pods/grow-{fsType}/mount");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Assert.Equal(CsiStatus.Ok, await _stager.StageAsync(new StageRequest(created.VolumeId, staging, capability), CancellationToken.None));
        await File.WriteAllTextAsync(Path.Combine(staging, "data.txt"), "before");
        Assert.Equal(CsiStatus.Ok, await _publisher.PublishAsync(new PublishRequest(created.VolumeId, staging, target, capability, Readonly: true), CancellationToken.None));
        var before = new DriveInfo(staging).TotalSize;

        // kubelet passes the pod's (read-only) target as volume_path; the filesystem grows through the staging mount.
        var outcome = await _expander.ExpandAsync(new ExpandRequest(created.VolumeId, target, "", 1024 * MiB, 0, capability), CancellationToken.None);

        Assert.Equal(1024 * MiB, Assert.IsType<VolumeExpanded>(outcome.Value).CapacityBytes);
        Assert.Equal(1024 * MiB, _agent.Model.Volume(PoolName, name)!.SizeBytes);
        Assert.Equal(1024 * MiB, long.Parse(Tool.Run("blockdev", "--getsize64", _locator.LoopOf(name)!.Path).Trim(), System.Globalization.CultureInfo.InvariantCulture));
        var after = new DriveInfo(staging).TotalSize;
        Assert.True(after > before * 2, $"{fsType} grew from {before} to {after} bytes");
        Assert.Equal(after, new DriveInfo(target).TotalSize);
        Assert.Equal("before", await File.ReadAllTextAsync(Path.Combine(target, "data.txt")));

        // Again: nothing to do, still OK.
        Assert.IsType<VolumeExpanded>((await _expander.ExpandAsync(new ExpandRequest(created.VolumeId, staging, staging, 1024 * MiB, 0, capability), CancellationToken.None)).Value);
        Assert.Single(_agent.Received(ResizeVolumeRequest.TypeName));

        Assert.Equal(CsiStatus.Ok, await _publisher.UnpublishAsync(created.VolumeId, target, CancellationToken.None));
        Assert.Equal(CsiStatus.Ok, await _unstager.UnstageAsync(created.VolumeId, staging, CancellationToken.None));
    }

    [RequiresRootFact]
    public async Task Unstage_WhileAPodBindMountRemains_IsAborted_AndNothingIsDetached()
    {
        _agent.Model.AddVolume(PoolName, "pvc-busy", 512L * 1024 * 1024);
        var volumeId = $"{_agent.Model.StorageId:D}/pvc-busy";
        var staging = Directory.CreateDirectory(_folder.File("staging-busy")).FullName;
        var orphanedBind = Directory.CreateDirectory(_folder.File("orphaned-bind")).FullName;
        Assert.Equal(CsiStatus.Ok, await _stager.StageAsync(new StageRequest(volumeId, staging, NodePublisherTests.Capability()), CancellationToken.None));
        Tool.Run("mount", "--bind", staging, orphanedBind); // e.g. a pod's bind mount kubelet forgot after a restart

        var status = await _unstager.UnstageAsync(volumeId, staging, CancellationToken.None);

        Assert.Equal(Grpc.Core.StatusCode.Aborted, status.Code);
        Assert.Equal(VmA, _agent.Model.Volume(PoolName, "pvc-busy")!.AttachedTo);
        Assert.Empty(_agent.Received(DetachVolumeRequest.TypeName));
        Tool.Run("umount", orphanedBind);

        Assert.Equal(CsiStatus.Ok, await _unstager.UnstageAsync(volumeId, staging, CancellationToken.None));
    }
}
