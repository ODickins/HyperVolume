using System.Security.AccessControl;
using System.Security.Principal;

namespace HyperVolume.Agent.Configuration;

/// <summary>
/// agent.json decides which folder the agent may create and delete VHDX files in, so only SYSTEM and
/// Administrators may change it. %ProgramData% lets ordinary users create files in subfolders by default.
/// </summary>
internal static class SettingsDirectorySecurity
{
    /// <summary>Applies the restricted ACL. Returns null on success or the reason it failed (e.g. not elevated).</summary>
    public static string? TryRestrict(string directory, string settingsFile)
    {
        try
        {
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

            var directorySecurity = new DirectorySecurity();
            directorySecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            directorySecurity.SetOwner(administrators);
            directorySecurity.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            directorySecurity.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            directorySecurity.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(directory).SetAccessControl(directorySecurity);

            // Drop any explicit entries on the file (e.g. if someone pre-created it) so it only inherits the above.
            if (File.Exists(settingsFile))
            {
                var fileSecurity = new FileSecurity();
                fileSecurity.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                fileSecurity.SetOwner(administrators);
                new FileInfo(settingsFile).SetAccessControl(fileSecurity);
            }

            return null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PrivilegeNotHeldException or InvalidOperationException or IOException or SystemException)
        {
            return ex.Message;
        }
    }
}
