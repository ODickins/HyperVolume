using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.Rules;

/// <summary>Who this node is in the OCFS2 cluster (plan 07 D11, Identity).</summary>
/// <param name="Hostname">UTS hostname (<c>uname -n</c>): the o2cb node name.</param>
/// <param name="NodeName">The Kubernetes node name.</param>
/// <param name="VmId">The node VM's ID (from the agent's handshake).</param>
/// <param name="Ip">The node's IPv4 address on the OCFS2 network.</param>
public sealed record NodeIdentity(string Hostname, string NodeName, Guid VmId, string Ip);

/// <summary>Create the record (expected generation 0).</summary>
public sealed record CreateRecord(SharedClusterRecord Record);

/// <summary>Put a changed record (append, nodeName-only change, heartbeat UUID).</summary>
public sealed record PutRecord(SharedClusterRecord Record, long ExpectedGeneration, string Why);

/// <summary>This node is already registered as <see cref="Entry"/>; nothing to change.</summary>
public sealed record AlreadyRegistered(SharedClusterNode Entry);

/// <summary>Same hostname, number and IP, another VM ID or node name: a re-bind (needs the slot idle and the admin's approval).</summary>
public sealed record RebindRequired(SharedClusterRecord Record, long ExpectedGeneration, SharedClusterNode Entry);

/// <summary>Registration refused (not ready + event naming the reason).</summary>
public sealed record RecordRegistrationRefused(string Reason);

public union RegistrationDecision(CreateRecord, PutRecord, AlreadyRegistered, RebindRequired, RecordRegistrationRefused);

/// <summary>
/// The OCFS2 driver's side of the cluster record rules (plan 07 D6, D11 Membership): what to put so the agent's
/// validation accepts it, and which partial matches to refuse before asking. Pure.
/// </summary>
public static class ClusterRecordRules
{
    public const int MaxNodes = 32;

    /// <summary>o2nm numbers 0–254.</summary>
    public const int MaxNodeNumber = 254;

    /// <summary>A Warning event once this many numbers have been handed out (the offline reset reclaims them).</summary>
    public const int NumbersWarningAt = 200;

    public const int MaxHostnameLength = 64;
    public const int MaxNodeNameLength = 63;

    /// <summary>The record Helm's values seed (generation 1, no nodes, numbers from 0).</summary>
    public static SharedClusterRecord NewRecord(O2cbSeed seed) => new()
    {
        ClusterName = seed.ClusterName,
        Port = seed.Port,
        DeadThreshold = seed.DeadThreshold,
        IdleTimeoutMs = seed.IdleTimeoutMs,
        KeepaliveDelayMs = seed.KeepaliveDelayMs,
        ReconnectDelayMs = seed.ReconnectDelayMs,
        FenceMethod = SharedFenceMethod.Reset,
        Generation = 1,
        NextNodeNumber = 0,
        Nodes = [],
    };

    /// <summary>Helm values that differ from the record's fixed fields (a Warning event: the record wins).</summary>
    public static IReadOnlyList<string> SeedDifferences(SharedClusterRecord record, O2cbSeed seed)
    {
        var differences = new List<string>();
        void Compare<T>(string name, T recorded, T helm)
        {
            if (!EqualityComparer<T>.Default.Equals(recorded, helm))
            {
                differences.Add($"{name}: record {recorded}, Helm {helm}");
            }
        }

        Compare("clusterName", record.ClusterName, seed.ClusterName);
        Compare("port", record.Port, seed.Port);
        Compare("deadThreshold", record.DeadThreshold, seed.DeadThreshold);
        Compare("idleTimeoutMs", record.IdleTimeoutMs, seed.IdleTimeoutMs);
        Compare("keepaliveDelayMs", record.KeepaliveDelayMs, seed.KeepaliveDelayMs);
        Compare("reconnectDelayMs", record.ReconnectDelayMs, seed.ReconnectDelayMs);
        return differences;
    }

    /// <summary>The next put of <paramref name="changed"/> over <paramref name="stored"/>: generation + 1.</summary>
    public static SharedClusterRecord NextGeneration(SharedClusterRecord stored, SharedClusterRecord changed) =>
        changed with { Generation = stored.Generation + 1 };

