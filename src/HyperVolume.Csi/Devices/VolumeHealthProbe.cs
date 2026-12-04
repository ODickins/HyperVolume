using HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Devices;

/// <summary>What <c>statvfs</c> says about a mounted filesystem (bytes and inodes; CSI <c>VolumeUsage</c>).</summary>
public sealed record FilesystemUsage(long TotalBytes, long AvailableBytes, long UsedBytes, long TotalInodes, long FreeInodes, long UsedInodes, bool ReadOnly);

/// <summary><c>statvfs</c> failed: <paramref name="Errno"/> <c>EIO</c> means the filesystem has shut down (xfs after errors).</summary>
public sealed record FilesystemStatFailed(int Errno, string Reason)
{
    public bool IsIoError => Errno == LinuxNative.EIO;
}

public union FilesystemStatResult(FilesystemUsage, FilesystemStatFailed);

/// <summary>NodeGetVolumeStats' only I/O besides the mount table: <c>statvfs</c> and "does this block device still exist".</summary>
public interface IVolumeHealthProbe
{
    FilesystemStatResult Stat(string path);

    /// <summary><c>/sys/dev/block/&lt;major&gt;:&lt;minor&gt;</c> exists: the kernel still has the device (a removed SCSI disk is gone).</summary>
    bool DeviceExists(DeviceNumber device);
}

public sealed class LinuxVolumeHealthProbe(string sysfsRoot = "/sys") : IVolumeHealthProbe
{
    public FilesystemStatResult Stat(string path)
    {
        if (!LinuxNative.TryStatVfs(path, out var stat, out var errno))
        {
            return new FilesystemStatFailed(errno, LinuxNative.Describe(errno));
        }

        var unit = stat.FragmentSize != 0 ? stat.FragmentSize : stat.BlockSize;
        return new FilesystemUsage(
            TotalBytes: Clamp(stat.Blocks * unit),
            AvailableBytes: Clamp(stat.BlocksAvailable * unit),
            UsedBytes: Clamp((stat.Blocks - stat.BlocksFree) * unit),
            TotalInodes: Clamp(stat.Files),
            FreeInodes: Clamp(stat.FilesFree),
            UsedInodes: Clamp(stat.Files - stat.FilesFree),
            ReadOnly: (stat.Flag & LinuxNative.ST_RDONLY) != 0);
    }

    public bool DeviceExists(DeviceNumber device) => Directory.Exists(Path.Combine(sysfsRoot, "dev", "block", $"{device.Major}:{device.Minor}"));

    private static long Clamp(ulong value) => value > long.MaxValue ? long.MaxValue : (long)value;
}
