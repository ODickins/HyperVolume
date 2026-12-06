using Csi.V1;
using Grpc.Core;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Ocfs2.Kubernetes;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Csi.Ocfs2.Services;
using HyperVolume.Csi.Ocfs2.Staging;
using HyperVolume.Csi.Rules;
using HyperVolume.Csi.Staging;
using HyperVolume.Protocol;
using CreateVolumeRequest = Csi.V1.CreateVolumeRequest;
using AccessMode = Csi.V1.VolumeCapability.Types.AccessMode.Types.Mode;

namespace HyperVolume.Csi.Ocfs2.Tests.Staging;

public sealed class UnstagePublishStatsTests : IDisposable
{
    private const long GiB = 1024L * 1024 * 1024;
    private readonly FakeAgentModel _model = TestIds.Model();
    private readonly NodeHarness _node;

    public UnstagePublishStatsTests()
    {
        _node = new NodeHarness(_model, TestIds.Vm1);
        var volume = _model.AddSharedVolume(TestIds.Pool, "pvc-1", 4 * GiB);
        volume.Formatted = true;
        _node.Operations.FsSize = 4 * GiB;
    }

    public void Dispose() => _node.Dispose();

    [LinuxFact]
    public async Task Unstage_Unmounts_DeletesTheDevice_AndDetaches()
    {
        Assert.True((await _node.StageAsync("pvc-1")).IsOk);

        var status = await _node.Unstager.UnstageAsync(NodeHarness.IdOf("pvc-1"), _node.Staging("pvc-1"), CancellationToken.None);

        Assert.True(status.IsOk, status.Message);
        Assert.Contains(_node.Staging("pvc-1"), _node.Mounter.Unmounted);
        Assert.Single(_node.Locator.Deleted);
        Assert.Empty(_model.SharedVolume(TestIds.Pool, "pvc-1")!.AttachedTo);
        Assert.Empty(_model.SharedVolume(TestIds.Pool, "pvc-1")!.Holders);
    }

    [LinuxFact]
    public async Task Unstage_BusyDevice_IsAborted_AndNotDetached()
    {
        Assert.True((await _node.StageAsync("pvc-1")).IsOk);
        _node.Inspector.Busy = true;

        var status = await _node.Unstager.UnstageAsync(NodeHarness.IdOf("pvc-1"), _node.Staging("pvc-1"), CancellationToken.None);

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.NotEmpty(_model.SharedVolume(TestIds.Pool, "pvc-1")!.AttachedTo);
    }

    [LinuxFact]
    public async Task Unstage_DeviceNotFound_IsAborted_NeverABlindDetach()
    {
        Assert.True((await _node.StageAsync("pvc-1")).IsOk);
        _node.Locator.Missing = true;

        var status = await _node.Unstager.UnstageAsync(NodeHarness.IdOf("pvc-1"), _node.Staging("pvc-1"), CancellationToken.None);

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.NotEmpty(_model.SharedVolume(TestIds.Pool, "pvc-1")!.AttachedTo);
    }

    [LinuxFact]
    public async Task Unstage_OfADeletedVolume_IsOk() =>
        Assert.True((await _node.Unstager.UnstageAsync(NodeHarness.IdOf("pvc-gone"), _node.Staging("pvc-gone"), CancellationToken.None)).IsOk);

    [LinuxFact]
    public async Task Unstage_NotAttachedHere_JustReleasesTheHolderLease()
    {
        _model.SharedVolume(TestIds.Pool, "pvc-1")!.Holders.Add(TestIds.Vm1);
        Assert.True((await _node.Unstager.UnstageAsync(NodeHarness.IdOf("pvc-1"), _node.Staging("pvc-1"), CancellationToken.None)).IsOk);
        Assert.Empty(_model.SharedVolume(TestIds.Pool, "pvc-1")!.Holders);
    }

