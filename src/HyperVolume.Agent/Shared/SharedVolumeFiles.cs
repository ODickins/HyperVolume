using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Shared;

/// <summary>A path Hyper-V reports that is a shared volume's disk: its <c>disk.vhds</c>, or a VHD Set member <c>.avhdx</c>.</summary>
public sealed record SharedDiskPath(SharedVolumeKey Key, bool IsMember);

/// <summary>
/// Naming and layout of shared volumes (plan 07 D1): <c>VhdRoot\_shared\&lt;pool folder&gt;\&lt;name&gt;\</c> with fixed
/// names: <c>disk.vhds</c>, its member <c>disk_&lt;GUID&gt;.avhdx</c>, <c>volume.json</c>, <c>volume.lock</c> and one holder
/// lease <c>&lt;vmId&gt;.lease</c> per VM. The heartbeat volume lives in <c>_o2hb</c> (no CSI name can start with
/// <c>_</c>), which also holds the pool's OCFS2 cluster record <c>cluster.json</c>. Names are validated, never sanitised.
/// </summary>
public static class SharedVolumeFiles
{
    public const string SharedFolder = VolumeFiles.SharedFolder;

    /// <summary>The heartbeat volume's folder (and its <see cref="SharedVolumeKey.Name"/>).</summary>
    public const string HeartbeatName = "_o2hb";

    public const string DiskFileName = "disk.vhds";

    public const string RecordFileName = "volume.json";

    public const string LockFileName = "volume.lock";

    public const string ClusterRecordFileName = "cluster.json";

    public const string LeaseExtension = ".lease";

    public const string TempExtension = ".tmp";

    /// <summary>The longest shared volume name the agent accepts (the OCFS2 driver hashes longer CSI names, D10).</summary>
    public const int MaxNameLength = 85;

    private const string MemberPrefix = "disk_";
    private const string MemberExtension = ".avhdx";

    /// <summary>Why <paramref name="name"/> isn't a valid shared volume name, or null when it is.</summary>
    public static string? ValidateName(string? name)
    {
        if (VolumeNames.Validate(name).Value is InvalidVolumeName invalid)
        {
            return invalid.Reason;
        }

        return name!.Length > MaxNameLength ? $"shared volume names are at most {MaxNameLength} characters" : null;
    }

    public static string SharedRoot(string root) => VolumeFiles.SharedFolderPath(root);

    public static string PoolFolder(string root, string pool) => Path.Combine(SharedRoot(root), pool);

    public static string VolumeFolder(string root, SharedVolumeKey key) => Path.Combine(PoolFolder(root, key.Pool), key.Name);

    public static string DiskPath(string root, SharedVolumeKey key) => Path.Combine(VolumeFolder(root, key), DiskFileName);

    public static string RecordPath(string root, SharedVolumeKey key) => Path.Combine(VolumeFolder(root, key), RecordFileName);

    public static string ClusterRecordPath(string root, string pool) => Path.Combine(VolumeFolder(root, SharedVolumeKey.Heartbeat(pool)), ClusterRecordFileName);

    public static string HolderLeaseFileName(Guid vmId) => vmId.ToString("D") + LeaseExtension;

    /// <summary>A holder lease file's VM ID, or null when the name isn't <c>&lt;GUID&gt;.lease</c>.</summary>
    public static Guid? HolderOf(string fileName) =>
        fileName.EndsWith(LeaseExtension, StringComparison.OrdinalIgnoreCase)
        && Guid.TryParseExact(fileName[..^LeaseExtension.Length], "D", out var vm) ? vm : null;

    /// <summary><c>disk_&lt;GUID&gt;.avhdx</c>: the only member name a VHD Set made by the agent can have.</summary>
    public static bool IsMemberFileName(string fileName) =>
        fileName.StartsWith(MemberPrefix, StringComparison.OrdinalIgnoreCase)
        && fileName.EndsWith(MemberExtension, StringComparison.OrdinalIgnoreCase)
        && Guid.TryParse(fileName[MemberPrefix.Length..^MemberExtension.Length], out _);