    /// <summary>
    /// The agent's rule for a record entry's names: ASCII letters, digits, '.', '_' and '-', not starting with '.' (so
    /// '.', '..' and any all-dots name are refused: the hostname becomes a configfs directory name).
    /// </summary>
    public static bool IsRecordName(string value, int maxLength) =>
        value.Length >= 1 && value.Length <= maxLength && value[0] != '.' && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    /// <summary>
    /// The driver's own check of this node's names before registering, as the agent checks them (hostname 1-64, node name
    /// 1-63, both [A-Za-z0-9._-]); null = fine. The message names the bad value.
    /// </summary>
    public static string? NameProblem(NodeIdentity me)
    {
        if (!IsRecordName(me.Hostname, MaxHostnameLength))
        {
            return $"the hostname '{me.Hostname}' can't go into the OCFS2 cluster record: it must be 1-{MaxHostnameLength} characters of [A-Za-z0-9._-], not starting with '.'";
        }

        if (!IsRecordName(me.NodeName, MaxNodeNameLength))
        {
            return $"the Kubernetes node name '{me.NodeName}' can't go into the OCFS2 cluster record: it must be 1-{MaxNodeNameLength} characters of [A-Za-z0-9._-], not starting with '.'";
        }

        return null;
    }

    public static RegistrationDecision Register(SharedClusterRecord? record, NodeIdentity me, O2cbSeed seed)
    {
        if (NameProblem(me) is { } nameProblem)
        {
            return new RecordRegistrationRefused(nameProblem);
        }

        if (record is null)
        {
            return new CreateRecord(NewRecord(seed));
        }

        var exact = record.Nodes.FirstOrDefault(n => n.Hostname == me.Hostname && n.NodeName == me.NodeName && n.VmId == me.VmId);
        if (exact is not null)
        {
            return exact.Ip == me.Ip
                ? new AlreadyRegistered(exact)
                : new RecordRegistrationRefused(
                    $"this node is registered as number {exact.Number} with IP {exact.Ip}, but its OCFS2 address is now {me.Ip}: an IP change needs the offline reset (runbook §OCFS2)");
        }

        var byHostname = record.Nodes.FirstOrDefault(n => n.Hostname == me.Hostname);
        if (byHostname is not null)
        {
            if (byHostname.Ip != me.Ip)
            {
                return new RecordRegistrationRefused(
                    $"hostname {me.Hostname} is registered as number {byHostname.Number} with IP {byHostname.Ip}, but this node's OCFS2 address is {me.Ip}: an IP change needs the offline reset (runbook §OCFS2)");
            }

            if (byHostname.VmId == me.VmId)
            {
                // A renamed Kubernetes node: the caller's own entry, nodeName only (accepted without approval).
                var renamed = Replace(record, byHostname, byHostname with { NodeName = me.NodeName });
                return new PutRecord(NextGeneration(record, renamed), record.Generation, $"node name {byHostname.NodeName} → {me.NodeName}");
            }

            // A rebuilt VM (same hostname, number and IP): re-bind the entry to this VM (and node name).
            var rebound = Replace(record, byHostname, byHostname with { VmId = me.VmId, NodeName = me.NodeName });
            return new RebindRequired(NextGeneration(record, rebound), record.Generation, byHostname);
        }

        if (record.Nodes.FirstOrDefault(n => n.Ip == me.Ip) is { } sameIp)
        {
            return new RecordRegistrationRefused(
                $"IP {me.Ip} is already registered for hostname {sameIp.Hostname} (number {sameIp.Number}, node {sameIp.NodeName}): o2net refuses duplicate addresses; fix the address or use the offline reset (runbook §OCFS2)");
        }

        if (record.Nodes.FirstOrDefault(n => n.VmId == me.VmId) is { } sameVm)
        {
            return new RecordRegistrationRefused(
                $"this VM is already registered as hostname {sameVm.Hostname} (number {sameVm.Number}): a hostname change needs the offline reset (runbook §OCFS2)");
        }

        if (record.Nodes.FirstOrDefault(n => n.NodeName == me.NodeName) is { } sameNodeName)
        {
            return new RecordRegistrationRefused(
                $"Kubernetes node {me.NodeName} is already registered for hostname {sameNodeName.Hostname} (number {sameNodeName.Number}): the hostname changed; use the offline reset (runbook §OCFS2)");
        }

        if (record.Nodes.Count >= MaxNodes)
        {
            return new RecordRegistrationRefused($"the OCFS2 cluster already has {record.Nodes.Count} nodes (at most {MaxNodes})");
        }

        if (record.NextNodeNumber > MaxNodeNumber)
        {
            return new RecordRegistrationRefused($"every o2cb node number (0-{MaxNodeNumber}) has been handed out: reclaim them with the offline reset (runbook §OCFS2)");
        }

        var entry = new SharedClusterNode(me.Hostname, me.NodeName, me.VmId, me.Ip, record.NextNodeNumber);
        var appended = record with { Nodes = [.. record.Nodes, entry], NextNodeNumber = record.NextNodeNumber + 1 };
        return new PutRecord(NextGeneration(record, appended), record.Generation, $"register {me.Hostname} as number {entry.Number}");
    }

