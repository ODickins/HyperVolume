using Grpc.Core;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Ocfs2.Agent;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Csi.Rules;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.Tests.O2cb;

/// <summary>The fixes from the independent review of the OCFS2 driver (one test or more per finding).</summary>
public sealed class ReviewFixesTests
{
    private readonly FakeAgentModel _model = TestIds.Model();
    private readonly FakeLeases _leases = new();

    private ManagerNode Node(int n, Guid vm) => new(_model, vm, $"vm-{n}", $"node-{n}", $"10.0.0.{n + 1}", _leases);

    private static SharedClusterRecord Record(params SharedClusterNode[] nodes) =>
        ClusterRecordRules.NewRecord(O2cbSeed.Default) with { Generation = 4, Nodes = nodes, NextNodeNumber = nodes.Length };

    // Finding 1: configfs write order (port, address, num, local), checked; a failure removes the half-made node dir.
    [LinuxFact]
    public void ApplyAdditions_WritesPortAddressThenNum_TheOrderTheKernelAccepts()
    {
        var node = Node(0, TestIds.Vm1);
        node.Configfs.AddCluster("hvocfs2", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true)], "R", active: true);
        var added = new SharedClusterNode("vm-1", "node-1", TestIds.Vm2, "10.0.0.2", 1);

        Assert.Null(node.Manager.ApplyAdditions(Record(added), [added]));

        Assert.Equal(["cluster/hvocfs2/node/vm-1/ipv4_port", "cluster/hvocfs2/node/vm-1/ipv4_address", "cluster/hvocfs2/node/vm-1/num"],
            node.Configfs.Writes.Where(w => w.Contains("vm-1", StringComparison.Ordinal)));
        Assert.Equal("1", node.Configfs.Values["cluster/hvocfs2/node/vm-1/num"]);
        Assert.False(node.Configfs.Values.ContainsKey("cluster/hvocfs2/node/vm-1/local")); // a peer is never local
    }

    [LinuxFact]
    public void ApplyAdditions_SetsLocal_ForThisNodeOnly()
    {
        var node = Node(0, TestIds.Vm1);
        var me = new SharedClusterNode("vm-0", "node-0", TestIds.Vm1, "10.0.0.1", 0);
        Assert.Null(node.Manager.ApplyAdditions(Record(me), [me], "vm-0"));
        Assert.Equal("cluster/hvocfs2/node/vm-0/local", node.Configfs.Writes.Last());
    }

    [LinuxFact]
    public void FakeConfigfs_RefusesNumBeforeAddressAndPort_AsTheKernelDoes()
    {
        var configfs = new FakeConfigfs();
        configfs.Mkdir("cluster/c/node/x");
        Assert.Equal(22, Assert.IsType<ConfigfsFailed>(configfs.Write("cluster/c/node/x/num", "1").Value).Errno);
    }

    [LinuxFact]
    public void ApplyAdditions_AFailedWrite_RemovesTheHalfMadeNodeDir()
    {
        var node = Node(0, TestIds.Vm1);
        var added = new SharedClusterNode("vm-1", "node-1", TestIds.Vm2, "10.0.0.2", 1);
        node.Configfs.FailWrites.Add("cluster/hvocfs2/node/vm-1/ipv4_address");

        Assert.Contains("can't be added", node.Manager.ApplyAdditions(Record(added), [added]), StringComparison.Ordinal);
        Assert.DoesNotContain("cluster/hvocfs2/node/vm-1", node.Configfs.Dirs);
        Assert.Contains("cluster/hvocfs2/node/vm-1", node.Configfs.Removed);
    }

    // Round 2, item 6: o2nm refuses a second write of port, address or num (EBUSY), as the fake now does.
    [LinuxTheory]
    [InlineData("ipv4_port", "7777")]
    [InlineData("ipv4_address", "10.0.0.9")]
    [InlineData("num", "3")]
    public void FakeConfigfs_RefusesASecondAttributeWrite_AsTheKernelDoes(string attribute, string value)
    {
        var configfs = new FakeConfigfs();
        configfs.Mkdir("cluster/c/node/x");
        Assert.IsType<ConfigfsDone>(configfs.Write("cluster/c/node/x/ipv4_port", "7777").Value);
        Assert.IsType<ConfigfsDone>(configfs.Write("cluster/c/node/x/ipv4_address", "10.0.0.1").Value);
        Assert.IsType<ConfigfsDone>(configfs.Write("cluster/c/node/x/num", "1").Value);
        Assert.Equal(16, Assert.IsType<ConfigfsFailed>(configfs.Write($"cluster/c/node/x/{attribute}", value).Value).Errno);
    }

    [LinuxFact]
    public void ApplyAdditions_AHalfMadeNodeDir_IsRemovedAndMadeAgain()
    {
        var node = Node(0, TestIds.Vm1);
        node.Configfs.AddCluster("hvocfs2", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true)], "R", active: true);
        node.Configfs.Mkdir("cluster/hvocfs2/node/vm-1");
        Assert.IsType<ConfigfsDone>(node.Configfs.Write("cluster/hvocfs2/node/vm-1/ipv4_port", "7777").Value); // left by a crash
        var added = new SharedClusterNode("vm-1", "node-1", TestIds.Vm2, "10.0.0.2", 1);

        Assert.Null(node.Manager.ApplyAdditions(Record(added), [added]));

        Assert.Contains("cluster/hvocfs2/node/vm-1", node.Configfs.Removed);
        Assert.Equal("1", node.Configfs.Values["cluster/hvocfs2/node/vm-1/num"]);
        Assert.Equal("10.0.0.2", node.Configfs.Values["cluster/hvocfs2/node/vm-1/ipv4_address"]);
    }

    [LinuxFact]
    public void ApplyAdditions_AnEmptyNodeDir_IsUsedAsItIs()
    {
        var node = Node(0, TestIds.Vm1);
        node.Configfs.AddCluster("hvocfs2", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true)], "R", active: true);
        node.Configfs.Mkdir("cluster/hvocfs2/node/vm-1");
        var added = new SharedClusterNode("vm-1", "node-1", TestIds.Vm2, "10.0.0.2", 1);

        Assert.Null(node.Manager.ApplyAdditions(Record(added), [added]));
        Assert.DoesNotContain("cluster/hvocfs2/node/vm-1", node.Configfs.Removed);
    }

    [LinuxFact]
    public void ApplyAdditions_AHalfMadeNodeDirThatCantBeRemoved_IsAProblem()
    {
        var node = Node(0, TestIds.Vm1);
        node.Configfs.AddCluster("hvocfs2", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true)], "R", active: true);
        node.Configfs.Mkdir("cluster/hvocfs2/node/vm-1");
        node.Configfs.Write("cluster/hvocfs2/node/vm-1/ipv4_port", "7777");
        node.Configfs.BusyOn.Add("cluster/hvocfs2/node/vm-1");
        var added = new SharedClusterNode("vm-1", "node-1", TestIds.Vm2, "10.0.0.2", 1);

        Assert.Contains("can't be removed first", node.Manager.ApplyAdditions(Record(added), [added]), StringComparison.Ordinal);
    }

    // Finding 5: a half-made node dir (no num) is an addition to finish, not a changed entry.
    [LinuxFact]
    public void Adopt_AHalfMadeNodeDir_IsFinishedAsAnAddition()
    {
        var a = new SharedClusterNode("vm-0", "node-0", TestIds.Vm1, "10.0.0.1", 0);
        var b = new SharedClusterNode("vm-1", "node-1", TestIds.Vm2, "10.0.0.2", 1);
        var record = Record(a, b) with { HeartbeatRegionUuid = "0b9c6c1e-7c2a-4f55-9c1b-2d3e4f5a6b7c" };
        var snapshot = new ConfigfsSnapshot([new ConfigfsCluster("hvocfs2",
            [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true), new ConfigfsNode("vm-1", -1, "", 0, false)],
            [new ConfigfsRegion(AdoptRules.RegionName(record.HeartbeatRegionUuid!), true)], new ConfigfsTimeouts(60000, 2000, 2000, 61))]);

        var adopt = Assert.IsType<AdoptCluster>(AdoptRules.Decide(snapshot, record, new NodeIdentity("vm-0", "node-0", TestIds.Vm1, "10.0.0.1")).Value);
        Assert.Equal([b], adopt.Additions);
    }

    // Finding 2: two nodes registering at almost the same time both pass the barrier (no heartbeat yet); each adds the
    // other after its own start-heartbeat, before reporting ready.
    [LinuxFact]
    public async Task NearSimultaneousJoiners_EachAddTheOther_BeforeReady()
    {
        var first = Node(0, TestIds.Vm1);
        var second = Node(1, TestIds.Vm2);

        // While node 0 is between its registration and its start-heartbeat, node 1 registers (and passes its barrier:
        // node 0 isn't heartbeating yet).
        var secondDone = (Task<string?>?)null;
        first.Host.OnStart += _ => secondDone = second.BringUpAsync();
        Assert.Null(await first.BringUpAsync());
        Assert.Null(await secondDone!);

        Assert.Contains("cluster/hvocfs2/node/vm-1", first.Configfs.Dirs);           // node 0 learned node 1 before ready
        Assert.Equal("1", first.Configfs.Values["cluster/hvocfs2/node/vm-1/num"]);
        Assert.Equal(_model.ClusterRecords[TestIds.Pool].Generation, first.State.AppliedGeneration);
        Assert.Contains("cluster/hvocfs2/node/vm-0", second.Configfs.Dirs);           // node 1 registered after node 0: knows it
    }

    // Finding 11: idle/keepalive written in an order that never violates idle > keepalive.
    [LinuxTheory]
    [InlineData(60000, 2000, 90000, 30000)] // idle grows past the old idle, keepalive past the old idle too: idle first
    [InlineData(60000, 30000, 20000, 10000)] // idle shrinks below the old keepalive: keepalive first
    public void WriteTimeouts_NeverPassThroughAnInvalidPair(int oldIdle, int oldKeepalive, int newIdle, int newKeepalive)
    {
        var node = Node(0, TestIds.Vm1);
        node.Configfs.AddCluster("hvocfs2", [], null, active: false, (oldIdle, oldKeepalive, 2000, 61));
        var record = ClusterRecordRules.NewRecord(O2cbSeed.Default with { IdleTimeoutMs = newIdle, KeepaliveDelayMs = newKeepalive });

        Assert.Null(node.Manager.WriteTimeouts(record));
        Assert.Equal(newIdle.ToString(System.Globalization.CultureInfo.InvariantCulture), node.Configfs.Values["cluster/hvocfs2/idle_timeout_ms"]);
        Assert.Equal(newKeepalive.ToString(System.Globalization.CultureInfo.InvariantCulture), node.Configfs.Values["cluster/hvocfs2/keepalive_delay_ms"]);
    }

    // Finding 3: the leave uses the record's cluster name, not the Helm seed's; every region counts.
    [LinuxFact]
    public async Task Leave_UsesTheRecordsName_WhenTheSeedDiffers()
    {
        var node = Node(0, TestIds.Vm1);
        _model.ClusterRecords[TestIds.Pool] = ClusterRecordRules.NewRecord(O2cbSeed.Default with { ClusterName = "prodocfs" });
        Assert.Null(await node.BringUpAsync()); // Helm seed says hvocfs2; the record says prodocfs
        Assert.Equal("prodocfs", node.State.Record!.ClusterName);

        var leaver = new ClusterLeaver(new FakeScanner(), node.Configfs, node.Host, node.Agent, null, Log.For<ClusterLeaver>());
        Assert.IsType<LeftCluster>((await leaver.LeaveAsync(node.State.Record.ClusterName, TestIds.StorageId, default)).Value);
        Assert.DoesNotContain(node.Configfs.Dirs, d => d.StartsWith("cluster/prodocfs", StringComparison.Ordinal));
        Assert.Empty(_model.SharedVolume(TestIds.Pool, FakeAgentModel.HeartbeatName)!.AttachedTo);
    }

    [LinuxFact]
    public async Task Leave_WithoutAName_TakesTheSingleClusterInConfigfs()
    {
        var configfs = new FakeConfigfs();
        configfs.AddCluster("prodocfs", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true)], "R", active: true);
        var leaver = new ClusterLeaver(new FakeScanner(), configfs, new FakeNodeHost("vm-0"), new ModelSharedAgent(_model, TestIds.Vm1), null, Log.For<ClusterLeaver>());

        Assert.IsType<LeftCluster>((await leaver.LeaveAsync(null, null, default)).Value);
        Assert.Contains("cluster/prodocfs", configfs.Removed);
    }

    [LinuxFact]
    public async Task Leave_NeverDetachesTheHeartbeat_WhileAnyClustersRegionIsActive()
    {
        var agent = new ModelSharedAgent(_model, TestIds.Vm1);
        await agent.CreateAsync(SharedVolumeRef.Heartbeat, 1L << 30, 1, TestIds.StorageId, default);
        await agent.AttachAsync(SharedVolumeRef.Heartbeat, TestIds.StorageId, default);
        var configfs = new FakeConfigfs();
        configfs.AddCluster("ours", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true)], "R1", active: true);
        configfs.AddCluster("legacy", [new ConfigfsNode("x", 0, "10.0.0.9", 7777, true)], "R2", active: true);
        var leaver = new ClusterLeaver(new FakeScanner(), configfs, new FakeNodeHost("vm-0"), agent, null, Log.For<ClusterLeaver>());

        var left = Assert.IsType<LeftCluster>((await leaver.LeaveAsync("ours", TestIds.StorageId, default)).Value);
        Assert.Contains("still active", left.Detail, StringComparison.Ordinal);
        Assert.NotEmpty(_model.SharedVolume(TestIds.Pool, FakeAgentModel.HeartbeatName)!.AttachedTo);
    }

    [LinuxFact]
    public async Task Leave_WithoutAName_AndSeveralClusters_IsRefused()
    {
        var configfs = new FakeConfigfs();
        configfs.AddCluster("a", [], "R1", active: true);
        configfs.AddCluster("b", [], "R2", active: true);
        var leaver = new ClusterLeaver(new FakeScanner(), configfs, new FakeNodeHost("vm-0"), new ModelSharedAgent(_model, TestIds.Vm1), null, Log.For<ClusterLeaver>());
        Assert.IsType<LeaveRefused>((await leaver.LeaveAsync(null, null, default)).Value);
        Assert.Empty(configfs.Removed);
    }

    // Finding 4: uname -n, not Environment.MachineName (which stops at the first dot on Linux).
    [LinuxFact]
    public void Hostname_IsTheFullUtsName()
    {
        var proc = Directory.CreateTempSubdirectory("hvo-proc").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(proc, "sys", "kernel"));
            File.WriteAllText(Path.Combine(proc, "sys", "kernel", "hostname"), "worker-1.example.internal\n");
            Assert.Equal("worker-1.example.internal", HostnameReader.Read(proc));
            Assert.Equal(Environment.MachineName, HostnameReader.Read(Path.Combine(proc, "missing")));
            Assert.Equal(File.ReadAllText("/proc/sys/kernel/hostname").Trim(), HostnameReader.Read());
        }
        finally
        {
            Directory.Delete(proc, recursive: true);
        }
    }

    // Finding 7: a namespace is "seen" only after its mountinfo was read.
    [LinuxFact]
    public void MountScanner_ANamespaceWhoseFirstProcessCantBeRead_IsReadThroughTheNext()
    {
        var proc = Directory.CreateTempSubdirectory("hvo-mountinfo").FullName;
        try
        {
            foreach (var pid in new[] { "10", "11" })
            {
                Directory.CreateDirectory(Path.Combine(proc, pid, "ns"));
                File.CreateSymbolicLink(Path.Combine(proc, pid, "ns", "mnt"), "mnt:[4026532001]");
            }

            Directory.CreateDirectory(Path.Combine(proc, "10", "mountinfo")); // unreadable as a file
            File.WriteAllText(Path.Combine(proc, "11", "mountinfo"), "36 35 8:32 / /data rw - ocfs2 /dev/sdc rw\n");

            var scan = new ProcMountScanner(proc).Scan();
            Assert.Single(scan.Mounts);
            Assert.Equal("/data", scan.Mounts[0].Target);
        }
        finally
        {
            Directory.Delete(proc, recursive: true);
        }
    }

    // Finding 6: renewals stop when FormatAsync throws.
    [LinuxFact]
    public async Task ClaimedFormat_StopsRenewing_WhenFormatThrows()
    {
        var volume = _model.AddSharedVolume(TestIds.Pool, "pvc-1", 2L << 30);
        var agent = new ModelSharedAgent(_model, TestIds.Vm1);
        Assert.True(Ocfs2ErrorMapping.TryGet(await agent.AttachAsync(SharedVolumeRef.Data("pvc-1"), TestIds.StorageId, default), out var attached, out _));
        var format = new ClaimedFormat(agent, new FakeInspector(), new ThrowingOperations(), TimeProvider.System, Log.For<ClaimedFormat>(), TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            format.RunAsync(SharedVolumeRef.Data("pvc-1"), TestIds.StorageId, attached.Claim!, "/dev/sdb", 2L << 30, 8, "hvocfs2", default));
        var renewals = agent.Formats.Count();
        await Task.Delay(150);
        Assert.Equal(renewals, agent.Formats.Count());
        Assert.False(volume.Formatted);
    }

    // Finding 13: NodeUnstage of a volume the agent no longer knows still unmounts its staging path.
    [LinuxFact]
    public async Task Unstage_OfADeletedVolume_StillUnmountsTheStagingPath()
    {
        using var node = new NodeHarness(_model, TestIds.Vm1);
        node.Mounter.Mount(node.Staging("pvc-gone"), new DeviceNumber(8, 16));

        Assert.True((await node.Unstager.UnstageAsync(NodeHarness.IdOf("pvc-gone"), node.Staging("pvc-gone"), default)).IsOk);
        Assert.Contains(node.Staging("pvc-gone"), node.Mounter.Unmounted);
    }

    private sealed class ThrowingOperations : IOcfs2Operations
    {
        public Task<OpResult> FormatAsync(string device, bool heartbeat, int slots, string clusterName, string uuid, string label, CancellationToken cancellationToken) =>
            Task.Delay(100, cancellationToken).ContinueWith<OpResult>(_ => throw new InvalidOperationException("mkfs blew up"), TaskScheduler.Default);

        public Task<OpResult> WipeAsync(string device, CancellationToken cancellationToken) => Task.FromResult<OpResult>(new OpDone());

        public Task<OpResult> MountAsync(string device, string target, IReadOnlyList<string> flags, CancellationToken cancellationToken) => Task.FromResult<OpResult>(new OpDone());

        public Task<OpResult> TunefsGrowAsync(string device, long sizeBytes, CancellationToken cancellationToken) => Task.FromResult<OpResult>(new OpDone());

        public Task<long?> FilesystemSizeAsync(string device, CancellationToken cancellationToken) => Task.FromResult<long?>(null);

        public Task<int?> MaxSlotsAsync(string device, CancellationToken cancellationToken) => Task.FromResult<int?>(null);

        public Task<IReadOnlyList<int>?> SlotmapAsync(string device, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<int>?>(null);

        public Task<HeartbeatSample?> HeartbeatAsync(string device, CancellationToken cancellationToken) => Task.FromResult<HeartbeatSample?>(null);

        public Task<string?> FsUuidAsync(string device, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }
}
