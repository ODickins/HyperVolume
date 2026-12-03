extern alias driver;

using System.Collections.Concurrent;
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
/// The fake agent's attachments, seen by the guest as loop devices: the first lookup of an attached volume creates a
/// loop device of the volume's size; <c>device/delete</c> detaches it (as the kernel removes a deleted SCSI disk).
/// Everything else in the device layer is real.
/// </summary>
public sealed class LoopLocator(FakeAgentModel model, Guid vmId) : IBlockDeviceLocator, IDisposable
{
    private readonly ConcurrentDictionary<string, LoopDevice> _loops = new(StringComparer.Ordinal);

    public LoopDevice? LoopOf(string volume) => _loops.GetValueOrDefault(volume);

    public LocateResult Locate(Guid vmbusId, int lun)
    {
        FakeVolume? volume;
        lock (model.Gate)
        {
            var vm = model.Vms[vmId];
            volume = model.Volumes.Values.FirstOrDefault(v => v.AttachedTo == vmId && v.ControllerLocation == lun && vm.ControllerVmbusId(v.ControllerNumber) == vmbusId);
        }

        if (volume is null)
        {
            return new DeviceNotLocated(LocateFailureKind.LunAbsent, "not attached (test)", 0);
        }

        var loop = _loops.GetOrAdd(volume.Name, _ => new LoopDevice(volume.SizeBytes));
        return new BlockDevice(Path.GetFileName(loop.Path), loop.Path, loop.Number, 0, lun);
    }

    public RescanResult Rescan(Guid vmbusId, int lun) => new Rescanned(0);

    public DeviceDeleteResult Delete(BlockDevice device)
    {
        var entry = _loops.FirstOrDefault(l => l.Value.Path == device.DevicePath);
        if (entry.Value is null)
        {
            return new DeviceDeleteRefused("no such loop device (test)");
        }

        var (exit, _, stderr) = Tool.TryRun("losetup", "--detach", device.DevicePath);
        return exit == 0 ? new DeviceDeleted() : new DeviceDeleteFailed(stderr);
    }

    public DeviceSizeResult ReadSize(BlockDevice device)
    {
        var text = File.ReadAllText($"/sys/class/block/{device.Name}/size").Trim();
        return new DeviceSize(long.Parse(text, System.Globalization.CultureInfo.InvariantCulture) * 512);
    }

    public RescanResult RescanDevice(BlockDevice device) => new Rescanned(0);

    public void Dispose()
    {
        foreach (var loop in _loops.Values)
        {
            loop.Dispose();
        }
    }
}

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

    public async Task InitializeAsync()
    {
        _agent = AgentHarness.Start();
        _locator = new LoopLocator(_agent.Model, VmA);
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
