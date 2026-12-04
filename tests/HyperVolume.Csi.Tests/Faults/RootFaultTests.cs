extern alias driver;

using System.Diagnostics;
using driver::HyperVolume.Csi.Agent;
using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Hosting;
using driver::HyperVolume.Csi.Rules;
using driver::HyperVolume.Csi.Staging;
using Grpc.Core;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Tests.Devices;
using HyperVolume.Csi.Tests.Staging;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using static HyperVolume.Csi.Tests.AgentHarness;
using V1 = Csi.V1;

namespace HyperVolume.Csi.Tests.Faults;

/// <summary>
/// The fault-injection suite (design §14.5, Stage 10): what can be scripted without Hyper-V, with the fake agent and loop
/// devices standing in for the host and its hot-added disks, and the real device layer (O_EXCL, mkfs, mount, flock).
/// Real-host faults (live migration, guest reboot, VM Off, host failure, …) are in docs/testing/test-progress.md. Root only:
/// tools/run-root-tests.sh, CI's root job.
/// </summary>
[Trait("Category", RequiresRootFactAttribute.Category)]
public sealed class RootFaultTests : IAsyncLifetime
{
    private const long Size = 512L * 1024 * 1024;
    private AgentHarness _agent = null!;
    private readonly TempFolder _folder = new();
    private readonly FakeLifetime _lifetime = new();
    private readonly DetachedOperations _detached = new();
    private readonly FakeEventSink _events = new();
    private readonly CsiMetrics _metrics = new();
    private NodeEvents _nodeEvents = null!;
    private LoopLocator _locator = null!;
    private Mounter _mounter = null!;
    private Stack _a = null!;
    private string _pluginDir = null!;

    /// <summary>One driver's node stack (its own flock instances: two of them on one plugin dir are two driver processes as far as flock is concerned).</summary>
    private sealed record Stack(NodeStager Stager, NodeUnstager Unstager, VolumeOperations Operations);

    public async Task InitializeAsync()
    {
        _agent = AgentHarness.Start();
        _locator = new LoopLocator((vmbusId, lun) => RootNodeLifecycleTests.AttachmentAt(_agent.Model, VmA, vmbusId, lun));
        _mounter = new Mounter(new ProcessExec());
        _pluginDir = Directory.CreateDirectory(_folder.File("plugin")).FullName;
        _nodeEvents = new NodeEvents(_events, _metrics, NodeEventOptions.Default, TimeProvider.System, NullLogger<NodeEvents>.Instance);
        await _nodeEvents.StartAsync(CancellationToken.None);
        _a = NewStack();
    }

    private Stack NewStack()
    {
        var exec = new ProcessExec();
        var inspector = new DeviceInspector(new LinuxBlockDeviceIo(), exec, _lifetime);
        var locks = new VolumeLocks(_pluginDir, TimeProvider.System);
        var operations = new VolumeOperations(locks, _detached);
        var teardown = new DeviceTeardown(inspector, _locator);
        var stager = new NodeStager(
            _agent.Client, new AgentHandshakeCache(), _locator, inspector, new Formatter(exec, _detached, _lifetime), _mounter,
            new FakeIdentityProbe(new FakeGuest(_agent.Model, VmA, new FakeMounter())), teardown, operations, DiskIdentityPolicy.Warn,
            StageTimings.Default, TimeProvider.System, NullLogger<NodeStager>.Instance, _nodeEvents);
        var unstager = new NodeUnstager(_agent.Client, _locator, inspector, _mounter, teardown, operations, TimeProvider.System, NullLogger<NodeUnstager>.Instance);
        return new Stack(stager, unstager, operations);
    }

    public async Task DisposeAsync()
    {
        foreach (var target in File.ReadAllLines("/proc/self/mountinfo").Select(l => l.Split(' ')).Where(f => f.Length > 4 && f[4].StartsWith(_folder.Path, StringComparison.Ordinal)).Select(f => f[4]).Reverse())
        {
            Tool.TryRun("umount", "--lazy", target);
        }

        await _nodeEvents.StopAsync(CancellationToken.None);
        _nodeEvents.Dispose();
        _metrics.Dispose();
        _locator.Dispose();
        await _agent.DisposeAsync();
        _lifetime.Dispose();
        _folder.Dispose();
    }

    private string Volume(string name)
    {
        _agent.Model.AddVolume(PoolName, name, Size);
        return $"{_agent.Model.StorageId:D}/{name}";
    }

    private string Staging(string name) => Directory.CreateDirectory(_folder.File($"plugins/staging/{name}")).FullName;

    private static Task<CsiStatus> Stage(Stack stack, string volumeId, string staging) =>
        stack.Stager.StageAsync(new StageRequest(volumeId, staging, NodePublisherTests.Capability()), CancellationToken.None);

