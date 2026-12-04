using System.Runtime.InteropServices;
using HyperVolume.Agent.Volumes;
using Microsoft.Win32.SafeHandles;

namespace HyperVolume.Agent.Support;

/// <summary>A file read for the snapshot, or why it wasn't.</summary>
public sealed record SharedRead(byte[]? Content, string? Problem, bool Missing = false);

/// <summary>
/// File-system rules every <c>support</c> read under the VHDX root follows (review S3, S4, S8): never through a reparse
/// point; files opened sharing read, write and delete (so the service's own writes and moves never fail because of a
/// snapshot, C6), and the path the handle really reaches checked to be in the folder it was expected in and never in
/// <c>_keys</c> (a junction or hard-to-see redirection is refused, and nothing about a key file, not even its hash, is
/// read). Windows uses <c>GetFinalPathNameByHandle</c>; elsewhere (tests) <c>/proc/self/fd</c> and <c>realpath</c>.
/// </summary>
public static partial class SupportFiles
{
    /// <summary>JSON files the snapshot copies are small; anything larger isn't read.</summary>
    public const int MaxReadBytes = 4 * 1024 * 1024;

    public static bool IsReparsePoint(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Why <paramref name="folder"/> can't be enumerated safely (a reparse point, or not a folder), or null.</summary>
    public static string? FolderProblem(string folder)
    {
        try
        {
            var attributes = File.GetAttributes(folder);
            return attributes.HasFlag(FileAttributes.ReparsePoint) ? "it is a reparse point (a junction or link): not followed"
                : !attributes.HasFlag(FileAttributes.Directory) ? "it is a file, not a folder"
                : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Reads <paramref name="path"/> (at most <see cref="MaxReadBytes"/>) through one handle. Refused: a reparse point; a
    /// handle whose real path isn't directly in <paramref name="expectedFolder"/> (when given); a real path inside any of
    /// <paramref name="forbidden"/> (then nothing is read at all).
    /// </summary>
    public static SharedRead ReadShared(string path, string? expectedFolder = null, IReadOnlyList<string>? forbidden = null) =>
        ReadShared(path, expectedFolder, forbidden, FinalPath);

    /// <param name="finalPath">How a handle's real path is found (tests make it fail).</param>
    internal static SharedRead ReadShared(string path, string? expectedFolder, IReadOnlyList<string>? forbidden, Func<SafeFileHandle, string?> finalPath)
    {
        try
        {
            if (IsReparsePoint(path))
            {
                return new SharedRead(null, "a reparse point (link): not followed, not read");
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (expectedFolder is not null || forbidden is { Count: > 0 })
            {
                // Fail closed: a path that can't be checked isn't read.
                if (finalPath(stream.SafeFileHandle) is not { } final)
                {
                    return new SharedRead(null, "its real path couldn't be checked: not read");
                }

                if (forbidden?.Any(f => IsAtOrUnder(final, f)) == true)
                {
                    return new SharedRead(null, "it resolves into a folder the snapshot never reads (_keys): not read");
                }

                if (expectedFolder is not null && !SamePath(Path.GetDirectoryName(final), CanonicalPath(expectedFolder) ?? expectedFolder))
                {
                    return new SharedRead(null, "it resolves outside its folder (redirected): not read");
                }
            }

            if (stream.Length > MaxReadBytes)
            {
                return new SharedRead(null, $"larger than {MaxReadBytes} bytes; not read");
            }

            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return new SharedRead(memory.ToArray(), null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new SharedRead(null, "does not exist", Missing: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SharedRead(null, ex.Message);
        }
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or inside it, both made canonical first.</summary>
    public static bool IsAtOrUnder(string path, string folder)
    {
        var canonicalFolder = CanonicalPath(folder) ?? VolumeFiles.NormalisePath(folder);
        var canonicalPath = CanonicalPath(path) ?? VolumeFiles.NormalisePath(path) ?? path;
        if (canonicalFolder is null)
        {
            return false;
        }

        var under = canonicalFolder.TrimEnd('\\', '/');
        return SamePath(canonicalPath, canonicalFolder)
            || canonicalPath.StartsWith(under + "\\", StringComparison.OrdinalIgnoreCase)
            || canonicalPath.StartsWith(under + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The same path: normalised (<see cref="VolumeFiles.PathsEqual"/>), or, for <c>\\?\Volume{GUID}\…</c> forms a
    /// handle can report on a CSV (which <c>NormalisePath</c> doesn't take), the same text ignoring case and trailing separators.
    /// </summary>
    internal static bool SamePath(string? a, string? b) =>
        a is not null && b is not null
        && (VolumeFiles.PathsEqual(a, b) || string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The path an existing file or folder really is (links, junctions and mount points resolved), normalised; null when it
    /// doesn't exist or can't be resolved (callers then fall back to the string form).
    /// </summary>
    public static string? CanonicalPath(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var handle = Native.CreateFileW(path, 0, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
                return handle.IsInvalid ? null : FinalPath(handle);
            }

            var resolved = Native.realpath(path, IntPtr.Zero);
            if (resolved == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                return VolumeFiles.NormalisePath(Marshal.PtrToStringUTF8(resolved));
            }
            finally
            {
                Native.free(resolved);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The path an open handle really reaches, normalised; null when it can't be read.</summary>
    public static unsafe string? FinalPath(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (OperatingSystem.IsWindows())
        {
            var buffer = new char[32768];
            fixed (char* chars = buffer)
            {
                var length = Native.GetFinalPathNameByHandleW(handle, chars, (uint)buffer.Length, 0);
                if (length == 0 || length >= buffer.Length)
                {
                    return null;
                }

                // A drive-letter path is normalised; a \\?\Volume{GUID}\ path (a volume with no DOS name, possible on a CSV)
                // is kept as it is, and compared like with like: the expected folder resolves through the same call.
                var raw = new string(buffer, 0, (int)length);
                return VolumeFiles.NormalisePath(raw) ?? raw;
            }
        }

        try
        {
            var link = new FileInfo($"/proc/self/fd/{handle.DangerousGetHandle()}").LinkTarget;
            return link is null ? null : VolumeFiles.NormalisePath(link);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Holds <paramref name="folder"/> open without delete sharing (review S4), so it can't be renamed, deleted or
    /// replaced by a junction while files are written into it by path. Windows only; elsewhere nothing is held.
    /// </summary>
    public static IDisposable HoldFolder(string folder)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new Released();
        }

        var handle = Native.CreateFileW(folder, ListDirectory, ShareReadWrite, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new IOException($"'{folder}' couldn't be held open (error {Marshal.GetLastPInvokeError()})");
        }

        return handle;
    }

    private sealed class Released : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private const uint ShareAll = 7;
    private const uint ShareReadWrite = 3;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint ListDirectory = 1;

    private static unsafe partial class Native
    {
        [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        internal static partial SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        internal static partial uint GetFinalPathNameByHandleW(SafeFileHandle file, char* path, uint length, uint flags);

        [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
        internal static partial IntPtr realpath(string path, IntPtr resolved);

        [LibraryImport("libc")]
        internal static partial void free(IntPtr pointer);
    }
}