    /// <summary>Whether the numbers handed out reached <see cref="NumbersWarningAt"/>.</summary>
    public static bool NumbersRunningOut(SharedClusterRecord record) => record.NextNodeNumber >= NumbersWarningAt;

    /// <summary>The record entry that is this node (hostname and VM ID), if any.</summary>
    public static SharedClusterNode? Me(SharedClusterRecord record, NodeIdentity me) =>
        record.Nodes.FirstOrDefault(n => n.Hostname == me.Hostname && n.VmId == me.VmId);

    private static SharedClusterRecord Replace(SharedClusterRecord record, SharedClusterNode old, SharedClusterNode replacement) =>
        record with { Nodes = [.. record.Nodes.Select(n => ReferenceEquals(n, old) ? replacement : n)] };
}

/// <summary>A node directory under <c>cluster/&lt;name&gt;/node/</c>.</summary>
/// <param name="Unreadable">One of <c>num</c>, <c>ipv4_address</c>, <c>ipv4_port</c> couldn't be read: can't tell.</param>
public sealed record ConfigfsNode(string Name, int Number, string Ip, int Port, bool Local, bool Unreadable = false);

public enum NodeDirState
{
    /// <summary>port, address and num all set.</summary>
    Complete,

    /// <summary>An addition that never finished (or a fresh mkdir): finish it as an addition.</summary>
    HalfMade,

    /// <summary>An attribute couldn't be read: not ready, never treated as half-made, never removed.</summary>
    Unreadable,

    /// <summary>Address and port set but num 0 where the record says another number: not ready + event, never remade.</summary>
    Conflict,
}

/// <summary>
/// What a configfs node directory is. o2nm shows unset attributes as the kernel's zeroed defaults (<c>num</c> 0,
/// <c>ipv4_address</c> 0.0.0.0, <c>ipv4_port</c> 0), so "unset" is read from those values: port 0 or no address →
/// half-made (an addition to finish; it is removed and made again only when an attribute is already set).
/// <para>
/// <c>num</c> is the ambiguous one: it is written last, and an unset <c>num</c> reads 0, the same as a real node 0. So a
/// directory with its address and port set and <c>num</c> 0 is complete only when its record entry is number 0 (or it is
/// the local node, whose number adopt checks). Otherwise (the entry has another number, or there is no entry by that
/// name) it is a <see cref="NodeDirState.Conflict"/>: not ready with an event, never removed or remade, because it can
/// equally be an addition that crashed before its num or a live node 0 under another name.
/// </para>
/// <para>
/// Accepted limits: (1) an addition that crashed between its address and its num for an entry other than #0 is never
/// finished online: the node stays not ready until the offline reset or a reboot clears configfs (runbook §13.7);
/// (2) a half-made directory for entry #0 itself (address and port set, num unset) reads as complete and is not
/// repaired online either: o2net would see node 0 at that address, which is what the record says.
/// </para>
/// </summary>
public static class ConfigfsNodeRules
{
    public static NodeDirState Classify(ConfigfsNode node, SharedClusterNode? entry, int recordPort)
    {
        if (node.Unreadable)
        {
            return NodeDirState.Unreadable;
        }

        if (node.Number < 0 || node.Port == 0 || !HasAddress(node))
        {
            return NodeDirState.HalfMade;
        }

        if (node.Number == 0 && !node.Local && entry is not { Number: 0 })
        {
            return NodeDirState.Conflict; // num 0 with address and port set: unset num or a real node 0? Can't tell.
        }

        return NodeDirState.Complete;
    }

    /// <summary>Any attribute already written (the kernel refuses a second write, EBUSY): the dir must be made again.</summary>
    public static bool HasAnyAttribute(ConfigfsNode node) => node.Port != 0 || HasAddress(node);

    private static bool HasAddress(ConfigfsNode node) => node.Ip.Length > 0 && node.Ip != "0.0.0.0";
}

/// <summary>A heartbeat region directory; <see cref="Active"/> = its device is set (the heartbeat thread runs).</summary>
public sealed record ConfigfsRegion(string Uuid, bool Active);

