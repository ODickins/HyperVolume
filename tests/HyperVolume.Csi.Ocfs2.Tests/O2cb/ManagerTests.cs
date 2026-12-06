using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Csi.Ocfs2.Hosting;
using HyperVolume.Csi.Ocfs2.Kubernetes;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.Tests.O2cb;

/// <summary>One node's o2cb manager over fakes and the shared fake agent model.</summary>
public sealed class ManagerNode
{
    public ManagerNode(FakeAgentModel model, Guid vmId, string hostname, string nodeName, string ip, FakeLeases? leases = null, O2cbSeed? seed = null, string? pluginDir = null)
    {
        Agent = new ModelSharedAgent(model, vmId);
        Locator = new FakeLocator(model, vmId);
        Mounter = new FakeMounter();
        Operations = new FakeOperations(Mounter, Locator);
        Host = new FakeNodeHost(hostname, ip);
        Leases = leases ?? new FakeLeases();
        Handshakes = new AgentHandshakeCache();
        Handshakes.Record(new HandshakeResponse
        {
            AgentVersion = "x", HostName = "hv", CallerVmId = vmId, InventoryReady = true, AttachedDisks = [], StorageId = Guid.Parse(TestIds.StorageId),
            ScsiFreeSlots = 40,
        }, DateTimeOffset.UtcNow);
        var options = new Ocfs2Options { Mode = Ocfs2Mode.Node, NodeName = nodeName, HostIp = ip, Seed = seed ?? O2cbSeed.Default, KeyFile = "/k" };
        if (pluginDir is not null)
        {
            options = options with { PluginDir = pluginDir };
        }

        var timings = new O2cbTimings(TimeSpan.FromMilliseconds(10), TimeSpan.FromSeconds(10), TimeSpan.Zero, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60),
            TimeSpan.FromSeconds(1), new DeviceWaitOptions(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10)));
        var format = new ClaimedFormat(Agent, Inspector, Operations, TimeProvider.System, Log.For<ClaimedFormat>());
        // The fake kernel: register-cluster creates the cluster from the record (heartbeat not started); start-heartbeat starts it.
        Host.OnRegister = name =>
        {
            var record = model.ClusterRecords[TestIds.Pool];
            Configfs.AddCluster(name,
                record.Nodes.Select(n => new ConfigfsNode(n.Hostname, n.Number, n.Ip, record.Port, n.Hostname == hostname)),
                record.HeartbeatRegionUuid is { } uuid ? AdoptRules.RegionName(uuid) : null, active: false);
        };
        Host.OnStart = name =>
        {
            foreach (var region in Configfs.Dirs.Where(d => d.StartsWith($"cluster/{name}/heartbeat/", StringComparison.Ordinal)).ToList())
            {
                Configfs.Values[region + "/pid"] = "4242";
            }
        };
        Manager = new O2cbManager(options, Handshakes, Agent, Configfs, Host, Operations, format, Locator, Leases, Events, State, new Ocfs2Metrics(), timings,
            TimeProvider.System, Log.For<O2cbManager>());
    }

    public ModelSharedAgent Agent { get; }

    public FakeLocator Locator { get; }

    public FakeMounter Mounter { get; }

    public FakeOperations Operations { get; }

    public FakeInspector Inspector { get; } = new();

    public FakeConfigfs Configfs { get; } = new();

    public FakeNodeHost Host { get; }

    public FakeLeases Leases { get; }

    public FakeEvents Events { get; } = new();

    public O2cbState State { get; } = new();

    public AgentHandshakeCache Handshakes { get; }

    public O2cbManager Manager { get; }

    public Task<string?> BringUpAsync() => Manager.TryBringUpAsync(CancellationToken.None);
}

public sealed class ManagerTests
{
    private readonly FakeAgentModel _model = TestIds.Model();
    private readonly FakeLeases _leases = new();

    private ManagerNode Node(int n, Guid vm, O2cbSeed? seed = null) => new(_model, vm, $"vm-{n}", $"node-{n}", $"10.0.0.{n + 1}", _leases, seed);

    private SharedClusterRecord Record => _model.ClusterRecords[TestIds.Pool];

