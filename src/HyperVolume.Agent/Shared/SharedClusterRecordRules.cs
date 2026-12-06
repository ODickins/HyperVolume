using System.Net;
using System.Net.Sockets;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Shared;

/// <summary>The put may be stored: <see cref="Record"/> is what to write (generation set by the agent).</summary>
public sealed record ClusterRecordPutAllowed(SharedClusterRecord Record, bool Rebound);

/// <summary><c>expectedGeneration</c> isn't the stored generation (compare-and-swap lost): <c>leaseConflict</c>.</summary>
public sealed record ClusterRecordGenerationConflict(string Message);

/// <summary>A change the agent doesn't allow: <c>sharedRefused clusterRecordChangeRefused</c>.</summary>
public sealed record ClusterRecordChangeRefused(string Message);

/// <summary>The creating put while <c>SharedVolumes.Enabled</c> is false: <c>sharedRefused sharedVolumesUnavailable</c>.</summary>
public sealed record ClusterRecordFeatureDisabled(string Message);

public union ClusterRecordPutDecision(ClusterRecordPutAllowed, ClusterRecordGenerationConflict, ClusterRecordChangeRefused, ClusterRecordFeatureDisabled);

/// <summary>
/// Which changes a <c>putSharedClusterRecord</c> may make to a pool's OCFS2 cluster record (plan 07 D6, D11), pure and
/// table-tested. Allowed: creating the record (while <c>SharedVolumes.Enabled</c>); setting <c>heartbeatRegionUuid</c>
/// once; appending an entry for the <b>caller's</b> VM with number = <c>nextNodeNumber</c> (then incremented), refused
/// if it would leave a duplicate <c>ip</c>, <c>hostname</c> or <c>vmId</c>; a <c>nodeName</c>-only change of the caller's
/// own entry; re-binding an entry's <c>vmId</c> to the caller's VM only with an unexpired <c>rebindApproved</c> for that
/// hostname (host command <c>shared ocfs2-rebind</c>) and only when the old VM holds no live (or unreadable, unexpired)
/// holder lease on <c>_o2hb</c>. Fixed fields never change; entries are never removed; <c>rebindApproved</c> is only ever
/// written by the host command (a put may carry it back unchanged or drop it, and an accepted re-bind consumes it).
/// </summary>
public static class SharedClusterRecordRules
{
    public const int MaxClusterNameLength = 16;
    public const int MaxHostnameLength = 64;
    public const int MaxNodeNameLength = 63;

    /// <summary>o2cb node numbers are 0..254.</summary>
    public const int MaxNodeNumber = 254;

