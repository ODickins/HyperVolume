using System.Net;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Csi.Rules;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.Tests.Rules;

public class ClusterRecordRulesTests
{
    private static readonly O2cbSeed Seed = O2cbSeed.Default;
    private static readonly NodeIdentity Me = new("vm-a", "node-a", TestIds.Vm1, "10.0.0.1");

    private static SharedClusterRecord Record(params SharedClusterNode[] nodes) =>
        ClusterRecordRules.NewRecord(Seed) with { Generation = 5, Nodes = nodes, NextNodeNumber = nodes.Length == 0 ? 0 : nodes.Max(n => n.Number) + 1 };

    [LinuxFact]
    public void NoRecord_CreatesOne_FromTheSeed()
    {
        var create = Assert.IsType<CreateRecord>(ClusterRecordRules.Register(null, Me, Seed).Value);
        Assert.Equal((Seed.ClusterName, 1L, 0, 0), (create.Record.ClusterName, create.Record.Generation, create.Record.NextNodeNumber, create.Record.Nodes.Count));
        Assert.Equal(SharedFenceMethod.Reset, create.Record.FenceMethod);
    }

    [LinuxFact]
    public void Append_TakesNextNodeNumber_AndIncrementsIt()
    {
        var record = Record(new SharedClusterNode("vm-b", "node-b", TestIds.Vm2, "10.0.0.2", 3));
        var put = Assert.IsType<PutRecord>(ClusterRecordRules.Register(record, Me, Seed).Value);
        Assert.Equal(5, put.ExpectedGeneration);
        Assert.Equal(6, put.Record.Generation);
        Assert.Equal(5, put.Record.NextNodeNumber);
        Assert.Equal(4, put.Record.Nodes.Single(n => n.VmId == TestIds.Vm1).Number);
    }

    [LinuxFact]
    public void NumbersAreNeverReused()
    {
        var record = Record(new SharedClusterNode("vm-b", "node-b", TestIds.Vm2, "10.0.0.2", 0)) with { NextNodeNumber = 7 };
        Assert.Equal(7, Assert.IsType<PutRecord>(ClusterRecordRules.Register(record, Me, Seed).Value).Record.Nodes.Last().Number);
    }

    [LinuxFact]
    public void ExactMatch_IsAlreadyRegistered()
    {
        var entry = new SharedClusterNode(Me.Hostname, Me.NodeName, Me.VmId, Me.Ip, 2);
        Assert.Equal(entry, Assert.IsType<AlreadyRegistered>(ClusterRecordRules.Register(Record(entry), Me, Seed).Value).Entry);
    }

    [LinuxFact]
    public void IpChange_OfARegisteredNode_IsRefused() =>
        Assert.Contains("offline reset", Assert.IsType<RecordRegistrationRefused>(ClusterRecordRules.Register(
            Record(new SharedClusterNode(Me.Hostname, Me.NodeName, Me.VmId, "10.0.0.9", 2)), Me, Seed).Value).Reason);

    [LinuxFact]
    public void NodeNameOnlyChange_OfTheCallersOwnEntry_IsAPut()
    {
        var record = Record(new SharedClusterNode(Me.Hostname, "old-name", Me.VmId, Me.Ip, 2));
        var put = Assert.IsType<PutRecord>(ClusterRecordRules.Register(record, Me, Seed).Value);
        Assert.Equal(Me.NodeName, put.Record.Nodes.Single().NodeName);
        Assert.Equal(2, put.Record.Nodes.Single().Number);
    }

    [LinuxFact]
    public void RebuiltVm_SameHostnameNumberAndIp_NeedsARebind()
    {
        var old = new SharedClusterNode(Me.Hostname, Me.NodeName, TestIds.Vm3, Me.Ip, 2);
        var rebind = Assert.IsType<RebindRequired>(ClusterRecordRules.Register(Record(old), Me, Seed).Value);
        Assert.Equal(old, rebind.Entry);
        Assert.Equal(Me.VmId, rebind.Record.Nodes.Single().VmId);
        Assert.Equal(2, rebind.Record.Nodes.Single().Number);
    }

