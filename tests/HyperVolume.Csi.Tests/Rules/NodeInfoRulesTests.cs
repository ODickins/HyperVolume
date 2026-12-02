extern alias driver;

using driver::HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>Design §5, NodeGetInfo: <c>max_volumes_per_node</c> is never ≤ 0 (0 means unlimited).</summary>
public sealed class NodeInfoRulesTests
{
    public static TheoryData<int, int, int, long?, bool, string> Cases => new()
    {
        // maxManagedVolumes, attached, headroom, reported (null = fail Unavailable), event, why
        { 64, 0, 1, 63, false, "one controller, nothing attached" },
        { 64, 10, 1, 63, false, "attached disks count towards the managed maximum" },
        { 2, 0, 1, 1, false, "one slot left after the headroom" },
        { 1, 0, 1, null, false, "headroom eats the only slot, nothing attached → fail registration" },
        { 0, 0, 1, null, false, "no free slots at all → fail registration" },
        { 0, 0, 0, null, false, "no headroom but no slots: never report 0 (= unlimited)" },
        { 1, 1, 1, 1, true, "full, with our disk attached: report 1 so it can unstage" },
        { 3, 3, 5, 1, true, "headroom larger than the total, disks attached: 1" },
        { 5, 0, 0, 5, false, "no headroom" },
        { 256, 0, 1, 255, false, "four controllers" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MaxVolumesPerNode_FollowsTheTable(int max, int attached, int headroom, long? expected, bool noFreeSlots, string why)
    {
        var result = NodeInfoRules.MaxVolumesPerNode(max, attached, headroom).Value;

        if (expected is null)
        {
            var refused = Assert.IsType<RegistrationRefused>(result);
            Assert.Equal(Grpc.Core.StatusCode.Unavailable, refused.Status.Code);
            Assert.Contains("SCSI controller", refused.Status.Message, StringComparison.Ordinal);
        }
        else
        {
            var reported = Assert.IsType<MaxVolumes>(result);
            Assert.True(expected == reported.Value, why);
            Assert.True(noFreeSlots == reported.NoFreeSlots, why);
            Assert.True(reported.Value > 0, why);
        }
    }

    [Fact]
    public void NegativeHeadroom_IsAProgrammingError()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NodeInfoRules.MaxVolumesPerNode(64, 0, -1));
    }
}