    private Guid? AttachedTo(string name) => _agent.Model.Volume(PoolName, name)!.AttachedTo;

    private async Task<bool> Mounted(string path) => (await _mounter.IsMountPointAsync(path, CancellationToken.None)).Value is MountPoint;

    [RequiresRootFact]
    public async Task AgentUnavailable_StageIsUnavailableBeforeAttach_UnstageTouchesNothing_ThenBothRecover()
    {
        var id = Volume("pvc-agent-down");
        var staging = Staging("agent-down");
        Assert.Equal(CsiStatus.Ok, await Stage(_a, id, staging));

        // The agent stops (service restart, host reboot): no listener, open connections gone.
        _agent.Server.StopListening(VmA);
        _agent.Server.DropAllConnections();

        var unstage = await _a.Unstager.UnstageAsync(id, staging, CancellationToken.None);
        Assert.Equal(StatusCode.Unavailable, unstage.Code);
        Assert.True(await Mounted(staging)); // getVolume first: nothing touched before a positive answer
        Assert.Equal(VmA, AttachedTo("pvc-agent-down"));

        var other = Volume("pvc-agent-down-2");
        Assert.Equal(StatusCode.Unavailable, (await Stage(_a, other, Staging("agent-down-2"))).Code);
        Assert.Null(AttachedTo("pvc-agent-down-2"));

        // The agent is back (same socket); the client's back-off runs on the harness clock.
        _agent.Server.Listen(VmA, _agent.SocketA);
        await _agent.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(CsiStatus.Ok, await _a.Unstager.UnstageAsync(id, staging, CancellationToken.None));
        Assert.False(await Mounted(staging));
        Assert.Null(AttachedTo("pvc-agent-down"));
        Assert.Equal(CsiStatus.Ok, await Stage(_a, other, Staging("agent-down-2")));
    }

    [RequiresRootFact]
    public async Task WrongKey_IsAbortedWithNothingAttached_ThenARotationWithGrace_NeedsNoRestart()
    {
        var id = Volume("pvc-key");
        var staging = Staging("key");
        await File.WriteAllTextAsync(_agent.KeyFile, "the-wrong-key\n");

        var refused = await Stage(_a, id, staging);
        Assert.Equal(StatusCode.Aborted, refused.Code);
        Assert.Contains("unauthorized", refused.Message, StringComparison.Ordinal);
        Assert.Null(AttachedTo("pvc-key"));

        // The Secret is fixed (the file re-read per request: no restart). The retry interval runs on the harness clock.
        await File.WriteAllTextAsync(_agent.KeyFile, Key + "\n");
        await _agent.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(CsiStatus.Ok, await Stage(_a, id, staging));

        // auth rotate-key --grace-minutes 60: the old key still works until the Secret is updated...
        var pool = _agent.Model.Pools[PoolName];
        pool.PreviousKey = pool.Key;
        pool.Key = "rotated-key-1234";
        Assert.Equal(CsiStatus.Ok, await _a.Unstager.UnstageAsync(id, staging, CancellationToken.None));

        // ...then the Secret gets the new key, and the grace period ends.
        await File.WriteAllTextAsync(_agent.KeyFile, "rotated-key-1234\n");
        pool.PreviousKey = null;
        Assert.Equal(CsiStatus.Ok, await Stage(_a, id, staging));
        Assert.Equal(CsiStatus.Ok, await _a.Unstager.UnstageAsync(id, staging, CancellationToken.None));
    }

    [RequiresRootFact]
    public async Task CheckpointBetweenStageAttempts_IsAborted_NothingAttached_ThenStagesOnceRemoved_AndAChainBlocksUnstageOnly()
    {
        var id = Volume("pvc-checkpoint");
        var staging = Staging("checkpoint");
        _agent.Model.Vms[VmA].HasCheckpoints = true;

        var refused = await Stage(_a, id, staging);
        Assert.Equal(StatusCode.Aborted, refused.Code);
        Assert.Contains("vmHasCheckpoints", refused.Message, StringComparison.Ordinal);
        Assert.Null(AttachedTo("pvc-checkpoint"));

        _agent.Model.Vms[VmA].HasCheckpoints = false;
        Assert.Equal(CsiStatus.Ok, await Stage(_a, id, staging));

        // A checkpoint taken while staged chains the disk: unstage refuses before touching the device.
        _agent.Model.Volume(PoolName, "pvc-checkpoint")!.InCheckpointChain = true;
        var unstage = await _a.Unstager.UnstageAsync(id, staging, CancellationToken.None);
        Assert.Equal(StatusCode.FailedPrecondition, unstage.Code);
        Assert.Equal(VmA, AttachedTo("pvc-checkpoint"));

        _agent.Model.Volume(PoolName, "pvc-checkpoint")!.InCheckpointChain = false;
        Assert.Equal(CsiStatus.Ok, await _a.Unstager.UnstageAsync(id, staging, CancellationToken.None));
    }

