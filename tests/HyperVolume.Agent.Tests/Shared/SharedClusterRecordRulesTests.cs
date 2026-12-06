using HyperVolume.Agent.Shared;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Tests.Shared;

/// <summary>
/// The cluster record put rules (plan 07 D6/D11), one row per allowed and refused transition. The table is the spec:
/// each row names the stored record, the proposed one, the caller, and the expected outcome, with why.
/// </summary>
public sealed class SharedClusterRecordRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Caller = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Other = new("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Old = new("33333333-3333-3333-3333-333333333333");

    public enum Outcome
    {
        Allowed,
        Conflict,
        Refused,
        Disabled,
    }

    private static SharedClusterRecord Base(long generation = 4, params SharedClusterNode[] nodes) => new()
    {
        ClusterName = "hvocfs2",
        Port = 7777,
        DeadThreshold = 61,
        IdleTimeoutMs = 60000,
        KeepaliveDelayMs = 2000,
        ReconnectDelayMs = 2000,
        FenceMethod = SharedFenceMethod.Reset,
        Generation = generation,
        NextNodeNumber = nodes.Length == 0 ? 0 : nodes.Max(n => n.Number) + 1,
        Nodes = nodes,
    };

    private static SharedClusterNode Node(int number, Guid vm, string host = "", string? ip = null, string? nodeName = null) =>
        new(host == "" ? $"node{number}" : host, nodeName ?? $"k8s-node-{number}", vm, ip ?? $"10.0.0.{number + 10}", number);

    private static readonly SharedClusterRecord Stored = Base(4, Node(0, Old), Node(1, Other));

    public sealed record Row(string Why, SharedClusterRecord? Stored, SharedClusterRecord Proposed, long Expected, Outcome Outcome, bool Enabled = true, bool OldHoldsHeartbeat = false, string? HeartbeatFsUuid = "0b5e5c1a-6d3f-4e2b-9a8c-7d6e5f4a3b2c");

    public static TheoryData<Row> Rows() =>
    [
        new("create: empty record", null, Base(0), 0, Outcome.Allowed),
        new("create: with the caller's own entry", null, Base(0, Node(0, Caller)), 0, Outcome.Allowed),
        new("create: with another VM's entry", null, Base(0, Node(0, Other)), 0, Outcome.Refused),
        new("create: two entries", null, Base(0, Node(0, Caller), Node(1, Other)), 0, Outcome.Refused),
        new("create: needs expectedGeneration 0", null, Base(0), 3, Outcome.Conflict),
        new("create: refused while SharedVolumes.Enabled is false", null, Base(0), 0, Outcome.Disabled, Enabled: false),
        new("create: with a rebind approval", null, Base(0) with { RebindApproved = new SharedRebindApproval("x", Now.AddHours(1)) }, 0, Outcome.Refused),
        new("create: bad cluster name", null, Base(0) with { ClusterName = "this-name-is-far-too-long" }, 0, Outcome.Refused),
        new("create: keepalive not below idle timeout", null, Base(0) with { KeepaliveDelayMs = 60000 }, 0, Outcome.Refused),
        new("update: later puts allowed while disabled", Stored, Stored with { HeartbeatRegionUuid = "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c" }, 4, Outcome.Allowed, Enabled: false),
        new("CAS: generation mismatch", Stored, Stored, 3, Outcome.Conflict),
        new("no-op put", Stored, Stored, 4, Outcome.Allowed),
        new("heartbeatRegionUuid: set once", Stored, Stored with { HeartbeatRegionUuid = "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c" }, 4, Outcome.Allowed),
        new("heartbeatRegionUuid: changed", Stored with { HeartbeatRegionUuid = "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c" }, Stored with { HeartbeatRegionUuid = "1b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c" }, 4, Outcome.Refused),
        new("heartbeatRegionUuid: cleared", Stored with { HeartbeatRegionUuid = "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c" }, Stored, 4, Outcome.Refused),
        new("heartbeatRegionUuid: set while _o2hb isn't formatted", Stored, Stored with { HeartbeatRegionUuid = "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c" }, 4, Outcome.Refused, HeartbeatFsUuid: null),
        new("heartbeatRegionUuid: not _o2hb's filesystem UUID", Stored, Stored with { HeartbeatRegionUuid = "1b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c" }, 4, Outcome.Refused),
        new("create: with the heartbeat UUID before _o2hb is formatted", null, Base(0) with { HeartbeatRegionUuid = "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c" }, 0, Outcome.Refused, HeartbeatFsUuid: null),
        new("create: with _o2hb's heartbeat UUID", null, Base(0) with { HeartbeatRegionUuid = "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c" }, 0, Outcome.Allowed),
        new("append: the caller with number = nextNodeNumber", Stored, Stored with { NextNodeNumber = 3, Nodes = [.. Stored.Nodes, Node(2, Caller)] }, 4, Outcome.Allowed),
        new("append: another VM", Stored, Stored with { NextNodeNumber = 3, Nodes = [.. Stored.Nodes, Node(2, Guid.NewGuid())] }, 4, Outcome.Refused),
        new("append: another number", Stored, Stored with { NextNodeNumber = 6, Nodes = [.. Stored.Nodes, Node(5, Caller)] }, 4, Outcome.Refused),
        new("append: nextNodeNumber not incremented", Stored, Stored with { Nodes = [.. Stored.Nodes, Node(2, Caller)] }, 4, Outcome.Refused),
        new("append: duplicate ip", Stored, Stored with { NextNodeNumber = 3, Nodes = [.. Stored.Nodes, Node(2, Caller, ip: "10.0.0.10")] }, 4, Outcome.Refused),
        new("append: duplicate hostname", Stored, Stored with { NextNodeNumber = 3, Nodes = [.. Stored.Nodes, Node(2, Caller, host: "node0")] }, 4, Outcome.Refused),
        new("append: duplicate vmId", Stored, Stored with { NextNodeNumber = 3, Nodes = [.. Stored.Nodes, Node(2, Other)] }, 4, Outcome.Refused),
        new("append: IPv6 address", Stored, Stored with { NextNodeNumber = 3, Nodes = [.. Stored.Nodes, Node(2, Caller, ip: "fe80::1")] }, 4, Outcome.Refused),
        new("nextNodeNumber changed alone", Stored, Stored with { NextNodeNumber = 7 }, 4, Outcome.Refused),
        new("nodeName-only change of the caller's own entry", Base(4, Node(0, Caller)), Base(4, Node(0, Caller, nodeName: "renamed")), 4, Outcome.Allowed),
        new("nodeName change of another VM's entry", Stored, Base(4, Node(0, Old, nodeName: "renamed"), Node(1, Other)), 4, Outcome.Refused),
        new("ip change of an entry", Base(4, Node(0, Caller)), Base(4, Node(0, Caller, ip: "10.0.0.99")), 4, Outcome.Refused),
        new("hostname change of an entry", Base(4, Node(0, Caller)), Base(4, Node(0, Caller, host: "renamed")), 4, Outcome.Refused),
        new("entry removed", Stored, Base(4, Node(0, Old)) with { NextNodeNumber = 2 }, 4, Outcome.Refused),
        new("re-bind without approval", Stored, Base(4, Node(0, Caller), Node(1, Other)), 4, Outcome.Refused),
        new("re-bind with an unexpired approval", Stored with { RebindApproved = new SharedRebindApproval("node0", Now.AddMinutes(30)) },
            Base(4, Node(0, Caller), Node(1, Other)) with { RebindApproved = new SharedRebindApproval("node0", Now.AddMinutes(30)) }, 4, Outcome.Allowed),
        new("re-bind, approval dropped from the put", Stored with { RebindApproved = new SharedRebindApproval("node0", Now.AddMinutes(30)) },
            Base(4, Node(0, Caller), Node(1, Other)), 4, Outcome.Allowed),
        new("re-bind with an expired approval", Stored with { RebindApproved = new SharedRebindApproval("node0", Now.AddMinutes(-1)) },
            Base(4, Node(0, Caller), Node(1, Other)) with { RebindApproved = new SharedRebindApproval("node0", Now.AddMinutes(-1)) }, 4, Outcome.Refused),
        new("re-bind with an approval for another hostname", Stored with { RebindApproved = new SharedRebindApproval("node1", Now.AddMinutes(30)) },
            Base(4, Node(0, Caller), Node(1, Other)) with { RebindApproved = new SharedRebindApproval("node1", Now.AddMinutes(30)) }, 4, Outcome.Refused),
        new("re-bind while the old VM holds a live _o2hb lease", Stored with { RebindApproved = new SharedRebindApproval("node0", Now.AddMinutes(30)) },
            Base(4, Node(0, Caller), Node(1, Other)), 4, Outcome.Refused, OldHoldsHeartbeat: true),
        new("re-bind to another VM than the caller", Stored with { RebindApproved = new SharedRebindApproval("node0", Now.AddMinutes(30)) },
            Base(4, Node(0, Guid.NewGuid()), Node(1, Other)), 4, Outcome.Refused),
        new("approval written through a put", Stored, Stored with { RebindApproved = new SharedRebindApproval("node0", Now.AddHours(1)) }, 4, Outcome.Refused),
        new("fixed field: clusterName", Stored, Stored with { ClusterName = "other" }, 4, Outcome.Refused),
        new("fixed field: port", Stored, Stored with { Port = 7778 }, 4, Outcome.Refused),
        new("fixed field: deadThreshold", Stored, Stored with { DeadThreshold = 31 }, 4, Outcome.Refused),
        new("fixed field: idleTimeoutMs", Stored, Stored with { IdleTimeoutMs = 30000 }, 4, Outcome.Refused),
        new("fixed field: keepaliveDelayMs", Stored, Stored with { KeepaliveDelayMs = 1000 }, 4, Outcome.Refused),
        new("fixed field: reconnectDelayMs", Stored, Stored with { ReconnectDelayMs = 1000 }, 4, Outcome.Refused),
        new("two entries added at once", Stored, Stored with { NextNodeNumber = 4, Nodes = [.. Stored.Nodes, Node(2, Caller), Node(3, Guid.NewGuid())] }, 4, Outcome.Refused),
    ];

    [Theory]
    [MemberData(nameof(Rows))]
    public void Transition(Row row)
    {
        var decision = SharedClusterRecordRules.Check(row.Stored, row.Proposed, row.Expected, Caller, row.Enabled, Now, _ => row.OldHoldsHeartbeat, row.HeartbeatFsUuid);

        var actual = decision.Value switch
        {
            ClusterRecordPutAllowed => Outcome.Allowed,
            ClusterRecordGenerationConflict => Outcome.Conflict,
            ClusterRecordChangeRefused => Outcome.Refused,
            ClusterRecordFeatureDisabled => Outcome.Disabled,
            _ => throw new InvalidOperationException(),
        };
        Assert.True(row.Outcome == actual, $"{row.Why}: expected {row.Outcome}, got {actual} ({decision.Value})");
    }

    [Fact]
    public void AnAcceptedPut_GetsTheNextGeneration_AndCreateStartsAtOne()
    {
        var created = Assert.IsType<ClusterRecordPutAllowed>(SharedClusterRecordRules.Check(null, Base(99), 0, Caller, true, Now, _ => false).Value);
        Assert.Equal(1, created.Record.Generation);

        var updated = Assert.IsType<ClusterRecordPutAllowed>(SharedClusterRecordRules.Check(Stored, Stored with { Generation = 0 }, 4, Caller, true, Now, _ => false).Value);
        Assert.Equal(5, updated.Record.Generation);
    }

    [Fact]
    public void AReBind_ConsumesTheApproval_AndOtherPutsKeepIt()
    {
        var approval = new SharedRebindApproval("node0", Now.AddMinutes(30));
        var stored = Stored with { RebindApproved = approval };

        var rebound = Assert.IsType<ClusterRecordPutAllowed>(SharedClusterRecordRules.Check(stored, Base(4, Node(0, Caller), Node(1, Other)), 4, Caller, true, Now, _ => false).Value);
        Assert.True(rebound.Rebound);
        Assert.Null(rebound.Record.RebindApproved);

        var other = Assert.IsType<ClusterRecordPutAllowed>(SharedClusterRecordRules.Check(stored, stored with { RebindApproved = null, HeartbeatRegionUuid = "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c" }, 4, Caller, true, Now, _ => false, "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c").Value);
        Assert.Equal(approval, other.Record.RebindApproved);
    }

    [Fact]
    public void ARefusalNamesTheClashingEntry()
    {
        var refused = Assert.IsType<ClusterRecordChangeRefused>(SharedClusterRecordRules.Check(
            Stored, Stored with { NextNodeNumber = 3, Nodes = [.. Stored.Nodes, Node(2, Caller, ip: "10.0.0.10")] }, 4, Caller, true, Now, _ => false).Value);
        Assert.Contains("10.0.0.10", refused.Message, StringComparison.Ordinal);
        Assert.Contains("node0", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARecordOver48KB_IsRefused()
    {
        static SharedClusterNode Long(int i, Guid vm) => new(new string('h', 60) + i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture),
            new string('n', 59) + i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture), vm, $"10.{i / 250}.{i % 250}.1", i);

        // The largest record of maximum-length entries still under the limit (about 200 entries, as documented).
        var count = 1;
        while (SharedFileStore.Serialize(Base(4, [.. Enumerable.Range(0, count + 1).Select(i => Long(i, Guid.NewGuid()))])).Length <= SharedFileStore.MaxClusterRecordBytes)
        {
            count++;
        }

        var nodes = Enumerable.Range(0, count).Select(i => Long(i, Guid.NewGuid())).ToArray();
        var stored = Base(4, nodes);
        Assert.True(count is > 150 and < 260, $"{count} entries fit");

        var add = stored with { NextNodeNumber = count + 1, Nodes = [.. nodes, Long(count, Caller)] };
        var refused = Assert.IsType<ClusterRecordChangeRefused>(SharedClusterRecordRules.Check(stored, add, 4, Caller, true, Now, _ => false).Value);
        Assert.Contains("ocfs2-reset-record", refused.Message, StringComparison.Ordinal);
    }
}
