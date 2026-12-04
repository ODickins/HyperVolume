using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Support;

/// <summary>
/// The scrubber's keys, and what couldn't be loaded. <see cref="SkippedPools"/> names pools (never keys) whose key file
/// couldn't be read; <see cref="Rejected"/> counts candidate keys refused (implausible, or from a file or folder someone
/// other than SYSTEM/Administrators can write or owns); <see cref="Problem"/> says why no key at all could be loaded
/// (the root unavailable, <c>_keys</c> untrusted or not answering). Recorded in <c>manifest.json</c> and warned about.
/// </summary>
/// <param name="LegacyNotUsed">
/// Legacy <c>&lt;pool&gt;\_pool.json</c> files not used because their pool folder isn't admin-only: on a real host Hyper-V
/// always grants VMs access to a pool folder, so this is expected, not a sign of planting.
/// </param>
public sealed record SupportKeyLoad(KeyScrubber Scrubber, int PoolsLoaded, IReadOnlyList<string> SkippedPools, int Rejected = 0, string? Problem = null, int LegacyNotUsed = 0)
{
    /// <summary>Every warning this load gives (console, <c>summary.txt</c>, <c>pack.txt</c>). Never a key.</summary>
    public IEnumerable<string> Warnings()
    {
        if (Problem is { } problem)
        {
            yield return problem;
        }

        foreach (var pool in SkippedPools)
        {
            yield return $"the key of pool {pool} couldn't be read, so it couldn't be scrubbed";
        }

        if (Rejected > 0)
        {
            yield return $"{Rejected} key candidate(s) were not used for scrubbing: implausible as a key, or in a file or folder someone other than SYSTEM/Administrators can write (planted?)";
        }

        if (LegacyNotUsed > 0)
        {
            yield return $"{LegacyNotUsed} legacy key(s) in a pool folder not used for scrubbing: the folder isn't admin-only (Hyper-V grants VMs access); keys never reach logs by design";
        }
    }
}

/// <summary>
/// Loads every pool's current and previous key for <see cref="KeyScrubber"/> (decision 5): each <c>_keys\&lt;pool&gt;.json</c>
/// (through <see cref="PoolKeyFiles.Read"/>, sharing read, write and delete), any rotation temp file beside them, and a
/// legacy <c>&lt;pool&gt;\_pool.json</c> (never trusted by the agent, but it may still hold an old key). Only from files
/// and folders nobody but SYSTEM/Administrators can write or owns (the agent's own key ACL check), never through a
/// reparse point, and only plausible keys (<see cref="IsPlausible"/>): a planted one-letter "key" would otherwise erase
/// that letter from the whole bundle. In memory only: the keys go straight into the scrubber and are never logged,
/// written or returned. Read-only.
/// </summary>
public static class SupportKeys
{
    /// <summary>Shorter non-GUID values aren't taken as keys (the agent's keys are GUIDs: <see cref="PoolKeyFiles.NewKey"/>).</summary>
    public const int MinKeyLength = 32;

    /// <summary>A GUID (any format <see cref="Guid.TryParse(string?, out Guid)"/> accepts), or at least <see cref="MinKeyLength"/> characters.</summary>
    public static bool IsPlausible(string? key) => key is not null && (Guid.TryParse(key, out _) || key.Length >= MinKeyLength);