    [LinuxTheory]
    [InlineData("vm-x", "node-x", "10.0.0.1", "IP 10.0.0.1")]       // duplicate ip
    [InlineData("vm-x", "node-a", "10.0.0.5", "Kubernetes node")]   // node name taken by another hostname
    public void PartialMatches_AreRefused_NamingTheClash(string hostname, string nodeName, string ip, string expected)
    {
        var record = Record(new SharedClusterNode(hostname, nodeName, TestIds.Vm2, ip, 0));
        Assert.Contains(expected, Assert.IsType<RecordRegistrationRefused>(ClusterRecordRules.Register(record, Me, Seed).Value).Reason);
    }

    [LinuxFact]
    public void SameVm_UnderAnotherHostname_IsRefused() =>
        Assert.Contains("hostname change", Assert.IsType<RecordRegistrationRefused>(ClusterRecordRules.Register(
            Record(new SharedClusterNode("vm-old", "node-old", Me.VmId, "10.0.0.7", 0)), Me, Seed).Value).Reason);

    [LinuxFact]
    public void The33rdNode_IsRefused()
    {
        var nodes = Enumerable.Range(0, 32).Select(i => new SharedClusterNode($"h{i}", $"n{i}", Guid.NewGuid(), $"10.1.0.{i + 1}", i)).ToArray();
        Assert.Contains("at most 32", Assert.IsType<RecordRegistrationRefused>(ClusterRecordRules.Register(Record(nodes), Me, Seed).Value).Reason);
    }

    [LinuxFact]
    public void NumbersExhausted_AreRefused_AndRunningOutWarns()
    {
        var record = Record() with { NextNodeNumber = 255 };
        Assert.Contains("offline reset", Assert.IsType<RecordRegistrationRefused>(ClusterRecordRules.Register(record, Me, Seed).Value).Reason);
        Assert.True(ClusterRecordRules.NumbersRunningOut(record with { NextNodeNumber = 200 }));
        Assert.False(ClusterRecordRules.NumbersRunningOut(record with { NextNodeNumber = 199 }));
    }

    [LinuxFact]
    public void SeedDifferences_ListTheFixedFields()
    {
        var record = ClusterRecordRules.NewRecord(Seed);
        Assert.Empty(ClusterRecordRules.SeedDifferences(record, Seed));
        var differences = ClusterRecordRules.SeedDifferences(record, Seed with { DeadThreshold = 91, Port = 7778 });
        Assert.Equal(2, differences.Count);
        Assert.Contains(differences, d => d.StartsWith("deadThreshold", StringComparison.Ordinal));
    }

    [LinuxFact]
    public void LongHostname_IsRefused() =>
        Assert.IsType<RecordRegistrationRefused>(ClusterRecordRules.Register(null, Me with { Hostname = new string('h', 65) }, Seed).Value);
}

public class AdoptRulesTests
{
    private const string Uuid = "0b9c6c1e-7c2a-4f55-9c1b-2d3e4f5a6b7c";
    private static readonly NodeIdentity Me = new("vm-a", "node-a", TestIds.Vm1, "10.0.0.1");

    private static SharedClusterRecord Record(params SharedClusterNode[] nodes) =>
        ClusterRecordRules.NewRecord(O2cbSeed.Default) with { Generation = 9, HeartbeatRegionUuid = Uuid, Nodes = nodes, NextNodeNumber = 5 };

    private static readonly SharedClusterNode A = new("vm-a", "node-a", TestIds.Vm1, "10.0.0.1", 0);
    private static readonly SharedClusterNode B = new("vm-b", "node-b", TestIds.Vm2, "10.0.0.2", 1);
    private static readonly SharedClusterNode C = new("vm-c", "node-c", TestIds.Vm3, "10.0.0.3", 2);

    private static readonly ConfigfsTimeouts Timeouts = new(60000, 2000, 2000, 61);

    private static ConfigfsSnapshot Kernel(string name, bool active, IEnumerable<ConfigfsNode> nodes, string? region = null, ConfigfsTimeouts? timeouts = null) =>
        new([new ConfigfsCluster(name, [.. nodes], [new ConfigfsRegion(region ?? AdoptRules.RegionName(Uuid), active)], timeouts ?? Timeouts)]);

    private static ConfigfsNode K(SharedClusterNode n, bool local = false, int port = 7777) => new(n.Hostname, n.Number, n.Ip, port, local);