    [RequiresRootFact]
    public async Task FullScsiController_IsResourceExhausted_NothingAttached_AndANodeEvent()
    {
        var id = Volume("pvc-full");
        _agent.Model.Vms[VmA].SlotsPerController = 1; // location 0 is the OS disk

        var status = await Stage(_a, id, Staging("full"));

        Assert.Equal(StatusCode.ResourceExhausted, status.Code);
        Assert.Contains("noFreeSlot", status.Message, StringComparison.Ordinal);
        Assert.Null(AttachedTo("pvc-full"));
        await Eventually(() => _events.Events.Any(e => e.Reason == NodeEventReasons.NoFreeScsiSlots), "the NoFreeScsiSlots event");

        _agent.Model.Vms[VmA].SlotsPerController = 64;
        Assert.Equal(CsiStatus.Ok, await Stage(_a, id, Staging("full")));
    }

    [RequiresRootFact]
    public async Task InterruptedMkfs_IsRefusedAndDetached_ThenTheRunbookRecoversIt()
    {
        var id = Volume("pvc-mkfs");
        var staging = Staging("mkfs");

        // A mkfs killed half-way: data in the first MiB, no signature anything recognises. Simulated by a complete mkfs
        // whose magic is then erased (the rest of the metadata stays).
        var volume = _agent.Model.Volume(PoolName, "pvc-mkfs")!;
        _agent.Model.AttachDirectly(volume, VmA);
        var vm = _agent.Model.Vms[VmA];
        var device = Assert.IsType<BlockDevice>(_locator.Locate(vm.ControllerVmbusId(volume.ControllerNumber), volume.ControllerLocation).Value);
        Tool.Run("mkfs.xfs", "-q", device.DevicePath);
        Tool.Run("wipefs", "--all", "--quiet", device.DevicePath);

        var refused = await Stage(_a, id, staging);
        Assert.Equal(StatusCode.FailedPrecondition, refused.Code);
        Assert.Contains("interrupted mkfs", refused.Message, StringComparison.Ordinal);
        Assert.False(await Mounted(staging));
        Assert.Null(AttachedTo("pvc-mkfs")); // detached again after the failure (runbook: "The disk is detached again")

        // Runbook 5, step 3 (on a maintenance VM; here the same loop file): wipefs -a, zero the first and last MiB.
        var loop = _locator.LoopOf("pvc-mkfs")!;
        loop.Reattach();
        Tool.Run("wipefs", "--all", "--quiet", loop.Path);
        Tool.Run("dd", "if=/dev/zero", $"of={loop.Path}", "bs=1M", "count=1", "oflag=direct", "status=none");
        Tool.Run("dd", "if=/dev/zero", $"of={loop.Path}", "bs=1M", "count=1", "oflag=direct", "status=none", $"seek={(Size / (1024 * 1024)) - 1}");
        Assert.Equal(0, loop.Detach().Exit);

        Assert.Equal(CsiStatus.Ok, await Stage(_a, id, staging));
        Assert.Contains("TYPE=\"xfs\"", Tool.Run("blkid", _locator.LoopOf("pvc-mkfs")!.Path), StringComparison.Ordinal);
    }

    [RequiresRootFact]
    public async Task RolloutOverlap_TwoDriversOnOnePluginDir_TheFlockSerialisesThem()
    {
        var id = Volume("pvc-rollout");
        var staging = Staging("rollout");
        var b = NewStack(); // the new pod: same plugin dir, its own flock opens

        // The old pod is mid-stage (its attach reply is held), holding the volume's flock.
        _agent.Server.Faults.DelayNextReply(AttachVolumeRequest.TypeName, TimeSpan.FromSeconds(10));
        var oldPod = Stage(_a, id, staging);
        await Eventually(() => _agent.Server.HeldReplies > 0, "the old pod's attach to be in flight");

        var newPod = await Stage(b, id, staging);
        Assert.Equal(StatusCode.Aborted, newPod.Code);
        Assert.Contains("another driver process holds this volume's lock", newPod.Message, StringComparison.Ordinal);

        await _agent.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(CsiStatus.Ok, await Within(oldPod, 120_000));

        // kubelet retries on the new pod: already staged, OK; and the new pod can unstage it.
        Assert.Equal(CsiStatus.Ok, await Stage(b, id, staging));
        Assert.Equal(VmA, AttachedTo("pvc-rollout"));
        Assert.Equal(CsiStatus.Ok, await b.Unstager.UnstageAsync(id, staging, CancellationToken.None));
        Assert.Null(AttachedTo("pvc-rollout"));
    }