/// <summary>The cluster's timeouts as configfs reports them.</summary>
public sealed record ConfigfsTimeouts(int IdleTimeoutMs, int KeepaliveDelayMs, int ReconnectDelayMs, int DeadThreshold);

public sealed record ConfigfsCluster(string Name, IReadOnlyList<ConfigfsNode> Nodes, IReadOnlyList<ConfigfsRegion> Regions, ConfigfsTimeouts? Timeouts)
{
    public bool HasActiveRegion => Regions.Any(r => r.Active);
}

/// <summary>What <c>/sys/kernel/config/cluster</c> holds (host-global).</summary>
public sealed record ConfigfsSnapshot(IReadOnlyList<ConfigfsCluster> Clusters)
{
    public static ConfigfsSnapshot Empty { get; } = new([]);
}

/// <summary>No cluster in configfs: bring it up from scratch.</summary>
public sealed record FreshCluster;

/// <summary>Our cluster with no active heartbeat region (a leave killed mid-teardown): tear down and rebuild.</summary>
public sealed record StaleCluster(ConfigfsCluster Cluster);

/// <summary>Our live cluster matches the record except for node additions: apply them online.</summary>
public sealed record AdoptCluster(IReadOnlyList<SharedClusterNode> Additions);

/// <summary>Can't adopt or rebuild: not ready + event (never re-number a live kernel, never tear down a live cluster).</summary>
public sealed record ClusterNotAdoptable(string Reason);

public union AdoptDecision(FreshCluster, StaleCluster, AdoptCluster, ClusterNotAdoptable);

