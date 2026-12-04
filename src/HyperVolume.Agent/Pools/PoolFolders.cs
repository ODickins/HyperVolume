using System.Collections.Concurrent;
using System.Security.AccessControl;
using System.Security.Principal;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Pools;

public sealed record PoolFolderReady(string Path, bool Created);

public sealed record PoolFolderUnavailable(string Reason);

public union PoolFolderResult(PoolFolderReady, PoolFolderUnavailable);

/// <summary>Creates a pool folder. Production applies a restricted ACL; tests use a plain folder.</summary>
public interface IPoolFolderCreator
{
    void Create(string path);
}

/// <summary>
/// New pool folders (and the reserved <c>_config</c>, <c>_hosts</c> and <c>_keys</c>) get SYSTEM and
/// BUILTIN\Administrators full control with inheritance from the parent disabled, owner BUILTIN\Administrators.
/// Hyper-V grants each VM access to the individual VHDX files it attaches (and, verified on a real host, adds its own
/// entries to a pool folder when it attaches a disk from it), so nothing else needs rights.
/// </summary>
public sealed class RestrictedPoolFolderCreator : IPoolFolderCreator
{
    public void Create(string path)
    {
        var folder = new DirectoryInfo(path);
        folder.Create(BuildSecurity());
        GiveToAdministrators(folder);
    }

    /// <summary>
    /// Owned by Administrators, not by the elevated admin who ran <c>auth init</c> (an owner can always re-permission
    /// it; the key ACL check reports a foreign owner). Best effort: without the right to, the owner stays as created.
    /// </summary>
    private static void GiveToAdministrators(DirectoryInfo folder)
    {
        try
        {
            var security = folder.GetAccessControl(AccessControlSections.Owner);
            security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            folder.SetAccessControl(security);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException or SystemException)
        {
            // Not elevated: the ACL check names the owner instead.
        }
    }

    public static DirectorySecurity BuildSecurity()
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }
}

/// <summary>
/// Creates pool folders on first use, and only while the VHDX root is available: when a CSV is offline its path
/// under <c>C:\ClusterStorage</c> can resolve to the system drive, so nothing is ever created there blind.
/// </summary>
public sealed class PoolFolders(IVhdRootState vhdRoot, IPoolFolderCreator creator, PoolKeyStore keys, ILogger<PoolFolders> logger)
{
    /// <summary>Path of the pool's folder, or null when no VHDX root is configured. Doesn't check or create anything.</summary>
    public string? PathFor(PoolInfo pool) => vhdRoot.Path is { } root ? VolumeFiles.PoolPath(root, pool.Name) : null;

    /// <summary>The folder existence check (tests replace it to observe or block it, as hung storage would).</summary>
    internal Func<string, bool> DirectoryExists { get; init; } = Directory.Exists;

    // Pool folders seen to exist (or created) in this process's lifetime, for EnsureSeen. Instance state, not static.
    private readonly ConcurrentDictionary<string, byte> _seen = new(StringComparer.OrdinalIgnoreCase);

    // The last failure logged per pool, so a failure that persists is logged once (requests only get a generic reply).
    private readonly ConcurrentDictionary<string, string> _failureLogged = new(StringComparer.Ordinal);

    /// <summary>
    /// <see cref="Ensure"/> for the handshake (the CSI's 20 s keep-alive): once the folder has been seen to exist in this
    /// process's lifetime, no file-system call at all, only the in-memory root state. Until then (and for creation) it
    /// is exactly <see cref="Ensure"/>: created only while the root is available and its marker exists. A folder deleted
    /// later is recreated by the other requests' prelude and the key load, which still use <see cref="Ensure"/>.
    /// </summary>
    public PoolFolderResult EnsureSeen(PoolInfo pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (vhdRoot.RequireAvailable().Value is not VhdRootReady ready)
        {
            return new PoolFolderUnavailable("the VHDX root is unavailable");
        }

        var path = VolumeFiles.PoolPath(ready.Path, pool.Name);
        if (_seen.ContainsKey(path))
        {
            return new PoolFolderReady(path, Created: false);
        }

        var result = Ensure(pool);
        if (result.Value is PoolFolderReady done)
        {
            _seen.TryAdd(done.Path, 0);
        }

        return result;
    }

    public PoolFolderResult Ensure(PoolInfo pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (vhdRoot.RequireAvailable().Value is not VhdRootReady ready)
        {
            return new PoolFolderUnavailable("the VHDX root is unavailable");
        }

        var path = VolumeFiles.PoolPath(ready.Path, pool.Name);
        try
        {
            if (DirectoryExists(path))
            {
                // A pool folder without a key file (created by an older agent, or by hand) is handled by the first
                // request's key load (PoolKeyStore.GetAsync), off the request thread: nothing more to do here.
                return new PoolFolderReady(path, Created: false);
            }

            // The monitor's view can be up to one poll interval old: re-check the marker right before creating.
            if (!File.Exists(VhdRootMarker.PathFor(ready.Path)))
            {
                return Failed(pool, $"the VHDX root marker '{VhdRootMarker.PathFor(ready.Path)}' is missing");
            }

            creator.Create(path);
            logger.LogInformation("Created pool folder {PoolFolder} for pool {Pool}", path, pool.Name);
            _failureLogged.TryRemove(pool.Name, out _);

            // The pool's key is created with its folder (exclusively: a racing agent's key wins), in <VhdRoot>\_keys
            // (created if needed, SYSTEM + Administrators only), never in the pool folder: Hyper-V re-permissions it.
            keys.Ensure(path, pool.Name);
            return new PoolFolderReady(path, Created: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failed(pool, $"cannot create '{path}': {ex.Message}");
        }
    }

    /// <summary>
    /// A folder that can't be created. The reason (which names paths) is logged here, once until it changes; a VM is only
    /// ever told that its pool's folder is unavailable.
    /// </summary>
    private PoolFolderUnavailable Failed(PoolInfo pool, string reason)
    {
        if (!_failureLogged.TryGetValue(pool.Name, out var last) || last != reason)
        {
            _failureLogged[pool.Name] = reason;
            logger.LogWarning("The folder of pool {Pool} can't be used: {Reason}", pool.Name, reason);
        }

        return new PoolFolderUnavailable(reason);
    }
}
