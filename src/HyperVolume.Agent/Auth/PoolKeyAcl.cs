using System.Collections.Concurrent;
using System.Security.AccessControl;
using System.Security.Principal;

namespace HyperVolume.Agent.Auth;

/// <summary>Only SYSTEM and Administrators can read, change or take over the file (or folder).</summary>
public sealed record PoolKeyAclRestricted;

/// <summary>
/// Someone else can read the key file, or (for a pool folder) create or delete files in it or re-permission it.
/// <see cref="Principals"/> names them (account names or SIDs). Logged at Error; the key is still used.
/// </summary>
public sealed record PoolKeyAclTooOpen(IReadOnlyList<string> Principals);

/// <summary>
/// Someone other than SYSTEM/Administrators can write, append to, delete, re-permission or take over the key file, or
/// owns it: they could plant a key they know. The key file is not trusted (requests get <c>poolKeyUnavailable</c>).
/// </summary>
public sealed record PoolKeyAclUnsafe(IReadOnlyList<string> Principals);

/// <summary>The ACL couldn't be read. For a key file this fails closed like <see cref="PoolKeyAclUnsafe"/>.</summary>
public sealed record PoolKeyAclUnknown(string Reason);

public union PoolKeyAclResult(PoolKeyAclRestricted, PoolKeyAclTooOpen, PoolKeyAclUnsafe, PoolKeyAclUnknown);

/// <summary>Checks who can access a <c>_pool.json</c> and its pool folder. Production reads the Windows ACL; tests use a fake.</summary>
public interface IPoolKeyAclVerifier
{
    /// <summary>The key file: <see cref="PoolKeyAclUnsafe"/> for write/owner exposure, <see cref="PoolKeyAclTooOpen"/> for read-only exposure.</summary>
    PoolKeyAclResult Verify(string path);

    /// <summary>
    /// <see cref="Verify(string)"/> for the key file open as <paramref name="file"/>: the very handle its key is read
    /// through (R3-003), so a file swapped in or out by path between the read and the check can't be mistaken for the
    /// one that was read.
    /// </summary>
    PoolKeyAclResult Verify(FileStream file);

    /// <summary>The pool folder: <see cref="PoolKeyAclTooOpen"/> when others can create or delete files in it (replace the key file).</summary>
    PoolKeyAclResult VerifyFolder(string path);
}

/// <summary>
/// <c>_pool.json</c> inherits its pool folder's ACL (SYSTEM + Administrators only, see
/// <see cref="Pools.RestrictedPoolFolderCreator"/>). For the file: an owner other than SYSTEM or Administrators (an
/// owner can always change the DACL), or any other principal with an Allow entry granting write, append, delete,
/// WRITE_DAC, WRITE_OWNER, GENERIC_WRITE or GENERIC_ALL, is <see cref="PoolKeyAclUnsafe"/>; one granting only read
/// (or generic read/execute) is <see cref="PoolKeyAclTooOpen"/>. For the folder: a foreign owner, or an Allow entry
/// (applying to the folder itself) granting create-files, delete-children, delete, WRITE_DAC, WRITE_OWNER or generic
/// write/all, is <see cref="PoolKeyAclTooOpen"/>. Account names are only for log/CLI text and are cached per SID.
/// </summary>
public sealed class WindowsPoolKeyAclVerifier : IPoolKeyAclVerifier
{
    // GENERIC_READ (0x80000000), GENERIC_WRITE (0x40000000), GENERIC_EXECUTE (0x20000000) and GENERIC_ALL (0x10000000),
    // which FileSystemRights doesn't name.
    private const FileSystemRights GenericWriteOrAll = unchecked((FileSystemRights)0x50000000);
    private const FileSystemRights GenericReadOrExecute = unchecked((FileSystemRights)0xA0000000);

    private const FileSystemRights FileModifyRights = FileSystemRights.WriteData | FileSystemRights.AppendData
        | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | GenericWriteOrAll;

    private const FileSystemRights FileReadRights = FileSystemRights.ReadData | GenericReadOrExecute;

    private const FileSystemRights FolderModifyRights = FileSystemRights.CreateFiles | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | GenericWriteOrAll;

    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    public PoolKeyAclResult Verify(string path) => Check(() => new FileInfo(path).GetAccessControl(), ClassifyFile);

    /// <summary>Reads the security descriptor through the open handle (it needs READ_CONTROL, which a read handle has).</summary>
    public PoolKeyAclResult Verify(FileStream file) => Check(file.GetAccessControl, ClassifyFile);

    private PoolKeyAclResult ClassifyFile(FileSecurity security)
    {
        var modify = new List<string>();
        var read = new List<string>();
        if (ForeignOwner(security) is { } owner)
        {
            modify.Add($"{NameOf(owner)} (owner)");
        }

        foreach (var (sid, rights, _) in OtherAllowRules(security))
        {
            if ((rights & FileModifyRights) != 0)
            {
                modify.Add(NameOf(sid));
            }
            else if ((rights & FileReadRights) != 0)
            {
                read.Add(NameOf(sid));
            }
        }

        return modify.Count > 0 ? new PoolKeyAclUnsafe([.. modify.Concat(read).Distinct(StringComparer.Ordinal)])
            : read.Count > 0 ? new PoolKeyAclTooOpen([.. read.Distinct(StringComparer.Ordinal)])
            : new PoolKeyAclRestricted();
    }

    public PoolKeyAclResult VerifyFolder(string path) => Check(() => new DirectoryInfo(path).GetAccessControl(), security =>
    {
        var others = new List<string>();
        if (ForeignOwner(security) is { } owner)
        {
            others.Add($"{NameOf(owner)} (owner)");
        }

        foreach (var (sid, rights, inheritOnly) in OtherAllowRules(security))
        {
            // An inherit-only entry doesn't apply to the folder itself (its effect on the key file shows in Verify).
            if (!inheritOnly && (rights & FolderModifyRights) != 0)
            {
                others.Add(NameOf(sid));
            }
        }

        return others.Count > 0 ? new PoolKeyAclTooOpen([.. others.Distinct(StringComparer.Ordinal)]) : new PoolKeyAclRestricted();
    });

    private static PoolKeyAclResult Check<T>(Func<T> read, Func<T, PoolKeyAclResult> classify)
        where T : FileSystemSecurity
    {
        try
        {
            return classify(read());
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException or SystemException)
        {
            return new PoolKeyAclUnknown(ex.Message);
        }
    }

    private static SecurityIdentifier? ForeignOwner(FileSystemSecurity security) =>
        security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && owner != SystemSid && owner != AdministratorsSid ? owner : null;

    private static IEnumerable<(SecurityIdentifier Sid, FileSystemRights Rights, bool InheritOnly)> OtherAllowRules(FileSystemSecurity security)
    {
        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow && rule.IdentityReference is SecurityIdentifier sid && sid != SystemSid && sid != AdministratorsSid)
            {
                yield return (sid, rule.FileSystemRights, rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly));
            }
        }
    }

    private readonly ConcurrentDictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Looks up the account name of a SID string (tests replace it to count calls).</summary>
    internal Func<string, string> Translate { get; init; } = static sid => new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;

    private string NameOf(SecurityIdentifier sid) => NameOf(sid.Value);

    /// <summary>
    /// The account name for log and CLI text, looked up once per SID and cached (R2-011): a lookup can block on a
    /// domain controller, and the check runs on every key-file refresh. Falls back to the SID string.
    /// </summary>
    internal string NameOf(string sid) => _names.GetOrAdd(sid, s =>
    {
        try
        {
            return Translate(s);
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException)
        {
            return s;
        }
    });
}
