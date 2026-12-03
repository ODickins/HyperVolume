using AccessMode = Csi.V1.VolumeCapability.Types.AccessMode.Types.Mode;

namespace HyperVolume.Csi.Rules;

/// <summary>The publish may go ahead.</summary>
public sealed record PublishAllowed;

/// <summary>A <c>SINGLE_NODE_SINGLE_WRITER</c> volume is already published at another target: <c>FAILED_PRECONDITION</c>.</summary>
public sealed record PublishedElsewhere(string OtherTarget);

public union PublishCheck(PublishAllowed, PublishedElsewhere);

/// <summary>
/// NodePublishVolume's access-mode rule (CSI spec, NodePublishVolume errors: "Exceeds capabilities" →
/// <c>FAILED_PRECONDITION</c>). <c>SINGLE_NODE_SINGLE_WRITER</c> (Kubernetes <c>ReadWriteOncePod</c>) may be published at
/// one target path at a time; the other single-node modes may be published at several targets on this node (the plugin
/// advertises <c>SINGLE_NODE_MULTI_WRITER</c>).
/// </summary>
public static class NodePublishRules
{
    /// <param name="mode">The publish request's access mode.</param>
    /// <param name="targetPath">The request's target path, resolved like the mount table's.</param>
    /// <param name="podsDir"><c>&lt;kubeletDir&gt;/pods</c>, resolved: only targets under it count as publishes.</param>
    /// <param name="deviceMountTargets">Every host-namespace mount of the staging device (staging path included), resolved.</param>
    /// <remarks>
    /// Only mounts under the kubelet's pods directory are publishes: the staging mount lives under <c>plugins/</c>, and when
    /// the kubelet directory is itself a bind mount of a shared mount (k3s, a relocated kubelet dir) every publish also
    /// appears at its peer path outside it, which must not count as a second publish.
    /// </remarks>
    public static PublishCheck Check(AccessMode mode, string targetPath, string podsDir, IEnumerable<string> deviceMountTargets)
    {
        if (mode != AccessMode.SingleNodeSingleWriter)
        {
            return new PublishAllowed();
        }

        var prefix = podsDir.TrimEnd('/') + "/";
        var other = deviceMountTargets.FirstOrDefault(t =>
            t.StartsWith(prefix, StringComparison.Ordinal) && !string.Equals(t, targetPath, StringComparison.Ordinal));
        return other is null ? new PublishAllowed() : new PublishedElsewhere(other);
    }
}