    [LinuxFact]
    public void Empty_IsFresh() => Assert.IsType<FreshCluster>(AdoptRules.Decide(ConfigfsSnapshot.Empty, Record(A), Me).Value);

    [LinuxFact]
    public void AnotherClusterName_IsNeverTornDown() =>
        Assert.Contains("never torn down", Assert.IsType<ClusterNotAdoptable>(AdoptRules.Decide(Kernel("other", true, [K(A, true)]), Record(A), Me).Value).Reason);

    [LinuxFact]
    public void NoActiveRegion_IsStale() =>
        Assert.IsType<StaleCluster>(AdoptRules.Decide(Kernel("hvocfs2", false, [K(A, true)]), Record(A), Me).Value);

    [LinuxFact]
    public void Live_WithAdditionsOnly_IsAdopted_WithThem()
    {
        var adopt = Assert.IsType<AdoptCluster>(AdoptRules.Decide(Kernel("hvocfs2", true, [K(A, true), K(B)]), Record(A, B, C), Me).Value);
        Assert.Equal([C], adopt.Additions);
    }

    [LinuxFact]
    public void Live_WithAChangedEntry_IsNotAdopted() =>
        Assert.Contains("changed or removed", Assert.IsType<ClusterNotAdoptable>(AdoptRules.Decide(
            Kernel("hvocfs2", true, [K(A, true), K(B with { Ip = "10.0.0.99" })]), Record(A, B), Me).Value).Reason);

    [LinuxFact]
    public void Live_WithARemovedEntry_IsNotAdopted() =>
        Assert.IsType<ClusterNotAdoptable>(AdoptRules.Decide(Kernel("hvocfs2", true, [K(A, true), K(B)]), Record(A), Me).Value);

    [LinuxFact]
    public void Live_WithAnotherLocalNumber_IsNeverRenumbered() =>
        Assert.Contains("never re-numbered", Assert.IsType<ClusterNotAdoptable>(AdoptRules.Decide(
            Kernel("hvocfs2", true, [K(A), K(B, true)]), Record(A, B), Me).Value).Reason);

    [LinuxFact]
    public void Live_WithAnotherRegion_IsNotAdopted() =>
        Assert.Contains("heartbeat region", Assert.IsType<ClusterNotAdoptable>(AdoptRules.Decide(
            Kernel("hvocfs2", true, [K(A, true)], region: "DEADBEEF"), Record(A), Me).Value).Reason);

    [LinuxFact]
    public void Live_WithOtherTimeouts_IsNotAdopted() =>
        Assert.Contains("timeouts", Assert.IsType<ClusterNotAdoptable>(AdoptRules.Decide(
            Kernel("hvocfs2", true, [K(A, true)], timeouts: Timeouts with { DeadThreshold = 31 }), Record(A), Me).Value).Reason);

    [LinuxFact]
    public void RegionName_IsUppercaseHexWithoutDashes() =>
        Assert.Equal("0B9C6C1E7C2A4F559C1B2D3E4F5A6B7C", AdoptRules.RegionName(Uuid));
}

