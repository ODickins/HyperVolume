using System.Diagnostics;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.Tests.O2cb;

/// <summary>Fixes from the fourth review round.</summary>
public sealed class ReviewRound4Tests
{
    private readonly FakeAgentModel _model = TestIds.Model();

    private static SharedClusterRecord Record(params SharedClusterNode[] nodes) =>
        ClusterRecordRules.NewRecord(O2cbSeed.Default) with { Generation = 4, Nodes = nodes, NextNodeNumber = nodes.Length == 0 ? 0 : nodes.Max(n => n.Number) + 1 };

    private static readonly SharedClusterNode Peer = new("vm-1", "node-1", TestIds.Vm2, "10.0.0.2", 1);

    // 3. Half-made detection from the kernel's zeroed defaults; unreadable = can't tell.
    [LinuxTheory]
    [InlineData(0, "0.0.0.0", 0, false, false, NodeDirState.HalfMade)]   // a fresh mkdir as the kernel shows it
    [InlineData(0, "10.0.0.2", 0, false, false, NodeDirState.HalfMade)]  // address set, port not
    [InlineData(0, "0.0.0.0", 7777, false, false, NodeDirState.HalfMade)] // port set, address not
    [InlineData(0, "10.0.0.2", 7777, false, false, NodeDirState.Conflict)] // port and address, num 0, entry #1: can't tell (round 5)
    [InlineData(0, "10.0.0.9", 7777, false, false, NodeDirState.Conflict)] // likewise with another address
    [InlineData(1, "10.0.0.2", 7777, false, false, NodeDirState.Complete)]
    [InlineData(0, "10.0.0.2", 7777, true, false, NodeDirState.Complete)]  // the local node: never guessed half-made
    [InlineData(1, "10.0.0.2", 7777, false, true, NodeDirState.Unreadable)]
    public void Classify_UsesTheKernelsDefaults_AndUnreadableIsCantTell(int num, string ip, int port, bool local, bool unreadable, NodeDirState expected) =>
        Assert.Equal(expected, ConfigfsNodeRules.Classify(new ConfigfsNode("vm-1", num, ip, port, local, unreadable), Peer, 7777));

