using Grpc.Core;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Ocfs2.Kubernetes;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.Tests.Staging;

/// <summary>NodeStage of OCFS2 volumes (plan 07 D7, D12) over the fake agent's shared-volume model.</summary>
public sealed class NodeStageTests : IDisposable
{
    private const long GiB = 1024L * 1024 * 1024;
    private readonly ManualTimeProvider _agentClock = ManualTimeProvider.AtDefaultStart();
    private readonly FakeAgentModel _model;
    private readonly NodeHarness _node;

    public NodeStageTests()
    {
        _model = TestIds.Model(_agentClock);
        _node = new NodeHarness(_model, TestIds.Vm1);
    }

    public void Dispose() => _node.Dispose();

    private FakeSharedVolume Volume(string name = "pvc-1", bool formatted = false, string? uuid = null)
    {
        var volume = _model.AddSharedVolume(TestIds.Pool, name, 4 * GiB);
        volume.Formatted = formatted;
        volume.FsUuid = uuid;
        return volume;
    }

    [LinuxFact]
    public async Task Formatted_Mounts_WithThePinnedOptions_AndNeverFormats()
    {
        Volume(formatted: true, uuid: "0b9c6c1e-7c2a-4f55-9c1b-2d3e4f5a6b7c");
        _node.Operations.FsUuid = "0B9C6C1E7C2A4F559C1B2D3E4F5A6B7C";
        _node.Operations.FsSize = 4 * GiB;

        var status = await _node.StageAsync("pvc-1", NodeHarness.Capability("noatime"));

        Assert.True(status.IsOk, status.Message);
        Assert.DoesNotContain(_node.Operations.Calls, c => c.StartsWith("mkfs", StringComparison.Ordinal));
        Assert.Contains(_node.Operations.Calls, c => c.EndsWith("noatime,errors=remount-ro,heartbeat=global", StringComparison.Ordinal));
        Assert.Equal(0, _node.Mounter.MountAsyncCalls); // IMounter.MountAsync refuses ocfs2 and is never called
        Assert.Empty(_node.Agent.Formats);
    }

