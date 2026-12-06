using HyperVolume.Csi.Agent;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Ocfs2.Agent;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.Tests.O2cb;

/// <summary>
/// The fake agent's shared rules against the agent's own (<c>SharedFormatClaims.Apply</c>,
/// <c>SharedClusterRecordRules.Check</c> on the agent branch, ported into <c>FakeAgentModel.Shared.cs</c>): one row per
/// semantic the review named. The agent's files depend on agent-only types, so they are ported rather than compiled in.
/// </summary>
public sealed class FakeAgentRulesTests
{
    private const string Uuid = "0b9c6c1e-7c2a-4f55-9c1b-2d3e4f5a6b7c";
    private readonly ManualTimeProvider _clock = ManualTimeProvider.AtDefaultStart();
    private readonly FakeAgentModel _model;
    private readonly ModelSharedAgent _agent;

    public FakeAgentRulesTests()
    {
        _model = TestIds.Model(_clock);
        _agent = new ModelSharedAgent(_model, TestIds.Vm1);
    }

    private async Task<long> ClaimAsync()
    {
        _model.AddSharedVolume(TestIds.Pool, "pvc-1", 2L << 30);
        Assert.True(Ocfs2ErrorMapping.TryGet(await _agent.AttachAsync(SharedVolumeRef.Data("pvc-1"), TestIds.StorageId, default), out var attached, out _));
        return attached.Claim!.Generation;
    }

    private Task<SharedResult<SharedVolumeFormatResponse>> Format(long generation, SharedFormatAction action, string? uuid) =>
        _agent.FormatAsync(SharedVolumeRef.Data("pvc-1"), generation, action, uuid, false, TestIds.StorageId, default);

    private static ErrorCode? CodeOf<T>(SharedResult<T> result)
        where T : class => result.Value is AgentError error ? error.Code : null;

    [LinuxFact]
    public async Task RenewAfterFormatted_IsAccepted_AndSaysFormatted()
    {
        var generation = await ClaimAsync();
        Assert.Null(CodeOf(await Format(generation, SharedFormatAction.Done, Uuid)));
        Assert.True(Ocfs2ErrorMapping.TryGet(await Format(generation, SharedFormatAction.Renew, null), out var reply, out _));
        Assert.True(reply.Formatted);
    }

    [LinuxFact]
    public async Task DoneAfterFormatted_WithAnotherUuid_IsLeaseConflict_WithoutAUuid_IsAccepted()
    {
        var generation = await ClaimAsync();
        Assert.Null(CodeOf(await Format(generation, SharedFormatAction.Done, Uuid)));
        Assert.Equal(ErrorCode.LeaseConflict, CodeOf(await Format(generation, SharedFormatAction.Done, "11111111-2222-4333-8444-555555555555")));
        Assert.True(Ocfs2ErrorMapping.TryGet(await Format(generation, SharedFormatAction.Done, null), out var reply, out _));
        Assert.Equal(Uuid, reply.FsUuid);
    }

    [LinuxFact]
    public async Task Uuids_CompareAsGuids()
    {
        var generation = await ClaimAsync();
        Assert.Null(CodeOf(await Format(generation, SharedFormatAction.Renew, Uuid.ToUpperInvariant())));
        Assert.Null(CodeOf(await Format(generation, SharedFormatAction.Done, Uuid)));
        Assert.Null(CodeOf(await Format(generation, SharedFormatAction.Done, "{" + Uuid + "}")));
    }

