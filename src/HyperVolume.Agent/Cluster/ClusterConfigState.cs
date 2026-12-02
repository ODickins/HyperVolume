using HyperVolume.Protocol;

namespace HyperVolume.Agent.Cluster;

/// <summary>The cluster settings in use. <see cref="Hash"/> is the SHA-256 (lowercase hex) of the applied file's bytes.</summary>
public sealed record ClusterConfigStatus(ClusterConfigSource Source, string? Hash, int? SchemaVersion, DateTimeOffset? AppliedAtUtc)
{
    public static readonly ClusterConfigStatus None = new(ClusterConfigSource.None, null, null, null);

    /// <summary>False: no cluster settings at all. Mutating requests are refused and the reconciler does nothing.</summary>
    public bool HasConfig => Source != ClusterConfigSource.None;

    public ClusterConfigInfo ToProtocol() => new(Source, Hash, SchemaVersion, AppliedAtUtc);
}

public interface IClusterConfigState
{
    ClusterConfigStatus Current { get; }

    /// <summary>Completes once startup has settled on shared, last-known-good or no settings.</summary>
    Task WhenFirstLoaded { get; }

    /// <summary>Raised after a configuration is applied (or the source changes).</summary>
    event Action<ClusterConfigStatus>? Applied;
}

/// <summary>Errors for requests made while there are no cluster settings.</summary>
public static class ClusterConfigErrors
{
    public static ErrorResponse Unavailable() => new()
    {
        Code = ErrorCode.ClusterConfigUnavailable,
        Message = "The agent has no cluster settings (no valid <VhdRoot>\\_config\\cluster.json and no last-known-good copy), so it changes nothing. Retry: it resumes as soon as a valid cluster.json is readable.",
    };
}
