extern alias driver;

using driver::HyperVolume.Csi.Agent;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Protocol;
using static HyperVolume.Csi.Tests.AgentHarness;

namespace HyperVolume.Csi.Tests;

/// <summary>
/// The connection pool against the fake agent's model of the real connection rules (idle close 30 s after a request,
/// 30 s unauthenticated lifetime, 60 s authorisation lapse, close after 3 failures, per-VM caps), on a manual clock.
/// </summary>
public sealed class AgentPoolTests : IAsyncLifetime
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private AgentHarness _h = null!;

    public Task InitializeAsync()
    {
        _h = Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private int Handshakes => _h.Received(HandshakeRequest.TypeName).Count;

    private async Task SettledAsync() => await Eventually(() => _h.Pool.Status is { Busy: 0, Opening: false }, "the pool to settle");

    [LinuxFact]
    public async Task NewConnection_StartsWithAHandshake_ThenTheRequest()
    {
        AgentClientTests.Ok(await _h.Client.CapacityAsync());

        var requests = _h.Received();
        Assert.Equal([HandshakeRequest.TypeName, CapacityRequest.TypeName], requests.Select(r => r.Type));
        Assert.Single(requests.Select(r => r.ConnectionId).Distinct());
        Assert.All(requests, r => Assert.True(r.Authorised));
    }

    [LinuxFact]
    public async Task AnAgentOnAnotherProtocol_IsRefused_NothingElseIsSent()
    {
        _h.Model.HandshakeProtocolVersion = HyperVolume.Protocol.ProtocolInfo.Version + 1;

        var failure = Assert.IsType<driver::HyperVolume.Csi.Agent.AgentTransportFailure>((await _h.Client.CapacityAsync()).Value);

        Assert.Contains($"wire protocol {HyperVolume.Protocol.ProtocolInfo.Version + 1}", failure.Message, StringComparison.Ordinal);
        Assert.Contains("same release", failure.Message, StringComparison.Ordinal);
        Assert.Empty(_h.Received(CapacityRequest.TypeName));
        await Eventually(() => _h.Pool.Status is { Idle: 0, Busy: 0 }, "the refused connection to be closed");
    }

    [LinuxFact]
    public async Task KeepAlive_Is20sAfterTheLastReply_AndKeepsTheConnectionOpen()
    {
        AgentClientTests.Ok(await _h.Client.CapacityAsync());
        var connection = _h.Received().Single(r => r.Type == CapacityRequest.TypeName).ConnectionId;

        await _h.Advance(TimeSpan.FromSeconds(19));
        await Task.Delay(50);
        Assert.Equal(1, Handshakes);

        await _h.Advance(Second);
        await Eventually(() => Handshakes == 2, "the first keep-alive");
        Assert.Equal(_h.Clock.GetUtcNow(), _h.Received(HandshakeRequest.TypeName)[^1].At);

        // Well past the agent's 30 s idle close: keep-alives every 20 s hold it open.
        await _h.AdvanceInSteps(TimeSpan.FromSeconds(80), TimeSpan.FromSeconds(5));
        Assert.Equal(6, Handshakes);
        Assert.All(_h.Received(), r => Assert.Equal(connection, r.ConnectionId));
        Assert.Equal(FakeCloseReason.Open, _h.Server.Connections.Single().Reason);
        Assert.Equal(1, _h.Pool.Status.Idle);
    }

    [LinuxFact]
    public async Task KeepAlive_TimedFromTheReply_NotFromTheSend()
    {
        _h.Server.Faults.DelayNextReply(GetVolumeRequest.TypeName, TimeSpan.FromSeconds(10));
        _h.Model.AddVolume(PoolName, "pvc-1", 1024 * 1024 * 1024);

        var get = _h.Client.GetVolumeAsync("pvc-1", null);
        await Eventually(() => _h.Server.HeldReplies == 1, "the request to be held");
        await _h.Advance(TimeSpan.FromSeconds(10));
        AgentClientTests.Ok(await Within(get));

        await _h.AdvanceInSteps(TimeSpan.FromSeconds(19), Second);
        Assert.Equal(1, Handshakes);
        await _h.Advance(Second);
        await Eventually(() => Handshakes == 2, "the keep-alive 20 s after the reply");
    }

    [LinuxFact]
    public async Task LongRequest_IsFollowedByAKeepAliveAtOnce()
    {
        _h.Model.AddVolume(PoolName, "pvc-1", 1024 * 1024 * 1024);
        AgentClientTests.Ok(await _h.Client.CapacityAsync());
        _h.Server.Faults.DelayNextReply(AttachVolumeRequest.TypeName, TimeSpan.FromSeconds(35));

        var attach = _h.Client.AttachVolumeAsync("pvc-1", null);
        await Eventually(() => _h.Server.HeldReplies == 1, "the attach to be held");
        await _h.Advance(TimeSpan.FromSeconds(35));
        AgentClientTests.Ok(await Within(attach));

        await Eventually(() => Handshakes == 2, "the keep-alive after the long request");
        var last = _h.Received()[^1];
        Assert.Equal(HandshakeRequest.TypeName, last.Type);
        Assert.Equal(_h.Clock.GetUtcNow(), last.At);
    }

    [LinuxFact]
    public async Task UnusedConnection_IsRetiredAfterTwoMinutes()
    {
        AgentClientTests.Ok(await _h.Client.CapacityAsync());

        await _h.AdvanceInSteps(TimeSpan.FromSeconds(115), TimeSpan.FromSeconds(5));
        Assert.Equal(1, _h.Pool.Status.Idle);

        await _h.AdvanceInSteps(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        await Eventually(() => _h.Server.Connections.Single().Reason == FakeCloseReason.ClientClosed, "the agent to see the close");
        Assert.Equal(1, _h.Pool.Status.Retired);
        Assert.Equal(0, _h.Pool.Status.Idle);
        Assert.Equal(6, Handshakes); // the opening one plus keep-alives at 20, 40, 60, 80, 100 s

        // The next request simply opens a new one.
        AgentClientTests.Ok(await _h.Client.CapacityAsync());
        Assert.Equal(2, _h.Server.Connections.Count);
    }

    [LinuxFact]
    public async Task RegularUse_KeepsTheConnection_SpareOneIsRetired()
    {
        _h.Server.Faults.DelayNextReply(CapacityRequest.TypeName, TimeSpan.FromSeconds(1));
        var first = _h.Client.CapacityAsync();
        await Eventually(() => _h.Server.HeldReplies == 1, "the first request to be held");
        var second = _h.Client.CapacityAsync();
        await Within(second);
        await _h.Advance(Second);
        await Within(first);
        await Within(second);

        // Used every 10 s: most-recent-first reuse keeps one connection busy and lets the other go unused.
        for (var i = 0; i < 13; i++)
        {
            await _h.AdvanceInSteps(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5));
            AgentClientTests.Ok(await _h.Client.CapacityAsync());
        }

        await SettledAsync();
        Assert.Equal(1, _h.Pool.Status.Retired);
        Assert.Single(_h.Server.Connections, c => c.Reason == FakeCloseReason.Open);
    }

    [LinuxFact]
    public async Task TimedOutRequest_DiscardsItsConnection_AndBacksOff()
    {
        AgentClientTests.Ok(await _h.Client.CapacityAsync());
        _h.Server.Faults.NeverReplyNext(GetVolumeRequest.TypeName);

        var get = _h.Client.GetVolumeAsync("pvc-1", null);
        await Eventually(() => _h.Server.HeldReplies == 1, "the request to be held");
        await _h.Advance(TimeSpan.FromSeconds(30));
        var timeout = Assert.IsType<AgentTimeout>((await Within(get)).Value);

        Assert.True(timeout.Sent);
        Assert.Equal(TimeSpan.FromSeconds(30), timeout.Timeout);
        Assert.Equal(1, _h.Pool.Status.DiscardedAfterTimeout);
        Assert.Equal(1, _h.Pool.Status.Closed);

        // Like a handler stuck on a hung CSV, the fake doesn't notice: its slot stays taken (why the pool backs off).
        Assert.Equal(1, _h.Server.OpenConnections(VmA));

        // No connection left and backing off: fail at once without connecting.
        var attempts = _h.Transport.Attempts;
        var failure = Assert.IsType<AgentTransportFailure>((await _h.Client.CapacityAsync()).Value);
        Assert.Equal(AgentTransportFailureKind.Unreachable, failure.Kind);
        Assert.Equal(attempts, _h.Transport.Attempts);

        await _h.Advance(Second);
        AgentClientTests.Ok(await _h.Client.CapacityAsync());
        Assert.Equal(0, _h.Pool.Status.FailureStreak);
    }

    [LinuxFact]
    public async Task Backoff_DoublesWhileRequestsTimeOut()
    {
        for (var i = 1; i <= 3; i++)
        {
            _h.Server.Faults.NeverReplyNext(CapacityRequest.TypeName);
            var call = _h.Client.CapacityAsync();
            await Eventually(() => _h.Server.HeldReplies == i, "the request to be held"); // the fake never notices the close
            await _h.Advance(TimeSpan.FromSeconds(30));
            Assert.IsType<AgentTimeout>((await Within(call)).Value);
            Assert.Equal(i, _h.Pool.Status.FailureStreak);
            Assert.Equal(TimeSpan.FromSeconds(1 << (i - 1)), _h.Pool.Status.BackoffRemaining);
            await _h.Advance(_h.Pool.Status.BackoffRemaining);
        }
    }

    [LinuxFact]
    public async Task FailedConnects_BackOffExponentially_ThenRecover()
    {
        _h.Transport.Fail = true;

        Assert.IsType<AgentTransportFailure>((await _h.Client.CapacityAsync()).Value);
        Assert.Equal(1, _h.Transport.Attempts);

        // 1 s, 2 s, 4 s: requests in between fail without a connect attempt.
        foreach (var (wait, attempts) in new[] { (1, 2), (2, 3), (4, 4) })
        {
            Assert.IsType<AgentTransportFailure>((await _h.Client.CapacityAsync()).Value);
            Assert.Equal(attempts - 1, _h.Transport.Attempts);
            await _h.Advance(TimeSpan.FromSeconds(wait));
            Assert.IsType<AgentTransportFailure>((await _h.Client.CapacityAsync()).Value);
            Assert.Equal(attempts, _h.Transport.Attempts);
        }

        Assert.Contains(_h.Logs.Entries, e => e.StartsWith("Warning", StringComparison.Ordinal) && e.Contains("connect refused (test)", StringComparison.Ordinal));
        _h.Transport.Fail = false;
        await _h.Advance(TimeSpan.FromSeconds(8));
        AgentClientTests.Ok(await _h.Client.CapacityAsync());
        Assert.Equal(0, _h.Pool.Status.FailureStreak);
    }

    [LinuxFact]
    public async Task LostConnection_IsReplaced_AndTheRequestResentOnce()
    {
        _h.Model.AddVolume(PoolName, "pvc-1", 1024 * 1024 * 1024);
        _h.Server.Faults.DropNext(GetVolumeRequest.TypeName);

        AgentClientTests.Ok(await _h.Client.GetVolumeAsync("pvc-1", null));

        var gets = _h.Received(GetVolumeRequest.TypeName);
        Assert.Equal(2, gets.Count);
        Assert.NotEqual(gets[0].ConnectionId, gets[1].ConnectionId);
        Assert.Equal(FakeCloseReason.Dropped, _h.Server.Connections[0].Reason);
    }

    [LinuxFact]
    public async Task IdleConnectionClosedByTheAgent_IsReplacedTransparently()
    {
        AgentClientTests.Ok(await _h.Client.CapacityAsync());
        _h.Server.DropAllConnections();
        await Eventually(() => _h.Server.OpenConnections(VmA) == 0, "the agent to close it");

        AgentClientTests.Ok(await _h.Client.CapacityAsync());

        Assert.Equal(2, _h.Server.Connections.Count);
    }

    [LinuxFact]
    public async Task LostTwice_IsConnectionLost()
    {
        _h.Server.Faults.DropNext(CapacityRequest.TypeName);
        _h.Server.Faults.DropNext(CapacityRequest.TypeName);

        var failure = Assert.IsType<AgentTransportFailure>((await _h.Client.CapacityAsync()).Value);

        Assert.Equal(AgentTransportFailureKind.ConnectionLost, failure.Kind);
        Assert.Equal(2, _h.Received(CapacityRequest.TypeName).Count);
    }

    [LinuxFact]
    public async Task Connections_OpenOneAtATime_UpToTheLimit()
    {
        await using var h = Start(o => o with { MaxConnections = 3 });
        for (var i = 0; i < 5; i++)
        {
            h.Server.Faults.DelayNextReply(CapacityRequest.TypeName, TimeSpan.FromSeconds(5));
        }

        var calls = Enumerable.Range(0, 5).Select(_ => h.Client.CapacityAsync()).ToList();
        await Eventually(() => h.Server.HeldReplies == 3 && h.Pool.Status is { Busy: 3, Opening: false, Waiting: 2 }, "three busy connections");
        await h.Advance(TimeSpan.FromSeconds(5));
        await Eventually(() => h.Server.HeldReplies == 2 && h.Pool.Status is { Busy: 2, Waiting: 0 }, "the last two requests to be held");
        await h.Advance(TimeSpan.FromSeconds(5));
        foreach (var call in calls)
        {
            AgentClientTests.Ok(await Within(call));
        }

        Assert.Equal(1, h.Server.MaxNeverAuthorisedAtOnce(VmA));
        Assert.Equal(3, h.Server.Connections.Count);
        Assert.Equal(3, h.Received(HandshakeRequest.TypeName).Count);
    }

    [LinuxFact]
    public async Task WithAWrongKey_OnlyOneConnectionIsEverOpen()
    {
        _h.Model.Pools[PoolName].Key = "rotated-key";

        var calls = Enumerable.Range(0, 4).Select(_ => _h.Client.CapacityAsync()).ToList();
        foreach (var call in calls)
        {
            Assert.IsType<AgentUnauthorized>((await Within(call)).Value);
        }

        Assert.Equal(1, _h.Server.MaxNeverAuthorisedAtOnce(VmA));
        Assert.All(_h.Received(), r => Assert.False(r.Authorised));
    }

    [LinuxFact]
    public async Task CumulativeFailures_TheConnectionIsDroppedAtTheAgentsLimit_WithoutAResend()
    {
        AgentClientTests.Ok(await _h.Client.CapacityAsync());
        for (var i = 0; i < 3; i++)
        {
            // Failures far apart, with successful keep-alives between: the agent's count never resets.
            _h.Server.Faults.Add(CapacityRequest.TypeName, new FakeFault.Unauthorized(UnauthorizedReason.MissingKey));
            Assert.IsType<AgentUnauthorized>((await _h.Client.CapacityAsync()).Value);
            await _h.AdvanceInSteps(TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(5));
        }

        await Eventually(() => _h.Server.Connections[0].Reason == FakeCloseReason.TooManyFailures, "the agent to close it");
        Assert.Equal(1, _h.Pool.Status.ClosedAfterFailures);

        AgentClientTests.Ok(await _h.Client.CapacityAsync());
        Assert.Equal(2, _h.Server.Connections.Count);
        Assert.Equal(5, _h.Received(CapacityRequest.TypeName).Count); // nothing was resent
    }

    [LinuxFact]
    public async Task Timeout_RunsFromEnqueue_NotFromSend()
    {
        await using var h = Start(o => o with { MaxConnections = 1 });
        AgentClientTests.Ok(await h.Client.CapacityAsync());
        h.Server.Faults.DelayNextReply(CapacityRequest.TypeName, TimeSpan.FromSeconds(20));
        h.Server.Faults.DelayNextReply(GetVolumeRequest.TypeName, TimeSpan.FromSeconds(15));

        var first = h.Client.CapacityAsync();
        await Eventually(() => h.Server.HeldReplies == 1, "the first request to be held");
        var queued = h.Client.GetVolumeAsync("pvc-1", null);
        await Eventually(() => h.Pool.Status.Waiting == 1, "the second request to wait");

        await h.Advance(TimeSpan.FromSeconds(20));
        AgentClientTests.Ok(await Within(first));
        await Eventually(() => h.Server.HeldReplies == 1 && h.Pool.Status is { Busy: 1, Waiting: 0 }, "the second request to be held");

        // Sent at 20 s, so a 30 s timeout from the send would end at 50 s; from enqueue it ends at 30 s.
        await h.Advance(TimeSpan.FromSeconds(10));
        Assert.IsType<AgentTimeout>((await Within(queued)).Value);
    }

    [LinuxFact]
    public async Task CancelledWhileWaiting_LeavesThePoolUsable()
    {
        await using var h = Start(o => o with { MaxConnections = 1 });
        h.Server.Faults.DelayNextReply(CapacityRequest.TypeName, TimeSpan.FromSeconds(5));
        var first = h.Client.CapacityAsync();
        await Eventually(() => h.Server.HeldReplies == 1, "the first request to be held");

        using var cancel = new CancellationTokenSource();
        var waiting = h.Client.CapacityAsync(cancel.Token);
        await Eventually(() => h.Pool.Status.Waiting == 1, "the second request to wait");
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        await h.Advance(TimeSpan.FromSeconds(5));
        AgentClientTests.Ok(await Within(first));
        AgentClientTests.Ok(await h.Client.CapacityAsync());
        Assert.Single(h.Server.Connections);
    }

    [LinuxFact]
    public void Options_RejectMoreThanThreeConnections()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AgentConnectionPool(
            _h.Transport, _h.Keys, _h.Options with { MaxConnections = 4 }, _h.Clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentConnectionPool>.Instance));
    }
}
