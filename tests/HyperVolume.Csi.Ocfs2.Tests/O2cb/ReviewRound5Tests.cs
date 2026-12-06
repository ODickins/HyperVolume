using HyperVolume.Csi.Devices;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Csi.Ocfs2.Kubernetes;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.Tests.O2cb;

/// <summary>Fixes from the fifth review round.</summary>
public sealed class ReviewRound5Tests
{
    private const long GiB = 1L << 30;
    private readonly FakeAgentModel _model = TestIds.Model();

    private static readonly SharedClusterNode Me = new("vm-0", "node-0", TestIds.Vm1, "10.0.0.1", 0);

    private static SharedClusterRecord Record(params SharedClusterNode[] nodes) =>
        ClusterRecordRules.NewRecord(O2cbSeed.Default) with
        {
            Generation = 4, Nodes = nodes, NextNodeNumber = nodes.Max(n => n.Number) + 1, HeartbeatRegionUuid = "0b9c6c1e-7c2a-4f55-9c1b-2d3e4f5a6b7c",
        };

    private static ConfigfsSnapshot Live(SharedClusterRecord record, params ConfigfsNode[] peers) => new([new ConfigfsCluster("hvocfs2",
        [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true), .. peers],
        [new ConfigfsRegion(AdoptRules.RegionName(record.HeartbeatRegionUuid!), true)], new ConfigfsTimeouts(60000, 2000, 2000, 61))]);

    // 1. num 0 with address and port set, where the record has another number (re-numbered) or no entry: conflict, never remade.
    [LinuxFact]
    public void Adopt_ARenumberedEntryThatReadsAsNumZero_IsNotAdoptable()
    {
        var renumbered = new SharedClusterNode("vm-1", "node-1", TestIds.Vm2, "10.0.0.2", 3);
        var record = Record(Me, renumbered);
        var decision = AdoptRules.Decide(Live(record, new ConfigfsNode("vm-1", 0, "10.0.0.2", 7777, false)), record, new NodeIdentity("vm-0", "node-0", TestIds.Vm1, "10.0.0.1"));
        Assert.Contains("reads as number 0", Assert.IsType<ClusterNotAdoptable>(decision.Value).Reason, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void Classify_NumZeroWithNoRecordEntry_IsAConflict() =>
        Assert.Equal(NodeDirState.Conflict, ConfigfsNodeRules.Classify(new ConfigfsNode("stranger", 0, "10.0.0.7", 7777, false), null, 7777));

    [LinuxFact]
    public void Classify_EntryNumberZero_WithItsAddress_IsComplete_TheAcceptedLimit() =>
        Assert.Equal(NodeDirState.Complete, ConfigfsNodeRules.Classify(new ConfigfsNode("vm-9", 0, "10.0.0.9", 7777, false), new SharedClusterNode("vm-9", "node-9", TestIds.Vm3, "10.0.0.9", 0), 7777));

    // 2. Lease publication is serialised, and each publication reads the sizes inside the gate.
    [LinuxFact]
    public async Task PublishLease_IsSerialised_WithTheSizesReadInsideIt()
    {
        var leases = new FakeLeases();
        var node = new ManagerNode(_model, TestIds.Vm1, "vm-0", "node-0", "10.0.0.1", leases);
        Assert.Null(await node.BringUpAsync());
        leases.PublishDelay = TimeSpan.FromMilliseconds(30);
        var before = leases.Published.Count;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => node.Manager.PublishLeaseAsync(default))));

        Assert.Equal(1, leases.MaxConcurrentPublishes);
        Assert.Equal(before + 8, leases.Published.Count);
    }

    // 3. tunefs gets the verified target, not "grow to the device".
    [LinuxFact]
    public async Task Grow_PassesTunefsTheVerifiedTarget()
    {
        using var node = new NodeHarness(_model, TestIds.Vm1);
        _model.AddSharedVolume(TestIds.Pool, "pvc-1", 4 * GiB).Formatted = true;
        node.Operations.FsSize = 4 * GiB;
        Assert.True((await node.StageAsync("pvc-1")).IsOk);
        node.Locator.ForVolume("pvc-1")!.SizeAfterRescan = 6 * GiB;
        node.Operations.Slotmap = [0];
        node.Leases.ByNodeName["node-0"] = new PeerLease("node-0", TestIds.Vm1, 1, true, new Dictionary<string, long> { ["pvc-1"] = 6 * GiB }, DateTimeOffset.UtcNow);

        Assert.IsType<HyperVolume.Csi.Staging.VolumeExpanded>((await node.Expander.ExpandAsync(
            new HyperVolume.Csi.Ocfs2.Staging.Ocfs2ExpandRequest(NodeHarness.IdOf("pvc-1"), node.Staging("pvc-1"), node.Staging("pvc-1"), 6 * GiB, 0), default)).Value);
        Assert.Contains(node.Operations.Calls, c => c.StartsWith("tunefs -S ", StringComparison.Ordinal) && c.EndsWith($" {6 * GiB}", StringComparison.Ordinal));
    }

    // 4. A symlinked kubelet dir: the mount table shows publish targets under its real path; still recognised.
    [LinuxFact]
    public async Task FastPath_ShortDevice_PublishedUnderASymlinkedKubeletDir_IsNotUnmounted()
    {
        var real = Directory.CreateTempSubdirectory("hvo-kubelet-real").FullName;
        var link = real + "-link";
        Directory.CreateDirectory(Path.Combine(real, "pods"));
        Directory.CreateSymbolicLink(link, real);
        try
        {
            using var node = new NodeHarness(_model, TestIds.Vm1, kubeletDir: link);
            _model.AddSharedVolume(TestIds.Pool, "pvc-1", 4 * GiB).Formatted = true;
            node.Operations.FsSize = 4 * GiB;
            Assert.True((await node.StageAsync("pvc-1")).IsOk);
            await node.Mounter.BindMountAsync(node.Staging("pvc-1"), Path.Combine(real, "pods", "uid", "volumes", "kubernetes.io~csi", "pvc-1", "mount"), false, default);

            node.Agent.Override = request => request.Value is GetSharedVolumeSizeRequest ? (AgentResponse?)new SharedVolumeSizeResponse { SizeBytes = 8 * GiB } : null;
            var again = await node.StageAsync("pvc-1");

            Assert.Equal(Grpc.Core.StatusCode.Aborted, again.Code);
            Assert.Contains("published to", again.Message, StringComparison.Ordinal);
            Assert.True(node.Mounter.IsMounted(node.Staging("pvc-1")));
        }
        finally
        {
            Directory.Delete(link);
            Directory.Delete(real, recursive: true);
        }
    }
}