/// <summary>Bring-up's adopt rule (plan 07 D11, Bring-up): configfs is host state — adopt, don't recreate.</summary>
public static class AdoptRules
{
    public static AdoptDecision Decide(ConfigfsSnapshot snapshot, SharedClusterRecord record, NodeIdentity me)
    {
        if (snapshot.Clusters.Count == 0)
        {
            return new FreshCluster();
        }

        if (snapshot.Clusters.FirstOrDefault(c => c.Name != record.ClusterName) is { } foreign)
        {
            return new ClusterNotAdoptable(
                $"the kernel already runs another OCFS2 cluster ('{foreign.Name}'); one cluster per kernel: it is never torn down by this driver (runbook §OCFS2, cluster-name clash)");
        }

        var ours = snapshot.Clusters[0];
        if (!ours.HasActiveRegion)
        {
            return new StaleCluster(ours);
        }

        if (ClusterRecordRules.Me(record, me) is not { } entry)
        {
            return new ClusterNotAdoptable("the kernel runs cluster " + record.ClusterName + ", but this node isn't in the cluster record");
        }

        var locals = ours.Nodes.Where(n => n.Local).ToList();
        if (locals.Count != 1 || locals[0].Number != entry.Number || locals[0].Name != entry.Hostname)
        {
            return new ClusterNotAdoptable(
                $"the kernel's local node ({string.Join(", ", locals.Select(l => $"{l.Name} #{l.Number}"))}) isn't this node's record entry ({entry.Hostname} #{entry.Number}): a live kernel is never re-numbered; reboot the node or use the offline reset");
        }

        var expectedRegion = record.HeartbeatRegionUuid is { } uuid ? RegionName(uuid) : null;
        if (expectedRegion is null || ours.Regions.Count != 1 || !string.Equals(ours.Regions[0].Uuid, expectedRegion, StringComparison.OrdinalIgnoreCase))
        {
            return new ClusterNotAdoptable(
                $"the kernel's heartbeat region ({string.Join(", ", ours.Regions.Select(r => r.Uuid))}) isn't the record's ({expectedRegion ?? "none"})");
        }

        var expected = new ConfigfsTimeouts(record.IdleTimeoutMs, record.KeepaliveDelayMs, record.ReconnectDelayMs, record.DeadThreshold);
        if (ours.Timeouts is { } actual && actual != expected)
        {
            return new ClusterNotAdoptable($"the kernel's timeouts ({actual}) differ from the record's ({expected})");
        }

        foreach (var node in ours.Nodes)
        {
            var byName = record.Nodes.FirstOrDefault(n => n.Hostname == node.Name);
            switch (ConfigfsNodeRules.Classify(node, byName, record.Port))
            {
                case NodeDirState.Unreadable:
                    return new ClusterNotAdoptable($"the kernel's node {node.Name}'s attributes can't be read: can't tell whether it is complete; retrying");
                case NodeDirState.Conflict:
                    return new ClusterNotAdoptable(
                        $"the kernel's node {node.Name} reads as number 0 ({node.Ip}:{node.Port}) but the record has it as {(byName is null ? "no entry" : $"#{byName.Number}")}: an addition that never got its num, or a live node 0; never changed online (offline reset, runbook §OCFS2)");
                case NodeDirState.HalfMade when byName is not null:
                    continue; // a half-made addition: finished below as an addition
            }

            var recorded = record.Nodes.FirstOrDefault(n => n.Number == node.Number);
            if (recorded is null || recorded.Hostname != node.Name || recorded.Ip != node.Ip || record.Port != node.Port)
            {
                return new ClusterNotAdoptable(
                    $"the kernel's node {node.Name} #{node.Number} ({node.Ip}:{node.Port}) was changed or removed in the record: entries are never changed online; use the offline reset (runbook §OCFS2)");
            }
        }

        var known = ours.Nodes.Where(n => ConfigfsNodeRules.Classify(n, record.Nodes.FirstOrDefault(r => r.Hostname == n.Name), record.Port) == NodeDirState.Complete)
            .Select(n => n.Number).ToHashSet();
        return new AdoptCluster(record.Nodes.Where(n => !known.Contains(n.Number)).OrderBy(n => n.Number).ToList());
    }

    /// <summary>A heartbeat region's configfs name: the filesystem UUID, uppercase hex without dashes (as o2cb names it).</summary>
    public static string RegionName(string uuid) => uuid.Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
}

/// <summary>One read of the heartbeat region: sequence per node number (live slots only).</summary>
public sealed record HeartbeatSample(IReadOnlyDictionary<int, ulong> Sequences);

/// <summary>A peer's per-node Lease as the barrier and Grow read it (<see cref="VmId"/> null when absent or unreadable).</summary>
public sealed record PeerLease(string NodeName, Guid? VmId, long AppliedGeneration, bool Ready, IReadOnlyDictionary<string, long> Sizes, DateTimeOffset? RenewedUtc);

public sealed record LeaseTrusted(PeerLease Lease);

public sealed record LeaseMissing;

public sealed record LeaseMismatched(string Reason);

public union LeaseLookup(LeaseTrusted, LeaseMissing, LeaseMismatched);

/// <summary>
/// Which Lease speaks for a record entry. Every node's service account can write every node Lease in the namespace, so a
/// Lease counts only when its <c>nodeName</c> and <c>vmId</c> annotations both equal the record entry's (the record is
/// written by the agents, which take the VM ID from the socket); any other Lease is ignored.
/// </summary>
public static class PeerLeaseRules
{
    public static LeaseLookup Find(IReadOnlyDictionary<string, PeerLease> leasesByNodeName, SharedClusterNode entry)
    {
        if (!leasesByNodeName.TryGetValue(entry.NodeName, out var lease))
        {
            return new LeaseMissing();
        }

        if (lease.NodeName != entry.NodeName)
        {
            return new LeaseMismatched($"its Lease names node {lease.NodeName}, not {entry.NodeName}");
        }

        if (lease.VmId != entry.VmId)
        {
            return new LeaseMismatched(lease.VmId is { } other ? $"its Lease names VM {other:D}, not the record's {entry.VmId:D}" : "its Lease names no VM ID");
        }

        return new LeaseTrusted(lease);
    }
}

public sealed record BarrierProceed;

public sealed record BarrierWait(string Reason, DateTimeOffset? OwnSlotAdvancingSince);

public sealed record BarrierRefused(string Reason);

public union BarrierDecision(BarrierProceed, BarrierWait, BarrierRefused);

/// <summary>
/// The join barrier (plan 07 D11): before <c>start-heartbeat</c>, two reads of the on-disk region ~5 s apart. Every other
/// number whose sequence advanced must have a Lease reporting <c>appliedGeneration ≥</c> the generation that added this
/// node (so every live node knows us before our heartbeat appears). This node's own slot advancing → wait up to
/// deadThreshold × 2 s + 10 s (our previous heartbeat after a quick leave/re-join stops by then), then refuse (another
/// node heartbeats with our number). Also every other record entry whose (trusted) Lease is ready and renewed within
/// <see cref="FreshLease"/> must have applied that generation: a live peer whose heartbeat writes stalled longer than
/// the two samples' gap shows no advancing slot.
/// </summary>
public static class JoinBarrierRules
{
    /// <summary>A ready Lease renewed within this long counts as a live peer even when its slot didn't advance.</summary>
    public static readonly TimeSpan FreshLease = TimeSpan.FromSeconds(30);

    public static TimeSpan OwnSlotGrace(int deadThreshold) => TimeSpan.FromSeconds((deadThreshold * 2) + 10);

    public static BarrierDecision Decide(
        HeartbeatSample first,
        HeartbeatSample second,
        int ownNumber,
        SharedClusterRecord record,
        long requiredGeneration,
        IReadOnlyDictionary<string, PeerLease> leasesByNodeName,
        DateTimeOffset? ownSlotAdvancingSince,
        DateTimeOffset now)
    {
        var advanced = second.Sequences
            .Where(s => !first.Sequences.TryGetValue(s.Key, out var before) || before != s.Value)
            .Select(s => s.Key)
            .Order()
            .ToList();

        if (advanced.Contains(ownNumber))
        {
            var since = ownSlotAdvancingSince ?? now;
            var grace = OwnSlotGrace(record.DeadThreshold);
            if (now - since > grace)
            {
                return new BarrierRefused(
                    $"node number {ownNumber}'s heartbeat slot is still advancing after {grace.TotalSeconds:0} s: another node heartbeats with this node's number (a live clone?); not joining");
            }

            return new BarrierWait($"this node's own heartbeat slot {ownNumber} is still advancing (a previous heartbeat stopping?); waiting up to {grace.TotalSeconds:0} s", since);
        }

        foreach (var number in advanced)
        {
            if (record.Nodes.FirstOrDefault(n => n.Number == number) is not { } entry)
            {
                return new BarrierWait($"node number {number} heartbeats but isn't in the cluster record (yet)", null);
            }

            PeerLease lease;
            switch (PeerLeaseRules.Find(leasesByNodeName, entry).Value)
            {
                case LeaseTrusted trusted:
                    lease = trusted.Lease;
                    break;
                case LeaseMismatched mismatched:
                    return new BarrierWait($"live node {entry.Hostname} (#{number}) has no Lease that matches the cluster record ({mismatched.Reason}; ignored)", null);
                default:
                    return new BarrierWait($"live node {entry.Hostname} (#{number}) has no Lease yet", null);
            }

            if (lease.AppliedGeneration < requiredGeneration)
            {
                return new BarrierWait(
                    $"live node {entry.Hostname} (#{number}) has applied record generation {lease.AppliedGeneration}, not yet {requiredGeneration} (the one that added this node)", null);
            }
        }

        foreach (var entry in record.Nodes.Where(n => n.Number != ownNumber && !advanced.Contains(n.Number)).OrderBy(n => n.Number))
        {
            if (PeerLeaseRules.Find(leasesByNodeName, entry).Value is LeaseTrusted { Lease: { Ready: true, RenewedUtc: { } renewed } fresh }
                && now - renewed <= FreshLease && fresh.AppliedGeneration < requiredGeneration)
            {
                return new BarrierWait(
                    $"node {entry.Hostname} (#{entry.Number}) is ready (Lease renewed {(now - renewed).TotalSeconds:0} s ago) but has applied record generation {fresh.AppliedGeneration}, not yet {requiredGeneration} (its heartbeat slot didn't advance: stalled writes?)", null);
            }
        }

        return new BarrierProceed();
    }
}

/// <summary>The VM settings OCFS2 needs (plan 07 D12 pre-flight), each problem with its fix.</summary>
public static class PreflightRules
{
    public static IReadOnlyList<string> Check(SharedNodeStatusResponse status)
    {
        var problems = new List<string>();
        switch (status.CriticalErrorAction)
        {
            case VmCriticalErrorAction.None:
                break;
            case VmCriticalErrorAction.Pause:
                problems.Add("the VM's automatic critical error action is Pause: OCFS2 nodes need None (with the VM off: Set-VM -Name <vm> -AutomaticCriticalErrorAction None); see the runbook's warning about the node's other disks");
                break;
            default:
                problems.Add("the VM's automatic critical error action can't be read (it must be None)");
                break;
        }

        if (status.AutomaticStopAction == VmStopAction.Save)
        {
            problems.Add("the VM's automatic stop action is Save: drain the node, shut the VM down and run Set-VM -Name <vm> -AutomaticStopAction ShutDown");
        }

        if (status.Clustered && status.ClusterSettingsOk != true)
        {
            problems.Add(status.ClusterProblem is { Length: > 0 } problem
                ? $"the VM's failover cluster settings would save or quick-migrate it: {problem} (OfflineAction Shut down, DefaultMoveType not quick, priority at least MoveTypeThreshold)"
                : "the VM's failover cluster settings can't be checked (OfflineAction, DefaultMoveType, priority)");
        }

        if (status.CheckpointCount > 0)
        {
            problems.Add($"the VM has {status.CheckpointCount} checkpoint(s): a VM holding a VHD Set can't use checkpoints; remove them (Remove-VMCheckpoint) and disable checkpoints");
        }

        return problems;
    }
}

public sealed record IpChosen(string Ip);

public sealed record IpRefused(string Reason);

public union IpDecision(IpChosen, IpRefused);

/// <summary>Which IPv4 address is this node's OCFS2 address (plan 07 D11, Identity).</summary>
public static class NodeIdentityRules
{
    /// <summary>
    /// With a CIDR: the lowest IPv4 address of this host inside it (a dedicated vNIC; static or reserved). Without one:
    /// <c>status.hostIP</c>, which must be IPv4 (o2net is IPv4-only).
    /// </summary>
    public static IpDecision ChooseIp(string? cidr, IReadOnlyCollection<IPAddress> hostAddresses, string? hostIp)
    {
        if (!string.IsNullOrEmpty(cidr))
        {
            if (!IPNetwork.TryParse(cidr, out var network))
            {
                return new IpRefused($"ocfs2.network.cidr '{cidr}' isn't a network");
            }

            var inside = hostAddresses
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && network.Contains(a))
                .OrderBy(a => a.GetAddressBytes(), ByteOrder.Instance)
                .ToList();
            return inside.Count > 0
                ? new IpChosen(inside[0].ToString())
                : new IpRefused($"this node has no IPv4 address inside ocfs2.network.cidr {cidr} (the dedicated OCFS2 vNIC needs a static address or a DHCP reservation)");
        }

        if (string.IsNullOrEmpty(hostIp) || !IPAddress.TryParse(hostIp, out var address))
        {
            return new IpRefused("the node's address (status.hostIP) isn't known; set ocfs2.network.cidr");
        }

        return address.AddressFamily == AddressFamily.InterNetwork
            ? new IpChosen(address.ToString())
            : new IpRefused($"the node's address {hostIp} isn't IPv4 (o2net is IPv4-only); set ocfs2.network.cidr to an IPv4 network");
    }

    private sealed class ByteOrder : IComparer<byte[]>
    {
        public static ByteOrder Instance { get; } = new();

        public int Compare(byte[]? x, byte[]? y)
        {
            for (var i = 0; i < Math.Min(x!.Length, y!.Length); i++)
            {
                if (x[i] != y[i])
                {
                    return x[i].CompareTo(y[i]);
                }
            }

            return x.Length.CompareTo(y.Length);
        }
    }
}

/// <summary>The per-node Lease's name and annotations (plan 07 D11).</summary>
public static class NodeLeaseNames
{
    public const string Prefix = "hypervolume-ocfs2-";
    public const string AppliedGeneration = "ocfs2.hypervolume.io/appliedGeneration";
    public const string VmId = "ocfs2.hypervolume.io/vmId";
    public const string Ready = "ocfs2.hypervolume.io/ready";
    public const string Sizes = "ocfs2.hypervolume.io/sizes";
    public const string NodeName = "ocfs2.hypervolume.io/nodeName";

