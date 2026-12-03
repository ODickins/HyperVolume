extern alias driver;

using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Rules;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Protocol;
using Grpc.Core;
using static HyperVolume.Csi.Tests.AgentHarness;
using V1 = driver::Csi.V1;

namespace HyperVolume.Csi.Tests.Staging;

/// <summary>
/// NodeStageVolume end to end against the fake agent and the fake device layer: one test (or theory row) per row family
/// of the Stage 4 tables (fast path, attach answers, lookup, size + rescan, identity, busy, format/mount decisions,
/// mkfs/mount failures, shutdown, best-effort detach, joins and Aborted).
/// </summary>
public sealed class NodeStagerTests : IAsyncLifetime
{
    private StagingHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = StagingHarness.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private async Task Restart(DiskIdentityPolicy policy)
    {
        await _h.DisposeAsync();
        _h = StagingHarness.Start(policy);
    }

    private FakeVolume Volume(string name = "pvc-a", long size = 1L << 30) => _h.AddVolume(name, size);

    private bool AttachedHere(string name = "pvc-a") => _h.Model.Volume(PoolName, name)!.AttachedTo == VmA;

    // --- the happy paths ---

    [LinuxFact]
    public async Task NewVolume_IsAttached_Formatted_AndMounted()
    {
        Volume();
        var staging = _h.Staging();

        Assert.Equal(CsiStatus.Ok, await _h.Stage(_h.VolumeId("pvc-a"), staging));

        Assert.True(AttachedHere());
        var dev = _h.DevicePath("pvc-a");
        Assert.Equal(["mkfs.xfs " + dev], _h.Formatter.Calls);
        Assert.False(_h.Formatter.RanWhileHeld);
        Assert.Equal(0, _h.Inspector.Held(dev));
        Assert.Equal(_h.Guest.NumberOf("pvc-a"), _h.Mounter.TopAt(staging)!.Device);
        Assert.Equal(["mount xfs " + dev + " " + staging + " []"], _h.Mounter.Calls.Where(c => c.StartsWith("mount", StringComparison.Ordinal)));
        Assert.Equal(1, _h.Requests(AttachVolumeRequest.TypeName));
        Assert.Contains(_h.Logs.Entries, e => e.Contains("disk identity", StringComparison.Ordinal) && e.Contains("confirmed", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task ExistingXfs_IsMounted_NeverFormatted()
    {
        Volume();
        _h.Inspector.Content[_h.DevicePath("pvc-a")] = DiskContent.Xfs;

        Assert.Equal(CsiStatus.Ok, await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging()));

        Assert.Empty(_h.Formatter.Calls);
        Assert.Single(_h.Mounter.Calls, c => c.StartsWith("mount xfs", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task AllowedMountFlags_ReachTheMount()
    {
        Volume();
        var capability = NodePublisherTests.Capability(flags: ["nodiratime,noatime"]);

        Assert.Equal(CsiStatus.Ok, await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging(), capability));

        Assert.Contains(_h.Mounter.Calls, c => c.StartsWith("mount xfs", StringComparison.Ordinal) && c.EndsWith("[noatime,nodiratime]", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task DeviceAppearsAfterAFewPolls_IsStaged()
    {
        Volume();
        _h.Guest.HiddenFor["pvc-a"] = 3;

        Assert.Equal(CsiStatus.Ok, await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging()));
    }

    // --- step 2/3: already staged ---

    [LinuxFact]
    public async Task AlreadyStaged_FastPath_FromTheCachedHandshake_SendsNoAttach()
    {
        Volume();
        var staging = _h.Staging();
        Assert.Equal(CsiStatus.Ok, await _h.Stage(_h.VolumeId("pvc-a"), staging));
        await _h.RefreshHandshake();

        Assert.Equal(CsiStatus.Ok, await _h.Stage(_h.VolumeId("pvc-a"), staging));

        Assert.Equal(1, _h.Requests(AttachVolumeRequest.TypeName));
        Assert.Single(_h.Mounter.Calls, c => c.StartsWith("mount", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task AlreadyStaged_NoCachedHandshake_AttachConfirmsTheDevice()
    {
        Volume();
        var staging = _h.Staging();
        Assert.Equal(CsiStatus.Ok, await _h.Stage(_h.VolumeId("pvc-a"), staging));

        Assert.Equal(CsiStatus.Ok, await _h.Stage(_h.VolumeId("pvc-a"), staging));

        Assert.Equal(2, _h.Requests(AttachVolumeRequest.TypeName));
        Assert.Single(_h.Mounter.Calls, c => c.StartsWith("mount", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task StagingMountedFromAnotherDevice_IsAborted_WithoutADetach()
    {
        Volume();
        var staging = _h.Staging();
        _h.Mounter.Add(staging, new DeviceNumber(8, 240));

        var status = await _h.Stage(_h.VolumeId("pvc-a"), staging);

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.True(AttachedHere());
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
    }

    // --- step 3: attachVolume answers ---

    [LinuxTheory]
    [InlineData("notFound", StatusCode.NotFound)]
    [InlineData("volumeInUse", StatusCode.FailedPrecondition)]
    [InlineData("noFreeSlot", StatusCode.ResourceExhausted)]
    [InlineData("storageIdMismatch", StatusCode.Aborted)]
    [InlineData("inCheckpointChain", StatusCode.Aborted)]
    [InlineData("vmHasCheckpoints", StatusCode.Aborted)]
    [InlineData("leaseConflict", StatusCode.Aborted)]
    [InlineData("notReady", StatusCode.Unavailable)]
    [InlineData("hyperVError", StatusCode.Aborted)]
    public async Task AttachAnswers_FollowTheFinalCodeRule(string answer, StatusCode expected)
    {
        var volume = Volume();
        var volumeId = _h.VolumeId("pvc-a");
        lock (_h.Model.Gate)
        {
            switch (answer)
            {
                case "notFound":
                    _h.Model.Volumes.Remove((PoolName, "pvc-a"));
                    break;
                case "volumeInUse":
                    _h.Model.AttachDirectly(volume, VmB);
                    break;
                case "noFreeSlot":
                    _h.Model.Vms[VmA].SlotsPerController = 1;
                    break;
                case "storageIdMismatch":
                    volumeId = "9a8b7c6d-0000-4000-8000-000000000001/pvc-a";
                    break;
                case "inCheckpointChain":
                    volume.InCheckpointChain = true;
                    break;
                case "vmHasCheckpoints":
                    _h.Model.Vms[VmA].HasCheckpoints = true;
                    break;
                case "leaseConflict":
                    _h.Model.AttachDirectly(volume, VmA);
                    volume.Lease = new FakeLease(VmB, DateTimeOffset.MaxValue);
                    break;
                case "notReady":
                    volume.StatCantTell = true;
                    break;
                case "hyperVError":
                    _h.Agent.Server.Faults.FailNextWith(AttachVolumeRequest.TypeName, ErrorCode.HyperVError);
                    break;
            }
        }

        var status = await _h.Stage(volumeId, _h.Staging());

        Assert.Equal(expected, status.Code);
        Assert.StartsWith("agent: ", status.Message, StringComparison.Ordinal);
        Assert.Empty(_h.Formatter.Calls);
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
    }

    // --- step 4: lookup ---

    [LinuxFact]
    public async Task DeviceNeverAppears_IsAborted_AfterOneScan_NeverADetach()
    {
        Volume();
        _h.Guest.NeverAppears["pvc-a"] = true;

        var status = await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging());

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.Contains("wasn't found", status.Message, StringComparison.Ordinal);
        Assert.Single(_h.Guest.Calls, c => c.StartsWith("rescan ", StringComparison.Ordinal));
        Assert.True(AttachedHere());
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
    }

    // --- step 5: size ---

    [LinuxFact]
    public async Task SizeMismatch_NewAttach_IsAborted_WithoutARescanOrDetach()
    {
        Volume();
        _h.Guest.SizeOverride["pvc-a"] = 1L << 29;

        var status = await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging());

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.DoesNotContain(_h.Guest.Calls, c => c.StartsWith("rescan-device", StringComparison.Ordinal));
        Assert.True(AttachedHere());
        Assert.Empty(_h.Formatter.Calls);
    }

    [LinuxFact]
    public async Task SmallerWhenAlreadyAttached_OneRescan_ThenStaged()
    {
        var volume = Volume();
        _h.Model.AttachDirectly(volume, VmA);
        _h.Guest.SizeOverride["pvc-a"] = 1L << 29;

        Assert.Equal(CsiStatus.Ok, await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging()));

        Assert.Single(_h.Guest.Calls, c => c.StartsWith("rescan-device", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task SmallerWhenAlreadyAttached_RescanDoesntHelp_IsAborted()
    {
        var volume = Volume();
        _h.Model.AttachDirectly(volume, VmA);
        _h.Guest.SizeOverride["pvc-a"] = 1L << 29;
        _h.Guest.RescanDeviceFixesSize = false;

        Assert.Equal(StatusCode.Aborted, (await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging())).Code);
        Assert.Empty(_h.Formatter.Calls);
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
    }

    // --- step 5b: disk identity ---

    [LinuxTheory]
    [InlineData(DiskIdentityPolicy.Strict, ProbeAnswer.Match, true, StatusCode.OK)]
    [InlineData(DiskIdentityPolicy.Strict, ProbeAnswer.Absent, true, StatusCode.Aborted)]
    [InlineData(DiskIdentityPolicy.Strict, ProbeAnswer.OpaqueBinary, true, StatusCode.Aborted)]
    [InlineData(DiskIdentityPolicy.Strict, ProbeAnswer.Mismatch, true, StatusCode.Aborted)]
    [InlineData(DiskIdentityPolicy.Strict, ProbeAnswer.Match, false, StatusCode.Aborted)]
    [InlineData(DiskIdentityPolicy.Warn, ProbeAnswer.Match, true, StatusCode.OK)]
    [InlineData(DiskIdentityPolicy.Warn, ProbeAnswer.Absent, true, StatusCode.OK)]
    [InlineData(DiskIdentityPolicy.Warn, ProbeAnswer.OpaqueBinary, true, StatusCode.OK)]
    [InlineData(DiskIdentityPolicy.Warn, ProbeAnswer.Mismatch, true, StatusCode.Aborted)]
    [InlineData(DiskIdentityPolicy.Warn, ProbeAnswer.Match, false, StatusCode.OK)]
    [InlineData(DiskIdentityPolicy.Off, ProbeAnswer.Mismatch, true, StatusCode.OK)]
    public async Task DiskIdentity_FollowsThePolicy(DiskIdentityPolicy policy, ProbeAnswer probe, bool agentSendsId, StatusCode expected)
    {
        await Restart(policy);
        var volume = Volume();
        if (!agentSendsId)
        {
            volume.VirtualDiskId = null;
        }

        _h.Probe.Answer = probe;

        var status = await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging());

        Assert.Equal(expected, status.Code);
        Assert.True(AttachedHere());
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
        Assert.Equal(expected == StatusCode.OK ? 1 : 0, _h.Formatter.Calls.Count);
        Assert.Equal(policy == DiskIdentityPolicy.Off ? 0 : 1, _h.Probe.Reads);
        if (expected == StatusCode.OK && policy == DiskIdentityPolicy.Warn && (probe != ProbeAnswer.Match || !agentSendsId))
        {
            Assert.Contains(_h.Logs.Entries, e => e.StartsWith("Warning", StringComparison.Ordinal) && e.Contains("couldn't be confirmed", StringComparison.Ordinal));
        }
    }

    // --- step 6: busy ---

    [LinuxFact]
    public async Task BusyDevice_IsAborted_WithoutADetach()
    {
        Volume();
        _h.Inspector.ForcedBusy[_h.DevicePath("pvc-a")] = true;

        var status = await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging());

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.Contains("in use", status.Message, StringComparison.Ordinal);
        Assert.Empty(_h.Formatter.Calls);
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
    }

    // --- step 7: format decisions and their failures ---

    [LinuxTheory]
    [InlineData(DiskContent.Ext4, StatusCode.FailedPrecondition)]
    [InlineData(DiskContent.UnknownData, StatusCode.FailedPrecondition)]
    public async Task WrongFsOrUnknownData_DetachesBestEffort_ThenFailedPrecondition(DiskContent content, StatusCode expected)
    {
        Volume();
        var dev = _h.DevicePath("pvc-a");
        _h.Inspector.Content[dev] = content;

        var status = await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging());

        Assert.Equal(expected, status.Code);
        Assert.Contains("detached", status.Message, StringComparison.Ordinal);
        Assert.False(AttachedHere());
        Assert.Contains("flush " + dev, _h.Inspector.Calls);
        Assert.Contains("delete " + dev[5..], _h.Guest.Calls);
        Assert.Equal(1, _h.Requests(DetachVolumeRequest.TypeName));
        Assert.Empty(_h.Formatter.Calls);
    }

    [LinuxFact]
    public async Task WrongFs_DetachVolumeFails_IsAborted_NeverFinal()
    {
        Volume();
        _h.Inspector.Content[_h.DevicePath("pvc-a")] = DiskContent.Ext4;

        // The fake applies the detach, then answers the injected error: like a reply lost after the agent acted.
        // Without a successful reply the answer can't be final.
        _h.Agent.Server.Faults.FailNextWith(DetachVolumeRequest.TypeName, ErrorCode.NotReady);

        var status = await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging());

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.Equal(1, _h.Requests(DetachVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task WrongFs_DeviceDeleteFails_NoDetachVolume_Aborted()
    {
        Volume();
        _h.Inspector.Content[_h.DevicePath("pvc-a")] = DiskContent.Ext4;
        _h.Guest.FailDelete = "write error";

        Assert.Equal(StatusCode.Aborted, (await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging())).Code);
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
        Assert.True(AttachedHere());
    }

    [LinuxFact]
    public async Task WrongFs_FlushFails_NoDetach_Aborted()
    {
        Volume();
        _h.Inspector.Content[_h.DevicePath("pvc-a")] = DiskContent.Ext4;
        _h.Inspector.FailFlush = "EIO";

        Assert.Equal(StatusCode.Aborted, (await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging())).Code);
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task BlkidFailure_IsAborted_WithoutADetach()
    {
        Volume();
        _h.Inspector.BlkidFails = true;

        Assert.Equal(StatusCode.Aborted, (await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging())).Code);
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
        Assert.True(AttachedHere());
    }

    [LinuxFact]
    public async Task MkfsFailure_DetachesBestEffort_ThenInternal()
    {
        Volume();
        _h.Formatter.Fail = "mkfs.xfs: write error";

        var status = await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging());

        Assert.Equal(StatusCode.Internal, status.Code);
        Assert.Contains("runbook", status.Message, StringComparison.Ordinal);
        Assert.False(AttachedHere());
    }

    [LinuxFact]
    public async Task MountFailure_DetachesBestEffort_ThenInternal()
    {
        Volume();
        _h.Mounter.FailMount = "mount: wrong fs type";

        Assert.Equal(StatusCode.Internal, (await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging())).Code);
        Assert.False(AttachedHere());
    }

    [LinuxFact]
    public async Task MountFailure_ButTheDeviceIsBusyAtTheRecheck_NoDetach_Aborted()
    {
        Volume();
        _h.Mounter.FailMount = "mount: failed";
        _h.Mounter.OnMount = (dev, _) => _h.Inspector.ForcedBusy[dev] = true;

        Assert.Equal(StatusCode.Aborted, (await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging())).Code);
        Assert.True(AttachedHere());
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task MountNotVisibleInTheHostNamespace_IsNeverDetached_WhileMounted()
    {
        Volume();
        var staging = _h.Staging();
        _h.Mounter.OnMount = (_, target) => _h.Mounter.TableUnavailable = true; // the re-check can't see it

        var status = await _h.Stage(_h.VolumeId("pvc-a"), staging);

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task ShutdownBeforeMkfs_IsAborted_NoMkfs_StaysAttached()
    {
        Volume();
        _h.Lifetime.StopApplication();

        var status = await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging());

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.Empty(_h.Formatter.Calls);
        Assert.True(AttachedHere());
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
    }

    // --- locks and the operation table ---

    [LinuxFact]
    public async Task SameStageTwice_Concurrently_JoinsOneOperation()
    {
        Volume();
        var staging = _h.Staging();
        _h.Formatter.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = _h.Stage(_h.VolumeId("pvc-a"), staging);
        await Eventually(() => !_h.Formatter.Calls.IsEmpty, "mkfs to start");
        var second = _h.Stage(_h.VolumeId("pvc-a"), staging);
        _h.Formatter.Gate.SetResult();

        Assert.Equal(CsiStatus.Ok, await Within(first));
        Assert.Equal(CsiStatus.Ok, await Within(second));
        Assert.Equal(1, _h.Requests(AttachVolumeRequest.TypeName));
        Assert.Single(_h.Formatter.Calls);
    }

    [LinuxFact]
    public async Task DifferentOperationOnTheSameVolume_IsAborted()
    {
        Volume();
        _h.Formatter.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = _h.Stage(_h.VolumeId("pvc-a"), _h.Staging());
        await Eventually(() => !_h.Formatter.Calls.IsEmpty, "mkfs to start");

        var other = await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging("other-staging"));

        Assert.Equal(StatusCode.Aborted, other.Code);
        Assert.Contains("another operation", other.Message, StringComparison.Ordinal);
        _h.Formatter.Gate.SetResult();
        Assert.Equal(CsiStatus.Ok, await Within(first));
    }

    [LinuxFact]
    public async Task FlockHeldByAnotherProcess_IsAborted_BeforeAnything()
    {
        Volume();
        var otherProcess = new VolumeLocks(_h.PluginDir, TimeProvider.System);
        using var held = Assert.IsType<VolumeLock>((await otherProcess.AcquireAsync(_h.VolumeId("pvc-a"), CancellationToken.None)).Value);

        var status = await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging());

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.Equal(0, _h.Requests(AttachVolumeRequest.TypeName));
    }

    // --- validation (before attach: final codes) ---

    [LinuxFact]
    public async Task Validation_FailsBeforeAnyAgentCall()
    {
        Volume();
        var staging = _h.Staging();
        var block = new V1.VolumeCapability
        {
            Block = new V1.VolumeCapability.Types.BlockVolume(),
            AccessMode = new V1.VolumeCapability.Types.AccessMode { Mode = V1.VolumeCapability.Types.AccessMode.Types.Mode.SingleNodeWriter },
        };

        Assert.Equal(StatusCode.InvalidArgument, (await _h.Stage("", staging)).Code);
        Assert.Equal(StatusCode.NotFound, (await _h.Stage("not-a-volume-id", staging)).Code);
        Assert.Equal(StatusCode.InvalidArgument, (await _h.Stage(_h.VolumeId("pvc-a"), "")).Code);
        Assert.Equal(StatusCode.InvalidArgument, (await _h.Stage(_h.VolumeId("pvc-a"), "relative")).Code);
        Assert.Equal(StatusCode.InvalidArgument, (await _h.Stage(_h.VolumeId("pvc-a"), staging, block)).Code);
        Assert.Equal(StatusCode.InvalidArgument, (await _h.Stage(_h.VolumeId("pvc-a"), staging, NodePublisherTests.Capability(fsType: "btrfs"))).Code);
        Assert.Equal(StatusCode.InvalidArgument, (await _h.Stage(_h.VolumeId("pvc-a"), staging, NodePublisherTests.Capability(flags: "nouuid"))).Code);
        Assert.Equal(StatusCode.InvalidArgument, (await _h.Stage(_h.VolumeId("pvc-a"), staging, NodePublisherTests.Capability(flags: "sync"))).Code);
        Assert.Equal(0, _h.Requests(AttachVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task HostMountTableUnreadable_IsUnavailable_BeforeAttach()
    {
        Volume();
        _h.Mounter.TableUnavailable = true;

        Assert.Equal(StatusCode.Unavailable, (await _h.Stage(_h.VolumeId("pvc-a"), _h.Staging())).Code);
        Assert.Equal(0, _h.Requests(AttachVolumeRequest.TypeName));
    }
}
