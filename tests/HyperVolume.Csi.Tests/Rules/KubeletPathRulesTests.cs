extern alias driver;

using driver::HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>
/// Kubelet's staging and target paths must lie under <c>--kubelet-dir</c> (lexically: the driver sees kubelet's
/// directory only at that mount point).
/// </summary>
public sealed class KubeletPathRulesTests
{
    private const string Snap = "/var/snap/microk8s/common/var/lib/kubelet";

    public static TheoryData<string, string, bool, string> Table => new()
    {
        // kubeletDir, path, under?, why
        { "/var/lib/kubelet", "/var/lib/kubelet/plugins/kubernetes.io/csi/csi.hypervolume.io/abc/globalmount", true, "kubeadm staging path" },
        { "/var/lib/kubelet", "/var/lib/kubelet/pods/uid/volumes/kubernetes.io~csi/pvc-a/mount", true, "kubeadm target path" },
        { "/var/lib/kubelet/", "/var/lib/kubelet/pods/x", true, "a trailing slash on kubeletDir is ignored" },
        { Snap, Snap + "/plugins/kubernetes.io/csi/csi.hypervolume.io/abc/globalmount", true, "MicroK8s with its preset" },
        { "/var/lib/kubelet", Snap + "/plugins/kubernetes.io/csi/csi.hypervolume.io/abc/globalmount", false, "MicroK8s with the chart defaults (the real-cluster case, 2026-12-16)" },
        { "/var/lib/kubelet", "/var/lib/rancher/k3s/agent/kubelet/pods/x", false, "k3s with the chart defaults" },
        { "/var/lib/kubelet", "/var/lib/kubelet2/pods/x", false, "a sibling directory with the same prefix" },
        { "/var/lib/kubelet", "/var/lib/kubelet", false, "the directory itself is no staging or target path" },
        { "/var/lib/kubelet", "/var/lib/kubelet/", false, "nor with a slash" },
        { "/var/lib/kubelet", "/var/lib/kubelet/../../../etc/x", false, "a .. segment leaves the directory" },
        { "/var/lib/kubelet", "/VAR/lib/kubelet/pods/x", false, "Linux paths are case-sensitive" },
    };

    [Theory]
    [MemberData(nameof(Table))]
    public void Check_FollowsTheTable(string kubeletDir, string path, bool under, string why)
    {
        var result = KubeletPathRules.Check(kubeletDir, "staging_target_path", path).Value;
        Assert.True(under == result is PathUnderKubeletDir, why);
    }

    [Fact]
    public void TheRefusal_NamesBothPaths_AndThePresets()
    {
        var outside = Assert.IsType<PathOutsideKubeletDir>(KubeletPathRules.Check("/var/lib/kubelet/", "target_path", Snap + "/pods/x").Value);

        Assert.StartsWith($"kubelet's target_path {Snap}/pods/x isn't under the driver's kubelet directory /var/lib/kubelet:", outside.Reason, StringComparison.Ordinal);
        Assert.Contains("nothing was attached or mounted", outside.Reason, StringComparison.Ordinal);
        Assert.Contains("values.microk8s.yaml", outside.Reason, StringComparison.Ordinal);
        Assert.Contains("values.k3s.yaml", outside.Reason, StringComparison.Ordinal);
    }
}
