using HyperVolume.Agent.Pools;

namespace HyperVolume.Agent.Volumes;

public enum VolumeFileKind
{
    /// <summary>Not a <c>.vhdx</c> or <c>.lease</c> file; ignored silently.</summary>
    Other,
    Disk,
    Lease,
}

/// <summary>A file inside a pool folder. <see cref="Name"/> is null (and <see cref="InvalidReason"/> set) for an invalid volume name.</summary>
public sealed record VolumeFileName(VolumeFileKind Kind, string? Name, string? InvalidReason);

/// <summary>The volume file exists.</summary>
public sealed record VolumeFileFound;

/// <summary>The file system confirmed there is no such file (or no folder).</summary>
public sealed record VolumeFileNotFound;

/// <summary>
/// The stat itself failed (I/O error, access denied, CSV metadata hiccup): whether the file exists is unknown.
/// <paramref name="Win32Error"/> is the Win32 error code from the exception's HRESULT when it carries one (e.g. 59,
/// <c>ERROR_UNEXP_NET_ERR</c>; 121, <c>ERROR_SEM_TIMEOUT</c>), else null.
/// </summary>
public sealed record VolumeFileStatFailed(string Reason, int? Win32Error = null);

/// <summary>Whether a volume file exists, telling "not found" from "can't tell" (V3-001; <see cref="File.Exists(string)"/> is false for both).</summary>
public union VolumeFileStat(VolumeFileFound, VolumeFileNotFound, VolumeFileStatFailed);

/// <summary>
/// Layout of the VHDX root, which is the volume database: <c>VhdRoot\&lt;pool&gt;\&lt;name&gt;.vhdx</c> is a managed
/// volume and <c>&lt;name&gt;.lease</c> beside it is its lease. Files directly in VhdRoot, folders that aren't pool
/// folders, sub-folders of pools and invalid names are not managed.
/// </summary>
public static class VolumeFiles
{
    public const string DiskExtension = ".vhdx";
    public const string LeaseExtension = ".lease";

    /// <summary>Above this, some Windows tools and APIs without long-path support fail on the files.</summary>
    public const int MaxSafePathLength = 240;

    /// <summary><c>VhdRoot\&lt;longest pool&gt;\&lt;128-char name&gt;.lease</c>: the longest path the agent can produce.</summary>
    public static int WorstCaseLeasePathLength(string root, int longestPoolFolder) =>
        Path.TrimEndingDirectorySeparator(root).Length + 1 + longestPoolFolder + 1 + VolumeNames.MaxLength + LeaseExtension.Length;

    /// <summary>
    /// Stats <paramref name="path"/>: only <c>FileNotFound</c>/<c>DirectoryNotFound</c> is a confirmed "not found"; any
    /// other I/O or access error is <see cref="VolumeFileStatFailed"/>. Modelled on <c>PoolKeyStore.Stat</c> (R3-008).
    /// <b>Verify on a real host</b> which errors a CSV reports for a missing file while it is redirected or pausing.
    /// </summary>
    public static VolumeFileStat Stat(string path)
    {
        try
        {
            // GetAttributes throws FileNotFound/DirectoryNotFound for a missing file and the real error otherwise.
            _ = File.GetAttributes(path);
            return new VolumeFileFound();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new VolumeFileNotFound();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new VolumeFileStatFailed(ex.Message, Win32ErrorOf(ex));
        }
    }

    /// <summary>
    /// The Win32 error code an I/O exception carries (<c>HRESULT_FROM_WIN32</c>: facility 7), or 5
    /// (<c>ERROR_ACCESS_DENIED</c>) for <see cref="UnauthorizedAccessException"/>; null when there is none.
    /// </summary>
    public static int? Win32ErrorOf(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        const int FacilityWin32 = 7;
        if (ex is UnauthorizedAccessException)
        {
            return 5;
        }

        var hresult = ex.HResult;
        return ((hresult >> 16) & 0x1FFF) == FacilityWin32 ? hresult & 0xFFFF : null;
    }

