using System.Security;

namespace HyperVolume.Agent.Storage;

public interface IVhdRootProbe
{
    /// <summary>Checks the root synchronously. May block on hung storage; callers apply a timeout.</summary>
    VhdRootCheck Probe(string root);
}

/// <summary>Available = folder exists, contains the marker, and a probe file can be created in it.</summary>
public sealed class VhdRootProbe : IVhdRootProbe
{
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

            var probePath = Path.Combine(root, $".hypervolume-probe-{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose))
            {
                stream.WriteByte(0);
                stream.Flush(flushToDisk: true);
            }

            return new VhdRootReady(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return new VhdRootUnavailable(root, $"the folder is not writable: {ex.Message}");
        }
    }
}
