extern alias driver;

using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Rules;
using driver::HyperVolume.Csi.Staging;
using Grpc.Core;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Protocol;
using static HyperVolume.Csi.Tests.AgentHarness;

namespace HyperVolume.Csi.Tests.Staging;

/// <summary>NodeExpandVolume (design §5, M2) against the fake agent and the fake device layer.</summary>
public sealed class NodeExpanderTests : IAsyncLifetime
{
    private const long GiB = 1L << 30;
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

    private async Task Staged(string fsType = "xfs")
    {
        _h.AddVolume("pvc-a", GiB);
        Assert.Equal(CsiStatus.Ok, await _h.Stage(Id, _staging, NodePublisherTests.Capability(fsType: fsType)));

        // The guest keeps seeing the old size until a capacity rescan (as a hot-grown SCSI disk does).
        _h.Guest.SizeOverride["pvc-a"] = GiB;
    }

    private Task<ExpandOutcome> Expand(long required, string? volumePath = null, string? staging = null, string? volumeId = null, long limit = 0) =>
        _h.Expander.ExpandAsync(new ExpandRequest(volumeId ?? Id, volumePath ?? _staging, staging ?? "", required, limit, null), CancellationToken.None);

    private static CsiStatus Failed(ExpandOutcome outcome) => Assert.IsType<CsiStatus>(outcome.Value);

