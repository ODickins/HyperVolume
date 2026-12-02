using System.Security;
using HyperVolume.Agent.Hosting;

namespace HyperVolume.Agent.Storage;

public interface IVhdRootProbe
{
    /// <summary>Checks the root synchronously. May block on hung storage; callers apply a timeout.</summary>
    VhdRootCheck Probe(string root);
}

/// <summary>
/// Available = folder exists, contains a readable marker with a storage ID (an old marker without one gets one), and a
/// probe file can be created in it.
/// </summary>
public sealed class VhdRootProbe(HostIdentity? host = null, TimeProvider? timeProvider = null) : IVhdRootProbe
{
    private readonly string _hostName = host?.HostName ?? Environment.MachineName;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public VhdRootCheck Probe(string root)
    {
        try
        {
            if (!Directory.Exists(root))
            {
                return new VhdRootUnavailable(root, "the folder does not exist or is not accessible");
            }

            if (!File.Exists(VhdRootMarker.PathFor(root)))
            {
                return new VhdRootUnavailable(root,
                    $"the marker file '{VhdRootMarker.FileName}' is missing (the cluster volume may be offline; for a new root run 'HyperVolume.Agent.exe configure --vhd-root \"{root}\"')");
            }

            StorageIdReady marker;
            switch (StorageIds.Ensure(root, _hostName, _time.GetUtcNow()).Value)
            {
                case StorageIdReady ready:
                    marker = ready;
                    break;
                case MarkerUnreadable unreadable:
                    return new VhdRootUnavailable(root,
                        $"the marker file '{VhdRootMarker.FileName}' exists but can't be used ({unreadable.Reason}). It is not overwritten automatically: check it (another host may be mid-write), fix it by hand or restore it.",
                        NeedsAttention: true);
                case MarkerBusy busy:
                    return new VhdRootUnavailable(root, $"the marker file is busy ({busy.Reason}); retrying");
                default:
                    return new VhdRootUnavailable(root, $"the marker file '{VhdRootMarker.FileName}' disappeared while being read");
            }

            var probePath = Path.Combine(root, $".hypervolume-probe-{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose))
            {
                stream.WriteByte(0);
                stream.Flush(flushToDisk: true);
            }

            return new VhdRootReady(root, marker.Marker, marker.Assigned);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return new VhdRootUnavailable(root, $"the folder is not writable: {ex.Message}");
        }
    }
}