    [LinuxFact]
    public void Classify_NumZero_ForAnEntryNumberedZero_IsComplete() =>
        Assert.Equal(NodeDirState.Complete, ConfigfsNodeRules.Classify(new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, false), new SharedClusterNode("vm-0", "node-0", TestIds.Vm1, "10.0.0.1", 0), 7777));

    [LinuxFact]
    public void FakeConfigfs_AFreshNodeDir_ReadsTheKernelsZeroedDefaults()
    {
        var configfs = new FakeConfigfs();
        configfs.AddCluster("c", [], "R", active: true);
        configfs.Mkdir("cluster/c/node/x");
        var node = Assert.Single(configfs.Read().Clusters.Single().Nodes);
        Assert.Equal((0, "0.0.0.0", 0, false), (node.Number, node.Ip, node.Port, node.Unreadable));
    }

    [LinuxFact]
    public void ApplyAdditions_PortAndAddressWrittenButNotNum_IsAConflict_NotReady_NeverRemade()
    {
        var node = new ManagerNode(_model, TestIds.Vm1, "vm-0", "node-0", "10.0.0.1");
        node.Configfs.AddCluster("hvocfs2", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true)], "R", active: true);
        node.Configfs.Mkdir("cluster/hvocfs2/node/vm-1");
        node.Configfs.Write("cluster/hvocfs2/node/vm-1/ipv4_port", "7777");
        node.Configfs.Write("cluster/hvocfs2/node/vm-1/ipv4_address", "10.0.0.2"); // crashed before num

        // num reads 0: an addition that never got its num, or a live node 0 under that name. Never remade (round 5).
        Assert.Equal([Peer], node.Manager.MissingFromConfigfs(Record(Peer)));
        Assert.Contains("never changed online", node.Manager.ApplyAdditions(Record(Peer), [Peer]), StringComparison.Ordinal);
        Assert.Empty(node.Configfs.Removed);
        Assert.False(node.Configfs.Values.ContainsKey("cluster/hvocfs2/node/vm-1/num"));
        Assert.True(node.Events.Has(Ocfs2.Kubernetes.Ocfs2EventReasons.NotReady));
    }

    [LinuxFact]
    public void ApplyAdditions_AnUnreadableNodeDir_IsNotReady_AndNeverRemoved()
    {
        var node = new ManagerNode(_model, TestIds.Vm1, "vm-0", "node-0", "10.0.0.1");
        node.Configfs.AddCluster("hvocfs2", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true), new ConfigfsNode("vm-1", 1, "10.0.0.2", 7777, false)], "R", active: true);
        node.Configfs.UnreadableNodes.Add("cluster/hvocfs2/node/vm-1");

        Assert.Equal([Peer], node.Manager.MissingFromConfigfs(Record(Peer)));
        Assert.Contains("can't be read", node.Manager.ApplyAdditions(Record(Peer), [Peer]), StringComparison.Ordinal);
        Assert.Empty(node.Configfs.Removed);
        Assert.DoesNotContain(node.Configfs.Writes, w => w.Contains("vm-1", StringComparison.Ordinal));
    }

    [LinuxFact]
    public void Adopt_AnUnreadableNodeDir_IsNotAdoptable()
    {
        var me = new SharedClusterNode("vm-0", "node-0", TestIds.Vm1, "10.0.0.1", 0);
        var record = Record(me, Peer) with { HeartbeatRegionUuid = "0b9c6c1e-7c2a-4f55-9c1b-2d3e4f5a6b7c" };
        var snapshot = new ConfigfsSnapshot([new ConfigfsCluster("hvocfs2",
            [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true), new ConfigfsNode("vm-1", -1, "", 0, false, Unreadable: true)],
            [new ConfigfsRegion(AdoptRules.RegionName(record.HeartbeatRegionUuid!), true)], new ConfigfsTimeouts(60000, 2000, 2000, 61))]);

        var refused = Assert.IsType<ClusterNotAdoptable>(AdoptRules.Decide(snapshot, record, new NodeIdentity("vm-0", "node-0", TestIds.Vm1, "10.0.0.1")).Value);
        Assert.Contains("can't be read", refused.Reason, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void Adopt_AKernelDefaultsHalfMadeDir_IsFinishedAsAnAddition()
    {
        var me = new SharedClusterNode("vm-0", "node-0", TestIds.Vm1, "10.0.0.1", 0);
        var record = Record(me, Peer) with { HeartbeatRegionUuid = "0b9c6c1e-7c2a-4f55-9c1b-2d3e4f5a6b7c" };
        var snapshot = new ConfigfsSnapshot([new ConfigfsCluster("hvocfs2",
            [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true), new ConfigfsNode("vm-1", 0, "0.0.0.0", 7777, false)],
            [new ConfigfsRegion(AdoptRules.RegionName(record.HeartbeatRegionUuid!), true)], new ConfigfsTimeouts(60000, 2000, 2000, 61))]);

        var adopt = Assert.IsType<AdoptCluster>(AdoptRules.Decide(snapshot, record, new NodeIdentity("vm-0", "node-0", TestIds.Vm1, "10.0.0.1")).Value);
        Assert.Equal([Peer], adopt.Additions);
    }

    // 6. A steady-state addition that fails makes the node not ready (with the event), as the docs say.
    [LinuxFact]
    public async Task Steady_AFailedAddition_IsNotReady_WithAnEvent()
    {
        var leases = new FakeLeases();
        var first = new ManagerNode(_model, TestIds.Vm1, "vm-0", "node-0", "10.0.0.1", leases);
        Assert.Null(await first.BringUpAsync());
        var second = new ManagerNode(_model, TestIds.Vm2, "vm-1", "node-1", "10.0.0.2", leases);
        await second.BringUpAsync(); // registers (waits at the barrier for node 0)
        Assert.Contains(_model.ClusterRecords[TestIds.Pool].Nodes, n => n.Hostname == "vm-1");

        first.Configfs.FailWrites.Add("cluster/hvocfs2/node/vm-1/ipv4_address");
        await first.Manager.SteadyAsync(default);

        Assert.False(first.State.IsReady);
        Assert.Contains("can't be added", first.State.Reason, StringComparison.Ordinal);
        Assert.True(first.Events.Has(Ocfs2.Kubernetes.Ocfs2EventReasons.NotReady));
    }

    // The agent answers detachSharedVolume with notReady while it may not release holder leases (disk removed, lease kept).
    [LinuxFact]
    public async Task Unstage_DetachNotReady_IsRetryable_AndARetryWithNothingAttachedSucceeds()
    {
        using var node = new NodeHarness(_model, TestIds.Vm1);
        _model.AddSharedVolume(TestIds.Pool, "pvc-1", 4L << 30).Formatted = true;
        node.Operations.FsSize = 4L << 30;
        Assert.True((await node.StageAsync("pvc-1")).IsOk);
        _model.HolderReleaseBlocked = true;

        var first = await node.Unstager.UnstageAsync(NodeHarness.IdOf("pvc-1"), node.Staging("pvc-1"), default);

        Assert.Contains(first.Code, new[] { Grpc.Core.StatusCode.Unavailable, Grpc.Core.StatusCode.Aborted });
        var volume = _model.SharedVolume(TestIds.Pool, "pvc-1")!;
        Assert.Empty(volume.AttachedTo);              // the disk is gone
        Assert.Contains(TestIds.Vm1, volume.Holders); // the lease stays

        _model.HolderReleaseBlocked = false;          // the agent's window ended
        var retry = await node.Unstager.UnstageAsync(NodeHarness.IdOf("pvc-1"), node.Staging("pvc-1"), default);
        Assert.True(retry.IsOk, retry.Message);
        Assert.Empty(volume.Holders);
    }

    [LinuxFact]
    public async Task Leave_HeartbeatDetachNotReady_LeavesTheRest_AndReportsIt()
    {
        var agent = new ModelSharedAgent(_model, TestIds.Vm1);
        await agent.CreateAsync(Agent.SharedVolumeRef.Heartbeat, 1L << 30, 1, TestIds.StorageId, default);
        await agent.AttachAsync(Agent.SharedVolumeRef.Heartbeat, TestIds.StorageId, default);
        var configfs = new FakeConfigfs();
        configfs.AddCluster("hvocfs2", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true)], "R1", active: true);
        var host = new FakeNodeHost("vm-0");
        var events = new FakeEvents();
        _model.HolderReleaseBlocked = true;
        var leaver = new ClusterLeaver(new FakeScanner(), configfs, host, agent, events, Log.For<ClusterLeaver>());

        var left = Assert.IsType<LeftCluster>((await leaver.LeaveAsync("hvocfs2", TestIds.StorageId, default)).Value);

        Assert.Contains("notReady", left.Detail, StringComparison.Ordinal);
        Assert.Contains("harmlessly", left.Detail, StringComparison.Ordinal);
        Assert.Contains("cluster/hvocfs2", configfs.Removed);   // the rest of the leave happened
        Assert.Contains("remove unit", host.Calls);
        Assert.True(events.Has(Ocfs2.Kubernetes.Ocfs2EventReasons.Leave));
    }

    // 4. The script unmounts pod bind mounts before the staging mount, and has its own deadline.
    private static (int Exit, string Dir) RunScript(string mountsListing, Func<string, string> adjust)
    {
        var dir = Directory.CreateTempSubdirectory("ocfs2-leave-r4").FullName;
        File.WriteAllText(Path.Combine(dir, "mounts"), mountsListing);
        // findmnt prints the listing minus what umount removed.
        File.WriteAllText(Path.Combine(dir, "findmnt"), $"#!/bin/sh\ntouch '{dir}/umounted'\ngrep -vxFf '{dir}/umounted' '{dir}/mounts'\nexit 0\n");
        File.WriteAllText(Path.Combine(dir, "umount"), $"#!/bin/sh\necho \"$1\" >> '{dir}/umounted'\n");
        File.WriteAllText(Path.Combine(dir, "sleep"), "#!/bin/sh\nexit 0\n");
        File.WriteAllText(Path.Combine(dir, "kill"), "#!/bin/sh\nexit 0\n");
        foreach (var tool in new[] { "findmnt", "umount", "sleep", "kill" })
        {
            File.SetUnixFileMode(Path.Combine(dir, tool), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var script = adjust(LeaveScript.Script("hvocfs2").Replace("PATH=/usr/sbin:/usr/bin:/sbin:/bin", $"PATH={dir}:/usr/sbin:/usr/bin:/sbin:/bin", StringComparison.Ordinal)
            .Replace("kill \"-$1\"", $"{dir}/kill \"-$1\"", StringComparison.Ordinal)
            .Replace("/sys/kernel/config/cluster/", $"{dir}/nocluster/", StringComparison.Ordinal));
        var path = Path.Combine(dir, "leave.sh");
        File.WriteAllText(path, script);
        using var sh = Process.Start(new ProcessStartInfo("/bin/sh", [path]) { RedirectStandardError = true, RedirectStandardOutput = true })!;
        Assert.True(sh.WaitForExit(90_000));
        return (sh.ExitCode, dir);
    }

    [LinuxFact]
    public void Script_UnmountsPodBindMountsBeforeTheStagingMount()
    {
        var (exit, dir) = RunScript("/var/lib/kubelet/plugins/x/staging/pvc-1\n/var/lib/kubelet/pods/uid/volumes/kubernetes.io~csi/pvc-1/mount\n", s => s);
        try
        {
            Assert.Equal(0, exit);
            var order = File.ReadAllLines(Path.Combine(dir, "umounted")).Where(l => l.Length > 0).ToList();
            Assert.Equal(["/var/lib/kubelet/pods/uid/volumes/kubernetes.io~csi/pvc-1/mount", "/var/lib/kubelet/plugins/x/staging/pvc-1"], order.Distinct().ToList());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [LinuxFact]
    public void Script_PastItsDeadline_StartsNoUmount_AndKeepsTheHeartbeat()
    {
        Assert.Contains($"deadline=$(( $(date +%s) + {LeaveScript.DeadlineSec} ))", LeaveScript.Script("hvocfs2"), StringComparison.Ordinal);
        var (exit, dir) = RunScript("/mnt/ocfs2-a\n", s => s.Replace($"+ {LeaveScript.DeadlineSec} ))", "- 1 ))", StringComparison.Ordinal));
        try
        {
            Assert.Equal(1, exit); // still mounted: no rmdir of the regions
            Assert.DoesNotContain("/mnt/ocfs2-a", File.ReadAllLines(Path.Combine(dir, "umounted")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