    [LinuxFact]
    public async Task Publish_NeedsTheStagingMount_ThenBindMounts()
    {
        var publisher = new Ocfs2Publisher(_node.Mounter, Log.For<Ocfs2Publisher>());
        var target = Path.Combine(_node.Staging("pvc-1") + "-target");
        var request = new Ocfs2PublishRequest(NodeHarness.IdOf("pvc-1"), _node.Staging("pvc-1"), target, NodeHarness.Capability(), false);

        Assert.Equal(StatusCode.FailedPrecondition, (await publisher.PublishAsync(request, CancellationToken.None)).Code);
        Assert.True((await _node.StageAsync("pvc-1")).IsOk);
        Assert.True((await publisher.PublishAsync(request, CancellationToken.None)).IsOk);
        Assert.True(_node.Mounter.IsMounted(target));
        Assert.True((await publisher.PublishAsync(request, CancellationToken.None)).IsOk); // idempotent
        Assert.True((await publisher.UnpublishAsync(request.VolumeId, target, CancellationToken.None)).IsOk);
        Assert.False(_node.Mounter.IsMounted(target));
    }

    [LinuxFact]
    public async Task Publish_ManyTargets_AreAllowed_ForMultiWriter()
    {
        var publisher = new Ocfs2Publisher(_node.Mounter, Log.For<Ocfs2Publisher>());
        Assert.True((await _node.StageAsync("pvc-1")).IsOk);
        foreach (var target in new[] { "/t1", "/t2" }.Select(t => _node.Staging("pvc-1") + t))
        {
            Assert.True((await publisher.PublishAsync(new Ocfs2PublishRequest(NodeHarness.IdOf("pvc-1"), _node.Staging("pvc-1"), target, NodeHarness.Capability(), false), CancellationToken.None)).IsOk);
        }
    }

    [LinuxFact]
    public async Task Stats_OfAnUnknownId_IsNotFound()
    {
        var stats = new Ocfs2Stats(_node.Mounter, new LinuxVolumeHealthProbe());
        var outcome = await stats.GetStatsAsync("5d0c4a5e-0f4b-4c7a-9b1e-2f6a8e3d7c11/pvc-1", "/tmp", CancellationToken.None);
        Assert.Equal(StatusCode.NotFound, Assert.IsType<CsiStatus>(outcome.Value).Code);
    }

    [LinuxFact]
    public async Task Stats_OfAMountedVolume_ReportsUsage()
    {
        var stats = new Ocfs2Stats(_node.Mounter, new LinuxVolumeHealthProbe());
        var path = Directory.CreateTempSubdirectory("ocfs2-stats").FullName;
        try
        {
            _node.Mounter.Mount(path, new DeviceNumber(8, 16));
            var usage = Assert.IsType<FilesystemUsage>((await stats.GetStatsAsync(NodeHarness.IdOf("pvc-1"), path, CancellationToken.None)).Value);
            Assert.True(usage.TotalBytes > 0);
        }
        finally
        {
            Directory.Delete(path);
        }
    }
}

public sealed class ExpandTests : IDisposable
{
    private const long GiB = 1024L * 1024 * 1024;
    private readonly FakeAgentModel _model = TestIds.Model();
    private readonly NodeHarness _node;

    public ExpandTests()
    {
        _node = new NodeHarness(_model, TestIds.Vm1);
        _model.AddSharedVolume(TestIds.Pool, "pvc-1", 4 * GiB).Formatted = true;
        _node.Operations.FsSize = 4 * GiB;
    }

    public void Dispose() => _node.Dispose();

    private async Task<FakeDisk> StageAsync()
    {
        Assert.True((await _node.StageAsync("pvc-1")).IsOk);
        var disk = _node.Locator.ForVolume("pvc-1")!;
        disk.SizeAfterRescan = 6 * GiB;
        return disk;
    }

    private Task<ExpandOutcome> ExpandAsync(long bytes) =>
        _node.Expander.ExpandAsync(new Ocfs2ExpandRequest(NodeHarness.IdOf("pvc-1"), _node.Staging("pvc-1"), _node.Staging("pvc-1"), bytes, 0), CancellationToken.None);

