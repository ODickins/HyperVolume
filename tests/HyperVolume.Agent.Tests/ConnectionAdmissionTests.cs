using System.Text;
using System.Text.Json;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.Sockets;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// R2-001: one VM (any pod on it, keyless included) must not be able to take every connection slot on the host.
/// R3-001: and a keyless pod must not be able to take every slot of its own VM (or, from several VMs, the host): a full
/// limit evicts the oldest never-authorised connection instead of refusing.
/// </summary>
public sealed class ConnectionAdmissionTests
{
    private readonly ManualTimeProvider _clock = ManualTimeProvider.AtDefaultStart();
    private readonly ListLogger<ConnectionAdmission> _log = new();

    private ConnectionAdmission Admission(int perVm = AgentOptions.DefaultMaxConnectionsPerVm) =>
        new(new AgentOptions { MaxConnectionsPerVm = perVm }, _clock, _log);

    private static AdmittedConnection Admit(ConnectionAdmission admission, Guid vm) =>
        Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(vm).Value).Connection;

    private static List<AdmittedConnection> Fill(ConnectionAdmission admission, Guid vm, int count, bool authorised)
    {
        var connections = Enumerable.Range(0, count).Select(_ => Admit(admission, vm)).ToList();
        if (authorised)
        {
            connections.ForEach(c => c.MarkAuthorised());
        }

        return connections;
    }

    [Fact]
    public void OneVmHoldingEverySlotItCan_LeavesRoomForAnotherVm()
    {
        var admission = Admission();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        for (var i = 0; i < ConnectionAdmission.MaxConcurrentConnections; i++)
        {
            Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(a).Value); // its own oldest is evicted each time
        }

        Assert.Equal(AgentOptions.DefaultMaxConnectionsPerVm, admission.OpenFor(a));
        Assert.Equal(AgentOptions.DefaultMaxConnectionsPerVm, admission.OpenTotal);
        Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(b).Value);
    }

    [Fact]
    public void FullVm_EvictsItsOldestNeverAuthorisedConnection_AndAdmitsTheNewOne()
    {
        var admission = Admission(perVm: 4);
        var vm = Guid.NewGuid();
        var authorised = Admit(admission, vm);
        authorised.MarkAuthorised();
        var idle = Fill(admission, vm, 3, authorised: false);

        var csi = Admit(admission, vm);

        Assert.True(idle[0].IsEvicted);
        Assert.True(idle[0].Evicted.IsCancellationRequested);
        Assert.False(idle[1].IsEvicted);
        Assert.False(authorised.IsEvicted);
        Assert.False(csi.IsEvicted);
        Assert.Equal(4, admission.OpenFor(vm));
    }

    [Fact]
    public void FullVm_WhoseConnectionsAreAllAuthorised_RefusesTheNewOne()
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
    public void FullHost_EvictsTheOldestNeverAuthorisedConnectionOfTheVmWithTheMost()
    {
        var admission = Admission(perVm: ConnectionAdmission.MaxConcurrentConnections);
        var few = Guid.NewGuid();
        var many = Guid.NewGuid();
        var authorisedVm = Guid.NewGuid();
        var fewConnections = Fill(admission, few, 8, authorised: false);         // oldest on the host
        var manyConnections = Fill(admission, many, 20, authorised: false);
        Fill(admission, authorisedVm, ConnectionAdmission.MaxConcurrentConnections - 28, authorised: true);
        Assert.Equal(ConnectionAdmission.MaxConcurrentConnections, admission.OpenTotal);

        var late = Admit(admission, Guid.NewGuid());

        Assert.True(manyConnections[0].IsEvicted);
        Assert.Equal(1, manyConnections.Count(c => c.IsEvicted));
        Assert.All(fewConnections, c => Assert.False(c.IsEvicted));
        Assert.False(late.IsEvicted);
        Assert.Equal(ConnectionAdmission.MaxConcurrentConnections, admission.OpenTotal);
    }

    [Fact]
    public void FullHost_WhoseConnectionsAreAllAuthorised_RefusesTheNewOne()
    {
        var admission = Admission(perVm: ConnectionAdmission.MaxConcurrentConnections);
        var open = new List<AdmittedConnection>();
        for (var i = 0; i < ConnectionAdmission.MaxConcurrentConnections; i++)
        {
            var c = Admit(admission, Guid.NewGuid());
            c.MarkAuthorised();
            open.Add(c);
        }

        var late = Guid.NewGuid();
        Assert.Contains("on this host", Assert.IsType<ConnectionRefused>(admission.TryAdmit(late).Value).Reason, StringComparison.Ordinal);
        Assert.Equal(0, admission.OpenFor(late));
        Assert.All(open, c => Assert.False(c.IsEvicted));
    }

    [Fact]
    public void ASlot_IsReleasedExactlyOnce_WhateverHappens()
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
        second.Dispose();                      // the session ending after its eviction
        second.MarkAuthorised();               // a late mark after release changes nothing
        Assert.Equal(2, admission.OpenFor(vm));
        Assert.Equal(2, admission.OpenTotal);

        third.MarkAuthorised();
        third.MarkAuthorised();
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
        Admit(admission, a).MarkAuthorised();
        Admit(admission, b).MarkAuthorised();

        for (var i = 0; i < 100; i++)
        {
            Assert.IsType<ConnectionRefused>(admission.TryAdmit(a).Value);
        }

        admission.TryAdmit(b);
        Assert.Equal(2, _log.Entries.Count(e => e.Level == LogLevel.Warning));

        _clock.Advance(TimeSpan.FromMinutes(1));
        admission.TryAdmit(a);

        var warnings = _log.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.Equal(3, warnings.Count);
        Assert.Contains(a.ToString(), warnings[2].Message, StringComparison.Ordinal);
        Assert.Contains("99 similar", warnings[2].Message, StringComparison.Ordinal);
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
        Assert.Contains("Closed the oldest connection from VM " + vm, first.Message, StringComparison.Ordinal);

        _clock.Advance(TimeSpan.FromMinutes(1));
        Admit(admission, vm);

        var warnings = _log.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Contains("49 similar", warnings[1].Message, StringComparison.Ordinal);
    }
}