    [LinuxFact]
    public async Task FirstNode_CreatesTheRecord_Registers_FormatsTheHeartbeat_AndStarts()
    {
        var node = Node(0, TestIds.Vm1);

        var reason = await node.BringUpAsync();

        Assert.Null(reason);
        Assert.True(node.State.IsReady && node.State.EverReady);
        Assert.Equal(0, node.State.Me!.Number);
        Assert.Equal(1, Record.NextNodeNumber);
        var heartbeat = _model.SharedVolume(TestIds.Pool, FakeAgentModel.HeartbeatName)!;
        Assert.True(heartbeat.Formatted);
        Assert.Equal(heartbeat.FsUuid, Record.HeartbeatRegionUuid);
        Assert.Contains(node.Operations.Calls, c => c.StartsWith("mkfs", StringComparison.Ordinal) && c.Contains(" hb ", StringComparison.Ordinal));
        Assert.Equal(["modules", "filesystems", "register-cluster hvocfs2", "install unit", "start-heartbeat hvocfs2"], node.Host.Calls);
        Assert.Contains("heartbeat:\n\tcluster = hvocfs2\n\tregion = ", node.Host.ClusterConf, StringComparison.Ordinal);
        Assert.Equal("61", node.Configfs.Values["cluster/hvocfs2/heartbeat/dead_threshold"]);
        Assert.Equal("60000", node.Configfs.Values["cluster/hvocfs2/idle_timeout_ms"]);
        Assert.Equal("reset", node.Configfs.Values["cluster/hvocfs2/fence_method"]);
        Assert.True(_leases.ByNodeName["node-0"].Ready);
        Assert.True(node.Events.Has(Ocfs2EventReasons.Ready));
    }

    [LinuxFact]
    public async Task SecondNode_GetsTheNextNumber_AndPassesTheBarrier_OnceThePeerAppliedIt()
    {
        var first = Node(0, TestIds.Vm1);
        Assert.Null(await first.BringUpAsync());
        var second = Node(1, TestIds.Vm2);
        second.Operations.Heartbeats.Enqueue(new HeartbeatSample(new Dictionary<int, ulong> { [0] = 10 }));
        second.Operations.Heartbeats.Enqueue(new HeartbeatSample(new Dictionary<int, ulong> { [0] = 11 }));

        var waiting = await second.BringUpAsync();

        Assert.Contains("join barrier", waiting, StringComparison.Ordinal);
        Assert.Equal(1, Record.Nodes.Single(n => n.VmId == TestIds.Vm2).Number);
        Assert.DoesNotContain("start-heartbeat hvocfs2", second.Host.Calls);

        await first.Manager.SteadyAsync(CancellationToken.None); // the live node applies the addition and publishes it
        Assert.Contains("cluster/hvocfs2/node/vm-1", first.Configfs.Dirs);
        Assert.Equal("1", first.Configfs.Values["cluster/hvocfs2/node/vm-1/num"]);
        second.Operations.Heartbeats.Enqueue(new HeartbeatSample(new Dictionary<int, ulong> { [0] = 12 }));
        second.Operations.Heartbeats.Enqueue(new HeartbeatSample(new Dictionary<int, ulong> { [0] = 13 }));

        Assert.Null(await second.BringUpAsync());
        Assert.Contains("start-heartbeat hvocfs2", second.Host.Calls);
        Assert.Equal(1, second.State.Me!.Number);
    }

    [LinuxFact]
    public async Task FailingPreflight_NeverTakesANodeNumber()
    {
        _model.SharedSettings(TestIds.Vm1).CriticalErrorAction = VmCriticalErrorAction.Pause;
        var node = Node(0, TestIds.Vm1);

        var reason = await node.BringUpAsync();

        Assert.Contains("pre-flight", reason, StringComparison.Ordinal);
        Assert.Empty(_model.ClusterRecords);
        Assert.True(node.Events.Has(Ocfs2EventReasons.Preflight));
        Assert.False(node.State.IsReady);
    }

    [LinuxFact]
    public async Task MissingKernelModule_IsNotReady_NamingThePackage()
    {
        var node = Node(0, TestIds.Vm1);
        node.Host.ModulesFail = "this kernel flavour has no ocfs2 module (…); some flavours need linux-modules-extra";
        Assert.Contains("linux-modules-extra", await node.BringUpAsync(), StringComparison.Ordinal);
        Assert.Empty(_model.ClusterRecords);
    }

