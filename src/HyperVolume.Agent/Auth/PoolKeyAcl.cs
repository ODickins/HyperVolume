using System.Collections.Concurrent;
using System.Security.AccessControl;
using System.Security.Principal;

namespace HyperVolume.Agent.Auth;

/// <summary>Only SYSTEM and Administrators can read, change or take over the file (or folder).</summary>
public sealed record PoolKeyAclRestricted;

/// <summary>
/// Someone else can read the key file, or list or read the <c>_keys</c> folder. <see cref="Principals"/> names them
/// (account names or SIDs). Logged at Error; the key is still used.
/// </summary>
public sealed record PoolKeyAclTooOpen(IReadOnlyList<string> Principals);

/// <summary>
/// Someone other than SYSTEM/Administrators can write, append to, delete, re-permission or take over the key file, or
/// owns it; or (for <c>_keys</c>) owns the folder or can create, delete or replace files in it or re-permission it: they
/// could plant a key they know. The key file (for <c>_keys</c>: every key file) is not trusted (requests get
/// <c>poolKeyUnavailable</c>).
/// </summary>
public sealed record PoolKeyAclUnsafe(IReadOnlyList<string> Principals);

/// <summary>The ACL couldn't be read. For a key file or <c>_keys</c> this fails closed like <see cref="PoolKeyAclUnsafe"/>.</summary>
public sealed record PoolKeyAclUnknown(string Reason);

public union PoolKeyAclResult(PoolKeyAclRestricted, PoolKeyAclTooOpen, PoolKeyAclUnsafe, PoolKeyAclUnknown);

/// <summary>Checks who can access a pool's key file and the <c>_keys</c> folder. Production reads the Windows ACL; tests use a fake.</summary>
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

    /// <summary>
    /// The <c>_keys</c> folder: <see cref="PoolKeyAclUnsafe"/> when someone else owns it or can create, delete or replace
    /// files or folders in it, or re-permission or take it over (they could plant a key file);
    /// <see cref="PoolKeyAclTooOpen"/> when someone else can only list or read it.
    /// </summary>
    PoolKeyAclResult VerifyKeysFolder(string path);
}

/// <summary>
/// Key files get their own protected DACL (SYSTEM + Administrators only, see <see cref="PoolKeyFiles"/>) in a protected
/// <c>_keys</c> folder (see <see cref="Pools.RestrictedPoolFolderCreator"/>). For the file: an owner other than SYSTEM
/// or Administrators (an owner can always change the DACL), or any other principal with an Allow entry granting write,
/// append, delete, WRITE_DAC, WRITE_OWNER, GENERIC_WRITE or GENERIC_ALL, is <see cref="PoolKeyAclUnsafe"/>; one
/// granting only read (or generic read/execute) is <see cref="PoolKeyAclTooOpen"/>. For <c>_keys</c>: a foreign owner,
/// or any other principal with an Allow entry (inherit-only ones included: nothing else has a reason to be there)
/// granting create-files, add-subdirectory, write, delete-child, delete, WRITE_DAC, WRITE_OWNER or generic write/all,
/// is <see cref="PoolKeyAclUnsafe"/>; one granting only list/read (or generic read/execute) is
/// <see cref="PoolKeyAclTooOpen"/>. Account names are only for log/CLI text and are cached per SID.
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

    // FileSystemRights.Write: create-files (WriteData), add-subdirectory (AppendData) and attribute writes.
    private const FileSystemRights KeysFolderModifyRights = FileSystemRights.Write | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | GenericWriteOrAll;

    private const FileSystemRights KeysFolderReadRights = FileSystemRights.ListDirectory | GenericReadOrExecute;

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

        foreach (var (sid, rights) in OtherAllowRules(security))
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

    public PoolKeyAclResult VerifyKeysFolder(string path) => Check(() => new DirectoryInfo(path).GetAccessControl(), security =>
    {
        var modify = new List<string>();
        var read = new List<string>();
        if (ForeignOwner(security) is { } owner)
        {
            modify.Add($"{NameOf(owner)} (owner)");
        }

        // Inherit-only entries count too: _keys is created protected with SYSTEM + Administrators only, so any other
        // entry was added by someone, and nothing else has a reason to be there.
        foreach (var (sid, rights) in OtherAllowRules(security))
        {
            if ((rights & KeysFolderModifyRights) != 0)
            {
                modify.Add(NameOf(sid));
            }
            else if ((rights & KeysFolderReadRights) != 0)
            {
                read.Add(NameOf(sid));
            }
        }

        return modify.Count > 0 ? new PoolKeyAclUnsafe([.. modify.Concat(read).Distinct(StringComparer.Ordinal)])
            : read.Count > 0 ? new PoolKeyAclTooOpen([.. read.Distinct(StringComparer.Ordinal)])
            : new PoolKeyAclRestricted();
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

    private static IEnumerable<(SecurityIdentifier Sid, FileSystemRights Rights)> OtherAllowRules(FileSystemSecurity security)
    {
        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow && rule.IdentityReference is SecurityIdentifier sid && sid != SystemSid && sid != AdministratorsSid)
            {
                yield return (sid, rule.FileSystemRights);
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
