extern alias driver;

using driver::HyperVolume.Csi.Rules;
using AccessMode = driver::Csi.V1.VolumeCapability.Types.AccessMode.Types.Mode;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>NodePublishVolume's access-mode rule: SINGLE_NODE_SINGLE_WRITER publishes at one target at a time (found by csi-sanity).</summary>
public sealed class NodePublishRulesTests
{
    private const string Pods = "/var/lib/kubelet/pods";
    private const string Target = "/var/lib/kubelet/pods/uid-a/volumes/kubernetes.io~csi/pv/mount";
    private const string Staging = "/var/lib/kubelet/plugins/kubernetes.io/csi/csi.hypervolume.io/abc/globalmount";
    private const string OtherPod = "/var/lib/kubelet/pods/uid-b/volumes/kubernetes.io~csi/pv/mount";

    public static TheoryData<AccessMode, string[], string?, string> Table => new()
    {
        // mode, mounts of the staging device, conflicting target (null = allowed), why
        { AccessMode.SingleNodeSingleWriter, [Staging], null, "first publish: only the staging mount" },
        { AccessMode.SingleNodeSingleWriter, [Staging, Target], null, "already published at this very target: idempotent" },
        { AccessMode.SingleNodeSingleWriter, [Staging, OtherPod], OtherPod, "ReadWriteOncePod: another pod has it" },
        { AccessMode.SingleNodeSingleWriter, [Staging, Target, OtherPod], OtherPod, "another target besides this one" },
        { AccessMode.SingleNodeSingleWriter, [Staging, "/data/kubelet/pods/uid-a/volumes/kubernetes.io~csi/pv/mount"], null, "a propagated peer of a publish outside the pods dir isn't a publish" },
        { AccessMode.SingleNodeSingleWriter, [Staging, "/var/lib/kubelet/podsx/y"], null, "prefix match is by directory" },
        { AccessMode.SingleNodeMultiWriter, [Staging, OtherPod], null, "multi writer: several targets are fine" },
        { AccessMode.SingleNodeWriter, [Staging, OtherPod], null, "ReadWriteOnce: several pods on one node are fine" },
        { AccessMode.SingleNodeReaderOnly, [Staging, OtherPod], null, "only SINGLE_NODE_SINGLE_WRITER is limited" },
    };

    [Theory]
    [MemberData(nameof(Table))]
    public void Check_FollowsTheTable(AccessMode mode, string[] mounts, string? conflict, string why)
    {
        var result = NodePublishRules.Check(mode, Target, Pods + "/", mounts).Value;
        if (conflict is null)
        {
            Assert.True(result is PublishAllowed, why);
        }
        else
        {
            Assert.True(result is PublishedElsewhere elsewhere && elsewhere.OtherTarget == conflict, why);
        }
    }
}