    [LinuxFact]
    public async Task MalformedUuid_IsInvalidArgument_DoneWithoutUuidBeforeFormatting_IsInvalidArgument()
    {
        var generation = await ClaimAsync();
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(await Format(generation, SharedFormatAction.Renew, "not-a-uuid")));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(await Format(generation, SharedFormatAction.Done, null)));
    }

    [LinuxFact]
    public async Task ExpiredClaim_CantRenew_AndAnAbandonedClaimIsNotOnTheWire()
    {
        var generation = await ClaimAsync();
        _clock.Advance(TimeSpan.FromMinutes(21));
        Assert.Equal(ErrorCode.LeaseConflict, CodeOf(await Format(generation, SharedFormatAction.Renew, null)));

        var reattach = await _agent.AttachAsync(SharedVolumeRef.Data("pvc-1"), TestIds.StorageId, default);
        Assert.True(Ocfs2ErrorMapping.TryGet(reattach, out var attached, out _));
        Assert.Equal(generation + 1, attached.Claim!.Generation);
        Assert.Null(CodeOf(await Format(attached.Claim.Generation, SharedFormatAction.Abandon, null)));
        Assert.True(Ocfs2ErrorMapping.TryGet(await Format(attached.Claim.Generation, SharedFormatAction.Abandon, null), out _, out _) is false);
    }

    private async Task<SharedClusterRecord> SeedRecordAsync()
    {
        var created = await _agent.PutClusterRecordAsync(ClusterRecordRules.NewRecord(O2cbSeed.Default), 0, TestIds.StorageId, default);
        Assert.True(Ocfs2ErrorMapping.TryGet(created, out var reply, out _));
        return reply.Record!;
    }

    private static SharedRefusalReason? RefusalOf(SharedResult<SharedClusterRecordResponse> result) =>
        result.Value is SharedRefusedResponse refused ? refused.Reason : null;

    [LinuxFact]
    public async Task DuplicateHostname_IsCheckedCaseInsensitively()
    {
        var stored = await SeedRecordAsync();
        var first = stored with { Generation = 2, Nodes = [new SharedClusterNode("Vm-A", "a", TestIds.Vm1, "10.0.0.1", 0)], NextNodeNumber = 1 };
        Assert.True(Ocfs2ErrorMapping.TryGet(await _agent.PutClusterRecordAsync(first, stored.Generation, TestIds.StorageId, default), out var reply, out _));

        var other = new ModelSharedAgent(_model, TestIds.Vm2);
        var clash = reply.Record! with { Nodes = [.. reply.Record!.Nodes, new SharedClusterNode("vm-a", "b", TestIds.Vm2, "10.0.0.2", 1)], NextNodeNumber = 2 };
        Assert.Equal(SharedRefusalReason.ClusterRecordChangeRefused, RefusalOf(await other.PutClusterRecordAsync(clash, reply.Record!.Generation, TestIds.StorageId, default)));
    }

    [LinuxFact]
    public async Task AtMostOneEntryChange_PerPut()
    {
        var stored = await SeedRecordAsync();
        var two = stored with
        {
            Nodes = [new SharedClusterNode("vm-a", "a", TestIds.Vm1, "10.0.0.1", 0), new SharedClusterNode("vm-b", "b", TestIds.Vm1, "10.0.0.2", 1)],
            NextNodeNumber = 2,
        };
        Assert.Equal(SharedRefusalReason.ClusterRecordChangeRefused, RefusalOf(await _agent.PutClusterRecordAsync(two, stored.Generation, TestIds.StorageId, default)));
    }

    [LinuxTheory]
    [InlineData("vm a", "a", "a node's hostname must be 1-64 characters of [A-Za-z0-9._-], not starting with '.' ('.' and '..' are refused).")]
    [InlineData("vm/a", "a", "a node's hostname must be 1-64 characters of [A-Za-z0-9._-], not starting with '.' ('.' and '..' are refused).")]
    [InlineData("vm-ä", "a", "a node's hostname must be 1-64 characters of [A-Za-z0-9._-], not starting with '.' ('.' and '..' are refused).")]
    [InlineData(".", "a", "a node's hostname must be 1-64 characters of [A-Za-z0-9._-], not starting with '.' ('.' and '..' are refused).")]
    [InlineData("..", "a", "a node's hostname must be 1-64 characters of [A-Za-z0-9._-], not starting with '.' ('.' and '..' are refused).")]
    [InlineData(".vm-a", "a", "a node's hostname must be 1-64 characters of [A-Za-z0-9._-], not starting with '.' ('.' and '..' are refused).")]
    [InlineData("vm-a", "...", "node vm-a's nodeName must be 1-63 characters of [A-Za-z0-9._-], not starting with '.' ('.' and '..' are refused).")]
    [InlineData("vm-a", "node a", "node vm-a's nodeName must be 1-63 characters of [A-Za-z0-9._-], not starting with '.' ('.' and '..' are refused).")]
    [InlineData("vm-a", "node:a", "node vm-a's nodeName must be 1-63 characters of [A-Za-z0-9._-], not starting with '.' ('.' and '..' are refused).")]
    public async Task RecordNames_OutsideTheAgentsCharacterSet_AreRefused(string hostname, string nodeName, string message)
    {
        var stored = await SeedRecordAsync();
        var bad = stored with { Nodes = [new SharedClusterNode(hostname, nodeName, TestIds.Vm1, "10.0.0.1", 0)], NextNodeNumber = 1 };
        var result = await _agent.PutClusterRecordAsync(bad, stored.Generation, TestIds.StorageId, default);
        var refused = Assert.IsType<SharedRefusedResponse>(result.Value);
        Assert.Equal(SharedRefusalReason.ClusterRecordChangeRefused, refused.Reason);
        Assert.Contains(message, refused.Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task RecordNames_WithDotsUnderscoresAndDashes_AreAccepted()
    {
        var stored = await SeedRecordAsync();
        var good = stored with { Nodes = [new SharedClusterNode("Vm_a.example-1", "node_a.example-1", TestIds.Vm1, "10.0.0.1", 0)], NextNodeNumber = 1 };
        Assert.True(Ocfs2ErrorMapping.TryGet(await _agent.PutClusterRecordAsync(good, stored.Generation, TestIds.StorageId, default), out _, out _));
    }

    [LinuxFact]
    public async Task CarryingARebindApproval_IsRefused_UnlessItIsTheStoredOne()
    {
        var stored = await SeedRecordAsync();
        var forged = stored with { RebindApproved = new SharedRebindApproval("vm-a", _clock.GetUtcNow().AddHours(1)) };
        Assert.Equal(SharedRefusalReason.ClusterRecordChangeRefused, RefusalOf(await _agent.PutClusterRecordAsync(forged, stored.Generation, TestIds.StorageId, default)));
    }
}