    [LinuxFact]
    public async Task IpChange_OfARegisteredNode_IsRefused()
    {
        Assert.Null(await Node(0, TestIds.Vm1).BringUpAsync());
        var moved = new ManagerNode(_model, TestIds.Vm1, "vm-0", "node-0", "10.0.0.99", _leases);

        Assert.Contains("offline reset", await moved.BringUpAsync(), StringComparison.Ordinal);
        Assert.True(moved.Events.Has(Ocfs2EventReasons.Registration));
    }

    [LinuxFact]
    public async Task Rebind_WithoutTheAdminsApproval_IsRefused_WithTheCommand()
    {
        Assert.Null(await Node(0, TestIds.Vm1).BringUpAsync());
        _model.SharedVolume(TestIds.Pool, FakeAgentModel.HeartbeatName)!.Holders.Remove(TestIds.Vm1);
        var rebuilt = new ManagerNode(_model, TestIds.Vm3, "vm-0", "node-0", "10.0.0.1", _leases);

        var reason = await rebuilt.BringUpAsync();

        Assert.Contains("HyperVolume.Agent.exe shared ocfs2-rebind --hostname vm-0 --confirm", reason, StringComparison.Ordinal);
        Assert.Equal(TestIds.Vm1, Record.Nodes.Single().VmId);
    }

    [LinuxFact]
    public async Task Rebind_WithApproval_AndAnIdleSlot_RebindsTheEntry()
    {
        Assert.Null(await Node(0, TestIds.Vm1).BringUpAsync());
        _model.SharedVolume(TestIds.Pool, FakeAgentModel.HeartbeatName)!.Holders.Remove(TestIds.Vm1);
        _model.ClusterRecords[TestIds.Pool] = Record with { RebindApproved = new SharedRebindApproval("vm-0", DateTimeOffset.UtcNow.AddHours(1)) };
        var rebuilt = new ManagerNode(_model, TestIds.Vm3, "vm-0", "node-0", "10.0.0.1", _leases);

        Assert.Null(await rebuilt.BringUpAsync());
        Assert.Equal((TestIds.Vm3, 0), (Record.Nodes.Single().VmId, Record.Nodes.Single().Number));
    }

    [LinuxFact]
    public async Task Rebind_WhileTheSlotStillHeartbeats_IsRefused()
    {
        Assert.Null(await Node(0, TestIds.Vm1).BringUpAsync());
        _model.ClusterRecords[TestIds.Pool] = Record with { RebindApproved = new SharedRebindApproval("vm-0", DateTimeOffset.UtcNow.AddHours(1)) };
        var clone = new ManagerNode(_model, TestIds.Vm3, "vm-0", "node-0", "10.0.0.1", _leases);
        clone.Operations.Heartbeats.Enqueue(new HeartbeatSample(new Dictionary<int, ulong> { [0] = 1 }));
        clone.Operations.Heartbeats.Enqueue(new HeartbeatSample(new Dictionary<int, ulong> { [0] = 2 }));

        Assert.Contains("still heartbeating", await clone.BringUpAsync(), StringComparison.Ordinal);
        Assert.Equal(TestIds.Vm1, Record.Nodes.Single().VmId);
    }