/// <summary>R3-001 end to end: real listener admission → session → dispatcher → authoriser, over fake sockets.</summary>
public sealed class ConnectionEvictionTests : IDisposable
{
    private readonly AuthTestFixture _f = new();

    public void Dispose() => _f.Dispose();

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task KeylessPodHoldingEverySlotOfItsVm_CantLockOutTheNodesCsiPod()
    {
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("cluster-a"));
        var key = _f.KeyFor(AuthTestFixture.Pool("cluster-a"));
        var (listener, admission) = _f.Listener();
        using var stop = new CancellationTokenSource();
        var idle = Enumerable.Range(0, AgentOptions.DefaultMaxConnectionsPerVm).Select(_ => new FakeClient(vm, "")).ToList();
        idle.ForEach(c => listener.Accept(c, stop.Token));
        Assert.Equal(AgentOptions.DefaultMaxConnectionsPerVm, admission.OpenFor(vm));

        var csi = new FakeClient(vm, AuthTestFixture.WithKey("handshake", key) + "\n");
        listener.Accept(csi, stop.Token);

        Assert.Equal("handshake", FakeClient.TypeOf(await csi.FirstLine.WaitAsync(Wait)));
        await idle[0].Closed.WaitAsync(Wait);                           // the oldest idle one was evicted
        Assert.Equal(1, idle.Count(c => c.Closed.IsCompleted));
        Assert.Equal(AgentOptions.DefaultMaxConnectionsPerVm, admission.OpenFor(vm));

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
        // A keyless pod floods its VM's connection slots with keyless requests (rate-limiting the VM) and idle
        // connections; the node's CSI pod still connects and is served, and keeps its connection through more flooding.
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
        Assert.True(SpinWait.SpinUntil(() => _f.Tracker.IsRateLimited(vm), Wait)); // the surviving keyless connections' requests