    private void Lease(string node, long size) =>
        _node.Leases.ByNodeName[node] = new PeerLease(node, node == "node-1" ? TestIds.Vm2 : TestIds.Vm1, 1, true, new Dictionary<string, long> { ["pvc-1"] = size }, DateTimeOffset.UtcNow);

    [LinuxFact]
    public async Task Expand_Resizes_Rescans_WaitsForEverySlotmapNode_ThenTunefs()
    {
        await StageAsync();
        _node.Operations.Slotmap = [0];
        Lease("node-0", 6 * GiB);

        var outcome = await ExpandAsync(6 * GiB);

        Assert.Equal(6 * GiB, Assert.IsType<VolumeExpanded>(outcome.Value).CapacityBytes);
        Assert.Equal(6 * GiB, _model.SharedVolume(TestIds.Pool, "pvc-1")!.SizeBytes);
        Assert.Contains(_node.Operations.Calls, c => c.StartsWith("tunefs -S", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task Expand_AStalledPeerInTheSlotmap_IsAborted_WithoutTunefs()
    {
        await StageAsync();
        var record = _node.Record with { Nodes = [.. _node.Record.Nodes, new SharedClusterNode("vm-1", "node-1", TestIds.Vm2, "10.0.0.2", 1)] };
        _node.State.Applied(record);
        _node.Operations.Slotmap = [0, 1];
        Lease("node-0", 6 * GiB);
        Lease("node-1", 4 * GiB); // still sees the old size

        var outcome = await ExpandAsync(6 * GiB);

        var status = Assert.IsType<CsiStatus>(outcome.Value);
        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.Contains("vm-1 (#1)", status.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_node.Operations.Calls, c => c.StartsWith("tunefs", StringComparison.Ordinal));
    }

    // Round 4: tunefs grows to this node's device size; when that is larger than the target, every slotmap node must
    // report the larger size first.
    [LinuxFact]
    public async Task Expand_DeviceHereLargerThanTheTarget_WaitsForTheLargerSize_ThenAborts()
    {
        var disk = await StageAsync();
        disk.SizeAfterRescan = 8 * GiB;                 // a later expand already rescanned here
        _node.Operations.Slotmap = [0];
        Lease("node-0", 6 * GiB);                       // reports the call's target only

        var status = Assert.IsType<CsiStatus>((await ExpandAsync(6 * GiB)).Value);

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.DoesNotContain(_node.Operations.Calls, c => c.StartsWith("tunefs", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task Expand_DeviceHereLargerThanTheTarget_GrowsOnceEverySlotmapNodeReportsIt()
    {
        var disk = await StageAsync();
        disk.SizeAfterRescan = 8 * GiB;
        _node.Operations.Slotmap = [0];
        Lease("node-0", 8 * GiB);

        Assert.IsType<VolumeExpanded>((await ExpandAsync(6 * GiB)).Value);
        Assert.Contains(_node.Operations.Calls, c => c.StartsWith("tunefs -S", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task Expand_AttachedButNotMountedHolders_AreIgnored()
    {
        await StageAsync();
        _model.SharedVolume(TestIds.Pool, "pvc-1")!.Holders.Add(TestIds.Vm3); // holds a lease, not in the slotmap
        _node.Operations.Slotmap = [0];
        Lease("node-0", 6 * GiB);

        Assert.IsType<VolumeExpanded>((await ExpandAsync(6 * GiB)).Value);
    }

    [LinuxFact]
    public async Task Expand_FilesystemAlreadyGrown_IsIdempotent()
    {
        await StageAsync();
        _node.Operations.FsSize = 6 * GiB;

        Assert.IsType<VolumeExpanded>((await ExpandAsync(6 * GiB)).Value);
        Assert.DoesNotContain(_node.Operations.Calls, c => c.StartsWith("tunefs", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task Expand_Past16TiB_IsOutOfRange_BeforeTheAgentIsCalled()
    {
        var outcome = await ExpandAsync((16L * 1024 * GiB) + 1);
        Assert.Equal(StatusCode.OutOfRange, Assert.IsType<CsiStatus>(outcome.Value).Code);
        Assert.Empty(_node.Agent.Sent);
    }

    [LinuxFact]
    public async Task Expand_WhenO2cbIsntReady_IsUnavailable()
    {
        _node.State.SetNotReady("x");
        Assert.Equal(StatusCode.Unavailable, Assert.IsType<CsiStatus>((await ExpandAsync(6 * GiB)).Value).Code);
    }
}

public sealed class NodeInfoAndProvisioningTests
{
    private const long GiB = 1024L * 1024 * 1024;

    private static AgentHandshakeCache Handshake(int? freeSlots = 40)
    {
        var cache = new AgentHandshakeCache();
        cache.Record(new HandshakeResponse
        {
            AgentVersion = "x", HostName = "h", CallerVmId = TestIds.Vm1, InventoryReady = true, AttachedDisks = [],
            StorageId = Guid.Parse(TestIds.StorageId), ScsiFreeSlots = freeSlots, MaxManagedVolumes = 60, ManagedAttachedCount = 0,
        }, DateTimeOffset.UtcNow);
        return cache;
    }

    [LinuxFact]
    public async Task NodeGetInfo_WaitsThenUnavailable_UntilO2cbIsReady()
    {
        var state = new O2cbState();
        var info = new Ocfs2NodeInfo(state, Handshake(), 8, new FakeEvents(), TimeSpan.FromMilliseconds(100));
        var (answer, status) = await info.GetAsync(CancellationToken.None);
        Assert.Null(answer);
        Assert.Equal(StatusCode.Unavailable, status.Code);
    }

    [LinuxFact]
    public async Task NodeGetInfo_AnswersOnceReady_WhileWaiting()
    {
        var state = new O2cbState();
        var info = new Ocfs2NodeInfo(state, Handshake(), 8, new FakeEvents(), TimeSpan.FromSeconds(10));
        var pending = info.GetAsync(CancellationToken.None);
        await Task.Delay(50);
        Assert.False(pending.IsCompleted);
        using var node = new NodeHarness(TestIds.Model(), TestIds.Vm1);
        state.SetReady(node.Record, node.Record.Nodes[0], new NodeIdentity("h", "n", TestIds.Vm1, "10.0.0.1"), TestIds.StorageId, "/dev/sdz");
        var (answer, _) = await pending;
        Assert.Equal((TestIds.Vm1.ToString("D"), TestIds.StorageId, 8L), (answer!.NodeId, answer.StorageId, answer.MaxVolumesPerNode));
    }

    [LinuxFact]
    public async Task NodeGetInfo_ReportsBothTopologyKeys()
    {
        using var node = new NodeHarness(TestIds.Model(), TestIds.Vm1);
        var service = new Ocfs2NodeService(new Ocfs2NodeInfo(node.State, Handshake(), 8, new FakeEvents()), node.Stager, node.Unstager,
            new Ocfs2Publisher(node.Mounter, Log.For<Ocfs2Publisher>()), node.Expander, new Ocfs2Stats(node.Mounter, new LinuxVolumeHealthProbe()));
        var response = await service.NodeGetInfo(new NodeGetInfoRequest(), new TestServerCallContext());
        Assert.Equal(2, response.AccessibleTopology.Segments.Count);
        Assert.Equal(TestIds.StorageId, response.AccessibleTopology.Segments["ocfs2.hypervolume.io/storage"]);
        Assert.Equal("true", response.AccessibleTopology.Segments["ocfs2.hypervolume.io/enabled"]);
    }

    [LinuxFact]
    public async Task NodeGetInfo_NoFreeSlots_ReportsOne_WithAnEvent()
    {
        using var node = new NodeHarness(TestIds.Model(), TestIds.Vm1);
        node.State.SetHeartbeatAttached(false);
        var events = new FakeEvents();
        var (answer, _) = await new Ocfs2NodeInfo(node.State, Handshake(freeSlots: 1), 8, events).GetAsync(CancellationToken.None);
        Assert.Equal(1, answer!.MaxVolumesPerNode);
        Assert.True(events.Has(Ocfs2EventReasons.NoFreeSlots));
    }

    private static (Ocfs2Provisioner Provisioner, FakeAgentModel Model, NodeHarness Node) Provisioner()
    {
        var model = TestIds.Model();
        var node = new NodeHarness(model, TestIds.Vm1);
        return (new Ocfs2Provisioner(node.Agent, Handshake(), node.State, Log.For<Ocfs2Provisioner>()), model, node);
    }

    private static CreateVolumeRequest Create(string name = "pvc-a", long required = 0, AccessMode mode = AccessMode.MultiNodeMultiWriter, int? slots = null)
    {
        var request = new CreateVolumeRequest { Name = name, CapacityRange = new CapacityRange { RequiredBytes = required } };
        request.VolumeCapabilities.Add(Rules.CapabilityRulesTests.Mount(mode));
        if (slots is { } s)
        {
            request.Parameters[Ocfs2Driver.SlotsParameter] = s.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return request;
    }

    [LinuxFact]
    public async Task CreateVolume_MakesASharedVolume_WithTheTwoKeys()
    {
        var (provisioner, model, node) = Provisioner();
        using var _ = node;
        var (response, status) = await provisioner.CreateAsync(Create(required: 2 * GiB, slots: 4), CancellationToken.None);
        Assert.True(status.IsOk, status.Message);
        Assert.Equal($"{TestIds.StorageId}/ocfs2/pvc-a", response!.Volume.VolumeId);
        Assert.Equal(2 * GiB, response.Volume.CapacityBytes);
        Assert.Equal("true", response.Volume.AccessibleTopology.Single().Segments["ocfs2.hypervolume.io/enabled"]);
        Assert.Equal(4, model.SharedVolume(TestIds.Pool, "pvc-a")!.Slots);
    }

    [LinuxFact]
    public async Task CreateVolume_ReadWriteOncePod_IsInvalidArgument()
    {
        var (provisioner, _, node) = Provisioner();
        using var _ = node;
        Assert.Equal(StatusCode.InvalidArgument, (await provisioner.CreateAsync(Create(mode: AccessMode.SingleNodeSingleWriter), CancellationToken.None)).Status.Code);
    }

    [LinuxFact]
    public async Task CreateVolume_SizeLimits()
    {
        var (provisioner, model, node) = Provisioner();
        using var _ = node;
        var (small, _) = await provisioner.CreateAsync(Create("pvc-small", required: 100 * 1024 * 1024), CancellationToken.None);
        Assert.Equal(GiB, small!.Volume.CapacityBytes);
        Assert.Equal(StatusCode.OutOfRange, (await provisioner.CreateAsync(Create("pvc-big", required: (16L * 1024 * GiB) + 1), CancellationToken.None)).Status.Code);
        Assert.Null(model.SharedVolume(TestIds.Pool, "pvc-big"));
    }

    [LinuxFact]
    public async Task CreateVolume_WhenO2cbIsntReady_IsResourceExhausted()
    {
        var (provisioner, _, node) = Provisioner();
        using var _ = node;
        node.State.SetNotReady("barrier");
        Assert.Equal(StatusCode.ResourceExhausted, (await provisioner.CreateAsync(Create(), CancellationToken.None)).Status.Code);
    }

    [LinuxFact]
    public async Task CreateVolume_FeatureDisabled_IsFailedPrecondition()
    {
        var (provisioner, model, node) = Provisioner();
        using var _ = node;
        model.SharedVolumesEnabled = false;
        var (_, status) = await provisioner.CreateAsync(Create(), CancellationToken.None);
        Assert.Equal(StatusCode.FailedPrecondition, status.Code);
        Assert.Contains("sharedVolumesUnavailable", status.Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task CreateVolume_LongNames_AreHashed()
    {
        var (provisioner, _, node) = Provisioner();
        using var _ = node;
        var (response, status) = await provisioner.CreateAsync(Create(new string('a', 100)), CancellationToken.None);
        Assert.True(status.IsOk);
        Assert.Matches("/ocfs2/v-[0-9a-f]{32}$", response!.Volume.VolumeId);
    }

    [LinuxFact]
    public async Task DeleteVolume_InUse_IsFailedPrecondition_ThenDeletes()
    {
        var (provisioner, model, node) = Provisioner();
        using var _ = node;
        model.AddSharedVolume(TestIds.Pool, "pvc-a", GiB).Holders.Add(TestIds.Vm2);
        Assert.Equal(StatusCode.FailedPrecondition, (await provisioner.DeleteAsync(NodeHarness.IdOf("pvc-a"), CancellationToken.None)).Code);
        model.SharedVolume(TestIds.Pool, "pvc-a")!.Holders.Clear();
        Assert.True((await provisioner.DeleteAsync(NodeHarness.IdOf("pvc-a"), CancellationToken.None)).IsOk);
        Assert.True((await provisioner.DeleteAsync(NodeHarness.IdOf("pvc-a"), CancellationToken.None)).IsOk); // idempotent
    }

    [LinuxFact]
    public async Task Validate_ConfirmsOnlyOcfs2MultiWriter()
    {
        var (provisioner, model, node) = Provisioner();
        using var _ = node;
        model.AddSharedVolume(TestIds.Pool, "pvc-a", GiB);
        var ok = new ValidateVolumeCapabilitiesRequest { VolumeId = NodeHarness.IdOf("pvc-a") };
        ok.VolumeCapabilities.Add(Rules.CapabilityRulesTests.Mount(AccessMode.MultiNodeMultiWriter));
        Assert.NotNull((await provisioner.ValidateAsync(ok, CancellationToken.None)).Response!.Confirmed);

        var rwop = new ValidateVolumeCapabilitiesRequest { VolumeId = NodeHarness.IdOf("pvc-a") };
        rwop.VolumeCapabilities.Add(Rules.CapabilityRulesTests.Mount(AccessMode.SingleNodeSingleWriter));
        Assert.Null((await provisioner.ValidateAsync(rwop, CancellationToken.None)).Response!.Confirmed);

        var missing = new ValidateVolumeCapabilitiesRequest { VolumeId = NodeHarness.IdOf("pvc-none") };
        missing.VolumeCapabilities.Add(Rules.CapabilityRulesTests.Mount(AccessMode.MultiNodeMultiWriter));
        Assert.Equal(StatusCode.NotFound, (await provisioner.ValidateAsync(missing, CancellationToken.None)).Status.Code);
    }

    [LinuxFact]
    public void Capabilities_AreTheDesignsSet()
    {
        var plugin = Ocfs2Capabilities.Plugin(Configuration.Ocfs2Mode.Node);
        Assert.Equal(3, plugin.Capabilities.Count);
        var controller = Ocfs2Capabilities.Controller(Configuration.Ocfs2Mode.Node).Capabilities.Select(c => c.Rpc.Type).ToList();
        Assert.Equal([ControllerServiceCapability.Types.RPC.Types.Type.CreateDeleteVolume, ControllerServiceCapability.Types.RPC.Types.Type.SingleNodeMultiWriter], controller);
        Assert.DoesNotContain(ControllerServiceCapability.Types.RPC.Types.Type.ExpandVolume, controller);
        Assert.Empty(Ocfs2Capabilities.Controller(Configuration.Ocfs2Mode.Resizer).Capabilities);
        Assert.Equal([NodeServiceCapability.Types.RPC.Types.Type.ExpandVolume], Ocfs2Capabilities.Node(Configuration.Ocfs2Mode.Resizer).Capabilities.Select(c => c.Rpc.Type));
        Assert.Equal(5, Ocfs2Capabilities.Node(Configuration.Ocfs2Mode.Node).Capabilities.Count);
    }
}
