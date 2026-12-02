using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Checkpoints;

/// <summary>
/// Hyper-V writes a checkpoint's differencing disk next to its parent as <c>&lt;parent name&gt;_&lt;GUID&gt;.avhdx</c>
/// (<c>.avhd</c> for VHD). In a pool folder that's <c>pvc-x_6F1C…E2.avhdx</c>. The agent never removes, merges,
/// deletes or modifies these files.
/// </summary>
public static class CheckpointFiles
{
    public static readonly IReadOnlyList<string> Extensions = [".avhdx", ".avhd"];

    public static bool IsCheckpointDiskPath(string? path) =>
        path is not null && Extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// <c>&lt;valid volume name&gt;_&lt;GUID&gt;.avhdx</c> → the volume name it claims as parent. Only a claim: the real
    /// parent is confirmed through Hyper-V (<see cref="CheckpointInspector"/>).
    /// </summary>
    public static bool TryParseChild(string fileName, out string volumeName)
    {
        volumeName = "";
        var extension = Extensions.FirstOrDefault(e => fileName.EndsWith(e, StringComparison.OrdinalIgnoreCase));
        if (extension is null)
        {
            return false;
        }

        var stem = fileName[..^extension.Length];
        var separator = stem.LastIndexOf('_');
        if (separator <= 0 || !Guid.TryParse(stem[(separator + 1)..], out _))
        {
            return false;
        }

        if (VolumeNames.Validate(stem[..separator]).Value is not ValidVolumeName valid)
        {
            return false;
        }

        volumeName = valid.Name;
        return true;
    }
}