public class JoinBarrierRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static readonly SharedClusterRecord Record = ClusterRecordRules.NewRecord(O2cbSeed.Default) with
    {
        Generation = 7,
        Nodes = [new("vm-a", "node-a", TestIds.Vm1, "10.0.0.1", 0), new("vm-b", "node-b", TestIds.Vm2, "10.0.0.2", 1)],
        NextNodeNumber = 2,
    };

    private static HeartbeatSample Sample(params (int Node, ulong Seq)[] slots) => new(slots.ToDictionary(s => s.Node, s => s.Seq));

    private static Dictionary<string, PeerLease> Leases(params (string Node, long Generation)[] leases) =>
        leases.ToDictionary(l => l.Node, l => new PeerLease(l.Node, Record.Nodes.Single(n => n.NodeName == l.Node).VmId, l.Generation, true, new Dictionary<string, long>(), Now));

    private static Dictionary<string, PeerLease> Lease(string node, long generation, bool ready, DateTimeOffset? renewed) =>
        new() { [node] = new PeerLease(node, Record.Nodes.Single(n => n.NodeName == node).VmId, generation, ready, new Dictionary<string, long>(), renewed) };

    [LinuxFact]
    public void ReadyPeer_WithAFreshLease_ButAStalledSlot_OnAnOlderGeneration_Waits() =>
        Assert.Contains("stalled writes", Assert.IsType<BarrierWait>(JoinBarrierRules.Decide(Sample((1, 10)), Sample((1, 10)), 0, Record, 7,
            Lease("node-b", 6, true, Now - TimeSpan.FromSeconds(10)), null, Now).Value).Reason);

    [LinuxTheory]
    [InlineData(6, true, 31)]   // the Lease is older than 30 s: not counted as live
    [InlineData(6, false, 5)]   // not ready
    [InlineData(7, true, 5)]    // applied the generation
    public void StoppedSlotPeer_ThatIsStaleNotReadyOrCurrent_Proceeds(long generation, bool ready, int ageSeconds) =>
        Assert.IsType<BarrierProceed>(JoinBarrierRules.Decide(Sample((1, 10)), Sample((1, 10)), 0, Record, 7,
            Lease("node-b", generation, ready, Now - TimeSpan.FromSeconds(ageSeconds)), null, Now).Value);

    [LinuxFact]
    public void OwnFreshLease_OnAnOlderGeneration_DoesNotBlockItself() =>
        Assert.IsType<BarrierProceed>(JoinBarrierRules.Decide(Sample(), Sample(), 0, Record, 7, Lease("node-a", 6, true, Now), null, Now).Value);

    [LinuxFact]
    public void LivePeer_WhoseLeaseNamesAnotherVm_IsIgnored_AndWaits()
    {
        var forged = new Dictionary<string, PeerLease> { ["node-b"] = new("node-b", TestIds.Vm3, 7, true, new Dictionary<string, long>(), Now) };
        var wait = Assert.IsType<BarrierWait>(JoinBarrierRules.Decide(Sample((1, 10)), Sample((1, 11)), 0, Record, 7, forged, null, Now).Value);
        Assert.Contains("no Lease that matches the cluster record", wait.Reason, StringComparison.Ordinal);
        Assert.Contains(TestIds.Vm3.ToString("D"), wait.Reason, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void LivePeer_WhoseLeaseHasNoVmId_IsIgnored_AndWaits() =>
        Assert.Contains("names no VM ID", Assert.IsType<BarrierWait>(JoinBarrierRules.Decide(Sample((1, 10)), Sample((1, 11)), 0, Record, 7,
            new Dictionary<string, PeerLease> { ["node-b"] = new("node-b", null, 7, true, new Dictionary<string, long>(), Now) }, null, Now).Value).Reason);

    [LinuxFact]
    public void LivePeer_KeyedUnderItsNameButNamingAnotherNode_IsIgnored_AndWaits() =>
        Assert.Contains("names node node-x", Assert.IsType<BarrierWait>(JoinBarrierRules.Decide(Sample((1, 10)), Sample((1, 11)), 0, Record, 7,
            new Dictionary<string, PeerLease> { ["node-b"] = new("node-x", TestIds.Vm2, 7, true, new Dictionary<string, long>(), Now) }, null, Now).Value).Reason);

    [LinuxFact]
    public void NobodyHeartbeating_Proceeds() =>
        Assert.IsType<BarrierProceed>(JoinBarrierRules.Decide(Sample(), Sample(), 0, Record, 7, Leases(), null, Now).Value);

    [LinuxFact]
    public void LivePeer_ThatAppliedOurGeneration_Proceeds() =>
        Assert.IsType<BarrierProceed>(JoinBarrierRules.Decide(Sample((1, 10)), Sample((1, 11)), 0, Record, 7, Leases(("node-b", 7)), null, Now).Value);

    [LinuxFact]
    public void LivePeer_OnAnOlderGeneration_Waits() =>
        Assert.Contains("generation 6", Assert.IsType<BarrierWait>(JoinBarrierRules.Decide(Sample((1, 10)), Sample((1, 11)), 0, Record, 7, Leases(("node-b", 6)), null, Now).Value).Reason);

    [LinuxFact]
    public void LivePeer_WithoutALease_Waits() =>
        Assert.IsType<BarrierWait>(JoinBarrierRules.Decide(Sample((1, 10)), Sample((1, 11)), 0, Record, 7, Leases(), null, Now).Value);

    [LinuxFact]
    public void StoppedPeer_DoesNotCount() =>
        Assert.IsType<BarrierProceed>(JoinBarrierRules.Decide(Sample((1, 10)), Sample((1, 10)), 0, Record, 7, Leases(), null, Now).Value);

    [LinuxFact]
    public void UnknownNumber_Heartbeating_Waits() =>
        Assert.Contains("isn't in the cluster record", Assert.IsType<BarrierWait>(JoinBarrierRules.Decide(Sample((9, 1)), Sample((9, 2)), 0, Record, 7, Leases(), null, Now).Value).Reason);

    [LinuxFact]
    public void OwnSlotAdvancing_WaitsUpToTheGrace_ThenRefuses()
    {
        var first = Assert.IsType<BarrierWait>(JoinBarrierRules.Decide(Sample((0, 1)), Sample((0, 2)), 0, Record, 7, Leases(), null, Now).Value);
        Assert.Equal(Now, first.OwnSlotAdvancingSince);

        var grace = JoinBarrierRules.OwnSlotGrace(Record.DeadThreshold);
        Assert.Equal(TimeSpan.FromSeconds((61 * 2) + 10), grace);
        Assert.IsType<BarrierWait>(JoinBarrierRules.Decide(Sample((0, 3)), Sample((0, 4)), 0, Record, 7, Leases(), Now, Now + grace).Value);
        Assert.Contains("another node heartbeats with this node's number",
            Assert.IsType<BarrierRefused>(JoinBarrierRules.Decide(Sample((0, 5)), Sample((0, 6)), 0, Record, 7, Leases(), Now, Now + grace + TimeSpan.FromSeconds(1)).Value).Reason);
    }

    [LinuxFact]
    public void OwnSlotStopped_AfterAQuickRejoin_Proceeds() =>
        Assert.IsType<BarrierProceed>(JoinBarrierRules.Decide(Sample((0, 9)), Sample((0, 9)), 0, Record, 7, Leases(), Now, Now + TimeSpan.FromSeconds(30)).Value);
}

public class PreflightRulesTests
{
    private static SharedNodeStatusResponse Status(
        VmCriticalErrorAction critical = VmCriticalErrorAction.None, VmStopAction stop = VmStopAction.ShutDown, bool clustered = false, bool? ok = null,
        string? problem = null, int checkpoints = 0) => new()
        {
            CriticalErrorAction = critical, AutomaticStopAction = stop, Clustered = clustered, ClusterSettingsOk = ok, ClusterProblem = problem,
            CheckpointCount = checkpoints, SharedDisks = [],
        };

    [LinuxFact]
    public void GoodVm_Passes() => Assert.Empty(PreflightRules.Check(Status()));

    [LinuxFact]
    public void ClusteredAndOk_Passes() => Assert.Empty(PreflightRules.Check(Status(clustered: true, ok: true)));

    [LinuxTheory]
    [InlineData(VmCriticalErrorAction.Pause, VmStopAction.ShutDown, false, null, 0, "critical error action is Pause")]
    [InlineData(VmCriticalErrorAction.Unknown, VmStopAction.ShutDown, false, null, 0, "can't be read")]
    [InlineData(VmCriticalErrorAction.None, VmStopAction.Save, false, null, 0, "AutomaticStopAction ShutDown")]
    [InlineData(VmCriticalErrorAction.None, VmStopAction.ShutDown, true, false, 0, "OfflineAction is Save")]
    [InlineData(VmCriticalErrorAction.None, VmStopAction.ShutDown, true, null, 0, "can't be checked")]
    [InlineData(VmCriticalErrorAction.None, VmStopAction.ShutDown, false, null, 2, "2 checkpoint(s)")]
    public void Problems_NameTheFix(VmCriticalErrorAction critical, VmStopAction stop, bool clustered, bool? ok, int checkpoints, string expected) =>
        Assert.Contains(expected, Assert.Single(PreflightRules.Check(Status(critical, stop, clustered, ok, ok == false ? "OfflineAction is Save" : null, checkpoints))));
}

public class NodeIdentityRulesTests
{
    private static readonly IPAddress[] Addresses = [IPAddress.Parse("192.168.1.20"), IPAddress.Parse("10.20.0.7"), IPAddress.Parse("10.20.0.5"), IPAddress.Parse("fe80::1")];

    [LinuxFact]
    public void Cidr_PicksTheLowestAddressInside() =>
        Assert.Equal("10.20.0.5", Assert.IsType<IpChosen>(NodeIdentityRules.ChooseIp("10.20.0.0/24", Addresses, "192.168.1.20").Value).Ip);

    [LinuxFact]
    public void Cidr_WithNoAddressInside_IsRefused() =>
        Assert.Contains("static address or a DHCP reservation", Assert.IsType<IpRefused>(NodeIdentityRules.ChooseIp("172.16.0.0/16", Addresses, null).Value).Reason);

    [LinuxFact]
    public void NoCidr_UsesHostIp() => Assert.Equal("192.168.1.20", Assert.IsType<IpChosen>(NodeIdentityRules.ChooseIp(null, Addresses, "192.168.1.20").Value).Ip);

    [LinuxFact]
    public void Ipv6HostIp_IsRefused() =>
        Assert.Contains("IPv4-only", Assert.IsType<IpRefused>(NodeIdentityRules.ChooseIp(null, Addresses, "fd00::5").Value).Reason);
}

public class LeaseNameAndGrowRulesTests
{
    [LinuxFact]
    public void LeaseName_IsValid_AndUniquePerNode()
    {
        var name = NodeLeaseNames.For("worker-1.example.internal");
        Assert.StartsWith("hypervolume-ocfs2-worker-1-example-internal-", name);
        Assert.Matches("^[a-z0-9-]+$", name);
        Assert.NotEqual(NodeLeaseNames.For("a.b"), NodeLeaseNames.For("a-b"));
        var longName = NodeLeaseNames.For(new string('n', 200));
        Assert.Equal(18 + 40 + 1 + 8, longName.Length); // a DNS subdomain name (≤ 253)
    }

    [LinuxFact]
    public void LeaseName_TrimsTrailingDashesOfTheHead() => Assert.DoesNotContain("--", NodeLeaseNames.For(new string('a', 39) + ".b"));

    [LinuxFact]
    public void Sizes_RoundTrip()
    {
        var sizes = new Dictionary<string, long> { ["pvc-b"] = 2, ["pvc-a"] = 1 };
        Assert.Equal("pvc-a=1,pvc-b=2", NodeLeaseNames.FormatSizes(sizes));
        Assert.Equal(sizes, NodeLeaseNames.ParseSizes("pvc-a=1,pvc-b=2,garbage"));
    }

    private static readonly SharedClusterRecord Record = ClusterRecordRules.NewRecord(O2cbSeed.Default) with
    {
        Nodes = [new("vm-a", "node-a", TestIds.Vm1, "10.0.0.1", 0), new("vm-b", "node-b", TestIds.Vm2, "10.0.0.2", 1), new("vm-c", "node-c", TestIds.Vm3, "10.0.0.3", 2)],
    };

    private static PeerLease L(string node, long size) => new(node, Record.Nodes.Single(n => n.NodeName == node).VmId, 1, true, new Dictionary<string, long> { ["v"] = size }, null);

    [LinuxFact]
    public void Grow_ALeaseNamingAnotherVm_DoesNotCount()
    {
        var leases = new Dictionary<string, PeerLease> { ["node-a"] = L("node-a", 200), ["node-b"] = L("node-b", 200) with { VmId = TestIds.Vm1 } };
        Assert.Equal(["vm-b (#1)"], Assert.IsType<GrowWaiting>(GrowRules.Decide([0, 1], Record, leases, "v", 200).Value).Waiting);
    }

    [LinuxFact]
    public void Grow_ALeaseNamingAnotherNode_DoesNotCount()
    {
        var leases = new Dictionary<string, PeerLease> { ["node-a"] = L("node-a", 200), ["node-b"] = L("node-b", 200) with { NodeName = "node-a" } };
        Assert.IsType<GrowWaiting>(GrowRules.Decide([0, 1], Record, leases, "v", 200).Value);
    }

    [LinuxFact]
    public void Grow_WaitsFor_EverySlotmapNode()
    {
        var leases = new Dictionary<string, PeerLease> { ["node-a"] = L("node-a", 200), ["node-b"] = L("node-b", 100) };
        var waiting = Assert.IsType<GrowWaiting>(GrowRules.Decide([0, 1], Record, leases, "v", 200).Value);
        Assert.Equal(["vm-b (#1)"], waiting.Waiting);
    }

    [LinuxFact]
    public void Grow_IgnoresNodesNotInTheSlotmap() =>
        Assert.IsType<GrowReady>(GrowRules.Decide([0], Record, new Dictionary<string, PeerLease> { ["node-a"] = L("node-a", 200), ["node-c"] = L("node-c", 1) }, "v", 200).Value);

    [LinuxFact]
    public void Grow_ASlotmapNodeWithoutALease_KeepsWaiting() =>
        Assert.IsType<GrowWaiting>(GrowRules.Decide([0, 2], Record, new Dictionary<string, PeerLease> { ["node-a"] = L("node-a", 200) }, "v", 200).Value);
}

public class LeaveRulesTests
{
    [LinuxFact]
    public void NoMounts_Leaves() => Assert.IsType<LeaveNow>(LeaveRules.Decide(new MountScan([], true)).Value);

    [LinuxFact]
    public void AMountInAnotherNamespace_Stays() =>
        Assert.IsType<StayInCluster>(LeaveRules.Decide(new MountScan([new Ocfs2Mount("mnt:[4026532001]", "/data", "/dev/sdc", 4242)], true)).Value);

    [LinuxFact]
    public void AnIncompleteScan_Stays() => Assert.IsType<StayInCluster>(LeaveRules.Decide(new MountScan([], false, "denied")).Value);

    [LinuxFact]
    public void Teardown_RegionsThenNodesThenCluster()
    {
        var cluster = new ConfigfsCluster("hvocfs2",
            [new ConfigfsNode("b", 1, "10.0.0.2", 7777, false), new ConfigfsNode("a", 0, "10.0.0.1", 7777, true)],
            [new ConfigfsRegion("ABC", true)], null);
        Assert.Equal(
            ["cluster/hvocfs2/heartbeat/ABC", "cluster/hvocfs2/node/a", "cluster/hvocfs2/node/b", "cluster/hvocfs2"],
            LeaveRules.TeardownOrder(cluster));
    }
}

public class ClaimUuidTests
{
    [LinuxFact]
    public void Deterministic_PerVolumeAndGeneration()
    {
        var a = ClaimUuids.For(TestIds.StorageId, "pvc-1", 1);
        Assert.Equal(a, ClaimUuids.For(TestIds.StorageId, "pvc-1", 1));
        Assert.NotEqual(a, ClaimUuids.For(TestIds.StorageId, "pvc-1", 2));
        Assert.NotEqual(a, ClaimUuids.For(TestIds.StorageId, "pvc-2", 1));
        Assert.Equal('4', a[14]);
        Assert.True(Guid.TryParse(a, out _));
    }

    [LinuxFact]
    public void Same_IgnoresCaseAndDashes() => Assert.True(ClaimUuids.Same("0B9C6C1E7C2A4F559C1B2D3E4F5A6B7C", "0b9c6c1e-7c2a-4f55-9c1b-2d3e4f5a6b7c"));
}

public class StageRulesTests
{
    private static SharedVolumeAttachedResponse Attached(bool formatted, SharedFormatClaim? claim, string? uuid = null) => new()
    {
        Pool = "p", Name = "v", ControllerNumber = 0, ControllerLocation = 1, ControllerVmbusId = Guid.NewGuid(), VirtualSizeBytes = 1, AlreadyAttached = false,
        Slots = 8, Formatted = formatted, FsUuid = uuid, Claim = claim,
    };

    private static readonly DateTimeOffset Later = DateTimeOffset.UtcNow.AddMinutes(10);

    [LinuxFact]
    public void Formatted_Mounts() => Assert.IsType<MountFormatted>(Ocfs2StageRules.Claim(Attached(true, null, "u")).Value);

    [LinuxFact]
    public void OurClaim_Formats() => Assert.Equal(3, Assert.IsType<FormatUnderClaim>(Ocfs2StageRules.Claim(Attached(false, new SharedFormatClaim(3, Later, true))).Value).Generation);

    [LinuxFact]
    public void AnotherNodesClaim_IsNotOurs() => Assert.IsType<ClaimNotOurs>(Ocfs2StageRules.Claim(Attached(false, new SharedFormatClaim(3, Later, false))).Value);

    [LinuxFact]
    public void NoClaimWhileUnformatted_IsNotOurs() => Assert.IsType<ClaimNotOurs>(Ocfs2StageRules.Claim(Attached(false, null)).Value);

    private const string Current = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    private const string Previous = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";

    public static TheoryData<string, Type> SignatureTable => new()
    {
        { "blank", typeof(FormatBlank) },
        { "own-current", typeof(WipeOwnAndFormat) },
        { "own-previous", typeof(WipeOwnAndFormat) },
        { "foreign-ocfs2", typeof(AbandonForeign) },
        { "unknown-data", typeof(AbandonForeign) },
        { "xfs", typeof(AbandonForeign) },
        { "unreadable", typeof(RetryLater) },
        { "shutting-down", typeof(RetryLater) },
    };

    [LinuxTheory]
    [MemberData(nameof(SignatureTable))]
    public void Signature_Table(string situation, Type expected)
    {
        FormatDecision decision = situation switch
        {
            "blank" => new FormatNew("ocfs2"),
            "own-current" or "own-previous" or "foreign-ocfs2" => new MountExisting("ocfs2"),
            "unknown-data" => new RefuseDevice(FormatRefusal.UnknownData, "data"),
            "xfs" => new RefuseDevice(FormatRefusal.WrongFsType, "xfs"),
            "unreadable" => new RefuseDevice(FormatRefusal.DeviceUnreadable, "eio"),
            _ => new RefuseDevice(FormatRefusal.ShuttingDown, "stop"),
        };
        var found = situation switch { "own-current" => Current.ToUpperInvariant(), "own-previous" => Previous, "foreign-ocfs2" => "cccccccc-cccc-4ccc-8ccc-cccccccccccc", _ => null };
        Assert.IsType(expected, Ocfs2StageRules.Signature(decision, found, Current, Previous).Value);
    }

    [LinuxFact]
    public void PreviousUuid_OnlyCountsWhenThereIsAPreviousGeneration() =>
        Assert.IsType<AbandonForeign>(Ocfs2StageRules.Signature(new MountExisting("ocfs2"), Previous, Current, null).Value);

    [LinuxTheory]
    //          exit                              mounted  detach? ifDetached
    [InlineData(StageExit.ForeignData, false, true, Grpc.Core.StatusCode.FailedPrecondition)]
    [InlineData(StageExit.SlotsExhausted, false, true, Grpc.Core.StatusCode.FailedPrecondition)]
    [InlineData(StageExit.MkfsFailed, false, true, Grpc.Core.StatusCode.Internal)]
    [InlineData(StageExit.MountFailed, false, true, Grpc.Core.StatusCode.Internal)]
    [InlineData(StageExit.MountFailed, true, false, Grpc.Core.StatusCode.Aborted)]      // never while staging is mounted
    [InlineData(StageExit.ClaimNotOurs, false, false, Grpc.Core.StatusCode.Aborted)]
    [InlineData(StageExit.DeviceShort, false, false, Grpc.Core.StatusCode.Aborted)]
    [InlineData(StageExit.PostMountShort, false, false, Grpc.Core.StatusCode.Aborted)]
    [InlineData(StageExit.IdentityRefused, false, false, Grpc.Core.StatusCode.Aborted)]
    [InlineData(StageExit.FlushFailed, false, false, Grpc.Core.StatusCode.Aborted)]
    public void FinalCodeRule_Table(StageExit exit, bool stagingMounted, bool detach, Grpc.Core.StatusCode ifDetached)
    {
        var plan = Ocfs2StageRules.Plan(exit, stagingMounted, "r");
        Assert.Equal(detach, plan.AttemptDetach);
        Assert.Equal(ifDetached, plan.Answer(detachSucceeded: true).Code);
        Assert.Equal(Grpc.Core.StatusCode.Aborted, plan.Answer(detachSucceeded: false).Code);
    }

    [LinuxFact]
    public void EveryExit_HasARow()
    {
        foreach (var exit in Enum.GetValues<StageExit>())
        {
            Ocfs2StageRules.Plan(exit, false, "r");
        }
    }
}