    /// <param name="stored">The record on disk (null when there is none).</param>
    /// <param name="oldVmHoldsHeartbeat">Whether a VM holds a live (or unreadable, unexpired) holder lease on <c>_o2hb</c>.</param>
    public static ClusterRecordPutDecision Check(
        SharedClusterRecord? stored,
        SharedClusterRecord proposed,
        long expectedGeneration,
        Guid caller,
        bool sharedVolumesEnabled,
        DateTimeOffset now,
        Func<Guid, bool> oldVmHoldsHeartbeat,
        string? heartbeatFsUuid = null)
    {
        ArgumentNullException.ThrowIfNull(proposed);
        ArgumentNullException.ThrowIfNull(oldVmHoldsHeartbeat);
        if (stored is null)
        {
            if (expectedGeneration != 0)
            {
                return new ClusterRecordGenerationConflict($"There is no cluster record yet (expected generation {expectedGeneration}); a creating put uses 0.");
            }

            if (!sharedVolumesEnabled)
            {
                return new ClusterRecordFeatureDisabled("Shared volumes aren't enabled on this storage (cluster.json SharedVolumes.Enabled), so a new cluster record can't be created.");
            }

            return HeartbeatProblem(null, proposed, heartbeatFsUuid) is { } createProblem
                ? new ClusterRecordChangeRefused(createProblem)
                : CheckCreate(proposed, caller);
        }

        if (expectedGeneration != stored.Generation)
        {
            return new ClusterRecordGenerationConflict($"The cluster record is at generation {stored.Generation}, not {expectedGeneration}; read it again.");
        }

        if (Shape(proposed) is { } invalid)
        {
            return new ClusterRecordChangeRefused(invalid);
        }

        if (FixedFieldChange(stored, proposed) is { } fixedField)
        {
            return new ClusterRecordChangeRefused($"{fixedField} is fixed when the cluster record is created and never changes (the offline reset is the only way).");
        }

        if (proposed.RebindApproved is { } carried && carried != stored.RebindApproved)
        {
            return new ClusterRecordChangeRefused("rebindApproved is written only by the host command 'shared ocfs2-rebind'.");
        }

        if (stored.HeartbeatRegionUuid is { } hb && !string.Equals(hb, proposed.HeartbeatRegionUuid, StringComparison.Ordinal))
        {
            return new ClusterRecordChangeRefused("heartbeatRegionUuid is set once and never changes.");
        }

        if (HeartbeatProblem(stored, proposed, heartbeatFsUuid) is { } heartbeatProblem)
        {
            return new ClusterRecordChangeRefused(heartbeatProblem);
        }

        var before = stored.Nodes.GroupBy(n => n.Number).ToDictionary(g => g.Key, g => g.First());
        var after = proposed.Nodes.ToDictionary(n => n.Number);
        if (stored.Nodes.FirstOrDefault(n => !after.ContainsKey(n.Number)) is { } removed)
        {
            return new ClusterRecordChangeRefused($"node {removed.Number} ({removed.Hostname}) can't be removed online (only the offline reset clears entries).");
        }

        var added = proposed.Nodes.Where(n => !before.ContainsKey(n.Number)).ToList();
        var changed = proposed.Nodes.Where(n => before.TryGetValue(n.Number, out var old) && old != n).ToList();
        if (added.Count + changed.Count > 1)
        {
            return new ClusterRecordChangeRefused("a put may add or change at most one node entry.");
        }

        if (added is [var entry])
        {
            if (entry.VmId != caller)
            {
                return new ClusterRecordChangeRefused($"a node may only register itself (the entry for {entry.Hostname} names another VM).");
            }

            if (entry.Number != stored.NextNodeNumber || proposed.NextNodeNumber != stored.NextNodeNumber + 1)
            {
                return new ClusterRecordChangeRefused($"a new entry takes number {stored.NextNodeNumber} (nextNodeNumber), and nextNodeNumber becomes {stored.NextNodeNumber + 1}.");
            }
        }
        else if (proposed.NextNodeNumber != stored.NextNodeNumber)
        {
            return new ClusterRecordChangeRefused("nextNodeNumber changes only when an entry is added.");
        }

        var rebound = false;
        if (changed is [var updated])
        {
            var old = before[updated.Number];
            if (!string.Equals(old.Hostname, updated.Hostname, StringComparison.Ordinal) || !string.Equals(old.Ip, updated.Ip, StringComparison.Ordinal))
            {
                return new ClusterRecordChangeRefused($"node {old.Number}'s hostname and ip can't change online (only the offline reset).");
            }

            if (old.VmId == updated.VmId)
            {
                if (old.VmId != caller)
                {
                    return new ClusterRecordChangeRefused($"only node {old.Hostname} itself may change its nodeName.");
                }
            }
            else
            {
                if (updated.VmId != caller)
                {
                    return new ClusterRecordChangeRefused($"node {old.Hostname} can only be re-bound to the calling VM.");
                }

                if (stored.RebindApproved is not { } approval || !string.Equals(approval.Hostname, old.Hostname, StringComparison.Ordinal))
                {
                    return new ClusterRecordChangeRefused($"re-binding node {old.Hostname} to another VM needs an administrator's approval: run 'shared ocfs2-rebind --hostname {old.Hostname} --confirm' on a Hyper-V host.");
                }

                if (approval.ExpiresUtc <= now)
                {
                    return new ClusterRecordChangeRefused($"the approval to re-bind node {old.Hostname} expired at {approval.ExpiresUtc:o}; run 'shared ocfs2-rebind' again.");
                }

                if (oldVmHoldsHeartbeat(old.VmId))
                {
                    return new ClusterRecordChangeRefused($"node {old.Hostname}'s previous VM {old.VmId} still holds the heartbeat volume; turn it off first.");
                }

                rebound = true;
            }
        }

        if (Duplicate(proposed.Nodes) is { } clash)
        {
            return new ClusterRecordChangeRefused(clash);
        }

        if (SharedFileStore.Serialize(proposed).Length > SharedFileStore.MaxClusterRecordBytes)
        {
            return new ClusterRecordChangeRefused($"the cluster record would exceed {SharedFileStore.MaxClusterRecordBytes} bytes; the offline reset ('shared ocfs2-reset-record') compacts it.");
        }

        return new ClusterRecordPutAllowed(proposed with
        {
            Generation = stored.Generation + 1,
            RebindApproved = rebound ? null : stored.RebindApproved,
        }, rebound);
    }

