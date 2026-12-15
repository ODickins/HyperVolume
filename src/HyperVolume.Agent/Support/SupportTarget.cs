using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Support.Collectors;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Support;

/// <summary>Where a snapshot goes.</summary>
public static class SupportTargetKind
{
    /// <summary><c>&lt;VhdRoot&gt;\_support</c>, on the shared storage.</summary>
    public const string Share = "share";

    /// <summary><c>%ProgramData%\HyperVolume\support</c>: the fallback when the share can't be used.</summary>
    public const string Local = "local";

    /// <summary>A folder given with <c>--out</c>.</summary>
    public const string Out = "out";
}

/// <param name="Folder">The folder the snapshot folder is created in (verified, or the admin's <c>--out</c>).</param>
/// <param name="FallbackReason">Why it isn't the share (shown in yellow), or null.</param>
public sealed record SupportTargetChosen(string Kind, string Folder, string? FallbackReason);

/// <param name="ExitCode">1 (nothing could be written) or 2 (a usage error: <c>--out</c> missing or under the root).</param>
public sealed record SupportTargetRefused(string Reason, int ExitCode);

public union SupportTargetResult(SupportTargetChosen, SupportTargetRefused);

/// <summary>
/// The rules for where snapshots and packs are written, and for trusting the folders they're read from (amendments 1,
/// 5, 6). <c>_support</c> and the local <c>support</c> folder are created (only while the root's marker exists, for
/// <c>_support</c>) with the protected SYSTEM + Administrators DACL at creation, and checked before every use with the
/// key folder's check: owned by anyone else, or writable, re-permissionable or readable by anyone else, is untrusted
/// and never used, and never re-permissioned automatically. A reparse point is never used or followed.
/// </summary>
public static class SupportTarget
{
    /// <summary>How long the VHDX root gets to answer the marker read (amendment 6).</summary>
    public static readonly TimeSpan RootTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The VHDX root's state for the snapshot: agent.json's root, then (on a thread, at most <paramref name="timeout"/>)
    /// the folder and its marker. Read-only: unlike the service's probe, nothing is written (no probe file, no storage ID
    /// assigned). A missing storage ID is acceptable here.
    /// </summary>
    public static async Task<SupportRoot> CheckRootAsync(SettingsLoadResult settings, TimeSpan timeout, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        string root;
        switch (settings.Value)
        {
            case SettingsLoaded { Settings.Agent.VhdRootOrNull: { } configured }:
                root = configured;
                break;
            case SettingsLoaded loaded:
                return new SupportRoot(null, false, $"no VHDX root is configured in '{loaded.Path}'");
            case SettingsInvalid invalid:
                return new SupportRoot(null, false, $"'{invalid.Path}' is invalid ({string.Join(" ", invalid.Errors)})");
            default:
                return new SupportRoot(null, false, "agent.json couldn't be read");
        }

        var check = Task.Run(() => Probe(root));
        try
        {
            return await check.WaitAsync(timeout, time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _ = check.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return new SupportRoot(root, false, $"the VHDX root did not respond within {timeout.TotalSeconds:0} s", TimedOut: true);
        }
    }

    private static SupportRoot Probe(string root)
    {
        try
        {
            if (!Directory.Exists(root))
            {
                return new SupportRoot(root, false, "the folder doesn't exist or isn't accessible (the cluster volume may be offline)");
            }

            return StorageIds.Read(root).Value switch
            {
                StorageIdReady ready => new SupportRoot(root, true, null, ready.Marker),
                StorageIdMissing => new SupportRoot(root, true, null),
                MarkerUnreadable unreadable => new SupportRoot(root, false, $"its marker is unreadable ({unreadable.Reason})"),
                _ => new SupportRoot(root, false, $"its marker '{VhdRootMarker.FileName}' is missing (the cluster volume may be offline)"),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SupportRoot(root, false, ex.Message);
        }
    }

    /// <summary>
    /// Chooses the snapshot's folder: <c>--out</c> (must exist; never under the VHDX root), else <c>_support</c> when the
    /// root is available and the folder trusted, else the local fallback (also trusted), else refused.
    /// </summary>
    public static SupportTargetResult Choose(SupportRoot root, string? outFolder, string dataDirectory, IPoolFolderCreator creator, IPoolKeyAclVerifier acl)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (outFolder is not null)
        {
            if (!Directory.Exists(outFolder))
            {
                return new SupportTargetRefused($"--out '{outFolder}' doesn't exist (create it first).", 2);
            }

            if (root.Path is { } configured && IsAtOrUnder(outFolder, configured))
            {
                return new SupportTargetRefused($"--out '{outFolder}' is under the VHDX root: choose a folder elsewhere (the share is written only through {VolumeFiles.SupportFolder}, and only while it is available).", 2);
            }

            // S4: a folder someone else can write could have the snapshot redirected under it mid-run; and the snapshot
            // inside it is meant to be admin-only, which an admin-only parent is needed for.
            if (Untrusted(outFolder, acl) is { } untrusted)
            {
                return new SupportTargetRefused($"--out '{outFolder}' can't be used: {untrusted}. Use a folder only SYSTEM and Administrators can write and own (it is never re-permissioned automatically).", 1);
            }

            return new SupportTargetChosen(SupportTargetKind.Out, outFolder, null);
        }

        string? reason = null;
        if (root.Usable is { } path)
        {
            var share = VolumeFiles.SupportFolderPath(path);
            reason = Ensure(share, VhdRootMarker.PathFor(path), creator, acl);
            if (reason is null)
            {
                return new SupportTargetChosen(SupportTargetKind.Share, share, null);
            }

            reason = $"{share} can't be used: {reason}";
        }
        else
        {
            reason = root.Problem is { } problem ? $"the VHDX root can't be used: {problem}" : "no VHDX root";
        }

        var local = SupportPaths.LocalFolder(dataDirectory);
        if (Ensure(local, null, creator, acl) is { } localProblem)
        {
            return new SupportTargetRefused($"{reason}; and the local fallback {local} can't be used either: {localProblem}. Fix or remove it (it is never re-permissioned automatically).", 1);
        }

        return new SupportTargetChosen(SupportTargetKind.Local, local, reason);
    }

    /// <summary>
    /// Creates <paramref name="folder"/> if missing (only while <paramref name="marker"/> exists, when given), restricted
    /// at creation; then checks it. Null when it can be used; else why not.
    /// </summary>
    public static string? Ensure(string folder, string? marker, IPoolFolderCreator creator, IPoolKeyAclVerifier acl)
    {
        ArgumentNullException.ThrowIfNull(creator);
        try
        {
            if (!Directory.Exists(folder) && !File.Exists(folder))
            {
                // Re-check the marker right before creating anything under the root (as EnsureKeysFolder does).
                if (marker is not null && !File.Exists(marker))
                {
                    return $"the VHDX root's marker '{marker}' is missing";
                }

                creator.Create(folder);
            }

            return Untrusted(folder, acl);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Why <paramref name="folder"/> can't be trusted (a reparse point, not a folder, or an ACL other than SYSTEM +
    /// Administrators only), or null.
    /// </summary>
    public static string? Untrusted(string folder, IPoolKeyAclVerifier acl)
    {
        ArgumentNullException.ThrowIfNull(acl);
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }

        if (attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return "it is a reparse point (a junction or link), never followed";
        }

        if (!attributes.HasFlag(FileAttributes.Directory))
        {
            return "it is a file, not a folder";
        }

        var verdict = acl.VerifyKeysFolder(folder);
        if (verdict.Value is PoolKeyAclRestricted)
        {
            return null;
        }

        var problem = $"its permissions are {SupportFolders.Verdict(verdict)}, not SYSTEM + Administrators only";
        return verdict.Value is PoolKeyAclUnsafe { Principals: [var account] } && IsPersonalAccount(account)
            ? $"{problem}. Opening an Administrators-only folder in File Explorer and choosing 'Continue' adds your own account like this; remove it with: icacls \"{folder}\" /remove:g \"{account}\""
            : problem;
    }

    /// <summary>
    /// A single named account (DOMAIN\user or HOST\user) with an entry in the ACL, not the owner and not a built-in group:
    /// what File Explorer's "Continue" adds to a folder an elevated-only admin opens (seen on the test cluster,
    /// 2026-12-15). icacls can remove such an entry; it can't fix an owner.
    /// </summary>
    internal static bool IsPersonalAccount(string principal) =>
        principal.Contains('\\', StringComparison.Ordinal)
        && !principal.EndsWith(" (owner)", StringComparison.Ordinal)
        && !principal.StartsWith(@"BUILTIN\", StringComparison.OrdinalIgnoreCase)
        && !principal.StartsWith(@"NT AUTHORITY\", StringComparison.OrdinalIgnoreCase)
        && !principal.StartsWith(@"NT SERVICE\", StringComparison.OrdinalIgnoreCase)
        && !principal.StartsWith(@"NT VIRTUAL MACHINE\", StringComparison.OrdinalIgnoreCase)
        && !principal.StartsWith(@"APPLICATION PACKAGE AUTHORITY\", StringComparison.OrdinalIgnoreCase)
        && !principal.EndsWith(@"\Domain Users", StringComparison.OrdinalIgnoreCase)
        && !principal.EndsWith(@"\Everyone", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> or inside it (normalised, case-insensitive).</summary>
    /// <remarks>Both as written and as the paths really resolve (links, junctions, mount points; S8).</remarks>
    public static bool IsAtOrUnder(string path, string root) =>
        VolumeFiles.PathsEqual(path, root) || SupportContext.IsUnderRoot(root, path) || SupportFiles.IsAtOrUnder(path, root);
}