    /// <summary>
    /// A real driver process (the sanity host: the driver with the fake agent's socket and loop devices) killed with
    /// SIGKILL while its NodeStage waits for the attach reply (the agent completes the attach; nobody hears it); a new
    /// process on the same plugin dir and endpoint stages the volume (the kernel dropped the dead process's flock; the agent
    /// answers <c>alreadyAttached</c>), then unstages it.
    /// </summary>
    [RequiresRootFact]
    public async Task DriverKilledMidStage_ANewProcessFinishesTheStage_AndUnstagesIt()
    {
        var id = Volume("pvc-killed");
        var staging = Staging("killed");
        var endpoint = Path.Combine(_folder.Path, "csi.sock");
        _agent.Server.Faults.DelayNextReply(AttachVolumeRequest.TypeName, TimeSpan.FromSeconds(30));

        using (var first = await DriverProcess.StartAsync(_agent, endpoint, _folder.Path, _pluginDir))
        {
            var node = new V1.Node.NodeClient(RunningDriver.ChannelTo(endpoint));
            var call = node.NodeStageVolumeAsync(StageRequest(id, staging)).ResponseAsync;
            await Eventually(() => _agent.Server.HeldReplies > 0, "the attach to be in flight", 60_000);

            first.Kill();
            await Assert.ThrowsAsync<RpcException>(() => call);
        }

        // The agent finished the attach the dead driver asked for; nobody heard the reply.
        _agent.Model.AttachDirectly(_agent.Model.Volume(PoolName, "pvc-killed")!, VmA);

        using (var second = await DriverProcess.StartAsync(_agent, endpoint, _folder.Path, _pluginDir))
        {
            var node = new V1.Node.NodeClient(RunningDriver.ChannelTo(endpoint));
            await node.NodeStageVolumeAsync(StageRequest(id, staging));
            Assert.True(await Mounted(staging));
            await File.WriteAllTextAsync(Path.Combine(staging, "data.txt"), "survived");

            await node.NodeUnstageVolumeAsync(new V1.NodeUnstageVolumeRequest { VolumeId = id, StagingTargetPath = staging });
            Assert.False(await Mounted(staging));
            Assert.Null(AttachedTo("pvc-killed"));
            await second.StopAsync();
        }
    }

    private static V1.NodeStageVolumeRequest StageRequest(string id, string staging) => new()
    {
        VolumeId = id,
        StagingTargetPath = staging,
        VolumeCapability = new V1.VolumeCapability
        {
            Mount = new V1.VolumeCapability.Types.MountVolume { FsType = "xfs" },
            AccessMode = new V1.VolumeCapability.Types.AccessMode { Mode = V1.VolumeCapability.Types.AccessMode.Types.Mode.SingleNodeWriter },
        },
    };
}

/// <summary>The sanity host (tests/HyperVolume.Csi.SanityHost, built with this project) as a child process.</summary>
internal sealed class DriverProcess : IDisposable
{
    private readonly Process _process;

    private DriverProcess(Process process) => _process = process;

    public static string HostPath()
    {
        // Same configuration as this test assembly (bin/<Configuration>/net11.0).
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var path = Path.Combine(Repo.Root().FullName, "tests", "HyperVolume.Csi.SanityHost", "bin", configuration, "net11.0", "HyperVolume.Csi.SanityHost.dll");
        return File.Exists(path) ? path : throw new FileNotFoundException("Build tests/HyperVolume.Csi.SanityHost first.", path);
    }

    public static async Task<DriverProcess> StartAsync(AgentHarness agent, string endpoint, string kubeletDir, string pluginDir)
    {
        var ready = Path.Combine(kubeletDir, $"ready-{Guid.NewGuid():N}");
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in new[]
        {
            HostPath(), "--agent-socket", agent.SocketA, "--ready-file", ready, "--endpoint", $"unix://{endpoint}", "--key-file", agent.KeyFile,
            "--kubelet-dir", kubeletDir, "--plugin-dir", pluginDir, "--http-port", "0", "--shutdown-timeout", "20",
            "--disk-identity", "warn", // loop devices have no SCSI identity pages; strict would refuse them
        })
        {
            info.ArgumentList.Add(arg);
        }

        var process = Process.Start(info)!;
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await Eventually(() => File.Exists(ready) || process.HasExited, "the driver process to be ready", 60_000);
        return process.HasExited ? throw new InvalidOperationException($"The driver process exited with {process.ExitCode}.") : new DriverProcess(process);
    }

    /// <summary>SIGKILL: no shutdown, no cleanup; the kernel releases its flocks.</summary>
    public void Kill()
    {
        _process.Kill();
        _process.WaitForExit();
    }

    public async Task StopAsync()
    {
        Tool.Run("kill", "-TERM", _process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
    }

    public void Dispose()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit();
        }

        _process.Dispose();
    }
}