    /// <summary>The creating put: a valid shape, no approval, and at most the caller's own entry (numbered <c>nextNodeNumber − 1</c>).</summary>
    private static ClusterRecordPutDecision CheckCreate(SharedClusterRecord proposed, Guid caller)
    {
        if (Shape(proposed) is { } invalid)
        {
            return new ClusterRecordChangeRefused(invalid);
        }

        if (proposed.RebindApproved is not null)
        {
            return new ClusterRecordChangeRefused("rebindApproved is written only by the host command 'shared ocfs2-rebind'.");
        }

        switch (proposed.Nodes)
        {
            case []:
                break;
            case [var only] when only.VmId == caller && only.Number == proposed.NextNodeNumber - 1:
                break;
            default:
                return new ClusterRecordChangeRefused("a new cluster record may hold only the creating VM's own entry, numbered nextNodeNumber - 1.");
        }

        return new ClusterRecordPutAllowed(proposed with { Generation = 1 }, Rebound: false);
    }

    /// <summary>
    /// A put that sets <c>heartbeatRegionUuid</c> (none stored yet) must name the heartbeat volume's own filesystem: the
    /// <c>_o2hb</c> volume is formatted and its <c>volume.json.fsUuid</c> (<paramref name="heartbeatFsUuid"/>; null when it
    /// isn't formatted or has no record) equals it. Null = fine.
    /// </summary>
    private static string? HeartbeatProblem(SharedClusterRecord? stored, SharedClusterRecord proposed, string? heartbeatFsUuid)
    {
        if (proposed.HeartbeatRegionUuid is not { } uuid || stored?.HeartbeatRegionUuid is not null)
        {
            return null;
        }

        if (heartbeatFsUuid is null)
        {
            return "heartbeatRegionUuid can only be set once the heartbeat volume (_o2hb) is formatted.";
        }

        var same = Guid.TryParse(uuid, out var a) && Guid.TryParse(heartbeatFsUuid, out var b) ? a == b : string.Equals(uuid, heartbeatFsUuid, StringComparison.OrdinalIgnoreCase);
        return same ? null : "heartbeatRegionUuid must be the heartbeat volume's filesystem UUID (its volume.json fsUuid).";
    }

    /// <summary>Field rules every stored record must meet (also used by the host commands before they write).</summary>
    public static string? Shape(SharedClusterRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrEmpty(record.ClusterName) || record.ClusterName.Length > MaxClusterNameLength || !record.ClusterName.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            return $"clusterName must be 1-{MaxClusterNameLength} characters of [A-Za-z0-9_-].";
        }

        if (record.Port is < 1 or > 65535)
        {
            return "port must be 1-65535.";
        }

        if (record.DeadThreshold is < 3 or > 10000 || record.IdleTimeoutMs is < 1000 or > 3_600_000
            || record.KeepaliveDelayMs < 1 || record.KeepaliveDelayMs >= record.IdleTimeoutMs || record.ReconnectDelayMs is < 1 or > 3_600_000)
        {
            return "the timeouts are out of range (deadThreshold 3-10000, idleTimeoutMs 1000-3600000, keepaliveDelayMs below idleTimeoutMs, reconnectDelayMs 1-3600000).";
        }

