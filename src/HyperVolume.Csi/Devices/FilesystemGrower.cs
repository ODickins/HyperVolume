namespace HyperVolume.Csi.Devices;

public sealed record Grown(string FsType);

public sealed record GrowFailed(string Reason);

public union GrowResult(Grown, GrowFailed);

/// <summary>
/// Grows a mounted filesystem to fill its (already larger) device: xfs through its mount point (<c>xfs_growfs</c> works
/// only on a mounted filesystem), ext4 through its device (<c>resize2fs</c> finds the mount itself and resizes online).
/// Both are no-ops when the filesystem already fills the device.
/// </summary>
public interface IFilesystemGrower
{
    Task<GrowResult> GrowAsync(string fsType, string devicePath, string mountPoint, CancellationToken cancellationToken);
}

public sealed class FilesystemGrower(IExec exec) : IFilesystemGrower
{
    /// <summary>Online growth of a large filesystem writes new allocation groups / block groups; generous.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    /// <summary>The tool and its arguments for <paramref name="fsType"/>, or null for a filesystem we don't grow.</summary>
    public static (string Tool, IReadOnlyList<string> Arguments)? For(string fsType, string devicePath, string mountPoint) => fsType switch
    {
        "xfs" => (KnownTools.XfsGrowfs, [mountPoint]),
        "ext4" => (KnownTools.Resize2fs, [devicePath]),
        _ => null,
    };

    public async Task<GrowResult> GrowAsync(string fsType, string devicePath, string mountPoint, CancellationToken cancellationToken)
    {
        if (For(fsType, devicePath, mountPoint) is not var (tool, arguments))
        {
            return new GrowFailed($"{fsType} isn't a filesystem this driver grows");
        }

        var result = await exec.RunAsync(tool, arguments, Timeout, cancellationToken).ConfigureAwait(false);
        return result.Value is ExecCompleted { ExitCode: 0 } ? new Grown(fsType) : new GrowFailed(result.Describe(tool));
    }
}