    /// <summary>The label every OCFS2 node Lease carries (listed by it).</summary>
    public const string Label = "app.kubernetes.io/component";
    public const string LabelValue = "ocfs2-node-lease";

    /// <summary>
    /// <c>hypervolume-ocfs2-&lt;first 40 chars of the node name, dots as dashes, trailing dashes trimmed&gt;-&lt;8 hex of
    /// its SHA-256&gt;</c>: a valid, unique Lease name for any node name.
    /// </summary>
    public static string For(string nodeName)
    {
        var head = nodeName.Length > 40 ? nodeName[..40] : nodeName;
        head = head.Replace('.', '-').TrimEnd('-');
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nodeName)))[..8];
        return $"{Prefix}{head}-{hash}";
    }

    /// <summary><c>name=bytes</c> pairs, sorted, comma-separated.</summary>
    public static string FormatSizes(IReadOnlyDictionary<string, long> sizes) =>
        string.Join(',', sizes.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}={s.Value.ToString(CultureInfo.InvariantCulture)}"));

    public static IReadOnlyDictionary<string, long> ParseSizes(string? text)
    {
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var pair in (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0 && long.TryParse(pair[(equals + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var bytes))
            {
                sizes[pair[..equals]] = bytes;
            }
        }

        return sizes;
    }
}