    public static string DiskFileName(string name) => name + DiskExtension;

    /// <summary>
    /// The file name of <paramref name="path"/> without any folder, splitting on both <c>\</c> and <c>/</c> whatever the OS
    /// (Hyper-V reports Windows paths). What a reply to a VM may say about a file: never the folder it lives in.
    /// </summary>
    public static string FileNameOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var trimmed = path.TrimEnd('\\', '/');
        var cut = trimmed.LastIndexOfAny(['\\', '/']);
        return cut < 0 ? trimmed : trimmed[(cut + 1)..];
    }

    public static string LeaseFileName(string name) => name + LeaseExtension;

    public static string PoolPath(string root, string pool) => Path.Combine(root, pool);

    public static string DiskPath(string root, VolumeKey key) => Path.Combine(root, key.Pool, DiskFileName(key.Name));

    public static string LeasePath(string root, VolumeKey key) => Path.Combine(root, key.Pool, LeaseFileName(key.Name));

    /// <summary>Classifies a file name found in a pool folder. Extensions match case-insensitively; names must be valid exactly as written.</summary>
    public static VolumeFileName Parse(string fileName)
    {
        var kind = fileName.EndsWith(DiskExtension, StringComparison.OrdinalIgnoreCase) ? VolumeFileKind.Disk
            : fileName.EndsWith(LeaseExtension, StringComparison.OrdinalIgnoreCase) ? VolumeFileKind.Lease
            : VolumeFileKind.Other;
        if (kind == VolumeFileKind.Other)
        {
            return new VolumeFileName(kind, null, null);
        }

        var name = fileName[..^(kind == VolumeFileKind.Disk ? DiskExtension.Length : LeaseExtension.Length)];
        return VolumeNames.Validate(name).Value switch
        {
            ValidVolumeName valid => new VolumeFileName(kind, valid.Name, null),
            InvalidVolumeName invalid => new VolumeFileName(kind, null, invalid.Reason),
            _ => new VolumeFileName(kind, null, "unknown"),
        };
    }

    /// <summary>
    /// <c>_config</c> (cluster.json), <c>_hosts</c> (host status files), <c>_keys</c> (pool keys) and <c>_support</c>
    /// (support snapshots): HyperVolume's own, never pools or volumes.
    /// </summary>
    public const string ConfigFolder = "_config";

    public const string HostsFolder = "_hosts";

    /// <summary>The pools' key files (see <c>Auth.PoolKeyFiles</c>): <c>_keys\&lt;pool folder&gt;.json</c>.</summary>
    public const string KeysFolder = "_keys";

    /// <summary>
    /// <c>support snapshot</c>'s output (<c>_support\&lt;HOST&gt;_&lt;UTC&gt;\</c>; see <c>Support.SupportPaths</c>). Never
    /// scanned, listed or warned about; the agent never writes or deletes anything in it.
    /// </summary>
    public const string SupportFolder = "_support";

    /// <summary>
    /// Shared (OCFS2, VHD Set) volumes, plan 07 (<c>_shared\&lt;pool folder&gt;\&lt;name&gt;\</c>; see
    /// <c>Shared.SharedVolumeFiles</c>). Never a pool, never scanned for exclusive volumes or leases.
    /// </summary>
    public const string SharedFolder = "_shared";

    public static readonly IReadOnlyList<string> ReservedFolders = [ConfigFolder, HostsFolder, KeysFolder, SupportFolder, SharedFolder];

    /// <summary>
    /// The pool's key file before keys moved to <c>_keys</c> (Hyper-V re-permissions a pool folder when it attaches a
    /// disk from it, which opened the key up). Never read or trusted; still reserved, so scans skip it.
    /// </summary>
    public const string LegacyPoolKeyFileName = "_pool.json";

    /// <summary>The old key rotation lock beside <see cref="LegacyPoolKeyFileName"/>. Never used; still reserved.</summary>
    public const string LegacyPoolKeyLockFileName = "_pool.lock";

    /// <summary>The cross-host quota lock (see <c>Pools.PoolQuotaLock</c>).</summary>
    public const string QuotaLockFileName = "_quota.lock";

    /// <summary>
    /// HyperVolume's own files in a pool folder: never volumes, leases, orphans or usage, never listed or warned about.
    /// Volume names can't start with <c>_</c> anyway; this makes the rule explicit wherever a pool folder is scanned.
    /// </summary>
    public static readonly IReadOnlyList<string> ReservedFiles = [LegacyPoolKeyFileName, LegacyPoolKeyLockFileName, QuotaLockFileName];

    public static bool IsReservedFile(string fileName) =>
        ReservedFiles.Any(r => string.Equals(r, fileName, StringComparison.OrdinalIgnoreCase));

    public static bool IsReservedFolder(string folderName) =>
        ReservedFolders.Any(r => string.Equals(r, folderName, StringComparison.OrdinalIgnoreCase));

    public static string ConfigFolderPath(string root) => Path.Combine(root, ConfigFolder);

    public static string HostsFolderPath(string root) => Path.Combine(root, HostsFolder);

    public static string KeysFolderPath(string root) => Path.Combine(root, KeysFolder);

    public static string SupportFolderPath(string root) => Path.Combine(root, SupportFolder);

    public static string SharedFolderPath(string root) => Path.Combine(root, SharedFolder);

    /// <summary>Canonical pool folder name for a folder found under the root, or null if it isn't a pool folder.</summary>
    public static string? PoolFolderOrNull(string folderName)
    {
        if (IsReservedFolder(folderName))
        {
            return null;
        }

        if (string.Equals(folderName, PoolNames.DefaultFolder, StringComparison.OrdinalIgnoreCase))
        {
            return PoolNames.DefaultFolder;
        }

        return PoolNames.IsPoolFolderName(folderName) ? folderName : null;
    }

    /// <summary>
    /// True when <paramref name="diskPath"/> (as Hyper-V reports it) is a managed volume: its folder is a pool folder
    /// directly under <paramref name="root"/> and its file is <c>&lt;valid name&gt;.vhdx</c>. Hyper-V may report a
    /// different letter case than the file on disk (NTFS is case-insensitive), so ASCII case is folded first.
    /// </summary>
    public static bool TryGetManagedVolume(string root, string diskPath, out VolumeKey key)
    {
        key = default;
        var normalisedDisk = NormalisePath(diskPath);
        var poolDirectory = Path.GetDirectoryName(normalisedDisk);
        var parent = Path.GetDirectoryName(poolDirectory);
        if (normalisedDisk is null || poolDirectory is null || parent is null || !PathsEqual(parent, root))
        {
            return false;
        }

        var pool = AsciiLower(Path.GetFileName(poolDirectory)) is { } folder ? PoolFolderOrNull(folder) : null;
        var file = AsciiLower(Path.GetFileName(normalisedDisk));
        if (pool is null || file is null || Parse(file) is not { Kind: VolumeFileKind.Disk, Name: { } name })
        {
            return false;
        }

        key = new VolumeKey(pool, name);
        return true;
    }

    /// <summary>Case-insensitive comparison after normalising both paths.</summary>
    public static bool PathsEqual(string? left, string? right)
    {
        var a = NormalisePath(left);
        var b = NormalisePath(right);
        return a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Full path without <c>\\?\</c> (or <c>\\?\UNC\</c>) prefix and without trailing separators.
    /// Returns null for paths that cannot be normalised.
    /// </summary>
    public static string? NormalisePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.Trim();
        if (trimmed.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = @"\\" + trimmed[8..];
        }
        else if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal) || trimmed.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            trimmed = trimmed[4..];
        }

        try
        {
            if (!Path.IsPathFullyQualified(trimmed))
            {
                return null;
            }

            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>Lowercases ASCII letters only; null if the text has any non-ASCII character.</summary>
    private static string? AsciiLower(string text)
    {
        foreach (var c in text)
        {
            if (!char.IsAscii(c))
            {
                return null;
            }
        }

        return text.ToLowerInvariant();
    }
}