    [LinuxFact]
    public async Task LiveKernelCluster_IsAdopted_WithAdditions_WithoutRestartingTheHeartbeat()
    {
        var first = Node(0, TestIds.Vm1);
        Assert.Null(await first.BringUpAsync());
        var second = Node(1, TestIds.Vm2);

        // Node 0 is ready with a fresh Lease on the generation before node 1's registration: node 1 waits until it applies it.
        Assert.Contains("join barrier", await second.BringUpAsync(), StringComparison.Ordinal);
        await first.Manager.SteadyAsync(default);
        Assert.Null(await second.BringUpAsync());

        // A driver restart on node 0 while node 1 registered: configfs still has the old cluster (node 0 only).
        var restarted = Node(0, TestIds.Vm1);
        restarted.Configfs.AddCluster("hvocfs2", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true)], AdoptRules.RegionName(Record.HeartbeatRegionUuid!), active: true,
            (60000, 2000, 2000, 61));

        Assert.Null(await restarted.BringUpAsync());
        Assert.Contains("cluster/hvocfs2/node/vm-1", restarted.Configfs.Dirs);
        Assert.Equal("10.0.0.2", restarted.Configfs.Values["cluster/hvocfs2/node/vm-1/ipv4_address"]);
        Assert.DoesNotContain(restarted.Host.Calls, c => c.StartsWith("start-heartbeat", StringComparison.Ordinal) || c.StartsWith("register-cluster", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task StaleKernelCluster_IsTornDown_AndRebuilt()
    {
        var node = Node(0, TestIds.Vm1);
        node.Configfs.AddCluster("hvocfs2", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true)], "ABC", active: false);

        Assert.Null(await node.BringUpAsync());
        Assert.Equal(["cluster/hvocfs2/heartbeat/ABC", "cluster/hvocfs2/node/vm-0", "cluster/hvocfs2"], node.Configfs.Removed);
        Assert.Contains("start-heartbeat hvocfs2", node.Host.Calls);
    }

    [LinuxFact]
    public async Task AnotherCluster_InTheKernel_IsNeverTouched()
    {
        var node = Node(0, TestIds.Vm1);
        node.Configfs.AddCluster("legacy", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true)], "ABC", active: true);

        Assert.Contains("never torn down", await node.BringUpAsync(), StringComparison.Ordinal);
        Assert.Empty(node.Configfs.Removed);
    }

    [LinuxFact]
    public async Task Timeouts_ComeFromTheRecord_NotHelm()
    {
        var seeded = ClusterRecordRules.NewRecord(O2cbSeed.Default with { DeadThreshold = 91, IdleTimeoutMs = 90000 });
        _model.ClusterRecords[TestIds.Pool] = seeded;
        var node = Node(0, TestIds.Vm1); // Helm says 61 / 60000

        Assert.Null(await node.BringUpAsync());
        Assert.Equal("91", node.Configfs.Values["cluster/hvocfs2/heartbeat/dead_threshold"]);
        Assert.Equal("90000", node.Configfs.Values["cluster/hvocfs2/idle_timeout_ms"]);
        Assert.True(node.Events.Has(Ocfs2EventReasons.RecordSeed));
    }

    [LinuxFact]
    public async Task OwnSlotAdvancing_Waits_ThenRefuses()
    {
        var node = Node(0, TestIds.Vm1);
        for (var i = 0; i < 8; i++)
        {
            node.Operations.Heartbeats.Enqueue(new HeartbeatSample(new Dictionary<int, ulong> { [0] = (ulong)i }));
        }

        Assert.Contains("own heartbeat slot 0 is still advancing", await node.BringUpAsync(), StringComparison.Ordinal);
        node.State.OwnSlotAdvancingSince = DateTimeOffset.UtcNow.AddMinutes(-5);
        Assert.Contains("another node heartbeats with this node's number", await node.BringUpAsync(), StringComparison.Ordinal);
        Assert.True(node.Events.Has(Ocfs2EventReasons.Barrier));
    }

    [LinuxFact]
    public async Task OwnEntryChanged_WhileLive_GoesNotReady()
    {
        var node = Node(0, TestIds.Vm1);
        Assert.Null(await node.BringUpAsync());
        _model.ClusterRecords[TestIds.Pool] = Record with { Generation = Record.Generation + 1, Nodes = [Record.Nodes[0] with { Ip = "10.9.9.9" }] };

        await node.Manager.SteadyAsync(CancellationToken.None);

        Assert.False(node.State.IsReady);
        Assert.True(node.State.EverReady);
    }

    [LinuxFact]
    public async Task HeartbeatBeingFormattedByAnotherNode_Waits()
    {
        var other = new ModelSharedAgent(_model, TestIds.Vm2);
        await other.CreateAsync(Agent.SharedVolumeRef.Heartbeat, 1L << 30, 1, TestIds.StorageId, CancellationToken.None);
        await other.AttachAsync(Agent.SharedVolumeRef.Heartbeat, TestIds.StorageId, CancellationToken.None); // node 2 takes the claim

        Assert.Contains("another node is formatting the heartbeat volume", await Node(0, TestIds.Vm1).BringUpAsync(), StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task Sizes_InTheLease_AreThisNodesDeviceSizes()
    {
        var node = Node(0, TestIds.Vm1);
        Assert.Null(await node.BringUpAsync());
        _model.AddSharedVolume(TestIds.Pool, "pvc-1", 4L << 30).Formatted = true;
        await node.Agent.AttachAsync(Agent.SharedVolumeRef.Data("pvc-1"), TestIds.StorageId, CancellationToken.None); // Grow's size counts only while attached
        await node.Manager.ReportSizeAsync("pvc-1", 5L << 30, CancellationToken.None);
        Assert.Equal(5L << 30, _leases.ByNodeName["node-0"].Sizes["pvc-1"]);
    }
}