    /// <summary>True when <paramref name="path"/> lies under <c>VhdRoot\_shared\</c> (case-insensitive, after normalising).</summary>
    public static bool IsUnderShared(string root, string? path)
    {
        var shared = VolumeFiles.NormalisePath(SharedRoot(root));
        var normalised = VolumeFiles.NormalisePath(path);
        return shared is not null && normalised is not null
            && normalised.StartsWith(shared + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The shared volume a disk path belongs to: <c>VhdRoot\_shared\&lt;pool folder&gt;\&lt;name or _o2hb&gt;\disk.vhds</c>,
    /// or the member <c>disk_&lt;GUID&gt;.avhdx</c> in the same folder. Anything else (deeper, shallower, another file,
    /// an invalid pool folder or name) is null. ASCII case is folded first: Hyper-V may report another case (NTFS).
    /// </summary>
    public static SharedDiskPath? ParseDisk(string root, string? path)
    {
        var normalised = VolumeFiles.NormalisePath(path);
        var volumeFolder = Path.GetDirectoryName(normalised);
        var poolFolder = Path.GetDirectoryName(volumeFolder);
        var sharedFolder = Path.GetDirectoryName(poolFolder);
        if (normalised is null || volumeFolder is null || poolFolder is null || sharedFolder is null
            || !VolumeFiles.PathsEqual(sharedFolder, SharedRoot(root)))
        {
            return null;
        }

        var file = Path.GetFileName(normalised);
        var isMember = IsMemberFileName(file);
        if (!isMember && !string.Equals(file, DiskFileName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var pool = AsciiLower(Path.GetFileName(poolFolder)) is { } folderName ? VolumeFiles.PoolFolderOrNull(folderName) : null;
        var name = AsciiLower(Path.GetFileName(volumeFolder));
        if (pool is null || name is null || (name != HeartbeatName && ValidateName(name) is not null))
        {
            return null;
        }

        return new SharedDiskPath(new SharedVolumeKey(pool, name), isMember);
    }

    /// <summary>
    /// A path a shared removal may act on: the volume's <c>disk.vhds</c>, or a member <c>disk_&lt;GUID&gt;.avhdx</c> whose file
    /// name <paramref name="recordedMembers"/> (its <c>volume.json</c>) records. Never any other <c>.avhdx</c>.
    /// </summary>
    public static bool IsRemovable(string root, string? path, IReadOnlyCollection<string> recordedMembers) =>
        ParseDisk(root, path) switch
        {
            { IsMember: false } => true,
            { IsMember: true } => recordedMembers.Contains(Path.GetFileName(VolumeFiles.NormalisePath(path)!), StringComparer.OrdinalIgnoreCase),
            _ => false,
        };

    /// <summary>True when <paramref name="path"/> is a reparse point (junction, symlink), or can't be checked: walks never follow one.</summary>
    public static bool IsReparsePoint(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// The subfolders of <paramref name="folder"/> that aren't reparse points, or null when <paramref name="folder"/> itself
    /// is one or can't be listed. A missing folder has none.
    /// </summary>
    public static IReadOnlyList<string>? SafeSubfolders(string folder)
    {
        try
        {
            if (IsReparsePoint(folder))
            {
                return null;
            }

            return [.. Directory.EnumerateDirectories(folder).Where(d => !IsReparsePoint(d)).Order(StringComparer.Ordinal)];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The files a volume folder may hold: <c>disk.vhds</c>, the recorded members, <c>volume.json</c>, <c>volume.lock</c>,
    /// holder leases, the agent's own write temps (<c>volume.json.*.tmp</c>, <c>cluster.json.*.tmp</c>) and, in
    /// <c>_o2hb</c>, the cluster record. Anything else is unexpected (the shared delete refuses).
    /// </summary>
    public static bool IsKnownFile(string fileName, IReadOnlyCollection<string> recordedMembers, bool heartbeat)
    {
        if (string.Equals(fileName, DiskFileName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, RecordFileName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, LockFileName, StringComparison.OrdinalIgnoreCase)
            || HolderOf(fileName) is not null
            || IsTempOf(fileName, RecordFileName)
            || recordedMembers.Contains(fileName, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        return heartbeat && (string.Equals(fileName, ClusterRecordFileName, StringComparison.OrdinalIgnoreCase) || IsTempOf(fileName, ClusterRecordFileName));
    }

    /// <summary>A temp file the agent writes before moving it over <paramref name="target"/>: <c>&lt;target&gt;.&lt;guid&gt;.tmp</c>.</summary>
    public static bool IsTempOf(string fileName, string target) =>
        fileName.StartsWith(target + ".", StringComparison.OrdinalIgnoreCase) && fileName.EndsWith(TempExtension, StringComparison.OrdinalIgnoreCase);

    public static string TempPathFor(string path) => $"{path}.{Guid.NewGuid():N}{TempExtension}";

    /// <summary>
    /// Evidence that the pool has shared volumes (<c>pool remove</c>, <c>PoolKeyStore.InUse</c>): anything in
    /// <c>_shared\&lt;pool&gt;</c>. Null when that folder doesn't exist (or is empty): exactly today's answer. A listing that
    /// fails with anything but not-found counts as in use (as an unlistable pool folder does).
    /// </summary>
    public static string? PoolInUse(string root, string pool)
    {
        var folder = PoolFolder(root, pool);
        try
        {
            var entry = Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).FirstOrDefault();
            return entry is null ? null : $"the shared volume folder contains '{entry}'";
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"the shared volume folder can't be listed: {ex.Message}";
        }
    }

    /// <summary>Length of <c>VhdRoot\_shared\&lt;longest pool&gt;\&lt;85-char name&gt;\disk_&lt;GUID&gt;.avhdx</c>.</summary>
    public static int WorstCaseMemberPathLength(string root, int longestPoolFolder) =>
        Path.TrimEndingDirectorySeparator(root).Length + 1 + SharedFolder.Length + 1 + longestPoolFolder + 1 + MaxNameLength + 1
        + MemberPrefix.Length + 36 + MemberExtension.Length;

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
