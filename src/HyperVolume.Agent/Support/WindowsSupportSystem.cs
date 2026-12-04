using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Hosting;
using Microsoft.Management.Infrastructure;
using Microsoft.Management.Infrastructure.Options;
using Microsoft.Win32;

namespace HyperVolume.Agent.Support;

/// <summary>
/// WMI through Microsoft.Management.Infrastructure against the local machine. Read-only: queries only, never a method.
/// A missing namespace or class (no cluster, no Hyper-V role) is <see cref="CimNotPresent"/>.
/// <b>Verify on a real host:</b> the MSCluster namespace with packet privacy, and the error a missing class reports.
/// </summary>
public sealed class MiCimQuery : ICimQuery
{
    private const string Wql = "WQL";

    public CimQueryResult Query(string cimNamespace, string wql, bool packetPrivacy = false)
    {
        try
        {
            using var options = packetPrivacy
                ? new DComSessionOptions { PacketPrivacy = true, PacketIntegrity = true, Impersonation = ImpersonationType.Impersonate }
                : null;
            using var session = options is null ? CimSession.Create(null) : CimSession.Create(null, options);
            var rows = new List<IReadOnlyDictionary<string, object?>>();
            foreach (var instance in session.QueryInstances(cimNamespace, Wql, wql))
            {
                using (instance)
                {
                    var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var property in instance.CimInstanceProperties)
                    {
                        row[property.Name] = property.Value;
                    }

                    rows.Add(row);
                }
            }

            return new CimRows(rows);
        }
        catch (CimException ex) when (ex.NativeErrorCode is NativeErrorCode.InvalidNamespace or NativeErrorCode.InvalidClass)
        {
            return new CimNotPresent($"{cimNamespace}: {ex.NativeErrorCode}");
        }
        catch (CimException ex)
        {
            return new CimFailed($"{ex.Message} (native error {ex.NativeErrorCode})");
        }
    }
}

/// <summary>HKLM, 64-bit view, opened read-only.</summary>
public sealed class WindowsRegistryReader : IRegistryReader
{
    public object? GetValue(string keyPath, string valueName) => With<object>(keyPath, key => key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames));

    public IReadOnlyList<string>? GetSubKeyNames(string keyPath) => With(keyPath, key => (IReadOnlyList<string>)key.GetSubKeyNames());

    public IReadOnlyList<string>? GetValueNames(string keyPath) => With(keyPath, key => (IReadOnlyList<string>)key.GetValueNames());

    private static T? With<T>(string keyPath, Func<RegistryKey, T?> read)
        where T : class
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(keyPath, writable: false);
            return key is null ? null : read(key);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}

/// <summary><c>EventLogReader</c>, newest first. <b>Verify on a real host</b> the Hyper-V and FailoverClustering channel names.</summary>
public sealed class WindowsEventLogSource : IEventLogSource
{
    public EventReadResult Read(EventQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        try
        {
            var logQuery = new EventLogQuery(query.Channel, PathType.LogName, SupportEventQueries.XPath(query)) { ReverseDirection = true };
            using var reader = new EventLogReader(logQuery);
            var events = new List<SupportEvent>();
            while (!cancellationToken.IsCancellationRequested)
            {
                using var record = reader.ReadEvent();
                if (record is null)
                {
                    return new SupportEvents(events, Truncated: false);
                }

                if (events.Count == query.MaxEvents)
                {
                    return new SupportEvents(events, Truncated: true);
                }

                events.Add(new SupportEvent(
                    record.TimeCreated is { } created ? new DateTimeOffset(created.ToUniversalTime(), TimeSpan.Zero) : DateTimeOffset.MinValue,
                    record.Id,
                    SupportEventQueries.LevelName(record.Level),
                    record.ProviderName,
                    Describe(record)));
            }

            return new SupportEvents(events, Truncated: true);
        }
        catch (EventLogNotFoundException)
        {
            return new EventChannelMissing(query.Channel);
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new EventReadFailed(ex.Message);
        }
    }

