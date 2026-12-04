extern alias driver;

using driver::HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>The orphan predicate (design §7/§12): attached per the agent, nothing mounted, no lock, not in volumesInUse.</summary>
public sealed class OrphanRulesTests
{
    public static TheoryData<bool?, bool, bool?, bool, string> Table => new()
    {
        // device mounted, lock held, in volumesInUse, orphan?, why
        { false, false, false, true, "the forgotten uncertain stage" },
        { true, false, false, false, "mounted: staged (kubelet may just not have updated volumesInUse)" },
        { false, true, false, false, "a stage or unstage is running" },
        { false, false, true, false, "kubelet still tracks it (e.g. between stage attempts)" },
        { null, false, false, false, "mount table unreadable: can't tell" },
        { false, false, null, false, "Node unreadable: can't tell" },
        { true, true, true, false, "in use every way" },
    };

    [Theory]
    [MemberData(nameof(Table))]
    public void IsOrphan_FollowsTheTable(bool? mounted, bool lockHeld, bool? inUse, bool orphan, string why) =>
        Assert.True(orphan == OrphanRules.IsOrphan(new OrphanFacts(mounted, lockHeld, inUse)), why);

    [Fact]
    public void VolumesInUseName_IsKubeletsUniqueName() =>
        Assert.Equal(
            "kubernetes.io/csi/csi.hypervolume.io^5d0c4a5e-0f4b-4c7a-9b1e-2f6a8e3d7c11/pvc-a",
            OrphanRules.VolumesInUseName("csi.hypervolume.io", "5d0c4a5e-0f4b-4c7a-9b1e-2f6a8e3d7c11/pvc-a"));
}
