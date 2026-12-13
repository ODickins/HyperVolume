using System.Text;
using System.Text.Json;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.Sockets;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// R2-001: one VM (any pod on it, keyless included) must not be able to take every connection slot on the host.
/// R3-001: and a keyless pod must not be able to take every slot of its own VM (or, from several VMs, the host).
/// Review 4: never evict a request in flight (R4-001); authorised status lapses (R4-003); a late mark fails (R4-008).
/// </summary>
public sealed class ConnectionAdmissionTests
{
    private readonly ManualTimeProvider _clock = ManualTimeProvider.AtDefaultStart();
    private readonly ListLogger<ConnectionAdmission> _log = new();

    private ConnectionAdmission Admission(int perVm = AgentOptions.DefaultMaxConnectionsPerVm) =>
        new(new AgentOptions { MaxConnectionsPerVm = perVm }, ConnectionLimits.Default, _clock, _log);

    /// <summary>Admits a connection whose session has run and is waiting for a request (its eviction grace is over).</summary>
    private static AdmittedConnection Admit(ConnectionAdmission admission, Guid vm)
    {
        var connection = Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(vm).Value).Connection;
        connection.NothingToRead();
        return connection;
    }

    private static List<AdmittedConnection> Fill(ConnectionAdmission admission, Guid vm, int count, bool authorised) =>
        [.. Enumerable.Range(0, count).Select(_ =>
        {
            var c = Admit(admission, vm);
            if (authorised)
            {
                Assert.True(c.MarkAuthorised());
            }

            return c;
        })];

    [Fact]
    public void OneVmHoldingEverySlotItCan_LeavesRoomForAnotherVm()
    {
        var admission = Admission();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        for (var i = 0; i < ConnectionAdmission.MaxConcurrentConnections; i++)
        {
            Admit(admission, a); // its own oldest is evicted each time
        }

        Assert.Equal(ConnectionAdmission.MaxUnauthorisedPerVm, admission.OpenFor(a));
        Assert.Equal(ConnectionAdmission.MaxUnauthorisedPerVm, admission.OpenTotal);
        Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(b).Value);
    }

    [Fact]
    public void NeverAuthorisedConnections_HaveTheirOwnSmallBudget_BesideTheAuthorisedOnes()
    {
        var admission = Admission();
        var vm = Guid.NewGuid();
        var authorised = Fill(admission, vm, 10, authorised: true);
        var idle = Fill(admission, vm, ConnectionAdmission.MaxUnauthorisedPerVm, authorised: false);

        var late = Admit(admission, vm);

        Assert.True(idle[0].IsEvicted);
        Assert.True(idle[0].Evicted.IsCancellationRequested);
        Assert.Equal(1, idle.Count(c => c.IsEvicted));
        Assert.All(authorised, c => Assert.False(c.IsEvicted));
        Assert.False(late.IsEvicted);
        Assert.Equal(10 + ConnectionAdmission.MaxUnauthorisedPerVm, admission.OpenFor(vm));
    }

    [Fact]
    public void FullVm_EvictsItsOldestIdleNeverAuthorisedConnection_AndAdmitsTheNewOne()
    {
        var admission = Admission(perVm: 4);
        var vm = Guid.NewGuid();
        var authorised = Fill(admission, vm, 1, authorised: true)[0];
        var idle = Fill(admission, vm, 3, authorised: false);

        var csi = Admit(admission, vm);

        Assert.True(idle[0].IsEvicted);
        Assert.False(idle[1].IsEvicted);
        Assert.False(authorised.IsEvicted);
        Assert.False(csi.IsEvicted);
        Assert.Equal(4, admission.OpenFor(vm));
    }

    [Fact]
    public void AConnectionWithARequestInFlight_IsNeverEvicted()
    {
        // R4-001: the CSI's connection was evictable until its key check finished, so a connect loop closed it mid-request.
        var admission = Admission();
        var vm = Guid.NewGuid();
        var csi = Admit(admission, vm);
        csi.RequestStarted();

        for (var i = 0; i < 100; i++)
        {
            Admit(admission, vm);
        }

        Assert.False(csi.IsEvicted);
        csi.RequestEnded();
        Fill(admission, vm, ConnectionAdmission.MaxUnauthorisedPerVm, authorised: false);
        Assert.True(csi.IsEvicted); // idle and never authorised again: evictable like any other
    }

    [Fact]
    public void FreshConnection_IsNotEvicted_ByTheNextFewConnects_BeforeItCanSendItsFirstRequest()
    {
        // R5-002: a CSI connection was evictable from admission until its first line was read, so 4 quick connects from a
        // keyless pod on its VM closed it before its (already sent) handshake was read.
        var admission = Admission();
        var vm = Guid.NewGuid();
        var csi = Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(vm).Value).Connection;
        var quick = Enumerable.Range(0, ConnectionAdmission.MaxUnauthorisedPerVm - 1)
            .Select(_ => Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(vm).Value).Connection).ToList();

        Assert.IsType<ConnectionRefused>(admission.TryAdmit(vm).Value); // every candidate is fresh: refuse the newcomer
        Assert.False(csi.IsEvicted);

        _clock.Advance(ConnectionAdmission.EvictionGrace);                // grace over (a session that never ran)
        Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(vm).Value);
        Assert.True(csi.IsEvicted);                                       // then the oldest goes, as before
        Assert.All(quick, c => Assert.False(c.IsEvicted));
    }

    [Fact]
    public void TheGrace_EndsWhenTheSessionFindsNothingToRead_OrReadsALine()
    {
        var admission = Admission();
        var vm = Guid.NewGuid();
        var silent = Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(vm).Value).Connection;
        var pinged = Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(vm).Value).Connection;
        var fresh = Enumerable.Range(0, 2).Select(_ => Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(vm).Value).Connection).ToList();
        silent.NothingToRead();
        pinged.RequestStarted();
        pinged.RequestEnded();

        Admit(admission, vm);
        Admit(admission, vm);

        Assert.True(silent.IsEvicted);
        Assert.True(pinged.IsEvicted);
        Assert.All(fresh, c => Assert.False(c.IsEvicted));
    }

    [Fact]
    public void AKeylessPodConnectingContinuously_CantKeepTheNodesCsiOut()
    {
        // R5-002 turned around: if fresh connections were protected for a fixed time whatever they did, a pod reconnecting
        // in a loop would keep all 4 of its slots fresh and every CSI connect would be refused. The grace ends once the
        // session has run and found nothing to read, so the pod's silent connections are evictable almost at once.
        var admission = Admission();
        var vm = Guid.NewGuid();
        AdmittedConnection? csi = null;
        for (var i = 0; i < 1000; i++)
        {
            if (admission.TryAdmit(vm).Value is ConnectionAdmitted { Connection: var pod })
            {
                pod.NothingToRead(); // its session ran: nothing sent
            }

            if (i % 100 == 50 && csi is null)
            {
                csi = Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(vm).Value).Connection; // the clock never moves
            }
        }

        Assert.NotNull(csi);
        Assert.False(csi.IsEvicted);                    // and, still unread, it survives 950 further connects
        csi.RequestStarted();                           // its handshake is read ...
        Assert.True(csi.MarkAuthorised());              // ... and authorised: out of the keyless budget
        csi.RequestEnded();
        Assert.Contains(_log.Entries, e => e.Message.Contains("Closed an idle connection", StringComparison.Ordinal));
    }

    [Fact]
    public void WhenEveryCandidateHasARequestInFlight_TheNewConnectionIsRefused()
    {
        var admission = Admission();
        var vm = Guid.NewGuid();
        var busy = Fill(admission, vm, ConnectionAdmission.MaxUnauthorisedPerVm, authorised: false);
        busy.ForEach(c => c.RequestStarted());

        Assert.Contains("without a recent authorised request", Assert.IsType<ConnectionRefused>(admission.TryAdmit(vm).Value).Reason, StringComparison.Ordinal);
        Assert.All(busy, c => Assert.False(c.IsEvicted));
    }

    [Fact]
    public void FullVm_WhoseConnectionsAreAllRecentlyAuthorised_RefusesTheNewOne()
    {
        var admission = Admission(perVm: 3);
        var vm = Guid.NewGuid();
        var open = Fill(admission, vm, 3, authorised: true);

        var refused = Assert.IsType<ConnectionRefused>(admission.TryAdmit(vm).Value);

        Assert.Contains("per VM", refused.Reason, StringComparison.Ordinal);
        Assert.All(open, c => Assert.False(c.IsEvicted));
        Assert.Equal(3, admission.OpenFor(vm));
    }

    [Fact]
    public void AuthorisedStatus_Lapses_WithoutAnAuthorisedRequest()
    {
        // R4-003: an authorised connection was protected for ever (pings kept it open), even after its key was revoked.
        var admission = Admission(perVm: 2);
        var vm = Guid.NewGuid();
        var open = Fill(admission, vm, 2, authorised: true);
        Assert.IsType<ConnectionRefused>(admission.TryAdmit(vm).Value);

        _clock.Advance(ConnectionLimits.Default.AuthorisationLapse - TimeSpan.FromSeconds(1));
        Assert.True(open[1].MarkAuthorised());               // re-authorised: protected again
        _clock.Advance(TimeSpan.FromSeconds(1));
        var late = Admit(admission, vm);

        Assert.True(open[0].IsEvicted);                      // lapsed: evictable
        Assert.False(open[1].IsEvicted);
        Assert.False(late.IsEvicted);
    }

    [Fact]
    public void ALongAuthorisedRequest_KeepsTheConnectionAuthorised_ForTheFullLapseAfterItsReply()
    {
        // R5-005: admission measured the lapse from the key check, the session from the reply: after a 50 s attach the
        // CSI's only connection was evictable 10 s after its reply, while the session still counted it authorised.
        var admission = Admission(perVm: 1);
        var vm = Guid.NewGuid();
        var csi = Admit(admission, vm);
        csi.RequestStarted();
        Assert.True(csi.MarkAuthorised());
        _clock.Advance(TimeSpan.FromSeconds(50));                // a slow attach
        csi.AuthorisedRequestCompleted();
        csi.RequestEnded();

        _clock.Advance(ConnectionLimits.Default.AuthorisationLapse - TimeSpan.FromSeconds(1));
        Assert.IsType<ConnectionRefused>(admission.TryAdmit(vm).Value);
        Assert.False(csi.IsEvicted);
        Assert.Equal(TimeSpan.FromSeconds(1), csi.AuthorisationLeft());   // what the session closes it by

        _clock.Advance(TimeSpan.FromSeconds(1));                 // the full lapse after its reply
        Admit(admission, vm);
        Assert.True(csi.IsEvicted);
    }

    [Fact]
    public void AFullVm_NeverEvictsAnotherVmsConnection()
    {
        var admission = Admission(perVm: 2);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var others = Fill(admission, b, 2, authorised: false);
        Fill(admission, a, 2, authorised: true);

        Assert.IsType<ConnectionRefused>(admission.TryAdmit(a).Value);
        Assert.All(others, c => Assert.False(c.IsEvicted));
    }

    [Fact]
    public void FullHost_EvictsTheOldestIdleNeverAuthorisedConnectionOfTheVmWithTheMost()
    {
        var admission = Admission(perVm: ConnectionAdmission.MaxConcurrentConnections);
        var few = Fill(admission, Guid.NewGuid(), 2, authorised: false);         // oldest on the host
        var many = Fill(admission, Guid.NewGuid(), 4, authorised: false);
        var lapsed = Fill(admission, Guid.NewGuid(), 2, authorised: true);
        _clock.Advance(ConnectionLimits.Default.AuthorisationLapse);
        Fill(admission, Guid.NewGuid(), ConnectionAdmission.MaxConcurrentConnections - 8, authorised: true);
        Assert.Equal(ConnectionAdmission.MaxConcurrentConnections, admission.OpenTotal);

        var late = Admit(admission, Guid.NewGuid());

        Assert.True(many[0].IsEvicted);
        Assert.Equal(1, many.Count(c => c.IsEvicted));
        Assert.All(few, c => Assert.False(c.IsEvicted));
        Assert.All(lapsed, c => Assert.False(c.IsEvicted)); // never-authorised ones go first
        Assert.False(late.IsEvicted);

        many.Concat(few).Append(late).Where(c => !c.IsEvicted).ToList().ForEach(c => c.RequestStarted());
        Admit(admission, Guid.NewGuid());
        Assert.True(lapsed[0].IsEvicted);                    // then lapsed ones
        Assert.Equal(ConnectionAdmission.MaxConcurrentConnections, admission.OpenTotal);
    }

    [Fact]
    public void FullHost_WhoseConnectionsAreAllRecentlyAuthorised_RefusesTheNewOne()
    {
        var admission = Admission(perVm: ConnectionAdmission.MaxConcurrentConnections);
        var open = Enumerable.Range(0, ConnectionAdmission.MaxConcurrentConnections).Select(_ => Fill(admission, Guid.NewGuid(), 1, authorised: true)[0]).ToList();

        var late = Guid.NewGuid();
        Assert.Contains("on this host", Assert.IsType<ConnectionRefused>(admission.TryAdmit(late).Value).Reason, StringComparison.Ordinal);
        Assert.Equal(0, admission.OpenFor(late));
        Assert.All(open, c => Assert.False(c.IsEvicted));
    }

    [Fact]
    public void ASlot_IsReleasedExactlyOnce_WhateverHappens_AndALateMarkFails()
    {
        var admission = Admission(perVm: 2);
        var vm = Guid.NewGuid();
        var first = Admit(admission, vm);
        var second = Admit(admission, vm);

        first.Dispose();
        first.Dispose();                       // double release
        Assert.Equal(1, admission.OpenFor(vm));

        var third = Admit(admission, vm);
        var fourth = Admit(admission, vm);     // evicts 'second'
        Assert.True(second.IsEvicted);
        Assert.False(second.MarkAuthorised()); // R4-008: evicted between its key check and the mark: the handler mustn't run
        second.Dispose();                      // the session ending after its eviction
        Assert.Equal(2, admission.OpenFor(vm));
        Assert.Equal(2, admission.OpenTotal);

        Assert.True(third.MarkAuthorised());
        Assert.True(third.MarkAuthorised());
        third.Dispose();
        fourth.Dispose();
        Assert.Equal(0, admission.OpenFor(vm));
        Assert.Equal(0, admission.OpenTotal);
    }

    [Fact]
    public void Refusals_AreLoggedAtMostOnceAMinutePerVm_WithASuppressedCount()
    {
        var admission = Admission(perVm: 1);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var held = Fill(admission, a, 1, authorised: true)[0];
        Fill(admission, b, 1, authorised: true);

        for (var i = 0; i < 100; i++)
        {
            Assert.IsType<ConnectionRefused>(admission.TryAdmit(a).Value);
        }

        admission.TryAdmit(b);
        Assert.Equal(2, _log.Entries.Count(e => e.Level == LogLevel.Warning));

        _clock.Advance(TimeSpan.FromSeconds(59));
        Assert.True(held.MarkAuthorised());    // still in use: stays authorised
        Assert.IsType<ConnectionRefused>(admission.TryAdmit(a).Value);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.IsType<ConnectionRefused>(admission.TryAdmit(a).Value);

        var warnings = _log.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.Equal(3, warnings.Count);
        Assert.Contains(a.ToString(), warnings[2].Message, StringComparison.Ordinal);
        Assert.Contains("100 similar", warnings[2].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Evictions_AreLoggedAtMostOnceAMinutePerVm_WithASuppressedCount()
    {
        var admission = Admission(perVm: 1);
        var vm = Guid.NewGuid();
        Admit(admission, vm);

        for (var i = 0; i < 50; i++)
        {
            Admit(admission, vm);
        }

        var first = Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("Closed an idle connection from VM " + vm, first.Message, StringComparison.Ordinal);

        _clock.Advance(TimeSpan.FromMinutes(1));
        Admit(admission, vm);

        var warnings = _log.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Contains("49 similar", warnings[1].Message, StringComparison.Ordinal);
    }
}

/// <summary>R3-001 and review 4 end to end: real listener admission → session → dispatcher → authoriser, over fake sockets.</summary>
public sealed class ConnectionEvictionTests : IDisposable
{
    private readonly AuthTestFixture _f = new();

    public void Dispose() => _f.Dispose();

    /// <summary>Cap on waits for real sockets and threads; generous for a busy 2-core CI runner (each ends as soon as its condition holds).</summary>
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task KeylessPodHoldingEverySlotItCanOnItsVm_CantLockOutTheNodesCsiPod()
    {
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("cluster-a"));
        var key = _f.KeyFor(AuthTestFixture.Pool("cluster-a"));
        var (listener, admission) = _f.Listener();
        using var stop = new CancellationTokenSource();
        var idle = Enumerable.Range(0, AgentOptions.DefaultMaxConnectionsPerVm).Select(_ => new FakeClient(vm, "")).ToList();
        foreach (var c in idle)
        {
            listener.Accept(c, stop.Token);
            Assert.True(SpinWait.SpinUntil(() => admission.InGraceFor(vm) == 0, Wait)); // its session ran: nothing to read
        }

        Assert.Equal(ConnectionAdmission.MaxUnauthorisedPerVm, admission.OpenFor(vm));
        var survivors = idle.TakeLast(ConnectionAdmission.MaxUnauthorisedPerVm).ToList();

        var csi = new FakeClient(vm, AuthTestFixture.WithKey("handshake", key) + "\n");
        listener.Accept(csi, stop.Token);

        Assert.Equal("handshake", FakeClient.TypeOf(await csi.FirstLine.WaitAsync(Wait)));
        await survivors[0].Closed.WaitAsync(Wait);                      // the oldest idle one was evicted

        // Now authorised, the CSI's connection survives a further keyless flood on its VM.
        var flood = Enumerable.Range(0, 3 * AgentOptions.DefaultMaxConnectionsPerVm).Select(_ => new FakeClient(vm, "")).ToList();
        flood.ForEach(c => listener.Accept(c, stop.Token));
        await Task.WhenAll(idle.Select(c => c.Closed)).WaitAsync(Wait);
        Assert.False(csi.Closed.IsCompleted);

        await stop.CancelAsync();
        await listener.WhenAllServed().WaitAsync(Wait);
        Assert.Equal(0, admission.OpenTotal);
        Assert.DoesNotContain(_f.ListenerLog.Entries, e => e.Message.Contains("failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task KeylessFlood_ThroughConnectionAdmission_DoesNotDenyTheNodesCsiPods()
    {
        // A keyless pod floods its VM's connection slots with keyless requests and idle connections; the node's CSI pod
        // still connects and is served, and keeps its connection through more flooding.
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("cluster-a"));
        var key = _f.KeyFor(AuthTestFixture.Pool("cluster-a"));
        var (listener, admission) = _f.Listener();
        using var stop = new CancellationTokenSource();
        var keyless = string.Concat(Enumerable.Repeat(AuthTestFixture.WithKey("handshake", null) + "\n", 10));
        var flood = new List<FakeClient>();
        void Flood(int count)
        {
            for (var i = 0; i < count; i++)
            {
                var client = new FakeClient(vm, i % 2 == 0 ? keyless : "");
                flood.Add(client);
                listener.Accept(client, stop.Token);
            }
        }

        Flood(3 * AgentOptions.DefaultMaxConnectionsPerVm);
        Assert.True(SpinWait.SpinUntil(() => admission.InGraceFor(vm) == 0, Wait)); // the flood's sessions have run (R5-002 grace)

        // And the keyless ones have finished their requests (each closes after 3 failed ones). A connection with a request
        // in flight is never evicted (R5-001), so a CSI connecting while all 4 unauthorised slots are mid-request is
        // refused (a real CSI pod reconnects; this fake client doesn't). Under load that window was hit (CI, 2026-12-06).
        Assert.True(SpinWait.SpinUntil(() => flood.Where((_, i) => i % 2 == 0).All(c => c.Closed.IsCompleted), Wait));
        var csi = new FakeClient(vm, AuthTestFixture.WithKey("handshake", key) + "\n");
        listener.Accept(csi, stop.Token);
        Assert.Equal("handshake", FakeClient.TypeOf(await csi.FirstLine.WaitAsync(Wait)));

        Flood(3 * AgentOptions.DefaultMaxConnectionsPerVm);
        Assert.True(SpinWait.SpinUntil(() => flood.Count(c => !c.Closed.IsCompleted) <= ConnectionAdmission.MaxUnauthorisedPerVm, Wait));
        Assert.False(csi.Closed.IsCompleted);
        Assert.InRange(admission.OpenFor(vm), 1, 1 + ConnectionAdmission.MaxUnauthorisedPerVm); // keyless ones also close after 3 failed requests

        await stop.CancelAsync();
        await listener.WhenAllServed().WaitAsync(Wait);
        Assert.Equal(0, admission.OpenTotal);
    }

    [Fact]
    public async Task KeylessPod_ThatNeverReadsItsReplies_CantPinSlots_AgainstTheNodesCsi()
    {
        // R5-001: 4 keyless connections each sent 1,000 pings and never read; blocked writing their replies, they counted
        // as in flight, so none could be evicted and the CSI's connection was refused.
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("cluster-a"));
        var key = _f.KeyFor(AuthTestFixture.Pool("cluster-a"));
        var (listener, admission) = _f.Listener();
        using var stop = new CancellationTokenSource();
        var pings = string.Concat(Enumerable.Repeat("{\"type\":\"ping\"}\n", 1000));
        var pinners = Enumerable.Range(0, ConnectionAdmission.MaxUnauthorisedPerVm).Select(_ => new FakeClient(vm, pings, blockWrites: true)).ToList();
        pinners.ForEach(c => listener.Accept(c, stop.Token));
        await Task.WhenAll(pinners.Select(c => c.WriteBlocked)).WaitAsync(Wait);

        var csi = new FakeClient(vm, AuthTestFixture.WithKey("handshake", key) + "\n");
        listener.Accept(csi, stop.Token);

        Assert.Equal("handshake", FakeClient.TypeOf(await csi.FirstLine.WaitAsync(Wait)));
        await pinners[0].Closed.WaitAsync(Wait);                        // the oldest blocked one was evicted
        Assert.False(csi.Closed.IsCompleted);
        Assert.DoesNotContain(_f.AdmissionLog.Entries, e => e.Message.Contains("Refused", StringComparison.Ordinal));
        await stop.CancelAsync();
        await listener.WhenAllServed().WaitAsync(Wait);
        Assert.Equal(0, admission.OpenTotal);
    }

    [Fact]
    public async Task ACsiConnectionNotReadYet_IsNotEvicted_ByFourQuickKeylessConnects_AndItsHandshakeIsServed()
    {
        // R5-002: the accept loop admitted 4 more connections before the CSI's session had read its handshake; the CSI's
        // connection, the oldest never-authorised one, was evicted and its request never answered.
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("cluster-a"));
        var key = _f.KeyFor(AuthTestFixture.Pool("cluster-a"));
        var (listener, admission) = _f.Listener();
        using var stop = new CancellationTokenSource();
        var slot = Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(vm).Value).Connection; // its session hasn't run yet
        var quick = Enumerable.Range(0, ConnectionAdmission.MaxUnauthorisedPerVm).Select(_ => new FakeClient(vm, "")).ToList();
        quick.ForEach(c => listener.Accept(c, stop.Token));
        Assert.False(slot.IsEvicted);

        var csi = new FakeClient(vm, AuthTestFixture.WithKey("handshake", key) + "\n");
        var run = _f.Session().RunAsync(csi.OpenStream(), new CallerContext(vm), slot, stop.Token);

        Assert.Equal("handshake", FakeClient.TypeOf(await csi.FirstLine.WaitAsync(Wait)));
        await stop.CancelAsync();
        await run.WaitAsync(Wait);
        await listener.WhenAllServed().WaitAsync(Wait);
    }

    [Fact]
    public async Task AKeylessPodReconnectingInALoop_CantKeepTheNodesCsiOut()
    {
        // R5-002 turned around: a fixed grace for every new connection would let a pod reconnecting in a loop keep its 4
        // slots permanently fresh, so every CSI connect was refused. A silent connection's grace ends when its session runs.
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("cluster-a"));
        var key = _f.KeyFor(AuthTestFixture.Pool("cluster-a"));
        var (listener, admission) = _f.Listener();
        using var stop = new CancellationTokenSource();
        using var churning = new CancellationTokenSource();
        var churn = Task.Run(() =>
        {
            for (var i = 0; !churning.IsCancellationRequested && i < 100_000; i++)
            {
                listener.Accept(new FakeClient(vm, ""), stop.Token);
            }
        });
        Assert.True(SpinWait.SpinUntil(() => admission.OpenFor(vm) == ConnectionAdmission.MaxUnauthorisedPerVm, Wait)); // the pod holds its slots

        var served = false;
        for (var attempt = 0; attempt < 200 && !served; attempt++) // the manual clock never moves: no grace ever expires
        {
            var csi = new FakeClient(vm, AuthTestFixture.WithKey("handshake", key) + "\n");
            listener.Accept(csi, stop.Token);
            served = await Task.WhenAny(csi.FirstLine, csi.Closed).WaitAsync(Wait) == csi.FirstLine;
            await Task.Delay(5);
        }

        await churning.CancelAsync();
        await churn.WaitAsync(Wait);
        Assert.True(served, "every CSI connect was refused");
        await stop.CancelAsync();
        await listener.WhenAllServed().WaitAsync(Wait);
    }

    [Fact]
    public async Task ACorrectKeyRequestStillInItsKeyCheck_IsNotEvicted_ByKeylessConnectChurn()
    {
        // R4-001: the CSI's handshake, held in a slow key load, was closed without a reply by 16 connect-only clients.
        var pool = AuthTestFixture.Pool("cluster-a");
        var vm = _f.AddVm("node-1", pool);
        var key = _f.KeyFor(pool);
        _f.Clock.Advance(PoolKeyStore.RefreshInterval); // the next load re-reads and vets the file
        using var entered = new ManualResetEventSlim();
        using var gate = new ManualResetEventSlim();
        _f.Acl.DuringFolderCheck = _ => { entered.Set(); gate.Wait(Wait); }; // a slow CSV stat / ACL read
        var (listener, _) = _f.Listener();
        using var stop = new CancellationTokenSource();
        var csi = new FakeClient(vm, AuthTestFixture.WithKey("handshake", key) + "\n");
        listener.Accept(csi, stop.Token);
        Assert.True(entered.Wait(Wait));

        var churn = Enumerable.Range(0, 5 * AgentOptions.DefaultMaxConnectionsPerVm).Select(_ => new FakeClient(vm, "")).ToList();
        churn.ForEach(c => listener.Accept(c, stop.Token));
        gate.Set();

        Assert.Equal("handshake", FakeClient.TypeOf(await csi.FirstLine.WaitAsync(Wait)));
        Assert.False(csi.Closed.IsCompleted);
        await stop.CancelAsync();
        await listener.WhenAllServed().WaitAsync(Wait);
    }

    [Fact]
    public async Task AnAttachInFlight_SurvivesAContinuousConnectChurn_FromItsVm()
    {
        // R4-001 variant: churn running throughout a slow request (here a create held in Hyper-V).
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("cluster-a"));
        var key = _f.KeyFor(AuthTestFixture.Pool("cluster-a"));
        var (listener, admission) = _f.Listener(maxConnectionsPerVm: 2);
        using var stop = new CancellationTokenSource();
        var inHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _f.HyperV.DuringNextCreate = async () =>
        {
            inHandler.SetResult();
            await release.Task;
        };
        var csi = new FakeClient(vm, AuthTestFixture.WithKey("createVolume", key, ",\"name\":\"pvc-a\",\"sizeBytes\":1073741824") + "\n");
        listener.Accept(csi, stop.Token);
        await inHandler.Task.WaitAsync(Wait);

        using var churning = new CancellationTokenSource();
        var churned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var churn = Task.Run(() =>
        {
            for (var i = 0; !churning.IsCancellationRequested && i < 10_000; i++)
            {
                listener.Accept(new FakeClient(vm, ""), stop.Token);
                if (i == 100)
                {
                    churned.SetResult();
                }
            }
        });
        await churned.Task.WaitAsync(Wait);             // the churn is running while the create is held (not just started)
        release.SetResult();
        Assert.Equal("volume", FakeClient.TypeOf(await csi.FirstLine.WaitAsync(Wait)));
        await churning.CancelAsync();
        await churn.WaitAsync(Wait);

        Assert.False(csi.Closed.IsCompleted);
        Assert.Equal(2, admission.OpenFor(vm));
        await stop.CancelAsync();
        await listener.WhenAllServed().WaitAsync(Wait);
    }

    [Fact]
    public async Task OnePoolsKeyHolders_CantKeepAnotherPoolOffTheHost_OnceTheirKeyIsRevoked()
    {
        // R4-003: 8 VMs × 16 authorised connections of pool A held every host slot for ever (pings kept them open), and
        // still did after A's key was rotated with no grace period. Authorisation now lapses without authorised requests.
        var poolA = AuthTestFixture.Pool("cluster-a");
        var keyA = _f.KeyFor(poolA);
        var (listener, admission) = _f.Listener();
        using var stop = new CancellationTokenSource();
        var held = new List<FakeClient>();
        for (var v = 0; v < ConnectionAdmission.MaxConcurrentConnections / AgentOptions.DefaultMaxConnectionsPerVm; v++)
        {
            var node = _f.AddVm($"a-{v}", poolA);
            for (var i = 0; i < AgentOptions.DefaultMaxConnectionsPerVm; i++)
            {
                var c = new FakeClient(node, AuthTestFixture.WithKey("handshake", keyA) + "\n");
                held.Add(c);
                listener.Accept(c, stop.Token);
                await c.FirstLine.WaitAsync(Wait);
                await c.WaitingForInput.WaitAsync(Wait); // its session has its deadlines (real timers) before the clock moves
            }
        }

        Assert.Equal(ConnectionAdmission.MaxConcurrentConnections, admission.OpenTotal);
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Rotate(_f.PoolPath(poolA), _f.Clock.GetUtcNow(), TimeSpan.Zero, force: true).Value);
        var poolB = AuthTestFixture.Pool("cluster-b");
        var other = _f.AddVm("b-0", poolB);
        var keyB = _f.KeyFor(poolB);

        var early = new FakeClient(other, AuthTestFixture.WithKey("handshake", keyB) + "\n");
        listener.Accept(early, stop.Token);
        await early.Closed.WaitAsync(Wait);               // every slot was authorised a moment ago: refused

        _f.Clock.Advance(ConnectionLimits.Default.AuthorisationLapse); // A can't re-authorise with its revoked key
        var csi = new FakeClient(other, AuthTestFixture.WithKey("handshake", keyB) + "\n");
        listener.Accept(csi, stop.Token);

        Assert.Equal("handshake", FakeClient.TypeOf(await csi.FirstLine.WaitAsync(Wait)));
        await Task.WhenAny(held.Select(c => c.Closed)).WaitAsync(Wait); // one lapsed connection of pool A made room
        Assert.Equal(1, held.Count(c => c.Closed.IsCompleted));
        await stop.CancelAsync();
        await listener.WhenAllServed().WaitAsync(Wait);
    }

    [Fact]
    public async Task KeylessPodsFillingTheHost_CantLockOutAnotherVm()
    {
        var (listener, admission) = _f.Listener();
        using var stop = new CancellationTokenSource();
        var idle = new List<FakeClient>();
        for (var v = 0; v < ConnectionAdmission.MaxConcurrentConnections / ConnectionAdmission.MaxUnauthorisedPerVm; v++)
        {
            var attacker = _f.AddVm($"node-{v}", AuthTestFixture.Pool("cluster-a"));
            for (var i = 0; i < ConnectionAdmission.MaxUnauthorisedPerVm; i++)
            {
                var client = new FakeClient(attacker, "");
                idle.Add(client);
                listener.Accept(client, stop.Token);
            }

            Assert.True(SpinWait.SpinUntil(() => admission.InGraceFor(attacker) == 0, Wait));
        }

        Assert.Equal(ConnectionAdmission.MaxConcurrentConnections, admission.OpenTotal);
        var victim = _f.AddVm("other-node", AuthTestFixture.Pool("cluster-b"));
        var key = _f.KeyFor(AuthTestFixture.Pool("cluster-b"));

        var csi = new FakeClient(victim, AuthTestFixture.WithKey("handshake", key) + "\n");
        listener.Accept(csi, stop.Token);

        Assert.Equal("handshake", FakeClient.TypeOf(await csi.FirstLine.WaitAsync(Wait)));
        await Task.WhenAny(idle.Select(c => c.Closed)).WaitAsync(Wait);
        Assert.Equal(ConnectionAdmission.MaxConcurrentConnections, admission.OpenTotal);

        await stop.CancelAsync();
        await listener.WhenAllServed().WaitAsync(Wait);
        Assert.Equal(0, admission.OpenTotal);
    }

    [Fact]
    public async Task AConnectionEvictedDuringItsKeyCheck_NeverRunsItsHandler()
    {
        // R4-008: a mark after the eviction was ignored and the handler still ran (with a cancelled token).
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("cluster-a"));
        var key = _f.KeyFor(AuthTestFixture.Pool("cluster-a"));
        var created = false;
        _f.HyperV.DuringNextCreate = () =>
        {
            created = true;
            return Task.CompletedTask;
        };
        var line = System.Text.Encoding.UTF8.GetBytes(AuthTestFixture.WithKey("createVolume", key, ",\"name\":\"pvc-a\",\"sizeBytes\":1073741824"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _f.Dispatcher.DispatchRequestAsync(line, new CallerContext(vm), CancellationToken.None, onAuthorised: () => false));

        Assert.False(created);
        Assert.Empty(_f.DispatcherLog.Entries);
    }
}

