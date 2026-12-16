namespace HyperVolume.Csi.Rules;

/// <summary>The path kubelet sent lies under the driver's <c>--kubelet-dir</c>.</summary>
public sealed record PathUnderKubeletDir;

/// <summary>
/// The path kubelet sent lies outside the driver's <c>--kubelet-dir</c>: kubelet runs with another root directory than
/// the DaemonSet was rendered for, so the driver can't see the paths kubelet asks it to mount at.
/// </summary>
public sealed record PathOutsideKubeletDir(string Reason);

public union KubeletPathResult(PathUnderKubeletDir, PathOutsideKubeletDir);

/// <summary>
/// Design §3 / §7: every staging and target path kubelet sends lies under its <c>--root-dir</c>, and the driver sees
/// kubelet's directory only at <c>--kubelet-dir</c> (the chart's <c>kubeletDir</c>, mounted at the same path inside the
/// container). A path outside it means the two differ: on MicroK8s with the chart's default <c>/var/lib/kubelet</c>,
/// kubelet sends <c>/var/snap/microk8s/common/var/lib/kubelet/…</c> (found on a real cluster, 2026-12-16).
/// The startup self-check can't catch that case: MicroK8s 1.37 creates a symlink <c>/var/lib/kubelet</c> →
/// <c>/var/snap/microk8s/common/var/lib/kubelet</c>, so the hostPath mount reaches kubelet's real directory and finds
/// its <c>pods/</c> and <c>plugins/</c>, yet every mount at kubelet's path then fails inside the container.
/// Lexical, never resolved: what matters is that kubelet's path exists at the same path inside the container, which is
/// only true under the mount point itself.
/// </summary>
public static class KubeletPathRules
{
    public static KubeletPathResult Check(string kubeletDir, string field, string path)
    {
        var root = kubeletDir.Length > 1 ? kubeletDir.TrimEnd('/') : kubeletDir;
        var under = root == "/"
            ? path.StartsWith('/')
            : path.StartsWith(root + "/", StringComparison.Ordinal) && path.Length > root.Length + 1;
        if (under && !path.Split('/').Contains(".."))
        {
            return new PathUnderKubeletDir();
        }

        return new PathOutsideKubeletDir(
            $"kubelet's {field} {path} isn't under the driver's kubelet directory {root}: the DaemonSet's kubeletDir doesn't match kubelet's root directory, "
            + "so nothing was attached or mounted. Set the chart's kubeletDir to kubelet's --root-dir "
            + "(MicroK8s: -f values.microk8s.yaml, /var/snap/microk8s/common/var/lib/kubelet; k3s: -f values.k3s.yaml) and roll out the DaemonSet");
    }
}
