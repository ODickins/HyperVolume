using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HyperVolume.Csi.Devices;

/// <summary>
/// The few libc calls the device layer needs. Files are opened with libc <c>open</c>, never <c>File.Open</c>: .NET on
/// Unix takes its own <c>flock</c> to emulate <c>FileShare</c>, which would interfere with <see cref="VolumeLocks"/>,
/// and it can't pass <c>O_EXCL</c> on a block device or <c>O_DIRECT</c>.
/// </summary>
internal static partial class LinuxNative
{
    public const int EBUSY = 16;
    public const int EINTR = 4;
    public const int EWOULDBLOCK = 11;
    public const int ENOENT = 2;

    public const int O_RDONLY = 0;
    public const int O_WRONLY = 1;
    public const int O_RDWR = 2;
    public const int O_CREAT = 0x40;
    public const int O_EXCL = 0x80;
    public const int O_CLOEXEC = 0x80000;
    public const int O_NOFOLLOW = 0x20000;

    public const int LOCK_EX = 2;
    public const int LOCK_NB = 4;
    public const int LOCK_UN = 8;

    /// <summary><c>_IOR(0x12, 114, size_t)</c>: the device size in bytes (same on x86-64 and arm64).</summary>
    public const ulong BLKGETSIZE64 = 0x80081272;

    /// <summary><c>O_DIRECT</c> differs between architectures (asm-generic vs x86).</summary>
    public static int O_DIRECT => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 or Architecture.X86 => 0x4000,
        Architecture.Arm64 or Architecture.Arm => 0x10000,
        var other => throw new PlatformNotSupportedException($"O_DIRECT isn't known for {other}."),
    };

    /// <summary>Opens <paramref name="path"/>; on failure returns null and the errno.</summary>
    public static SafeFileHandle? Open(string path, int flags, out int errno, uint mode = 0)
    {
        while (true)
        {
            var fd = OpenNative(path, flags, mode);
            if (fd >= 0)
            {
                errno = 0;
                return new SafeFileHandle(fd, ownsHandle: true);
            }

            errno = Marshal.GetLastPInvokeError();
            if (errno != EINTR)
            {
                return null;
            }
        }
    }

    /// <summary>The block device's size via <c>BLKGETSIZE64</c>, or the errno.</summary>
    public static bool TryGetSize(SafeFileHandle handle, out long size, out int errno)
    {
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            ulong bytes = 0;
            if (Ioctl(handle.DangerousGetHandle().ToInt32(), BLKGETSIZE64, ref bytes) != 0)
            {
                errno = Marshal.GetLastPInvokeError();
                size = 0;
                return false;
            }

            errno = 0;
            size = checked((long)bytes);
            return true;
        }
        finally
        {
            if (added)
            {
                handle.DangerousRelease();
            }
        }
    }

    /// <summary><c>pread</c> until <paramref name="length"/> bytes are in <paramref name="buffer"/>; false on error or EOF.</summary>
    public static unsafe bool TryReadExactly(SafeFileHandle handle, byte* buffer, int length, long offset, out int errno)
    {
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            var fd = handle.DangerousGetHandle().ToInt32();
            var done = 0;
            while (done < length)
            {
                var read = PRead(fd, buffer + done, (nuint)(length - done), offset + done);
                if (read < 0)
                {
                    errno = Marshal.GetLastPInvokeError();
                    if (errno == EINTR)
                    {
                        continue;
                    }

                    return false;
                }

                if (read == 0)
                {
                    errno = 0;
                    return false;
                }

                done += (int)read;
            }

            errno = 0;
            return true;
        }
        finally
        {
            if (added)
            {
                handle.DangerousRelease();
            }
        }
    }

    /// <summary><c>flock(fd, operation)</c>; false with the errno on failure.</summary>
    public static bool TryFlock(SafeFileHandle handle, int operation, out int errno)
    {
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            while (true)
            {
                if (Flock(handle.DangerousGetHandle().ToInt32(), operation) == 0)
                {
                    errno = 0;
                    return true;
                }

                errno = Marshal.GetLastPInvokeError();
                if (errno != EINTR)
                {
                    return false;
                }
            }
        }
        finally
        {
            if (added)
            {
                handle.DangerousRelease();
            }
        }
    }

    /// <summary><c>realpath(3)</c>: every symlink resolved; null (with the errno) when a component doesn't exist.</summary>
    public static string? RealPath(string path, out int errno)
    {
        var resolved = RealPathNative(path, IntPtr.Zero);
        if (resolved == IntPtr.Zero)
        {
            errno = Marshal.GetLastPInvokeError();
            return null;
        }

        try
        {
            errno = 0;
            return Marshal.PtrToStringUTF8(resolved);
        }
        finally
        {
            Free(resolved);
        }
    }

    /// <summary><c>ST_RDONLY</c> in <see cref="StatVfs.Flag"/>.</summary>
    public const ulong ST_RDONLY = 1;

    public const int EIO = 5;

    /// <summary>
    /// <c>struct statvfs</c> on 64-bit Linux (x86-64 and arm64), glibc and musl alike: eleven 64-bit fields, then 24
    /// bytes glibc calls six spare ints and musl <c>f_type</c> + five reserved ints (112 bytes, same offsets).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct StatVfs
    {
        public ulong BlockSize;
        public ulong FragmentSize;
        public ulong Blocks;
        public ulong BlocksFree;
        public ulong BlocksAvailable;
        public ulong Files;
        public ulong FilesFree;
        public ulong FilesAvailable;
        public ulong FsId;
        public ulong Flag;
        public ulong NameMax;
        private int _spare0;
        private int _spare1;
        private int _spare2;
        private int _spare3;
        private int _spare4;
        private int _spare5;
    }

    /// <summary><c>statvfs(3)</c> on a path (retried on <c>EINTR</c>); false with the errno on failure.</summary>
    public static bool TryStatVfs(string path, out StatVfs stat, out int errno)
    {
        while (true)
        {
            if (StatVfsNative(path, out stat) == 0)
            {
                errno = 0;
                return true;
            }

            errno = Marshal.GetLastPInvokeError();
            if (errno != EINTR)
            {
                return false;
            }
        }
    }

    public static string Describe(int errno) => $"{Marshal.GetPInvokeErrorMessage(errno)} (errno {errno})";

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenNative(string path, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int Ioctl(int fd, ulong request, ref ulong value);

    // pread, not pread64: musl (the Alpine image) has no pread64 symbol, and on 64-bit Linux (x86-64, arm64) off_t is
    // 64-bit in glibc and musl alike, so pread is the 64-bit call everywhere this runs.
    [LibraryImport("libc", EntryPoint = "pread", SetLastError = true)]
    private static unsafe partial nint PRead(int fd, byte* buffer, nuint count, long offset);

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static partial int Flock(int fd, int operation);

    [LibraryImport("libc", EntryPoint = "realpath", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr RealPathNative(string path, IntPtr resolved);

    [LibraryImport("libc", EntryPoint = "statvfs", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int StatVfsNative(string path, out StatVfs stat);

    [LibraryImport("libc", EntryPoint = "free")]
    private static partial void Free(IntPtr pointer);
}
