using Grpc.Core;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Hosting;
using HyperVolume.Csi.Ocfs2.Agent;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.Tests.O2cb;

/// <summary>Fixes from the third review round.</summary>
public sealed class ReviewRound3Tests : IDisposable
{
    private const long GiB = 1L << 30;
    private readonly FakeAgentModel _model = TestIds.Model();
    private readonly string _pluginDir = Directory.CreateTempSubdirectory("hvo-plugin").FullName;

    public void Dispose() => Directory.Delete(_pluginDir, recursive: true);

    private async Task<(ManagerNode Node, ModelSharedAgent Agent)> NodeWithAForeignClusterAsync()
    {
        var node = new ManagerNode(_model, TestIds.Vm1, "vm-0", "node-0", "10.0.0.1", pluginDir: _pluginDir);
        node.Configfs.AddCluster("legacy", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true)], "R1", active: true);

        // This VM holds the heartbeat volume (from an earlier run), so a wrong leave would detach it.
        var agent = new ModelSharedAgent(_model, TestIds.Vm1);
        await agent.CreateAsync(SharedVolumeRef.Heartbeat, GiB, 1, TestIds.StorageId, default);
        await agent.AttachAsync(SharedVolumeRef.Heartbeat, TestIds.StorageId, default);
        Assert.True(await node.Manager.TakeNodeLockAsync(default));
        return (node, agent);
    }

    private static Task SigtermAsync(ManagerNode node) =>
        new LeaveOnShutdown(node.Manager, node.State, new ClusterLeaver(new FakeScanner(), node.Configfs, node.Host, node.Agent, null, Log.For<ClusterLeaver>()),
            new DetachedOperations(), Log.For<LeaveOnShutdown>()).StoppedAsync(default);

    // 1. Bring-up never read the record (agent down), the kernel runs a foreign cluster: SIGTERM tears nothing down.
    [Fact]
    public async Task Sigterm_AfterABringUpThatNeverReadTheRecord_LeavesAForeignClusterAlone()
    {
        var (node, _) = await NodeWithAForeignClusterAsync();
        node.Agent.Override = request => request.Value is GetSharedClusterRecordRequest ? (AgentResponse?)new ErrorResponse { Code = ErrorCode.NotReady, Message = "busy" } : null;
        Assert.NotNull(await node.BringUpAsync());
        Assert.Null(node.State.KnownClusterName);

        await SigtermAsync(node);

        Assert.Empty(node.Configfs.Removed);
        Assert.Contains("cluster/legacy", node.Configfs.Dirs);
        Assert.NotEmpty(_model.SharedVolume(TestIds.Pool, FakeAgentModel.HeartbeatName)!.AttachedTo);
    }

    // 1. Bring-up read the record but didn't get ready (the foreign cluster can't be adopted): only the record's name counts.
    [Fact]
    public async Task Sigterm_AfterABringUpThatReadTheRecordButFailed_LeavesOnlyTheRecordsCluster()
    {
        var (node, _) = await NodeWithAForeignClusterAsync();
        Assert.NotNull(await node.BringUpAsync());
        Assert.False(node.State.IsReady);
        Assert.Equal("hvocfs2", node.State.KnownClusterName);

        await SigtermAsync(node);

        Assert.Empty(node.Configfs.Removed);                                                   // hvocfs2 isn't there; legacy is foreign
        Assert.NotEmpty(_model.SharedVolume(TestIds.Pool, FakeAgentModel.HeartbeatName)!.AttachedTo); // a region is active
    }

    [Fact]
    public async Task Leave_WithoutAName_RefusesUnlessTheSingleClusterFallbackIsAsked()
    {
        var configfs = new FakeConfigfs();
        configfs.AddCluster("prodocfs", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true)], "R", active: true);
        var leaver = new ClusterLeaver(new FakeScanner(), configfs, new FakeNodeHost("vm-0"), new ModelSharedAgent(_model, TestIds.Vm1), null, Log.For<ClusterLeaver>());

        Assert.IsType<LeaveRefused>((await leaver.LeaveAsync(null, TestIds.StorageId, default, singleClusterFallback: false)).Value);
        Assert.Empty(configfs.Removed);
        Assert.IsType<LeftCluster>((await leaver.LeaveAsync(null, TestIds.StorageId, default, singleClusterFallback: true)).Value); // --mode leave
    }

    // 2. Post-mount size check failing and the unmount failing too → Internal; the fast path checks the size again.
    [Fact]
    public async Task PostMountSizeCheck_WithAFailedUnmount_IsInternal_AndTheFastPathChecksAgain()
    {
        using var node = new NodeHarness(_model, TestIds.Vm1);
        _model.AddSharedVolume(TestIds.Pool, "pvc-1", 4 * GiB).Formatted = true;
        node.Operations.FsSize = 4 * GiB;
        node.Mounter.UnmountFails = true;
        var sizeFails = true;
        node.Agent.Override = request => sizeFails && request.Value is GetSharedVolumeSizeRequest ? (AgentResponse?)new ErrorResponse { Code = ErrorCode.NotReady, Message = "busy" } : null;

        var first = await node.StageAsync("pvc-1");
        Assert.Equal(StatusCode.Internal, first.Code);
        Assert.True(node.Mounter.IsMounted(node.Staging("pvc-1")));

        // The fast path (staging already mounted from the device) repeats the check: still failing → not OK.
        Assert.NotEqual(StatusCode.OK, (await node.StageAsync("pvc-1")).Code);

        // Once the recorded size can be read and fits, the fast path answers OK.
        sizeFails = false;
        Assert.True((await node.StageAsync("pvc-1")).IsOk);
    }

    [Fact]
    public async Task FastPath_ADeviceSmallerThanTheRecordedSize_Unmounts_AndAborts()
    {
        using var node = new NodeHarness(_model, TestIds.Vm1);
        var volume = _model.AddSharedVolume(TestIds.Pool, "pvc-1", 4 * GiB);
        volume.Formatted = true;
        node.Operations.FsSize = 4 * GiB;
        Assert.True((await node.StageAsync("pvc-1")).IsOk);

        // A resize recorded elsewhere; this node's device didn't grow (no rescan effect).
        node.Agent.Override = request => request.Value is GetSharedVolumeSizeRequest ? (AgentResponse?)new SharedVolumeSizeResponse { SizeBytes = 8 * GiB } : null;
        var again = await node.StageAsync("pvc-1");

        Assert.Equal(StatusCode.Aborted, again.Code);
        Assert.Contains(node.Staging("pvc-1"), node.Mounter.Unmounted);
    }
}
