using System.Globalization;
using System.Text.Json.Nodes;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// One part of a snapshot. It reads (never changes anything) and puts what it found into its
/// <see cref="SupportOutput"/>; the orchestrator writes it once the collector completes, and seals it when the
/// collector's time is up (amendment 2). An exception is <c>failed</c>; <see cref="SupportOutput.Skip"/> is
/// <c>skipped</c> (doesn't apply here). The snapshot carries on either way.
/// </summary>
public interface ISupportCollector
{
    /// <summary><c>host.os</c>, <c>hyperv.vms</c>, …: its name in <c>manifest.json</c>.</summary>
    string Name { get; }

    /// <summary>How long it may take (amendment 3: most get <c>--timeout</c>, 30 s by default; the slow ones more).</summary>
    TimeSpan Timeout(SupportContext context);

    Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken);
}

/// <summary>Helpers the collectors share: picking named CIM properties into JSON, and running a query.</summary>
internal static class Collect
{
    /// <summary>The named properties of a CIM row, converted to JSON (nothing else from the row is ever written).</summary>
    public static JsonObject Pick(IReadOnlyDictionary<string, object?> row, params ReadOnlySpan<string> names)
    {
        var result = new JsonObject();
        foreach (var name in names)
        {
            if (row.TryGetValue(name, out var value))
            {
                result[name] = ToNode(value);
            }
        }

        return result;
    }

