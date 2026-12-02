using System.Security.AccessControl;
using System.Security.Principal;

namespace HyperVolume.Agent.Auth;

/// <summary>Only SYSTEM and Administrators can read, change or take over the file.</summary>
public sealed record PoolKeyAclRestricted;

/// <summary>
/// Someone else can read, write, delete, re-permission or take over the file (or owns it).
/// <see cref="Principals"/> names them (account names or SIDs).
/// </summary>
public sealed record PoolKeyAclTooOpen(IReadOnlyList<string> Principals);

/// <summary>The ACL couldn't be read.</summary>
public sealed record PoolKeyAclUnknown(string Reason);

public union PoolKeyAclResult(PoolKeyAclRestricted, PoolKeyAclTooOpen, PoolKeyAclUnknown);

/// <summary>Checks who can access a <c>_pool.json</c>. Production reads the Windows ACL; tests use a fake.</summary>
public interface IPoolKeyAclVerifier
{
    PoolKeyAclResult Verify(string path);
}

/// <summary>
/// <c>_pool.json</c> inherits its pool folder's ACL (SYSTEM + Administrators only, see
/// <see cref="Pools.RestrictedPoolFolderCreator"/>). Any other principal with an Allow entry that grants read access, or
/// write/append (replace the key with one it knows), delete, WRITE_DAC or WRITE_OWNER (grant itself access), or any
/// generic right, is reported; so is an owner other than SYSTEM or Administrators (an owner can always change the DACL).
/// </summary>
public sealed class WindowsPoolKeyAclVerifier : IPoolKeyAclVerifier
{
    // GENERIC_READ (0x80000000), GENERIC_WRITE (0x40000000), GENERIC_EXECUTE (0x20000000) and GENERIC_ALL (0x10000000),
    // which FileSystemRights doesn't name.
    private const FileSystemRights GenericRights = unchecked((FileSystemRights)0xF0000000);

    private const FileSystemRights SensitiveRights = FileSystemRights.ReadData | FileSystemRights.WriteData | FileSystemRights.AppendData
        | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | GenericRights;

    public PoolKeyAclResult Verify(string path)
    {
        try
        {
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var security = new FileInfo(path).GetAccessControl();
            var others = new List<string>();
            if (security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && owner != system && owner != administrators)
            {
                others.Add($"{NameOf(owner)} (owner)");
            }

            var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.AccessControlType != AccessControlType.Allow
                    || (rule.FileSystemRights & SensitiveRights) == 0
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