        var csi = new FakeClient(vm, AuthTestFixture.WithKey("handshake", key) + "\n");
        listener.Accept(csi, stop.Token);
        Assert.Equal("handshake", FakeClient.TypeOf(await csi.FirstLine.WaitAsync(Wait)));

        Flood(3 * AgentOptions.DefaultMaxConnectionsPerVm);
        Assert.True(SpinWait.SpinUntil(() => flood.Count(c => !c.Closed.IsCompleted) <= AgentOptions.DefaultMaxConnectionsPerVm - 1, Wait));
        Assert.False(csi.Closed.IsCompleted);
        Assert.InRange(admission.OpenFor(vm), 1, AgentOptions.DefaultMaxConnectionsPerVm); // keyless ones also close after 3 rateLimited replies

        await stop.CancelAsync();
        await listener.WhenAllServed().WaitAsync(Wait);
        Assert.Equal(0, admission.OpenTotal);
    }

    [Fact]
    public async Task AConnection_IsProtectedFromEviction_AsSoonAsItsKeyIsChecked_NotOnlyWhenTheRequestFinishes()
    {
        var vm = _f.AddVm("node-1", AuthTestFixture.Pool("cluster-a"));
        var key = _f.KeyFor(AuthTestFixture.Pool("cluster-a"));
        var (listener, admission) = _f.Listener(maxConnectionsPerVm: 2);
        using var stop = new CancellationTokenSource();
        var flood = new List<FakeClient>();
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

        // While the create is still running, a keyless flood on the same VM evicts only its own connections.
        for (var i = 0; i < 10; i++)
        {
            var client = new FakeClient(vm, "");
            flood.Add(client);
            listener.Accept(client, stop.Token);
        }

        release.SetResult();
        Assert.Equal("volume", FakeClient.TypeOf(await csi.FirstLine.WaitAsync(Wait)));
        Assert.False(csi.Closed.IsCompleted);
        await Task.WhenAll(flood.SkipLast(1).Select(c => c.Closed)).WaitAsync(Wait); // each evicted by the next
        Assert.False(flood[^1].Closed.IsCompleted);
        Assert.Equal(2, admission.OpenFor(vm));

        await stop.CancelAsync();
        await listener.WhenAllServed().WaitAsync(Wait);
    }

    [Fact]
    public async Task KeylessPodsFillingTheHostFromEightVms_CantLockOutAnotherVm()
    {
        var (listener, admission) = _f.Listener();
        using var stop = new CancellationTokenSource();
        var idle = new List<FakeClient>();
        for (var v = 0; v < ConnectionAdmission.MaxConcurrentConnections / AgentOptions.DefaultMaxConnectionsPerVm; v++)
        {
            var attacker = _f.AddVm($"node-{v}", AuthTestFixture.Pool("cluster-a"));
            for (var i = 0; i < AgentOptions.DefaultMaxConnectionsPerVm; i++)
            {
                var client = new FakeClient(attacker, "");
                idle.Add(client);
                listener.Accept(client, stop.Token);
            }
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
}

/// <summary>R3-005: the listener's table of connection tasks.</summary>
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
}

/// <summary>
/// An accepted connection for <see cref="HyperVSocketListener.Accept"/>: sends <c>input</c>, then (unless
/// <c>endAfterInput</c>) waits until the connection is cancelled; records what the agent writes.
/// </summary>
internal sealed class FakeClient(Guid? vmId, string input, bool endAfterInput = false) : IAcceptedClient
{
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string> _firstLine = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly byte[] _input = Encoding.UTF8.GetBytes(input);

    public Guid? RemoteVmId => vmId;

    /// <summary>Completes when the agent closes the connection.</summary>
    public Task Closed => _closed.Task;

    /// <summary>The first response line.</summary>
    public Task<string> FirstLine => _firstLine.Task;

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
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return read;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _out.Write(buffer.Span);
            var text = Encoding.UTF8.GetString(_out.ToArray());
            if (text.IndexOf('\n') is var end and >= 0)
            {
                client._firstLine.TrySetResult(text[..end]);
            }

            return ValueTask.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private bool EndAfterInput => endAfterInput;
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