    /// <summary>A CIM value as JSON: numbers and booleans as such, times as ISO-8601 UTC, arrays element-wise, the rest as text.</summary>
    public static JsonNode? ToNode(object? value) => value switch
    {
        null => null,
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        byte or sbyte or short or ushort or int or uint or long => JsonValue.Create(Convert.ToInt64(value, CultureInfo.InvariantCulture)),
        ulong u => u <= long.MaxValue ? JsonValue.Create((long)u) : JsonValue.Create(u.ToString(CultureInfo.InvariantCulture)),
        float or double or decimal => JsonValue.Create(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
        DateTime d => JsonValue.Create(Iso(new DateTimeOffset(d.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(d, DateTimeKind.Local) : d))),
        DateTimeOffset o => JsonValue.Create(Iso(o)),
        TimeSpan t => JsonValue.Create(t.ToString("c", CultureInfo.InvariantCulture)),
        Guid g => JsonValue.Create(g.ToString("D")),
        System.Collections.IEnumerable list => new JsonArray([.. list.Cast<object?>().Select(ToNode)]),
        _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture)),
    };

    public static string Iso(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static JsonNode? Iso(DateTimeOffset? time) => time is { } t ? JsonValue.Create(Iso(t)) : null;

    /// <summary>
    /// A CIM query's rows, picked; a missing namespace or class or a failure is recorded in <paramref name="into"/> as
    /// <c>{ "error": … }</c> / <c>{ "notPresent": … }</c> and gives null.
    /// </summary>
    public static JsonArray? Rows(SupportContext context, JsonObject into, string property, string cimNamespace, string wql, params string[] names)
    {
        switch (context.System.Cim.Query(cimNamespace, wql).Value)
        {
            case CimRows rows:
                var array = new JsonArray([.. rows.Rows.Select(r => (JsonNode)Pick(r, names))]);
                into[property] = array;
                return array;
            case CimNotPresent missing:
                into[property] = new JsonObject { ["notPresent"] = missing.What };
                return null;
            case CimFailed failed:
                into[property] = new JsonObject { ["error"] = failed.Message };
                return null;
            default:
                return null;
        }
    }

    /// <summary>The query's rows, or null (with why in <paramref name="problem"/>).</summary>
    public static IReadOnlyList<IReadOnlyDictionary<string, object?>>? Query(SupportContext context, string cimNamespace, string wql, out string? problem, bool packetPrivacy = false)
    {
        switch (context.System.Cim.Query(cimNamespace, wql, packetPrivacy).Value)
        {
            case CimRows rows:
                problem = null;
                return rows.Rows;
            case CimNotPresent missing:
                problem = $"not present ({missing.What})";
                return null;
            case CimFailed failed:
                problem = failed.Message;
                return null;
            default:
                problem = "no result";
                return null;
        }
    }

    public static string? Text(IReadOnlyDictionary<string, object?> row, string name) =>
        row.TryGetValue(name, out var value) && value is not null ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;

    public static long? Number(IReadOnlyDictionary<string, object?> row, string name)
    {
        if (!row.TryGetValue(name, out var value) || value is null)
        {
            return null;
        }

        try
        {
            return Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>config validate</c>'s exact output for a file, read through <see cref="SupportFiles.ReadShared"/> (sharing read,
    /// write and delete; no reparse point; never from <c>_keys</c>) and validated from memory (C6). Null when it wasn't read.
    /// </summary>
    public static string? Validation(string path, string? expectedFolder, IReadOnlyList<string> forbidden, out string? problem)
    {
        var read = SupportFiles.ReadShared(path, expectedFolder, forbidden);
        problem = read.Problem;
        if (read.Content is not { } content)
        {
            return null;
        }

        using var text = new StringWriter();
        Configuration.ConfigValidateCommand.ValidateContent(path, content, text, text);
        return text.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>The folders no snapshot file may resolve into: the root's <c>_keys</c>.</summary>
    public static IReadOnlyList<string> Forbidden(SupportContext context) =>
        context.Root.Path is { } root ? [Volumes.VolumeFiles.KeysFolderPath(root)] : [];

    /// <summary>A registry value as JSON (strings, numbers, string arrays; binary as hex).</summary>
    public static JsonNode? Registry(SupportContext context, string key, string value) => context.System.Registry.GetValue(key, value) switch
    {
        null => null,
        byte[] bytes => JsonValue.Create(Convert.ToHexString(bytes)),
        var other => ToNode(other),
    };
}

/// <summary>The OS facts <c>summary.txt</c> uses.</summary>
public sealed record OsFact(string? Caption, string? Build, long? Ubr, string? DisplayVersion, string? InstallationType, DateTimeOffset? LastBootUtc, IReadOnlyList<string> RebootPending);

public sealed record HotfixFact(IReadOnlyList<string> Ids);

public sealed record HardwareFact(string? Manufacturer, string? Model, string? Cpu, long? MemoryBytes, string? Domain);

/// <param name="RootCsv">The CSV holding the VHDX root (name, state), if found.</param>
public sealed record ClusterFact(bool Clustered, string? Name, int Nodes, IReadOnlyList<string> NodeStates, string? RootCsv, string? Problem);

public sealed record ServiceFact(bool Installed, string? State, string? StartMode, long? ProcessId, InstanceMutexState Mutex, string? ExePath = null);

public sealed record InstallFact(string? MsiVersion, string? ExeVersion);

/// <summary>A host from <c>_hosts</c>, compared with this one.</summary>
/// <param name="HyperVUnavailableSince">That host's agent can't list its VMs since then (it holds its leases and changes nothing).</param>
/// <param name="StillApplying">
/// A different hash that is younger than <see cref="HostStatusService.SettleTime"/>: a change still on its way to one of
/// the two hosts, so not a problem yet.
/// </param>
public sealed record OtherHost(
    string Name,
    bool Live,
    string? Hash,
    bool SameHash,
    Guid? StorageId,
    bool SameStorageId,
    DateTimeOffset LastHeartbeatUtc,
    DateTimeOffset? HyperVUnavailableSince = null,
    bool StillApplying = false);

public sealed record ConfigFact(
    string? SharedHash, bool? SharedValid, int SharedErrors, string Source, string? Note, string? MyAppliedHash,
    IReadOnlyList<OtherHost> Hosts, IReadOnlyList<string> OutOfSync, IReadOnlyList<string> StorageIdMismatches, string LogLevels,
    DateTimeOffset? MyHyperVUnavailableSince = null);

public sealed record PoolFact(string Name, bool Configured, int? Volumes, long? VirtualBytes, long? FileBytes, string? Problem);

public sealed record PoolsFact(IReadOnlyList<PoolFact> Pools, long? CsvFreeBytes, long? CsvReserveBytes);

public sealed record KeysFact(IReadOnlyList<string> Problems);

/// <summary>A VM with HyperVolume disks: its checkpoint state matters (checkpoints on a node VM chain its volumes).</summary>
public sealed record VmFact(string Name, string State, int ManagedDisks, int? Checkpoints, string? CheckpointType);

public sealed record VmsFact(IReadOnlyList<VmFact> WithVolumes, int InScope, int Others);

/// <summary>Log lines naming each <c>--volume</c> (scrubbed), from the <c>logs</c> collector.</summary>
public sealed record VolumeLogLinesFact(IReadOnlyDictionary<string, IReadOnlyList<string>> Lines);

public sealed record EventLogFact(string Channel, string Status, int Events);