    private static string? Describe(EventRecord record)
    {
        try
        {
            return record.FormatDescription();
        }
        catch (Exception ex) when (ex is EventLogException or InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>Owner and DACL through <c>GetAccessControl</c> (READ_CONTROL only; content is never opened).</summary>
public sealed class WindowsAclReader(WindowsPoolKeyAclVerifier names) : IAclReader
{
    public SupportAclResult Read(string path)
    {
        try
        {
            FileSystemSecurity security;
            if (Directory.Exists(path))
            {
                security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            }
            else if (File.Exists(path))
            {
                security = new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            }
            else
            {
                return new SupportAclMissing();
            }

            var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            var entries = new List<SupportAce>();
            foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
            {
                var sid = rule.IdentityReference.Value;
                entries.Add(new SupportAce(
                    names.NameOf(sid),
                    sid,
                    rule.AccessControlType.ToString(),
                    rule.FileSystemRights.ToString(),
                    rule.IsInherited,
                    $"{rule.InheritanceFlags}/{rule.PropagationFlags}"));
            }

            return new SupportAcl(
                owner is null ? null : names.NameOf(owner.Value),
                owner?.Value,
                security.GetSecurityDescriptorSddlForm(AccessControlSections.Owner | AccessControlSections.Access),
                security.AreAccessRulesProtected,
                entries);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SystemException)
        {
            return new SupportAclUnreadable(ex.Message);
        }
    }
}

/// <summary>This process and machine: elevation, the instance mutex (opened, never acquired), processes and files.</summary>
public sealed class WindowsHostInfo : IHostInfo
{
    public bool IsElevated => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public string? ProcessPath => Environment.ProcessPath;

    public InstanceMutexState InstanceMutex()
    {
        try
        {
            // Opened to see that it exists, and closed at once: never waited on or acquired (a service start would race us).
            if (!Mutex.TryOpenExisting(AgentInstanceLock.MutexName, out var mutex))
            {
                return InstanceMutexState.Absent;
            }

            mutex.Dispose();
            return InstanceMutexState.Exists;
        }
        catch (UnauthorizedAccessException)
        {
            return InstanceMutexState.AccessDenied;
        }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or IOException)
        {
            return InstanceMutexState.Unknown;
        }
    }

    public ProcessDetails? Process(int processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return new ProcessDetails(new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero), process.WorkingSet64);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    public FileDetails? File(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
            var version = FileVersionInfo.GetVersionInfo(path);
            return new FileDetails(path, stream.Length, version.FileVersion, version.ProductVersion, hash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>A new file with the protected SYSTEM + Administrators DACL applied at creation (<see cref="PoolKeyFiles.RestrictedFileSecurity"/>).</summary>
public sealed class WindowsRestrictedFileCreator : IRestrictedFileCreator
{
    public Stream CreateNew(string path, FileShare share = FileShare.None) =>
        new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.Delete, share, 81920, FileOptions.None, PoolKeyFiles.RestrictedFileSecurity());
}

/// <summary>Pure helpers for the event log queries (testable anywhere).</summary>
public static class SupportEventQueries
{
    /// <summary>The XPath filter: time, levels (Critical, Error, Warning) and provider as asked.</summary>
    public static string XPath(EventQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var conditions = new List<string>
        {
            $"TimeCreated[@SystemTime>='{query.SinceUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)}']",
        };
        if (query.ErrorsAndWarningsOnly)
        {
            conditions.Add("(Level=1 or Level=2 or Level=3)");
        }

        if (query.Provider is { } provider)
        {
            conditions.Add($"Provider[@Name='{provider.Replace("'", "&apos;", StringComparison.Ordinal)}']");
        }

        return $"*[System[{string.Join(" and ", conditions)}]]";
    }

    /// <summary>A standard level's name (0 LogAlways, 1 Critical, 2 Error, 3 Warning, 4 Information, 5 Verbose).</summary>
    public static string LevelName(byte? level) => level switch
    {
        1 => "Critical",
        2 => "Error",
        3 => "Warning",
        4 or 0 => "Information",
        5 => "Verbose",
        null => "Unknown",
        _ => level.Value.ToString(CultureInfo.InvariantCulture),
    };
}
