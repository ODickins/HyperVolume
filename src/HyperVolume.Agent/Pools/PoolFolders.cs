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
/// New pool folders get SYSTEM and BUILTIN\Administrators full control with inheritance from the parent disabled.
/// Hyper-V grants each VM access to the individual VHDX files it attaches, so nothing else needs rights.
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
                return new PoolFolderUnavailable($"the VHDX root marker '{VhdRootMarker.PathFor(ready.Path)}' is missing");
            }

            creator.Create(path);
            logger.LogInformation("Created pool folder {PoolFolder} for pool {Pool}", path, pool.Name);

            // The pool's key is created with its folder (exclusively: a racing agent's key wins). It inherits the
            // folder's SYSTEM + Administrators ACL.
            keys.Ensure(path, pool.Name);
            return new PoolFolderReady(path, Created: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new PoolFolderUnavailable($"cannot create '{path}': {ex.Message}");
        }
    }
}
