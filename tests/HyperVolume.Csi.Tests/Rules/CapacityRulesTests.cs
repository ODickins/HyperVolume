extern alias driver;

using driver::HyperVolume.Csi.Rules;
using V1 = driver::Csi.V1;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>GetCapacity (capacity tracking): what each node's provisioner publishes as a CSIStorageCapacity.</summary>
public sealed class CapacityRulesTests
{
    private const long GiB = Sizes.GiB;
    private const long Max = Sizes.AgentMaximumBytes;
    private const string Storage = "5d0c4a5e-0f4b-4c7a-9b1e-2f6a8e3d7c11";

    public static TheoryData<long, long?, long, long, long, string> Answers => new()
    {
        // allocatable, quota, used virtual, available, maximum volume, why
        { 400 * GiB, null, 30 * GiB, 400 * GiB, Max, "no quota: any size schedules (dynamic VHDXs, overcommit allowed beyond the reserve)" },
        { 0, null, 30 * GiB, 0, 0, "CSV full down to the reserve: nothing schedules" },
        { 70 * GiB, 100 * GiB, 30 * GiB, 70 * GiB, 70 * GiB, "quota left 70 GiB, space enough" },
        { 20 * GiB, 100 * GiB, 30 * GiB, 20 * GiB, 70 * GiB, "quota left 70 GiB, CSV space 20 GiB: the agent still creates up to the quota" },
        { 0, 100 * GiB, 100 * GiB, 0, 0, "quota used up" },
        { 0, 100 * GiB, 120 * GiB, 0, 0, "over quota (a lowered quota)" },
        { 10 * GiB, 200 * 1024 * GiB, 0, 10 * GiB, Max, "quota left above 64 TiB: capped" },
        { -5, null, 0, 0, 0, "a negative answer counts as none" },
    };

    [Theory]
    [MemberData(nameof(Answers))]
    public void Answer_FollowsTheTable(long allocatable, long? quota, long used, long available, long maximum, string why) =>
        Assert.True(new CapacityAnswer(available, maximum) == CapacityRules.Answer(allocatable, quota, used), why);

    [Fact]
    public void NoTopology_IsThisNode() =>
        Assert.IsType<CapacityForThisNode>(CapacityRules.Scope(null, null, Storage).Value);

    [Fact]
    public void ThisNodesSegment_IsThisNode_CaseInsensitively() =>
        Assert.IsType<CapacityForThisNode>(CapacityRules.Scope(Segment(Storage.ToUpperInvariant()), [], Storage).Value);

    [Fact]
    public void AnotherSegment_IsElsewhere() =>
        Assert.IsType<CapacityElsewhere>(CapacityRules.Scope(Segment("17869c92-0000-4000-8000-000000000000"), [], Storage).Value);

    [Fact]
    public void ATopologyWithoutOurKey_IsElsewhere()
    {
        var topology = new V1.Topology();
        topology.Segments["topology.kubernetes.io/zone"] = "a";
        Assert.IsType<CapacityElsewhere>(CapacityRules.Scope(topology, [], Storage).Value);
    }

    [Fact]
    public void AnUnsupportedCapability_IsElsewhere_ASupportedOne_IsThisNode()
    {
        var block = new V1.VolumeCapability
        {
            Block = new V1.VolumeCapability.Types.BlockVolume(),
            AccessMode = new V1.VolumeCapability.Types.AccessMode { Mode = V1.VolumeCapability.Types.AccessMode.Types.Mode.SingleNodeWriter },
        };

        Assert.IsType<CapacityElsewhere>(CapacityRules.Scope(Segment(Storage), [block], Storage).Value);
        Assert.IsType<CapacityForThisNode>(CapacityRules.Scope(Segment(Storage), [Staging.NodePublisherTests.Capability()], Storage).Value);
    }

    private static V1.Topology Segment(string storage)
    {
        var topology = new V1.Topology();
        topology.Segments[CreateVolumeRules.TopologyKey] = storage;
        return topology;
    }
}
