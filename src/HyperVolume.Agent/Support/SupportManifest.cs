using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using HyperVolume.Agent.Support.View;

namespace HyperVolume.Agent.Support;

/// <summary>A collector's outcome in <c>manifest.json</c>.</summary>
public static class CollectorStatus
{
    public const string Ok = "ok";
    public const string Failed = "failed";
    public const string TimedOut = "timedOut";
    public const string Skipped = "skipped";
}

/// <param name="Name">The collector (<c>host.os</c>, <c>hyperv.vms</c>, …).</param>
/// <param name="Status">One of <see cref="CollectorStatus"/>.</param>
/// <param name="Error">Why it failed, timed out or was skipped (scrubbed like everything else).</param>
/// <param name="Files">What it wrote, relative to the snapshot folder.</param>
/// <param name="ThreadAbandoned">
/// It timed out and its work (a synchronous WMI, Event Log or I/O call) was still running: that thread is left until the
/// process exits; nothing it does after the timeout is written.
/// </param>
public sealed record CollectorRecord(string Name, string Status, long DurationMs, string? Error, IReadOnlyList<string> Files, bool ThreadAbandoned = false);

/// <param name="ScrubbedKeys">Pool key occurrences replaced in this file (never which key).</param>
public sealed record FileRecord(string Path, long SizeBytes, int ScrubbedKeys);

/// <summary>A JSON file copied masked (or, when it isn't valid JSON, described and not copied).</summary>
/// <param name="Path">The copy in the snapshot, or null when it wasn't copied.</param>
/// <param name="Source">The original's path on this host.</param>
/// <param name="MaskedProperties">Property paths whose values were masked.</param>
/// <param name="CommentsDropped">The original had comments, which the indented copy loses.</param>
/// <param name="NotCopied">Why there is no copy (not valid JSON: size, hash and parser position only).</param>
public sealed record MaskedFileRecord(string? Path, string Source, string SourceSha256, IReadOnlyList<string> MaskedProperties, bool CommentsDropped, string? NotCopied = null);

/// <param name="KeysLoaded">Distinct keys the scrubber searched for.</param>
/// <param name="PoolsLoaded">Pools whose key file was read.</param>
/// <param name="SkippedPools">Pools whose key file couldn't be read: their keys couldn't be scrubbed.</param>
/// <param name="RejectedCandidates">Candidate keys not used (implausible, or from a file or folder others can write).</param>
/// <param name="Problem">Why no key at all could be loaded (the root unavailable, <c>_keys</c> untrusted, a timeout), or null.</param>
/// <param name="LegacyNotUsed">Legacy <c>_pool.json</c> keys not used: their pool folder isn't admin-only (expected: Hyper-V grants VMs access).</param>
public sealed record ScrubberRecord(int KeysLoaded, int PoolsLoaded, IReadOnlyList<string> SkippedPools, int RejectedCandidates = 0, string? Problem = null, int LegacyNotUsed = 0);

public sealed record SupportManifestOptions(
    int? LogDays, bool NoLogs, bool NoEventLog, int TimeoutSeconds, bool AllVms, IReadOnlyList<string> Volumes);

/// <summary>
/// <c>manifest.json</c>: the snapshot format, who wrote it and when, and every collector's status, duration and error.
/// </summary>
/// <param name="Target">Where it was written: <c>share</c> (<c>&lt;VhdRoot&gt;\_support</c>), <c>local</c> (the fallback) or <c>out</c>.</param>
/// <param name="TargetNote">Why it isn't on the share (the fallback's reason), if it isn't.</param>
public sealed record SupportManifest(
    int FormatVersion,
    string AgentVersion,
    string Host,
    DateTimeOffset CreatedUtc,
    DateTimeOffset CompletedUtc,
    string Target,
    string? TargetNote,
    SupportManifestOptions Options,
    IReadOnlyList<CollectorRecord> Collectors,
    IReadOnlyList<FileRecord> Files,
    IReadOnlyList<MaskedFileRecord> MaskedFiles,
    ScrubberRecord Scrubber,
    IReadOnlyList<string> Notes)
{
    /// <summary>Bumped when a file's shape changes incompatibly (<c>support pack</c> reads <c>volumes.json</c>).</summary>
    public const int CurrentFormatVersion = 1;

    public const string FileName = "manifest.json";
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(SupportManifest))]
internal sealed partial class SupportManifestJsonContext : JsonSerializerContext;

/// <summary>The snapshot's JSON conventions: web names, indented, relaxed escaping (no <c>'</c> for quotes), no BOM.</summary>
internal static class SupportJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(
            SupportManifestJsonContext.Default, SupportViewJsonContext.Default),
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, (System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T)));

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize(json, (System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T)));
}
