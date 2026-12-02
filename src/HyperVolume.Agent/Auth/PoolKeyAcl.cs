using System.Security.AccessControl;
using System.Security.Principal;

namespace HyperVolume.Agent.Auth;

/// <summary>Only SYSTEM and Administrators can read the file.</summary>
public sealed record PoolKeyAclRestricted;

/// <summary>Someone else can read the file. <see cref="Principals"/> names them (account names or SIDs).</summary>
public sealed record PoolKeyAclTooOpen(IReadOnlyList<string> Principals);

/// <summary>The ACL couldn't be read.</summary>
public sealed record PoolKeyAclUnknown(string Reason);

public union PoolKeyAclResult(PoolKeyAclRestricted, PoolKeyAclTooOpen, PoolKeyAclUnknown);

/// <summary>Checks who can read a new <c>_pool.json</c>. Production reads the Windows ACL; tests use a fake.</summary>
public interface IPoolKeyAclVerifier
{
    PoolKeyAclResult Verify(string path);
}

/// <summary>
/// <c>_pool.json</c> inherits its pool folder's ACL (SYSTEM + Administrators only, see
/// <see cref="Pools.RestrictedPoolFolderCreator"/>). Any other principal with an Allow entry that grants read access is
/// reported.
/// </summary>
public sealed class WindowsPoolKeyAclVerifier : IPoolKeyAclVerifier
{
    // ReadData, plus GENERIC_READ (0x80000000) and GENERIC_ALL (0x10000000), which FileSystemRights doesn't name.
    private const FileSystemRights ReadRights = FileSystemRights.ReadData | unchecked((FileSystemRights)0x80000000) | (FileSystemRights)0x10000000;

    public PoolKeyAclResult Verify(string path)
    {
        try
        {
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var rules = new FileInfo(path).GetAccessControl().GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            var others = new List<string>();
            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.AccessControlType != AccessControlType.Allow
                    || (rule.FileSystemRights & ReadRights) == 0
                    || rule.IdentityReference is not SecurityIdentifier sid
                    || sid == system
                    || sid == administrators)
                {
                    continue;
                }

                others.Add(NameOf(sid));
            }

            return others.Count == 0 ? new PoolKeyAclRestricted() : new PoolKeyAclTooOpen([.. others.Distinct(StringComparer.Ordinal)]);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException or SystemException)
        {
            return new PoolKeyAclUnknown(ex.Message);
        }
    }

    private static string NameOf(SecurityIdentifier sid)
    {
        try
        {
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch (IdentityNotMappedException)
        {
            return sid.Value;
        }
    }
}