/// <summary>R3-005: the listener's table of connection tasks; R4-002: per-connection failures never stop it.</summary>
public sealed class ListenerConnectionTrackingTests : IDisposable
{
    private readonly AuthTestFixture _f = new();

    public void Dispose() => _f.Dispose();

    [Fact]
    public async Task ConnectionsThatCloseAtOnce_DontAccumulateInTheConnectionTable()
    {
        // A client that closes straight away finished (and removed its entry) before the listener added it, so the
        // completed task stayed in the table for ever: memory grew with every connect-and-close.
        var (listener, admission) = _f.Listener();
        var clients = new List<FakeClient>();
        for (var i = 0; i < 10_000; i++)
        {
            var client = new FakeClient(Guid.NewGuid(), "", endAfterInput: true);
            clients.Add(client);
            listener.Accept(client, CancellationToken.None);
        }

        await Task.WhenAll(clients.Select(c => c.Closed)).WaitAsync(TimeSpan.FromSeconds(30));
        await listener.WhenAllServed().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(SpinWait.SpinUntil(() => admission.OpenTotal == 0 && listener.OpenConnections == 0, TimeSpan.FromSeconds(10)),
            $"{listener.OpenConnections} connection task(s) still tracked, {admission.OpenTotal} slot(s) still counted");
    }