    [LinuxFact]
    public async Task Staged_GrowsTheVhdx_RescansTheDevice_AndGrowsTheFilesystemThroughStaging()
    {
        await Staged();

        var expanded = Assert.IsType<VolumeExpanded>((await Expand(2 * GiB, staging: _staging)).Value);

        Assert.Equal(2 * GiB, expanded.CapacityBytes);
        Assert.Equal(2 * GiB, _h.Model.Volume(PoolName, "pvc-a")!.SizeBytes);
        Assert.Contains(_h.Guest.Calls, c => c.StartsWith("rescan-device", StringComparison.Ordinal));
        Assert.Equal(("xfs", _h.DevicePath("pvc-a"), _staging), Assert.Single(_h.Grower.Calls));
        Assert.Single(_h.Agent.Received(ResizeVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task Twice_IsOk_TheSecondDoesntResizeAgain()
    {
        await Staged();
        Assert.IsType<VolumeExpanded>((await Expand(2 * GiB)).Value);

        Assert.Equal(2 * GiB, Assert.IsType<VolumeExpanded>((await Expand(2 * GiB)).Value).CapacityBytes);

        Assert.Equal(1, _h.Requests(ResizeVolumeRequest.TypeName));
        Assert.Equal(2, _h.Grower.Calls.Count);
    }

    [LinuxFact]
    public async Task Ext4_GrowsThroughTheDevice()
    {
        await Staged("ext4");

        Assert.IsType<VolumeExpanded>((await Expand(3 * GiB)).Value);

        Assert.Equal(("ext4", _h.DevicePath("pvc-a"), _staging), Assert.Single(_h.Grower.Calls));
    }

    [LinuxFact]
    public async Task ThroughAReadOnlyPublish_GrowsThroughTheStagingMount()
    {
        await Staged();
        var target = _h.Staging("target");
        _h.Mounter.Add(target, _h.Guest.NumberOf("pvc-a"), options: "ro,relatime");

        Assert.IsType<VolumeExpanded>((await Expand(2 * GiB, volumePath: target)).Value);

        Assert.Equal(_staging, Assert.Single(_h.Grower.Calls).MountPoint);
    }

    [LinuxFact]
    public async Task NoCapacityRange_GrowsTheFilesystemOnly()
    {
        await Staged();

        Assert.Equal(GiB, Assert.IsType<VolumeExpanded>((await Expand(0)).Value).CapacityBytes);

        Assert.Equal(0, _h.Requests(ResizeVolumeRequest.TypeName));
        Assert.Single(_h.Grower.Calls);
    }

    [LinuxFact]
    public async Task OverQuota_IsOutOfRange_WithWhatToDo_AndNothingGrows()
    {
        await Staged();
        _h.Model.Pools[PoolName].QuotaBytes = GiB + (GiB / 2);

        var status = Failed(await Expand(2 * GiB));

        Assert.Equal(StatusCode.OutOfRange, status.Code);
        Assert.StartsWith("agent: quotaExceeded:", status.Message, StringComparison.Ordinal);
        Assert.Contains("FileSystemResizePending", status.Message, StringComparison.Ordinal);
        Assert.Empty(_h.Grower.Calls);
        Assert.Equal(GiB, _h.Model.Volume(PoolName, "pvc-a")!.SizeBytes);

        // The PVC hears why (an event, queued): same message as the RPC, named by PV and agent code.
        var refusal = Assert.Single(_h.Refusals.Calls);
        Assert.Equal((Id, "pvc-a", "quotaExceeded", 2 * GiB), (refusal.VolumeId, refusal.PersistentVolume, refusal.Code, refusal.Target));
        Assert.Equal(status.Message, refusal.Message);
    }

    [LinuxFact]
    public async Task SuspendedPool_IsUnavailable_AndReportedToThePvc()
    {
        await Staged();
        _h.Agent.Server.Faults.FailNextWith(ResizeVolumeRequest.TypeName, ErrorCode.PoolSuspended);

        var status = Failed(await Expand(2 * GiB));

        Assert.Equal(StatusCode.Unavailable, status.Code);
        var refusal = Assert.Single(_h.Refusals.Calls);
        Assert.Equal("poolSuspended", refusal.Code);
        Assert.Equal(status.Message, refusal.Message);
    }

    [LinuxFact]
    public async Task OtherResizeFailures_AreNotReportedToThePvc()
    {
        await Staged();
        _h.Agent.Server.Faults.FailNextWith(ResizeVolumeRequest.TypeName, ErrorCode.NotReady);

        var status = Failed(await Expand(2 * GiB));

        Assert.Equal(StatusCode.Unavailable, status.Code);
        Assert.Empty(_h.Refusals.Calls);
    }

    [LinuxFact]
    public async Task GuestNeverSeesTheNewSize_IsAborted_AndTheFilesystemIsLeftAlone()
    {
        await Staged();
        _h.Guest.RescanDeviceFixesSize = false;

        var status = Failed(await Expand(2 * GiB));

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.Contains("capacity rescan", status.Message, StringComparison.Ordinal);
        Assert.Empty(_h.Grower.Calls);
    }

    [LinuxFact]
    public async Task AStallPastTheSizeWait_BeforeTheFirstRescan_StillRescans_AndGrows()
    {
        await Staged();
        var clock = ManualTimeProvider.AtDefaultStart();
        var expander = new NodeExpander(
            _h.Agent.Client, new StallsOnFirstSizeRead(_h.Guest, clock, TimeSpan.FromSeconds(90)), _h.Mounter, _h.Grower, _h.Operations,
            StagingHarness.FastExpandTimings, clock, _h.Logger<NodeExpander>());

        var outcome = await expander.ExpandAsync(new ExpandRequest(Id, _staging, "", 2 * GiB, 0, null), CancellationToken.None);

        Assert.Equal(2 * GiB, Assert.IsType<VolumeExpanded>(outcome.Value).CapacityBytes);
        Assert.Single(_h.Guest.Calls, c => c.StartsWith("rescan-device", StringComparison.Ordinal));
        Assert.Single(_h.Grower.Calls);
    }

    [LinuxFact]
    public async Task GrowFails_IsInternal()
    {
        await Staged();
        _h.Grower.Fail = "xfs_growfs exited with 1";

        var status = Failed(await Expand(2 * GiB));

        Assert.Equal(StatusCode.Internal, status.Code);
        Assert.Contains("xfs_growfs exited with 1", status.Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task InACheckpointChain_IsUnavailable_WithoutAResize()
    {
        await Staged();
        _h.Model.Volume(PoolName, "pvc-a")!.InCheckpointChain = true;

        Assert.Equal(StatusCode.Unavailable, Failed(await Expand(2 * GiB)).Code);
        Assert.Equal(0, _h.Requests(ResizeVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task AnotherStorageId_IsFailedPrecondition_FromTheAgent()
    {
        await Staged();
        var otherId = $"{Guid.NewGuid():D}/pvc-a";

        var status = Failed(await Expand(2 * GiB, volumeId: otherId));

        Assert.Equal(StatusCode.FailedPrecondition, status.Code);
        Assert.StartsWith("agent: storageIdMismatch:", status.Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task NotAttachedHere_IsFailedPrecondition()
    {
        _h.AddVolume("pvc-a", GiB);
        _h.Mounter.Add(_staging, new DeviceNumber(8, 99));

        Assert.Equal(StatusCode.FailedPrecondition, Failed(await Expand(2 * GiB)).Code);
    }

    [LinuxFact]
    public async Task MountedFromAnotherDevice_IsAborted()
    {
        await Staged();
        var other = _h.Staging("other");
        _h.Mounter.Add(other, new DeviceNumber(8, 99));

        Assert.Equal(StatusCode.Aborted, Failed(await Expand(2 * GiB, volumePath: other)).Code);
        Assert.Equal(0, _h.Requests(ResizeVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task AgentUnreachable_IsUnavailable()
    {
        await Staged();
        _h.Agent.Server.Faults.FailNextWith(GetVolumeRequest.TypeName, ErrorCode.NotReady);

        Assert.Equal(StatusCode.Unavailable, Failed(await Expand(2 * GiB)).Code);
    }

    [LinuxFact]
    public async Task Validation_InvalidArgumentFirst_ThenNotFound_NeverTheAgent()
    {
        var block = new driver::Csi.V1.VolumeCapability
        {
            Block = new driver::Csi.V1.VolumeCapability.Types.BlockVolume(),
            AccessMode = new driver::Csi.V1.VolumeCapability.Types.AccessMode { Mode = driver::Csi.V1.VolumeCapability.Types.AccessMode.Types.Mode.SingleNodeWriter },
        };

        async Task<StatusCode> Code(ExpandRequest request) => Failed(await _h.Expander.ExpandAsync(request, CancellationToken.None)).Code;

        Assert.Equal(StatusCode.InvalidArgument, await Code(new ExpandRequest("", _staging, "", GiB, 0, null)));
        Assert.Equal(StatusCode.InvalidArgument, await Code(new ExpandRequest(Id, "", "", GiB, 0, null)));
        Assert.Equal(StatusCode.InvalidArgument, await Code(new ExpandRequest("bogus", "", "", GiB, 0, null)));
        Assert.Equal(StatusCode.InvalidArgument, await Code(new ExpandRequest(Id, _staging, "relative", GiB, 0, null)));
        Assert.Equal(StatusCode.InvalidArgument, await Code(new ExpandRequest(Id, _staging, "", GiB, 0, block)));
        Assert.Equal(StatusCode.InvalidArgument, await Code(new ExpandRequest(Id, _staging, "", -1, 0, null)));
        Assert.Equal(StatusCode.NotFound, await Code(new ExpandRequest("bogus", "some/path", "", 0, 0, null)));
        Assert.Equal(StatusCode.NotFound, await Code(new ExpandRequest(Id, "some/path", "", 0, 0, null)));
        Assert.Equal(StatusCode.NotFound, await Code(new ExpandRequest(Id, _h.Folder.File("missing"), "", 0, 0, null)));
        Assert.Equal(StatusCode.NotFound, await Code(new ExpandRequest(Id, _staging, "", GiB, 0, null)));
        Assert.Equal(StatusCode.OutOfRange, await Code(new ExpandRequest(Id, _staging, "", 2 * GiB, GiB, null)));
        Assert.Equal(0, _h.Requests(GetVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task WhileAnotherExpandRuns_ADifferentOne_IsAborted_TheSameOneJoins()
    {
        await Staged();
        _h.Agent.Server.Faults.DelayNextReply(GetVolumeRequest.TypeName, TimeSpan.FromSeconds(10));

        var first = Expand(2 * GiB);
        await AgentHarness.Eventually(() => _h.Agent.Server.HeldReplies > 0, "the getVolume reply to be held");
        var joined = Expand(2 * GiB);

        Assert.Equal(StatusCode.Aborted, Failed(await Expand(3 * GiB)).Code);
        await _h.Agent.Advance(TimeSpan.FromSeconds(10));
        Assert.IsType<VolumeExpanded>((await AgentHarness.Within(first)).Value);
        Assert.IsType<VolumeExpanded>((await AgentHarness.Within(joined)).Value);
        Assert.Equal(1, _h.Requests(ResizeVolumeRequest.TypeName));
    }

    /// <summary>The clock jumps by <paramref name="stall"/> during the first size read, as if the guest stalled there.</summary>
    private sealed class StallsOnFirstSizeRead(FakeGuest inner, ManualTimeProvider clock, TimeSpan stall) : IBlockDeviceLocator
    {
        private int _reads;

        public LocateResult Locate(Guid vmbusId, int lun) => inner.Locate(vmbusId, lun);

        public RescanResult Rescan(Guid vmbusId, int lun) => inner.Rescan(vmbusId, lun);

        public DeviceDeleteResult Delete(BlockDevice device) => inner.Delete(device);

        public DeviceSizeResult ReadSize(BlockDevice device)
        {
            var result = inner.ReadSize(device);
            if (Interlocked.Increment(ref _reads) == 1)
            {
                clock.Advance(stall);
            }

            return result;
        }

        public RescanResult RescanDevice(BlockDevice device) => inner.RescanDevice(device);
    }
}