public sealed record GrowReady;

public sealed record GrowWaiting(IReadOnlyList<string> Waiting);

public union GrowDecision(GrowReady, GrowWaiting);

/// <summary>
/// <c>Grow</c>'s wait (plan 07 D11): every node in the volume's slotmap (the cluster clears a dead node's slot only
/// after recovering it, so no heartbeat filter) must report the new size in its Lease before <c>tunefs.ocfs2 -S</c>.
/// Attached-but-not-mounted holders aren't in the slotmap and are ignored.
/// </summary>
public static class GrowRules
{
    public static GrowDecision Decide(
        IReadOnlyCollection<int> slotmapNodes, SharedClusterRecord record, IReadOnlyDictionary<string, PeerLease> leases, string volume, long targetBytes)
    {
        var waiting = new List<string>();
        foreach (var number in slotmapNodes.Order())
        {
            var entry = record.Nodes.FirstOrDefault(n => n.Number == number);
            if (entry is null)
            {
                waiting.Add($"#{number} (not in the record)");
                continue;
            }

            if (PeerLeaseRules.Find(leases, entry).Value is not LeaseTrusted { Lease: var lease } || !lease.Sizes.TryGetValue(volume, out var size) || size < targetBytes)
            {
                waiting.Add($"{entry.Hostname} (#{number})");
            }
        }

        return waiting.Count == 0 ? new GrowReady() : new GrowWaiting(waiting);
    }
}

