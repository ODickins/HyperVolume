using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

/// <summary>How an OCFS2 node fences itself (o2cb's <c>fence_method</c>). Only <see cref="Reset"/> is supported.</summary>
public enum SharedFenceMethod
{
    /// <summary>Hard reset of the node.</summary>
    [JsonStringEnumMemberName("reset")]
    Reset,
}

/// <summary>One OCFS2 node registered in a <see cref="SharedClusterRecord"/>.</summary>
/// <param name="Hostname">The node's UTS hostname (<c>uname -n</c>); unique in the record.</param>
/// <param name="NodeName">The Kubernetes node name.</param>
/// <param name="VmId">The node VM's ID; unique in the record.</param>
/// <param name="Ip">The node's IPv4 address on the OCFS2 network; unique in the record.</param>
/// <param name="Number">The o2cb node number, never reused once handed out.</param>
public sealed record SharedClusterNode(
    string Hostname,
    string NodeName,
    Guid VmId,
    string Ip,
    int Number);

/// <summary>
/// An administrator's approval (host command <c>shared ocfs2-rebind</c>) for re-binding the entry with this
/// <see cref="Hostname"/> to the calling VM, valid until <see cref="ExpiresUtc"/>.
/// </summary>
public sealed record SharedRebindApproval(string Hostname, DateTimeOffset ExpiresUtc);

/// <summary>
/// A pool's OCFS2 cluster record (<c>_shared\&lt;pool&gt;\_o2hb\cluster.json</c>), read and written only through the
/// agent. The first seven fields are fixed at creation; the rest change only through the transitions the agent allows.
/// </summary>
public sealed record SharedClusterRecord
{
    /// <summary>The o2cb cluster name (stamped into every volume by mkfs; never changes).</summary>
    public required string ClusterName { get; init; }

    /// <summary>The o2net TCP port.</summary>
    public required int Port { get; init; }

    public required int DeadThreshold { get; init; }

    public required int IdleTimeoutMs { get; init; }

    public required int KeepaliveDelayMs { get; init; }

    public required int ReconnectDelayMs { get; init; }

    public required SharedFenceMethod FenceMethod { get; init; }

    /// <summary>Incremented by every accepted put (compare-and-swap key).</summary>
    public required long Generation { get; init; }

    /// <summary>The heartbeat volume's filesystem UUID; set once, absent until then.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HeartbeatRegionUuid { get; init; }

    /// <summary>The number the next registered node gets (monotonic; a removed entry's number is never reused).</summary>
    public required int NextNodeNumber { get; init; }

    public required IReadOnlyList<SharedClusterNode> Nodes { get; init; }

    /// <summary>An unexpired administrator approval for a re-bind; absent when none was given.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SharedRebindApproval? RebindApproved { get; init; }
}
