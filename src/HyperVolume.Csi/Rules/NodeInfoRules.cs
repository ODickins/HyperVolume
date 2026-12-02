using Grpc.Core;

namespace HyperVolume.Csi.Rules;

/// <summary>The <c>max_volumes_per_node</c> to report.</summary>
/// <param name="NoFreeSlots">The headroom ate every free slot, but disks are attached, so 1 is reported anyway: emit the Node event.</param>
public sealed record MaxVolumes(long Value, bool NoFreeSlots);

/// <summary>NodeGetInfo must fail (registration waits): no free slots and nothing attached.</summary>
public sealed record RegistrationRefused(CsiStatus Status);

public union MaxVolumesDecision(MaxVolumes, RegistrationRefused);

/// <summary>Design §5, NodeGetInfo.</summary>
public static class NodeInfoRules
{
    /// <summary>Slots kept back from the scheduler (chart value <c>maxVolumesHeadroom</c>).</summary>
    public const int DefaultHeadroom = 1;

    /// <summary>
    /// <c>maxManagedVolumes − headroom</c>, but never ≤ 0 (0 means "unlimited" to Kubernetes): if the result is ≤ 0 with
    /// no HyperVolume disks attached → fail <c>Unavailable</c> ("add a SCSI controller"); with disks attached → report
    /// <c>max(result, 1)</c> so the plugin can still register and unstage them.
    /// </summary>
    public static MaxVolumesDecision MaxVolumesPerNode(int maxManagedVolumes, int managedAttachedCount, int headroom)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(headroom);

        var result = (long)maxManagedVolumes - headroom;
        if (result > 0)
        {
            return new MaxVolumes(result, NoFreeSlots: false);
        }

        if (managedAttachedCount > 0)
        {
            return new MaxVolumes(1, NoFreeSlots: true);
        }

        return new RegistrationRefused(new CsiStatus(
            StatusCode.Unavailable,
            $"no free SCSI slots on this VM ({maxManagedVolumes} usable, headroom {headroom}); add a SCSI controller"));
    }
}
