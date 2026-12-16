extern alias driver;

using driver::HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>
/// The orphan predicate (design §7/§12): attached per the cached handshake, nothing mounted, no lock (a candidate), and
/// still attached per a handshake taken after the mount and lock were looked at.
/// </summary>
public sealed class OrphanRulesTests
{
    public static TheoryData<bool?, bool, bool?, bool, bool, string> Table => new()
    {
        // device mounted, lock held, still attached, candidate?, orphan?, why
        { false, false, true, true, true, "the forgotten uncertain stage, or a disk attached on the host by hand" },
        { false, false, false, true, false, "unstaged and detached since the cached handshake (the real-cluster false orphan)" },
        { false, false, null, true, false, "not confirmed yet: a candidate only" },
        { true, false, true, false, false, "mounted: staged" },
        { false, true, true, false, false, "a stage or unstage is running" },
        { null, false, true, false, false, "mount table unreadable: can't tell" },
        { true, true, true, false, false, "in use every way" },
    };

    [Theory]
    [MemberData(nameof(Table))]
    public void IsCandidate_AndIsOrphan_FollowTheTable(bool? mounted, bool lockHeld, bool? stillAttached, bool candidate, bool orphan, string why)
    {
        var facts = new OrphanFacts(mounted, lockHeld, stillAttached);
        Assert.True(candidate == OrphanRules.IsCandidate(facts), "candidate: " + why);
        Assert.True(orphan == OrphanRules.IsOrphan(facts), "orphan: " + why);
    }
}