    [LinuxFact]
    public async Task Blank_UnderOurClaim_Renews_Formats_Done_ThenMounts()
    {
        var volume = Volume();
        _node.Operations.FsSize = 4 * GiB;

        var status = await _node.StageAsync("pvc-1");

        Assert.True(status.IsOk, status.Message);
        var uuid = ClaimUuids.For(TestIds.StorageId, "pvc-1", 1);
        Assert.Equal([SharedFormatAction.Renew, SharedFormatAction.Done], _node.Agent.Formats.Select(f => f.Action));
        Assert.Equal(uuid, _node.Agent.Formats.First().Uuid); // the intended UUID is recorded before mkfs
        var calls = _node.Operations.Calls;
        Assert.True(calls.FindIndex(c => c.StartsWith("mkfs", StringComparison.Ordinal)) < calls.FindIndex(c => c.StartsWith("mount", StringComparison.Ordinal)));
        Assert.Contains($"uuid={uuid}", calls.Single(c => c.StartsWith("mkfs", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.True(volume.Formatted);
        Assert.Equal(uuid, volume.FsUuid);
        Assert.True(_node.Inspector.Flushes >= 1);
    }

    [LinuxFact]
    public async Task AnotherNodesClaim_IsAborted_AndNeverMountsOrFormats()
    {
        var volume = Volume();
        volume.Claim = new FakeSharedClaim(1, TestIds.Vm2, _agentClock.GetUtcNow().AddMinutes(10));

        var status = await _node.StageAsync("pvc-1");

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.Empty(_node.Operations.Calls);
        Assert.Empty(_node.Agent.Formats);
    }

    [LinuxFact]
    public async Task AnExpiredClaim_IsTakenOver_WithTheNextGeneration()
    {
        var volume = Volume();
        volume.Claim = new FakeSharedClaim(4, TestIds.Vm2, _agentClock.GetUtcNow().AddMinutes(-1));

        var status = await _node.StageAsync("pvc-1");

        Assert.True(status.IsOk, status.Message);
        Assert.All(_node.Agent.Formats, f => Assert.Equal(5, f.Generation));
    }

    [LinuxFact]
    public async Task OwnCurrentClaimUuid_OnDisk_IsWipedAndFormattedAgain()
    {
        var volume = Volume();
        volume.Claim = new FakeSharedClaim(2, TestIds.Vm1, _agentClock.GetUtcNow().AddMinutes(10));
        _node.Inspector.SignatureOcfs2(ClaimUuids.For(TestIds.StorageId, "pvc-1", 2));

        var status = await _node.StageAsync("pvc-1");

        Assert.True(status.IsOk, status.Message);
        var calls = _node.Operations.Calls;
        Assert.True(calls.FindIndex(c => c.StartsWith("wipefs", StringComparison.Ordinal)) < calls.FindIndex(c => c.StartsWith("mkfs", StringComparison.Ordinal)));
        Assert.Equal(SharedFormatAction.Done, _node.Agent.Formats.Last().Action);
    }

    [LinuxFact]
    public async Task PreviousClaimUuid_AfterItExpired_IsWipedAndFormattedAgain()
    {
        var volume = Volume();
        volume.Claim = new FakeSharedClaim(1, TestIds.Vm2, _agentClock.GetUtcNow().AddMinutes(-1), Uuid: ClaimUuids.For(TestIds.StorageId, "pvc-1", 1));
        _node.Inspector.SignatureOcfs2(ClaimUuids.For(TestIds.StorageId, "pvc-1", 1));

        var status = await _node.StageAsync("pvc-1");

        Assert.True(status.IsOk, status.Message);
        Assert.Contains(_node.Operations.Calls, c => c.StartsWith("wipefs", StringComparison.Ordinal));
        Assert.Equal(2, _node.Agent.Formats.Last().Generation);
    }

    [LinuxFact]
    public async Task PreviousClaimUuid_AfterAPlainAbandon_IsNotOurs_AndIsNeverWiped()
    {
        var volume = Volume();
        var previous = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee";
        volume.Claim = new FakeSharedClaim(1, TestIds.Vm2, _agentClock.GetUtcNow().AddMinutes(10), Uuid: previous, Abandoned: true);
        _node.Inspector.SignatureOcfs2(previous);

        var status = await _node.StageAsync("pvc-1");

        Assert.Equal(StatusCode.FailedPrecondition, status.Code); // the agent sent no previousUuid: not ours
        Assert.DoesNotContain(_node.Operations.Calls, c => c.StartsWith("wipefs", StringComparison.Ordinal) || c.StartsWith("mkfs", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task RecordedUuid_OfOurCurrentClaim_IsReused_AndItsSignatureWiped()
    {
        var volume = Volume();
        var recorded = "ffffffff-ffff-4fff-8fff-ffffffffffff";
        volume.Claim = new FakeSharedClaim(3, TestIds.Vm1, _agentClock.GetUtcNow().AddMinutes(10), Uuid: recorded);
        _node.Inspector.SignatureOcfs2(recorded);

        Assert.True((await _node.StageAsync("pvc-1")).IsOk);
        Assert.Contains(_node.Operations.Calls, c => c.StartsWith("wipefs", StringComparison.Ordinal));
        Assert.All(_node.Agent.Formats, f => Assert.Equal(recorded, f.Uuid));
        Assert.Equal(recorded, volume.FsUuid);
    }

    [LinuxFact]
    public async Task ForeignOcfs2Signature_AbandonsTheClaim_DetachesAndRefuses()
    {
        var volume = Volume();
        _node.Inspector.SignatureOcfs2("cccccccc-cccc-4ccc-8ccc-cccccccccccc");

        var status = await _node.StageAsync("pvc-1");

        Assert.Equal(StatusCode.FailedPrecondition, status.Code);
        Assert.Contains("runbook", status.Message, StringComparison.Ordinal);
        var abandon = Assert.Single(_node.Agent.Formats);
        Assert.Equal((SharedFormatAction.Abandon, false), (abandon.Action, abandon.AfterFailedMkfs));
        Assert.True(volume.Claim!.Abandoned);
        Assert.DoesNotContain(_node.Operations.Calls, c => c.StartsWith("mkfs", StringComparison.Ordinal) || c.StartsWith("wipefs", StringComparison.Ordinal));
        Assert.Empty(volume.AttachedTo); // best-effort detach after the refusal
        Assert.True(_node.Events.Has(Ocfs2EventReasons.Format));
    }

    [LinuxFact]
    public async Task UnknownData_IsNeverFormattedOver()
    {
        Volume();
        _node.Inspector.Edges = Csi.Rules.EdgeCheck.HasData;

        var status = await _node.StageAsync("pvc-1");

        Assert.Equal(StatusCode.FailedPrecondition, status.Code);
        Assert.DoesNotContain(_node.Operations.Calls, c => c.StartsWith("mkfs", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task MkfsFailure_FlushesThenAbandonsAfterFailedMkfs()
    {
        var volume = Volume();
        _node.Operations.MkfsFails = true;

        var status = await _node.StageAsync("pvc-1");

        Assert.Equal(StatusCode.Internal, status.Code); // detached, so the mkfs failure is final
        var last = _node.Agent.Formats.Last();
        Assert.Equal((SharedFormatAction.Abandon, true), (last.Action, last.AfterFailedMkfs));
        Assert.True(volume.Claim!.AbandonedAfterFailedMkfs);
        Assert.False(volume.Formatted);
        Assert.DoesNotContain(_node.Operations.Calls, c => c.StartsWith("mount", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task MkfsFailure_WithAFailedFlush_DoesNotAbandon_TheClaimExpires()
    {
        var volume = Volume();
        _node.Operations.MkfsFails = true;
        _node.Inspector.FlushFails = true;

        var status = await _node.StageAsync("pvc-1");

        Assert.NotEqual(StatusCode.OK, status.Code);
        Assert.DoesNotContain(_node.Agent.Formats, f => f.Action == SharedFormatAction.Abandon);
        Assert.False(volume.Claim!.Abandoned);
    }

    [LinuxFact]
    public async Task ShuttingDown_StartsNoMkfs_AndIsAborted()
    {
        Volume();
        _node.Operations.ShuttingDown = true;

        var status = await _node.StageAsync("pvc-1");

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.DoesNotContain(_node.Agent.Formats, f => f.Action is SharedFormatAction.Done or SharedFormatAction.Abandon);
    }

    [LinuxFact]
    public async Task SlotExhaustion_RaisesAnEvent_Detaches_AndIsFailedPrecondition()
    {
        var volume = Volume(formatted: true);
        _node.Operations.FsSize = 4 * GiB;
        _node.Operations.MountFails = true;
        _node.Operations.MaxSlots = 2;
        _node.Operations.Slotmap = [5, 6];

        var status = await _node.StageAsync("pvc-1");

        Assert.Equal(StatusCode.FailedPrecondition, status.Code);
        Assert.Contains("all 2 node slots of the OCFS2 volume are in use", status.Message, StringComparison.Ordinal);
        Assert.True(_node.Events.Has(Ocfs2EventReasons.SlotsExhausted));
        Assert.Empty(volume.AttachedTo);
    }

    [LinuxFact]
    public async Task OtherMountFailure_IsInternalAfterTheDetach()
    {
        Volume(formatted: true);
        _node.Operations.FsSize = 4 * GiB;
        _node.Operations.MountFails = true;
        _node.Operations.MaxSlots = 8;
        _node.Operations.Slotmap = [5];

        Assert.Equal(StatusCode.Internal, (await _node.StageAsync("pvc-1")).Code);
    }

    [LinuxFact]
    public async Task NotFound_IsFinal()
    {
        var status = await _node.StageAsync("pvc-missing");
        Assert.Equal(StatusCode.NotFound, status.Code);
    }

    [LinuxFact]
    public async Task NoFreeSlot_IsResourceExhausted_WithAnEvent()
    {
        Volume();
        _model.Vms[TestIds.Vm1].SlotsPerController = 1; // only location 0, the OS disk's

        var status = await _node.StageAsync("pvc-1");

        Assert.Equal(StatusCode.ResourceExhausted, status.Code);
        Assert.True(_node.Events.Has(Ocfs2EventReasons.NoFreeSlots));
    }

    [LinuxTheory]
    [InlineData(VmCriticalErrorAction.Pause, VmStopAction.ShutDown)]
    [InlineData(VmCriticalErrorAction.None, VmStopAction.Save)]
    public async Task VmSettingRefusals_AreAborted(VmCriticalErrorAction critical, VmStopAction stop)
    {
        Volume();
        _model.SharedSettings(TestIds.Vm1).CriticalErrorAction = critical;
        _model.SharedSettings(TestIds.Vm1).StopAction = stop;

        var status = await _node.StageAsync("pvc-1");

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.Contains("sharedRefused", status.Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task O2cbNotReady_IsUnavailable_BeforeTheAgentIsAsked()
    {
        Volume();
        _node.State.SetNotReady("join barrier");

        var status = await _node.StageAsync("pvc-1");

        Assert.Equal(StatusCode.Unavailable, status.Code);
        Assert.Empty(_node.Agent.Sent);
    }

    [LinuxFact]
    public async Task ShortDevice_IsRescannedOnce_ThenAborted()
    {
        var volume = Volume(formatted: true);
        volume.AttachedTo[TestIds.Vm1] = (0, 3);
        volume.Holders.Add(TestIds.Vm1);
        var disk = _node.Locator.DiskAt(_model.Vms[TestIds.Vm1].ControllerVmbusId(0), 3);
        disk.Size = 2 * GiB; // attached before an expand

        var status = await _node.StageAsync("pvc-1");

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.Equal(1, disk.Rescans);
        Assert.DoesNotContain(_node.Operations.Calls, c => c.StartsWith("mount", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task ShortDevice_ThatARescanFixes_Mounts()
    {
        var volume = Volume(formatted: true);
        volume.AttachedTo[TestIds.Vm1] = (0, 3);
        volume.Holders.Add(TestIds.Vm1);
        var disk = _node.Locator.DiskAt(_model.Vms[TestIds.Vm1].ControllerVmbusId(0), 3);
        disk.Size = 2 * GiB;
        disk.SizeAfterRescan = 4 * GiB;
        _node.Operations.FsSize = 4 * GiB;

        Assert.True((await _node.StageAsync("pvc-1")).IsOk);
    }

    [LinuxFact]
    public async Task FilesystemLargerThanTheDevice_IsNeverMounted()
    {
        Volume(formatted: true);
        _node.Operations.FsSize = 8 * GiB; // grown elsewhere; this node's device still shows 4 GiB

        var status = await _node.StageAsync("pvc-1");

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.DoesNotContain(_node.Operations.Calls, c => c.StartsWith("mount", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task RecordedUuidMismatch_IsAborted()
    {
        Volume(formatted: true, uuid: "0b9c6c1e-7c2a-4f55-9c1b-2d3e4f5a6b7c");
        _node.Operations.FsUuid = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
        _node.Operations.FsSize = 4 * GiB;

        Assert.Equal(StatusCode.Aborted, (await _node.StageAsync("pvc-1")).Code);
    }

    [LinuxFact]
    public async Task ResizedWhileMounting_PostMountCheck_UnmountsAndAborts()
    {
        var volume = Volume(formatted: true);
        _node.Operations.FsSize = 4 * GiB;
        _node.Agent.Override = request =>
        {
            if (request.Value is GetSharedVolumeSizeRequest)
            {
                volume.SizeBytes = 6 * GiB; // resizeSharedVolume recorded the new size before Grow
            }

            return null;
        };

        var status = await _node.StageAsync("pvc-1");

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.Contains(_node.Staging("pvc-1"), _node.Mounter.Unmounted);
    }

    [LinuxFact]
    public async Task AlreadyStaged_IsOk()
    {
        Volume(formatted: true);
        _node.Operations.FsSize = 4 * GiB;
        Assert.True((await _node.StageAsync("pvc-1")).IsOk);
        _node.Operations.Calls.Clear();

        Assert.True((await _node.StageAsync("pvc-1")).IsOk);
        Assert.Empty(_node.Operations.Calls);
    }

    [LinuxTheory]
    [InlineData("5d0c4a5e-0f4b-4c7a-9b1e-2f6a8e3d7c11/pvc-1", StatusCode.NotFound)] // the existing driver's ID
    [InlineData("", StatusCode.InvalidArgument)]
    public async Task BadIds(string id, StatusCode expected) =>
        Assert.Equal(expected, (await _node.Stager.StageAsync(new HyperVolume.Csi.Ocfs2.Staging.Ocfs2StageRequest(id, "/s", NodeHarness.Capability()), CancellationToken.None)).Code);

    [LinuxFact]
    public async Task ReadWriteOncePod_IsInvalidArgument() =>
        Assert.Equal(StatusCode.InvalidArgument, (await _node.StageAsync("pvc-1",
            Rules.CapabilityRulesTests.Mount(global::Csi.V1.VolumeCapability.Types.AccessMode.Types.Mode.SingleNodeSingleWriter))).Code);
}
