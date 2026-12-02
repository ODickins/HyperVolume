using System.ComponentModel;
using System.Runtime.InteropServices;

namespace HyperVolume.Agent.Storage;

/// <param name="TotalBytes">Size of the volume holding the path.</param>
/// <param name="FreeBytes">Free bytes available to the agent's account on that volume.</param>
public sealed record DiskSpace(long TotalBytes, long FreeBytes);

public sealed record DiskSpaceUnavailable(string Reason);

public union DiskSpaceResult(DiskSpace, DiskSpaceUnavailable);

/// <summary>Size and free space of the volume holding a path.</summary>
public interface IDiskSpaceProbe
{
    DiskSpaceResult Measure(string path);
}

/// <summary>
/// <c>GetDiskFreeSpaceEx</c> on the path itself. Unlike <see cref="DriveInfo"/> (drive letter only) it follows volume
/// mount points, so <c>C:\ClusterStorage\Volume1\...</c> reports the CSV, not the system drive.
/// </summary>
public sealed class Win32DiskSpaceProbe : IDiskSpaceProbe
{
    public DiskSpaceResult Measure(string path)
    {
        // The API wants a directory; a trailing separator is accepted and avoids any doubt about mount-point roots.
        var directory = Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
        if (!NativeMethods.GetDiskFreeSpaceExW(directory, out var freeToCaller, out var total, out _))
        {
            return new DiskSpaceUnavailable($"GetDiskFreeSpaceEx({path}) failed: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");
        }

        return new DiskSpace(ToLong(total), ToLong(freeToCaller));
    }

    private static long ToLong(ulong value) => value > long.MaxValue ? long.MaxValue : (long)value;

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetDiskFreeSpaceExW(string directoryName, out ulong freeBytesAvailableToCaller, out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);
    }
}
