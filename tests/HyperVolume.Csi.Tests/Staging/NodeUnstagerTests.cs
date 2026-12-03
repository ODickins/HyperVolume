extern alias driver;

using driver::HyperVolume.Csi.Rules;
using HyperVolume.Protocol;
using Grpc.Core;
using static HyperVolume.Csi.Tests.AgentHarness;

namespace HyperVolume.Csi.Tests.Staging;

/// <summary>NodeUnstageVolume's step loop against the fake agent and the fake device layer: one test per scenario of design §7.</summary>
public sealed class NodeUnstagerTests : IAsyncLifetime
{
    private StagingHarness _h = null!;
    private string _staging = null!;

    public Task InitializeAsync()
    {
        _h = StagingHarness.Start();
        _staging = _h.Staging();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private string Id => _h.VolumeId("pvc-a");

    private bool AttachedHere() => _h.Model.Volume(PoolName, "pvc-a")!.AttachedTo == VmA;

    private async Task Staged()
    {
        _h.AddVolume("pvc-a");
        Assert.Equal(CsiStatus.Ok, await _h.Stage(Id, _staging));
    }

    [LinuxFact]
    public async Task Staged_UnmountsFlushesDeletesAndDetaches()
    {
        await Staged();
        var dev = _h.DevicePath("pvc-a");

        Assert.Equal(CsiStatus.Ok, await _h.Unstage(Id, _staging));

        Assert.Null(_h.Mounter.TopAt(_staging));
        Assert.Contains("flush " + dev, _h.Inspector.Calls);
        Assert.Contains("delete " + dev[5..], _h.Guest.Calls);
        Assert.False(AttachedHere());
        Assert.Equal(1, _h.Requests(GetVolumeRequest.TypeName));
        Assert.Equal(1, _h.Requests(DetachVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task Twice_IsOk_TheSecondOnlyAsksAndDetaches()
    {
        await Staged();
        Assert.Equal(CsiStatus.Ok, await _h.Unstage(Id, _staging));

        Assert.Equal(CsiStatus.Ok, await _h.Unstage(Id, _staging));

        Assert.Single(_h.Guest.Calls, c => c.StartsWith("delete", StringComparison.Ordinal));
        Assert.Equal(2, _h.Requests(DetachVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task NotFound_IsOk()
    {
        Assert.Equal(CsiStatus.Ok, await _h.Unstage(Id, _staging));
        Assert.Equal(1, _h.Requests(GetVolumeRequest.TypeName));
    }

    [LinuxTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MalformedId_UnmountsIfMounted_ThenOk_WithoutTheAgent(bool mounted)
    {
        if (mounted)
        {
            _h.Mounter.Add(_staging, new(8, 240));
        }

        Assert.Equal(CsiStatus.Ok, await _h.Unstage("not-a-volume-id", _staging));

        Assert.Null(_h.Mounter.TopAt(_staging));
        Assert.Empty(_h.Agent.Received());
    }

    [LinuxTheory]
    [InlineData("notReady", StatusCode.Unavailable)]
    [InlineData("storageIdMismatch", StatusCode.Aborted)]
    [InlineData("unauthorized", StatusCode.Unauthenticated)]
    [InlineData("hyperVError", StatusCode.Internal)]
    public async Task NonPositiveGetVolume_AnswersBeforeTouchingAnything(string answer, StatusCode expected)
    {
        await Staged();
        var id = Id;
        switch (answer)
        {
            case "notReady":
                _h.Model.Volume(PoolName, "pvc-a")!.StatCantTell = true;
                break;
            case "storageIdMismatch":
                id = "9a8b7c6d-0000-4000-8000-000000000001/pvc-a";
                break;
            case "unauthorized":
                _h.Agent.Server.Faults.Add(GetVolumeRequest.TypeName, new FakeAgent.FakeFault.Unauthorized(UnauthorizedReason.MissingKey));
                break;
            case "hyperVError":
                _h.Agent.Server.Faults.FailNextWith(GetVolumeRequest.TypeName, ErrorCode.HyperVError);
                break;
        }

        var status = await _h.Unstage(id, _staging);

        Assert.Equal(expected, status.Code);
        Assert.NotNull(_h.Mounter.TopAt(_staging));
        Assert.DoesNotContain(_h.Mounter.Calls, c => c.StartsWith("umount", StringComparison.Ordinal));
        Assert.DoesNotContain(_h.Guest.Calls, c => c.StartsWith("delete", StringComparison.Ordinal));
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
        Assert.True(AttachedHere());
    }

    [LinuxFact]
    public async Task ThroughACheckpointChain_UnmountsOnly_AndFailsInCheckpointChain()
    {
        await Staged();
        _h.Model.Volume(PoolName, "pvc-a")!.InCheckpointChain = true;
        var before = _h.Guest.Calls.Count;

        var status = await _h.Unstage(Id, _staging);

        Assert.Equal(StatusCode.FailedPrecondition, status.Code);
        Assert.Contains("inCheckpointChain", status.Message, StringComparison.Ordinal);
        Assert.Null(_h.Mounter.TopAt(_staging));
        Assert.Empty(_h.Guest.Calls.Skip(before)); // the guest device isn't even looked up
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task DeviceAlreadyDeleted_ByAnEarlierAttempt_RescanFindsIt_ThenDetaches()
    {
        await Staged();
        await _h.Mounter.UnmountAsync(_staging, CancellationToken.None);
        var device = Assert.IsType<driver::HyperVolume.Csi.Devices.BlockDevice>(_h.Guest.Locate(
            _h.Model.Vms[VmA].ControllerVmbusId(0), _h.Model.Volume(PoolName, "pvc-a")!.ControllerLocation).Value);
        _h.Guest.Delete(device); // the earlier attempt deleted the guest device, then failed to detach

        Assert.Equal(CsiStatus.Ok, await _h.Unstage(Id, _staging));

        Assert.Single(_h.Guest.Calls, c => c.StartsWith("rescan ", StringComparison.Ordinal));
        Assert.False(AttachedHere());
    }

    [LinuxFact]
    public async Task DeviceNotFound_EvenAfterTheRescan_IsAborted_NeverABlindDetach()
    {
        await Staged();
        _h.Guest.NeverAppears["pvc-a"] = true;

        var status = await _h.Unstage(Id, _staging);

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.Single(_h.Guest.Calls, c => c.StartsWith("rescan ", StringComparison.Ordinal));
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
        Assert.True(AttachedHere());
    }

    [LinuxFact]
    public async Task RescanFailure_IsAborted()
    {
        await Staged();
        _h.Guest.NeverAppears["pvc-a"] = true;
        _h.Guest.FailRescan = "EACCES";

        Assert.Equal(StatusCode.Aborted, (await _h.Unstage(Id, _staging)).Code);
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task Busy_IsAborted_WithoutDeletingOrDetaching()
    {
        await Staged();
        _h.Inspector.ForcedBusy[_h.DevicePath("pvc-a")] = true; // e.g. an orphaned pod bind mount

        var status = await _h.Unstage(Id, _staging);

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.Contains("in use", status.Message, StringComparison.Ordinal);
        Assert.Null(_h.Mounter.TopAt(_staging));
        Assert.DoesNotContain(_h.Guest.Calls, c => c.StartsWith("delete", StringComparison.Ordinal));
        Assert.True(AttachedHere());
    }

    [LinuxFact]
    public async Task StagingMountedFromAnotherDevice_IsAborted_AfterUnmounting()
    {
        _h.AddVolume("pvc-a");
        _h.Model.AttachDirectly(_h.Model.Volume(PoolName, "pvc-a")!, VmA);
        _h.Mounter.Add(_staging, new(8, 240));

        var status = await _h.Unstage(Id, _staging);

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.Contains("8:240", status.Message, StringComparison.Ordinal);
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task UnmountFailure_IsInternal()
    {
        await Staged();
        _h.Mounter.FailUnmount = "umount: target is busy";

        Assert.Equal(StatusCode.Internal, (await _h.Unstage(Id, _staging)).Code);
        Assert.True(AttachedHere());
    }

    [LinuxFact]
    public async Task FlushFailure_IsAborted()
    {
        await Staged();
        _h.Inspector.FailFlush = "EIO";

        Assert.Equal(StatusCode.Aborted, (await _h.Unstage(Id, _staging)).Code);
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task DeleteFailure_IsAborted()
    {
        await Staged();
        _h.Guest.FailDelete = "write error";

        Assert.Equal(StatusCode.Aborted, (await _h.Unstage(Id, _staging)).Code);
        Assert.Equal(0, _h.Requests(DetachVolumeRequest.TypeName));
    }

    [LinuxTheory]
    [InlineData(ErrorCode.InCheckpointChain, StatusCode.FailedPrecondition)]
    [InlineData(ErrorCode.NotReady, StatusCode.Unavailable)]
    [InlineData(ErrorCode.StorageIdMismatch, StatusCode.Aborted)]
    [InlineData(ErrorCode.HyperVError, StatusCode.Internal)]
    public async Task DetachFailure_MapsThroughTheTable(ErrorCode code, StatusCode expected)
    {
        await Staged();
        _h.Agent.Server.Faults.FailNextWith(DetachVolumeRequest.TypeName, code);

        Assert.Equal(expected, (await _h.Unstage(Id, _staging)).Code);
    }

    [LinuxFact]
    public async Task WhileAStageRuns_IsAborted()
    {
        _h.AddVolume("pvc-a");
        _h.Formatter.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stage = _h.Stage(Id, _staging);
        await Eventually(() => !_h.Formatter.Calls.IsEmpty, "mkfs to start");

        Assert.Equal(StatusCode.Aborted, (await _h.Unstage(Id, _staging)).Code);

        _h.Formatter.Gate.SetResult();
        Assert.Equal(CsiStatus.Ok, await Within(stage));
        Assert.Equal(CsiStatus.Ok, await _h.Unstage(Id, _staging));
    }

    [LinuxFact]
    public async Task MissingFields_AreInvalidArgument()
    {
        Assert.Equal(StatusCode.InvalidArgument, (await _h.Unstage("", _staging)).Code);
        Assert.Equal(StatusCode.InvalidArgument, (await _h.Unstage(Id, "")).Code);
        Assert.Empty(_h.Agent.Received());
    }

    [LinuxFact]
    public async Task HostMountTableUnreadable_IsUnavailable_AfterGetVolume()
    {
        await Staged();
        _h.Mounter.TableUnavailable = true;

        Assert.Equal(StatusCode.Unavailable, (await _h.Unstage(Id, _staging)).Code);
        Assert.True(AttachedHere());
    }
}