    /// <param name="rootProblem">Why the root can't be read, when <paramref name="root"/> is null.</param>
    public static SupportKeyLoad Load(string? root, IPoolKeyAclVerifier acl, string? rootProblem = null)
    {
        ArgumentNullException.ThrowIfNull(acl);
        if (root is null)
        {
            return new SupportKeyLoad(KeyScrubber.None, 0, [], 0,
                $"no pool key could be loaded ({rootProblem ?? "no VHDX root"}), so nothing was scrubbed for keys");
        }

        var keys = new List<string>();
        var skipped = new List<string>();
        var loaded = 0;
        var rejected = 0;
        var legacyNotUsed = 0;
        var folder = VolumeFiles.KeysFolderPath(root);
        string? problem = null;
        IReadOnlyList<string> files = [];
        if (Directory.Exists(folder) || File.Exists(folder))
        {
            if (IsReparsePoint(folder))
            {
                problem = $"{VolumeFiles.KeysFolder} is a reparse point (not followed): no pool key was loaded, so nothing was scrubbed for keys";
            }
            else if (acl.VerifyKeysFolder(folder).Value is PoolKeyAclUnsafe or PoolKeyAclUnknown)
            {
                problem = $"{VolumeFiles.KeysFolder} can be written by or is owned by someone other than SYSTEM/Administrators (or its ACL can't be read): its keys were not used for scrubbing";
            }
            else if (SafeFiles(folder) is { } listed)
            {
                files = listed;
            }
            else
            {
                problem = $"{VolumeFiles.KeysFolder} couldn't be listed: no pool key was loaded, so nothing was scrubbed for keys";
            }
        }

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (IsReparsePoint(file))
            {
                rejected++;
                continue;
            }

            if (name.EndsWith(PoolKeyFiles.KeyExtension, StringComparison.OrdinalIgnoreCase))
            {
                var pool = name[..^PoolKeyFiles.KeyExtension.Length];
                switch (PoolKeyFiles.Read(VolumeFiles.PoolPath(root, pool), acl.Verify).Value)
                {
                    case PoolKeyFound { Acl: { } verdict } when verdict.Value is PoolKeyAclUnsafe or PoolKeyAclUnknown:
                        rejected++;
                        break;
                    case PoolKeyFound found:
                        rejected += Add(keys, found.Key);
                        loaded++;
                        break;
                    case PoolKeyMissing:
                        break;
                    default:
                        skipped.Add(pool);
                        break;
                }
            }
            else if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                // A rotation's new key before it was moved into place (or left by a crash).
                rejected += AddFrom(keys, file, acl);
            }
        }

        foreach (var poolFolder in SafeDirectories(root))
        {
            var legacy = Path.Combine(poolFolder, VolumeFiles.LegacyPoolKeyFileName);
            if (VolumeFiles.PoolFolderOrNull(Path.GetFileName(poolFolder)) is null || !File.Exists(legacy))
            {
                continue;
            }

            // A pool-shaped folder anyone could have created: its legacy file counts only if nobody else can write either.
            if (IsReparsePoint(poolFolder))
            {
                rejected++;
                continue;
            }

            if (acl.VerifyKeysFolder(poolFolder).Value is PoolKeyAclUnsafe or PoolKeyAclUnknown)
            {
                legacyNotUsed++;
                continue;
            }

            rejected += AddFrom(keys, legacy, acl);
        }

        return new SupportKeyLoad(new KeyScrubber(keys), loaded, skipped, rejected, problem, legacyNotUsed);
    }

    /// <summary>Adds the plausible keys; returns how many candidates were refused.</summary>
    private static int Add(List<string> keys, PoolKey key)
    {
        var refused = 0;
        foreach (var candidate in new[] { key.AuthKey, key.PreviousAuthKey }.OfType<string>())
        {
            if (IsPlausible(candidate))
            {
                keys.Add(candidate);
            }
            else
            {
                refused++;
            }
        }

        return refused;
    }

    /// <summary>Reads a key file (temp or legacy) through one handle, its ACL checked on that handle; returns refusals.</summary>
    private static int AddFrom(List<string> keys, string path, IPoolKeyAclVerifier acl)
    {
        try
        {
            if (IsReparsePoint(path))
            {
                return 1;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 64 * 1024)
            {
                return 0;
            }

            if (acl.Verify(stream).Value is PoolKeyAclUnsafe or PoolKeyAclUnknown)
            {
                return 1;
            }

            stream.Position = 0;
            using var reader = new StreamReader(stream);
            return PoolKeyFiles.Parse(reader.ReadToEnd(), path).Value is PoolKeyFound found ? Add(keys, found.Key) : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static bool IsReparsePoint(string path)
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

    /// <summary>The folder's files; empty when it doesn't exist; null when it can't be listed.</summary>
    private static IReadOnlyList<string>? SafeFiles(string folder)
    {
        try
        {
            return Directory.Exists(folder) ? [.. Directory.EnumerateFiles(folder)] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> SafeDirectories(string folder)
    {
        try
        {
            return [.. Directory.EnumerateDirectories(folder)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