/// <summary>An OCFS2 mount seen in some mount namespace on the node.</summary>
public sealed record Ocfs2Mount(string Namespace, string Target, string Source, int Pid);

/// <summary>The scan of every <c>/proc/*/mountinfo</c>; <see cref="Complete"/> false when some namespace couldn't be read.</summary>
public sealed record MountScan(IReadOnlyList<Ocfs2Mount> Mounts, bool Complete, string? Problem = null);

public sealed record LeaveNow;

public sealed record StayInCluster(string Reason);

public union LeaveDecision(LeaveNow, StayInCluster);

/// <summary>The leave decision (plan 07 D11a), made without the Kubernetes API.</summary>
public static class LeaveRules
{
    /// <summary>Any OCFS2 data volume mounted in any namespace → stay; a scan that couldn't tell → stay; none → leave.</summary>
    public static LeaveDecision Decide(MountScan scan)
    {
        if (scan.Mounts.Count > 0)
        {
            var where = string.Join(", ", scan.Mounts.Select(m => m.Target).Distinct(StringComparer.Ordinal).Take(5));
            return new StayInCluster($"{scan.Mounts.Count} OCFS2 mount(s) on this node ({where}): the kernel cluster keeps running and the next OCFS2 driver adopts it");
        }

        if (!scan.Complete)
        {
            return new StayInCluster($"the node's mounts couldn't all be read ({scan.Problem}): staying in the cluster");
        }

        return new LeaveNow();
    }

    /// <summary>
    /// configfs teardown order for <paramref name="cluster"/>: every heartbeat region (stops it), then every node, then
    /// the cluster — relative to the configfs root. Nothing else is ever removed.
    /// </summary>
    public static IReadOnlyList<string> TeardownOrder(ConfigfsCluster cluster)
    {
        var order = new List<string>();
        order.AddRange(cluster.Regions.Select(r => $"cluster/{cluster.Name}/heartbeat/{r.Uuid}"));
        order.AddRange(cluster.Nodes.OrderByDescending(n => n.Local).ThenBy(n => n.Number).Select(n => $"cluster/{cluster.Name}/node/{n.Name}"));
        order.Add($"cluster/{cluster.Name}");
        return order;
    }
}

/// <summary>
/// The filesystem UUID a new claim formats with (plan 07 D7), recorded with <c>renew {uuid}</c> before mkfs. Recovery
/// compares against what the agent returns on the claim (<c>uuid</c>, <c>previousUuid</c>); deriving it from volume and
/// generation only makes a retry by the same claimant pick the same UUID even before its renew was recorded.
/// </summary>
public static class ClaimUuids
{
    public static string For(string storageId, string volume, long generation)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"hypervolume-ocfs2|{storageId}|{volume}|{generation.ToString(CultureInfo.InvariantCulture)}"));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x40);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true).ToString("D");
    }

    public static bool Same(string? a, string? b) =>
        a is not null && b is not null && string.Equals(Normalise(a), Normalise(b), StringComparison.Ordinal);

    public static string Normalise(string uuid) => uuid.Replace("-", "", StringComparison.Ordinal).Trim().ToLowerInvariant();
}
