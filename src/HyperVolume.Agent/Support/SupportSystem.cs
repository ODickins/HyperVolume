namespace HyperVolume.Agent.Support;

/// <summary>A WMI/CIM query's rows: each row is the instance's properties by name (values as CIM returned them).</summary>
public sealed record CimRows(IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows);

/// <summary>The namespace or class doesn't exist here (no cluster, no Hyper-V role): not applicable, not a failure.</summary>
public sealed record CimNotPresent(string What);

public sealed record CimFailed(string Message);

public union CimQueryResult(CimRows, CimNotPresent, CimFailed);

/// <summary>
/// Read-only WMI over Microsoft.Management.Infrastructure (never <c>System.Management</c>, never PowerShell). Synchronous:
/// collectors run on their own thread with a timeout. Tests use a fake.
/// </summary>
public interface ICimQuery
{
    /// <param name="packetPrivacy">DCOM with packet privacy (required by <c>root\MSCluster</c>, amendment 19).</param>
    CimQueryResult Query(string cimNamespace, string wql, bool packetPrivacy = false);
}

/// <summary>Read-only access to <c>HKEY_LOCAL_MACHINE</c> (64-bit view). Paths are relative to HKLM. Tests use a fake.</summary>
public interface IRegistryReader
{
    /// <summary>The value, or null when the key or value doesn't exist (or can't be read).</summary>
    object? GetValue(string keyPath, string valueName);

    /// <summary>The key's subkey names, or null when the key doesn't exist.</summary>
    IReadOnlyList<string>? GetSubKeyNames(string keyPath);

    /// <summary>The key's value names, or null when the key doesn't exist.</summary>
    IReadOnlyList<string>? GetValueNames(string keyPath);
}

/// <summary>One event: <see cref="Message"/> is the rendered text (scrubbed before it is written, like everything else).</summary>
public sealed record SupportEvent(DateTimeOffset TimeUtc, long Id, string Level, string? Provider, string? Message);

/// <param name="Truncated">More events matched than were read.</param>
public sealed record SupportEvents(IReadOnlyList<SupportEvent> Events, bool Truncated);

/// <summary>The channel isn't registered on this host (no Hyper-V role, no failover clustering).</summary>
public sealed record EventChannelMissing(string Channel);

public sealed record EventReadFailed(string Message);

public union EventReadResult(SupportEvents, EventChannelMissing, EventReadFailed);

/// <summary>A query: newest first, at most <paramref name="MaxEvents"/>, since <paramref name="SinceUtc"/>.</summary>
/// <param name="Provider">Only this provider's events (the Application log's <c>HyperVolume Agent</c>), or null.</param>
/// <param name="ErrorsAndWarningsOnly">Critical, Error and Warning only (the System log).</param>
public sealed record EventQuery(string Channel, DateTimeOffset SinceUtc, int MaxEvents, string? Provider = null, bool ErrorsAndWarningsOnly = false);

/// <summary>Reads Windows event logs (<c>EventLogReader</c>). Tests use a fake.</summary>
public interface IEventLogSource
{
    EventReadResult Read(EventQuery query, CancellationToken cancellationToken);
}

/// <summary>One access rule, readable: the principal's name (or SID), its rights and where it came from.</summary>
public sealed record SupportAce(string Principal, string Sid, string Type, string Rights, bool Inherited, string Inheritance);

/// <summary>A file's or folder's owner and DACL, as SDDL and as readable entries.</summary>
public sealed record SupportAcl(string? Owner, string? OwnerSid, string Sddl, bool Protected, IReadOnlyList<SupportAce> Entries);

public sealed record SupportAclMissing;

public sealed record SupportAclUnreadable(string Reason);

public union SupportAclResult(SupportAcl, SupportAclMissing, SupportAclUnreadable);

/// <summary>Reads a path's security descriptor (owner + DACL only; never the content). Tests use a fake.</summary>
public interface IAclReader
{
    SupportAclResult Read(string path);
}

/// <summary>Whether the agent's single-instance mutex exists (amendment 18: opened, never acquired).</summary>
public enum InstanceMutexState
{
    Absent,
    Exists,
    AccessDenied,
    Unknown,
}

public sealed record ProcessDetails(DateTimeOffset? StartTimeUtc, long? WorkingSetBytes);

public sealed record FileDetails(string Path, long SizeBytes, string? FileVersion, string? ProductVersion, string Sha256);

/// <summary>Facts about this process and machine the collectors need (Windows API calls). Tests use a fake.</summary>
public interface IHostInfo
{
    bool IsElevated { get; }

    /// <summary>The running exe (the agent), or null.</summary>
    string? ProcessPath { get; }

    InstanceMutexState InstanceMutex();

    /// <summary>A process's start time and working set, or null when it isn't running or can't be read.</summary>
    ProcessDetails? Process(int processId);

    /// <summary>A file's size, version and SHA-256, or null when it can't be read.</summary>
    FileDetails? File(string path);
}

/// <summary>Creates a new file with SYSTEM + Administrators only, protected, at creation (pack zips). Tests use a plain file.</summary>
public interface IRestrictedFileCreator
{
    /// <summary>Creates <paramref name="path"/> (it must not exist) for writing, shared as <paramref name="share"/>.</summary>
    Stream CreateNew(string path, FileShare share = FileShare.None);
}

/// <summary>Everything Windows-specific a snapshot reads, behind interfaces so collectors are testable anywhere.</summary>
public sealed record SupportSystem(ICimQuery Cim, IRegistryReader Registry, IEventLogSource EventLog, IAclReader Acls, IHostInfo Host);
