using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>Listing helpers the <c>hypervolume.*</c> collectors share (never following anything, never throwing).</summary>
internal static class SupportFolders
{
    /// <summary>The pool folders directly under the root (canonical names, sorted), or null when it can't be listed.</summary>
    public static IReadOnlyList<string>? PoolFolders(string root)
    {
        try
        {
            return [.. new DirectoryInfo(root).EnumerateDirectories()
                .Where(d => !d.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .Select(d => VolumeFiles.PoolFolderOrNull(d.Name))
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// A folder's files matching <paramref name="pattern"/> (never a reparse point among them); empty when it doesn't exist,
    /// can't be listed, or is itself a reparse point (S3: a junctioned <c>_hosts</c> is never enumerated).
    /// </summary>
    public static IReadOnlyList<string> Files(string folder, string pattern)
    {
        try
        {
            return Directory.Exists(folder) && SupportFiles.FolderProblem(folder) is null
                ? [.. new DirectoryInfo(folder).EnumerateFiles(pattern)
                    .Where(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    .Select(f => f.FullName)
                    .Order(StringComparer.OrdinalIgnoreCase)]
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>An ACL verdict in words (the agent's own check: <c>WindowsPoolKeyAclVerifier</c>).</summary>
    public static string Verdict(PoolKeyAclResult result) => result.Value switch
    {
        PoolKeyAclRestricted => "restricted (SYSTEM and Administrators only)",
        PoolKeyAclTooOpen open => $"TOO OPEN (readable by {string.Join(", ", open.Principals)})",
        PoolKeyAclUnsafe @unsafe => $"UNSAFE (owned by or writable for {string.Join(", ", @unsafe.Principals)})",
        PoolKeyAclUnknown unknown => $"UNKNOWN ({unknown.Reason})",
        _ => "unknown",
    };
}