    [Fact]
    public async Task AFailedAccept_IsSkipped_AndTheNextConnectionIsServedAtOnce()
    {
        // R4-002: any accept error left the loop: the listener was torn down for 30 s for every VM on the host.
        var vm = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        var key = _f.KeyFor(AuthTestFixture.DefaultPool);
        var (listener, _) = _f.Listener();
        using var stop = new CancellationTokenSource();
        var csi = new FakeClient(vm, AuthTestFixture.WithKey("handshake", key) + "\n");
        var calls = 0;
        async ValueTask<IAcceptedClient> Accept(CancellationToken ct)
        {
            switch (++calls)
            {
                case 1: throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset);
                case 2: throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.NoBufferSpaceAvailable);
                case 3: return csi;
                default:
                    await Task.Delay(Timeout.Infinite, ct);
                    throw new InvalidOperationException();
            }
        }

        var loop = listener.AcceptLoopAsync(Accept, stop.Token);

        // "At once" = well inside the 30 s rebind the bug caused; 1 s timed out on a loaded CI runner (2026-12-13).
        Assert.Equal("handshake", FakeClient.TypeOf(await csi.FirstLine.WaitAsync(TimeSpan.FromSeconds(10))));
        Assert.False(loop.IsCompleted);
        Assert.Single(_f.ListenerLog.Entries, e => e.Message.Contains("the listener carries on", StringComparison.Ordinal)); // throttled
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
        await listener.WhenAllServed().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AListenerLevelError_LeavesTheLoop_SoTheListenerIsRebound()
    {
        var (listener, _) = _f.Listener();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => listener.AcceptLoopAsync(_ => throw new ObjectDisposedException("listener"), CancellationToken.None));
        var aborted = await Assert.ThrowsAsync<System.Net.Sockets.SocketException>(() => listener.AcceptLoopAsync(
            _ => throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.OperationAborted), CancellationToken.None));
        Assert.Equal(System.Net.Sockets.SocketError.OperationAborted, aborted.SocketErrorCode);
    }

    [Fact]
    public async Task AListenerLevelError_RebindsAtOnce_AndBacksOffOnlyWhenItRepeats()
    {
        // R5-008: every listener-level error waited 30 s before rebinding: an outage for every VM on the host.
        var (listener, _) = _f.Listener();
        var rebinds = new FakeRebinds(listener, bind => bind is 1 or 4 ? 1 : 0); // binds 1 and 4 accept a connection first

        await rebinds.ExpectBindsThenWaitAsync(2);  // bind 1 served, then failed: rebound at once; bind 2 failed: waits
        await rebinds.AdvanceAsync(3);              // bind 3 failed again: waits
        await rebinds.AdvanceAsync(5);              // bind 4 served, then failed: rebound at once; bind 5 failed: waits

        await rebinds.StopAsync();
        await listener.WhenAllServed().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AnAcceptThatFailsAfterEveryBind_RebindsOncePerRetryDelay_NotInATightLoop()
    {
        // R5-008 follow-up: through the real bind-then-accept flow, with no connection ever accepted, a listener whose
        // accept fails straight after every successful bind must back off, not rebind in a tight loop.
        var (listener, _) = _f.Listener();
        var rebinds = new FakeRebinds(listener, _ => 0);

        await rebinds.ExpectBindsThenWaitAsync(2); // the first error is retried at once, the second waits
        for (var minute = 1; minute <= 10; minute++)
        {
            await rebinds.AdvanceAsync(2 + minute * 2, by: TimeSpan.FromMinutes(1)); // two 30 s waits a minute
        }

        Assert.Equal(22, rebinds.Binds); // 10 simulated minutes: 2 + 20, not thousands
        await rebinds.StopAsync();
    }

    [Fact]
    public async Task AnErrorAfterTheListenerStayedUp_IsIsolated_AndRebindsAtOnce()
    {
        // An idle host (no connection accepted) whose listener ran for longer than the retry delay: its error is a first.
        var (listener, _) = _f.Listener();
        var rebinds = new FakeRebinds(listener, _ => 0, failAfter: bind => bind == 2 ? TimeSpan.FromHours(1) : TimeSpan.Zero);

        await rebinds.ExpectBindsThenWaitAsync(2); // bind 1 failed (rebound at once); bind 2 is up for an hour
        await rebinds.AdvanceAsync(3, by: TimeSpan.FromHours(1)); // bind 2 failed after an hour: rebound at once; bind 3 waits

        await rebinds.StopAsync();
    }

    /// <summary>
    /// Drives <see cref="HyperVSocketListener.ListenWithRebindAsync"/> through its real bind-then-accept flow on a
    /// manual clock: each bind accepts <c>serves(bind)</c> connections, then (after <c>failAfter(bind)</c> of simulated
    /// time) its accept fails with a listener-level error.
    /// </summary>
    private sealed class FakeRebinds
    {
        private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero)) { ControlsTimers = true };
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _run;
        private int _binds;

        public FakeRebinds(HyperVSocketListener listener, Func<int, int> serves, Func<int, TimeSpan>? failAfter = null)
        {
            _run = listener.ListenWithRebindAsync(
                () => new Socket(Interlocked.Increment(ref _binds), serves, failAfter ?? (_ => TimeSpan.Zero), _clock), _clock, _stop.Token);
        }

        public int Binds => Volatile.Read(ref _binds);

        /// <summary>Waits until exactly <paramref name="binds"/> binds happened and the loop is parked on a timer.</summary>
        public async Task ExpectBindsThenWaitAsync(int binds)
        {
            Assert.True(SpinWait.SpinUntil(() => Binds >= binds && _clock.PendingTimers == 1, TimeSpan.FromSeconds(10)),
                $"{Binds} bind(s), {_clock.PendingTimers} pending timer(s); expected {binds} and a wait");
            await Task.Yield();
            Assert.Equal(binds, Binds);
            Assert.False(_run.IsCompleted);
        }

        public Task AdvanceAsync(int binds, TimeSpan? by = null)
        {
            var step = TimeSpan.FromSeconds(30);
            for (var left = by ?? step; left > TimeSpan.Zero; left -= step)
            {
                _clock.Advance(step < left ? step : left);
                Assert.True(SpinWait.SpinUntil(() => _clock.PendingTimers == 1, TimeSpan.FromSeconds(10)), "the loop never waited again");
            }

            return ExpectBindsThenWaitAsync(binds);
        }

        public async Task StopAsync()
        {
            await _stop.CancelAsync();
            await _run.WaitAsync(TimeSpan.FromSeconds(10));
            _stop.Dispose();
        }

        private sealed class Socket(int bind, Func<int, int> serves, Func<int, TimeSpan> failAfter, ManualTimeProvider clock) : IListeningSocket
        {
            private int _accepted;

            public async ValueTask<IAcceptedClient> AcceptAsync(CancellationToken cancellationToken)
            {
                await Task.Yield(); // a regression to a tight loop then spins on the pool and fails the test, not hangs it
                if (_accepted < serves(bind))
                {
                    _accepted++;
                    return new FakeClient(null, "");
                }

                if (failAfter(bind) > TimeSpan.Zero)
                {
                    await Task.Delay(failAfter(bind), clock, cancellationToken);
                }

                throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.OperationAborted);
            }

            public void Dispose()
            {
            }
        }
    }

    [Fact]
    public void AnEndpointThatCantBeRead_IsRefused_AndAcceptNeverThrows()
    {
        // R4-002: Accept is documented as never throwing, but RemoteVmId only caught SocketException.
        var (listener, admission) = _f.Listener();
        var broken = new BrokenEndpointClient();

        listener.Accept(broken, CancellationToken.None);

        Assert.True(broken.Disposed);
        Assert.Equal(0, admission.OpenTotal);
        Assert.Equal(0, listener.OpenConnections);
        Assert.Contains(_f.ListenerLog.Entries, e => e.Message.Contains("the listener carries on", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConnectResetChurn_LogsAtMostOneWarningPerMinutePerVm()
    {
        // R5-003: every connection that died with an I/O error logged a Warning with a stack trace, at whatever rate a
        // guest could connect and reset.
        var vm = _f.AddVm("node-1", AuthTestFixture.DefaultPool);
        var (listener, _) = _f.Listener();
        for (var i = 0; i < 200; i++)
        {
            listener.Accept(new ResettingClient(vm), CancellationToken.None);
            await listener.WhenAllServed().WaitAsync(TimeSpan.FromSeconds(10));
        }

        var warning = Assert.Single(_f.SessionLog.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Contains("connection reset by peer", warning.Message, StringComparison.Ordinal);
        Assert.Null(warning.Exception);                                                  // no stack trace above Debug
        Assert.Equal(200, _f.SessionLog.Entries.Count(e => e.Level == LogLevel.Debug && e.Exception is IOException));
        Assert.DoesNotContain(_f.ListenerLog.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task AFailureOutsideTheSession_IsThrottledPerVm_Too()
    {
        // R5-003: the listener's own catch around a connection (here: its stream can't be opened) logged every one.
        var vm = Guid.NewGuid();
        var (listener, _) = _f.Listener();
        for (var i = 0; i < 50; i++)
        {
            listener.Accept(new ResettingClient(vm, failOpen: true), CancellationToken.None);
            await listener.WhenAllServed().WaitAsync(TimeSpan.FromSeconds(10));
        }

        var warning = Assert.Single(_f.ListenerLog.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Null(warning.Exception);
        Assert.Contains(vm.ToString(), warning.Message, StringComparison.Ordinal);
    }

    /// <summary>A guest that connects and resets at once: every read fails (or the stream can't even be opened).</summary>
    private sealed class ResettingClient(Guid vmId, bool failOpen = false) : IAcceptedClient
    {
        public Guid? RemoteVmId => vmId;

        public Stream OpenStream() => failOpen ? throw new IOException("connection reset by peer (test)") : new ResettingStream();

        public void Dispose()
        {
        }

        private sealed class ResettingStream : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                ValueTask.FromException<int>(new IOException("connection reset by peer"));

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }

    private sealed class BrokenEndpointClient : IAcceptedClient
    {
        public bool Disposed { get; private set; }

        public Guid? RemoteVmId => throw new ArgumentException("malformed SOCKADDR_HV (test)");

        public Stream OpenStream() => throw new InvalidOperationException();

        public void Dispose() => Disposed = true;
    }
}

/// <summary>
/// An accepted connection for <see cref="HyperVSocketListener.Accept"/>: sends <c>input</c>, then (unless
/// <c>endAfterInput</c>) waits until the connection is cancelled; records what the agent writes.
/// </summary>
internal sealed class FakeClient(Guid? vmId, string input, bool endAfterInput = false, bool blockWrites = false) : IAcceptedClient
{
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _writeBlocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string> _firstLine = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _waitingForInput = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly byte[] _input = Encoding.UTF8.GetBytes(input);

    public Guid? RemoteVmId => vmId;

    /// <summary>Completes when the agent closes the connection.</summary>
    public Task Closed => _closed.Task;

    /// <summary>The first response line.</summary>
    public Task<string> FirstLine => _firstLine.Task;

    /// <summary>With <c>blockWrites</c> (a peer that never reads its replies): completes once a write is blocked.</summary>
    public Task WriteBlocked => _writeBlocked.Task;

    /// <summary>
    /// Completes when the agent's session has read all the input and waits for more: it has handled every request
    /// (replied) and computed its next deadlines from the clock, so moving the clock no longer changes them.
    /// </summary>
    public Task WaitingForInput => _waitingForInput.Task;

    public Stream OpenStream() => new ClientStream(this);

    public void Dispose() => _closed.TrySetResult();

    public static string? TypeOf(string line) => JsonDocument.Parse(line).RootElement.GetProperty("type").GetString();

    private sealed class ClientStream(FakeClient client) : Stream
    {
        private readonly MemoryStream _in = new(client._input);
        private readonly MemoryStream _out = new();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _in.ReadAsync(buffer, cancellationToken);
            if (read == 0 && !client.EndAfterInput)
            {
                client._waitingForInput.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return read;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (client.BlockWrites)
            {
                client._writeBlocked.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            _out.Write(buffer.Span);
            var text = Encoding.UTF8.GetString(_out.ToArray());
            if (text.IndexOf('\n') is var end and >= 0)
            {
                client._firstLine.TrySetResult(text[..end]);
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private bool EndAfterInput => endAfterInput;

    private bool BlockWrites => blockWrites;
}

public sealed class VmLogThrottleTests
{
    [Fact]
    public void QuietVms_ArePruned_EvenIfTheySuppressedSomething()
    {
        // R2-010: an entry with a suppressed count was kept until that VM logged again.
        var clock = ManualTimeProvider.AtDefaultStart();
        var throttle = new VmLogThrottle(clock);
        var vms = Enumerable.Range(0, 100).Select(_ => Guid.NewGuid()).ToList();
        foreach (var vm in vms)
        {
            Assert.True(throttle.ShouldLog(vm, out _));
            Assert.False(throttle.ShouldLog(vm, out _)); // suppressed: 1
        }

        clock.Advance(VmLogThrottle.Interval);
        Assert.True(throttle.ShouldLog(Guid.NewGuid(), out _));

        Assert.Equal(1, throttle.TrackedVms);
    }

    [Fact]
    public void ARecentlyLoggedVm_KeepsItsSuppressedCount()
    {
        var clock = ManualTimeProvider.AtDefaultStart();
        var throttle = new VmLogThrottle(clock);
        var vm = Guid.NewGuid();
        throttle.ShouldLog(vm, out _);
        throttle.ShouldLog(vm, out _);
        throttle.ShouldLog(vm, out _);
        foreach (var other in Enumerable.Range(0, 100).Select(_ => Guid.NewGuid()))
        {
            throttle.ShouldLog(other, out _);
        }

        clock.Advance(VmLogThrottle.Interval);
        Assert.True(throttle.ShouldLog(vm, out var suppressed));

        Assert.Equal(2, suppressed);
    }
}