        if (record.FenceMethod != SharedFenceMethod.Reset)
        {
            return "fenceMethod must be reset.";
        }

        if (record.NextNodeNumber is < 0 or > MaxNodeNumber + 1)
        {
            return $"nextNodeNumber must be 0-{MaxNodeNumber + 1}.";
        }

        if (record.HeartbeatRegionUuid is { } uuid && (uuid.Length is 0 or > 64 || !uuid.All(c => char.IsAsciiHexDigit(c) || c == '-')))
        {
            return "heartbeatRegionUuid must be a UUID.";
        }

        foreach (var node in record.Nodes)
        {
            if (string.IsNullOrEmpty(node.Hostname) || node.Hostname.Length > MaxHostnameLength || !IsNodeText(node.Hostname))
            {
                return $"a node's hostname must be 1-{MaxHostnameLength} characters of [A-Za-z0-9._-], not starting with '.' ('.' and '..' are refused).";
            }

            if (string.IsNullOrEmpty(node.NodeName) || node.NodeName.Length > MaxNodeNameLength || !IsNodeText(node.NodeName))
            {
                return $"node {node.Hostname}'s nodeName must be 1-{MaxNodeNameLength} characters of [A-Za-z0-9._-], not starting with '.' ('.' and '..' are refused).";
            }

            if (!IPAddress.TryParse(node.Ip, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != node.Ip)
            {
                return $"node {node.Hostname}'s ip must be an IPv4 address (o2net is IPv4 only).";
            }

            if (node.Number < 0 || node.Number >= record.NextNodeNumber)
            {
                return $"node {node.Hostname}'s number {node.Number} must be below nextNodeNumber {record.NextNodeNumber}.";
            }

            if (node.VmId == Guid.Empty)
            {
                return $"node {node.Hostname} has no vmId.";
            }
        }

        return record.Nodes.GroupBy(n => n.Number).FirstOrDefault(g => g.Count() > 1) is { } twice ? $"node number {twice.Key} appears twice." : null;
    }

    private static string? FixedFieldChange(SharedClusterRecord stored, SharedClusterRecord proposed) =>
        !string.Equals(stored.ClusterName, proposed.ClusterName, StringComparison.Ordinal) ? "clusterName"
        : stored.Port != proposed.Port ? "port"
        : stored.DeadThreshold != proposed.DeadThreshold ? "deadThreshold"
        : stored.IdleTimeoutMs != proposed.IdleTimeoutMs ? "idleTimeoutMs"
        : stored.KeepaliveDelayMs != proposed.KeepaliveDelayMs ? "keepaliveDelayMs"
        : stored.ReconnectDelayMs != proposed.ReconnectDelayMs ? "reconnectDelayMs"
        : stored.FenceMethod != proposed.FenceMethod ? "fenceMethod"
        : null;

    /// <summary>A duplicate ip, hostname or vmId would wedge every live node (o2nm refuses duplicate addresses).</summary>
    private static string? Duplicate(IReadOnlyList<SharedClusterNode> nodes)
    {
        foreach (var (what, key) in new (string, Func<SharedClusterNode, string>)[]
                 {
                     ("ip", n => n.Ip),
                     ("hostname", n => n.Hostname.ToLowerInvariant()),
                     ("vmId", n => n.VmId.ToString()),
                 })
        {
            if (nodes.GroupBy(key).FirstOrDefault(g => g.Count() > 1) is { } clash)
            {
                return $"the {what} '{clash.Key}' would appear twice (nodes {string.Join(" and ", clash.Select(n => $"{n.Number} ({n.Hostname})"))}).";
            }
        }

        return null;
    }

    /// <summary>
    /// <c>hostname</c> and <c>nodeName</c> go into the guests' <c>cluster.conf</c> and configfs names: ASCII letters, digits,
    /// <c>.</c>, <c>_</c> and <c>-</c> only (no whitespace, separators or control characters), and never starting with
    /// <c>.</c> (so never <c>.</c>, <c>..</c> or any other all-dots name: a configfs directory of that name can't exist).
    /// </summary>
    internal static bool IsNodeText(string value) =>
        value.Length > 0 && value[0] != '.' && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
}
