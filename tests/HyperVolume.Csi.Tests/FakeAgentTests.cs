using System.Net.Sockets;
using System.Text;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Protocol;
using HyperVolume.Transport;

namespace HyperVolume.Csi.Tests;

/// <summary>The fake agent itself, over raw NDJSON: caller VM by socket, keys, and the agent's connection rules.</summary>
public sealed class FakeAgentTests : IAsyncLifetime
{
    private const string Key = "fake-key-1";
    private static readonly Guid VmA = Guid.Parse("9fb76e3e-96b6-475b-b29f-fc92db5d87a1");
    private static readonly Guid VmB = Guid.Parse("2c0f6a3d-1e5b-4d8a-9c7f-3b6e1a2d4f58");

    private readonly TempFolder _folder = new();
    private readonly ManualTimeProvider _clock = ManualTimeProvider.AtDefaultStart();
    private FakeAgentModel _model = null!;
    private FakeAgentServer _server = null!;
    private string _socketA = null!;
    private string _socketB = null!;

    public Task InitializeAsync()
    {
        _model = new FakeAgentModel(_clock);
        _model.AddPool("team-a", Key);
        _model.AddVm(VmA, "node-a", "team-a");
        _model.AddVm(VmB, "node-b", "team-a");
        _server = new FakeAgentServer(_model, _clock, _folder.Path);
        _socketA = _server.Listen(VmA);
        _socketB = _server.Listen(VmB);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _folder.Dispose();
    }

    private static string Handshake => $$"""{"type":"handshake","authKey":"{{Key}}"}""";

    private async Task Step(TimeSpan by)
    {
        _clock.Advance(by);
        await Task.Delay(30);
    }

    [LinuxFact]
    public async Task CallerVm_IsChosenByTheSocket()
    {
        await using var a = await RawConnection.OpenAsync(_socketA);
        await using var b = await RawConnection.OpenAsync(_socketB);

        Assert.Equal(VmA, Assert.IsType<HandshakeResponse>(await a.SendAsync(Handshake)).CallerVmId);
        Assert.Equal(VmB, Assert.IsType<HandshakeResponse>(await b.SendAsync(Handshake)).CallerVmId);
    }

    [LinuxFact]
    public async Task Ping_NeedsNoKey_EverythingElseDoes()
    {
        await using var c = await RawConnection.OpenAsync(_socketA);

        Assert.IsType<PongResponse>(await c.SendAsync("""{"type":"ping"}"""));
        Assert.Equal(UnauthorizedReason.MissingKey, Assert.IsType<UnauthorizedResponse>(await c.SendAsync("""{"type":"capacity"}""")).Reason);
        Assert.Equal(UnauthorizedReason.InvalidKey, Assert.IsType<UnauthorizedResponse>(await c.SendAsync("""{"type":"capacity","authKey":"nope"}""")).Reason);
    }

    [LinuxFact]
    public async Task ThreeFailedRequests_CloseTheConnection_HoweverFarApart()
    {
        await using var c = await RawConnection.OpenAsync(_socketA);
        Assert.IsType<UnauthorizedResponse>(await c.SendAsync("""{"type":"capacity","authKey":"nope"}"""));
        Assert.IsType<HandshakeResponse>(await c.SendAsync(Handshake));
        await Step(TimeSpan.FromSeconds(20));
        Assert.IsType<UnauthorizedResponse>(await c.SendAsync("""{"type":"capacity","authKey":"nope"}"""));
        Assert.IsType<HandshakeResponse>(await c.SendAsync(Handshake));
        Assert.IsType<UnauthorizedResponse>(await c.SendAsync("""{"type":"capacity","authKey":"nope"}"""));

        Assert.Null(await c.ReadAsync());
        Assert.Equal(FakeCloseReason.TooManyFailures, _server.Connections.Single().Reason);
    }

    [LinuxFact]
    public async Task IdleConnection_ClosesAfter30s_FromTheLastRequest()
    {
        await using var c = await RawConnection.OpenAsync(_socketA);
        Assert.IsType<HandshakeResponse>(await c.SendAsync(Handshake));

        await Step(TimeSpan.FromSeconds(29));
        Assert.Equal(1, _server.OpenConnections(VmA));
        await Step(TimeSpan.FromSeconds(1));

        Assert.Null(await c.ReadAsync());
        Assert.Equal(FakeCloseReason.IdleTimeout, _server.Connections.Single().Reason);
    }

    [LinuxFact]
    public async Task NeverAuthorised_ClosesAfter30s_WhateverItSends()
    {
        await using var c = await RawConnection.OpenAsync(_socketA);
        for (var i = 0; i < 3; i++)
        {
            Assert.IsType<PongResponse>(await c.SendAsync("""{"type":"ping"}"""));
            await Step(TimeSpan.FromSeconds(10));
        }

        Assert.Null(await c.ReadAsync());
        Assert.Equal(FakeCloseReason.UnauthenticatedLifetime, _server.Connections.Single().Reason);
    }

    [LinuxFact]
    public async Task Authorisation_LapsesAfter60s_PingsDontRenewIt()
    {
        await using var c = await RawConnection.OpenAsync(_socketA);
        Assert.IsType<HandshakeResponse>(await c.SendAsync(Handshake));
        for (var i = 0; i < 2; i++)
        {
            await Step(TimeSpan.FromSeconds(20));
            Assert.IsType<PongResponse>(await c.SendAsync("""{"type":"ping"}"""));
        }

        await Step(TimeSpan.FromSeconds(20));
        Assert.Null(await c.ReadAsync());
        Assert.Equal(FakeCloseReason.AuthorisationLapsed, _server.Connections.Single().Reason);
    }

    [LinuxFact]
    public async Task UnauthorisedBudget_EvictsTheOldestPastItsGrace_ElseRefuses()
    {
        var silent = new List<RawConnection>();
        for (var i = 0; i < 4; i++)
        {
            silent.Add(await RawConnection.OpenAsync(_socketA));
        }

        await Eventually(() => _server.OpenConnections(VmA) == 4, "four connections");
        await using var refused = await RawConnection.OpenAsync(_socketA);
        Assert.Null(await refused.ReadAsync());

        await Step(TimeSpan.FromSeconds(2));
        await using var admitted = await RawConnection.OpenAsync(_socketA);
        Assert.IsType<HandshakeResponse>(await admitted.SendAsync(Handshake));

        Assert.Equal(FakeCloseReason.Refused, _server.Connections[4].Reason);
        // The eviction closes the victim's socket at once, but its record is updated when its session loop ends, on the
        // thread pool: on a busy runner that can trail the admitted connection's reply (seen in a stress run).
        await Eventually(() => _server.Connections[0].Reason != FakeCloseReason.Open, "the evicted session to end");
        Assert.Equal(FakeCloseReason.Evicted, _server.Connections[0].Reason);
        Assert.Equal(4, _server.MaxNeverAuthorisedAtOnce(VmA));
        foreach (var connection in silent)
        {
            await connection.DisposeAsync();
        }
    }

    [LinuxFact]
    public async Task Faults_FailDelayAndDrop_OneRequestEach()
    {
        await using var c = await RawConnection.OpenAsync(_socketA);
        _server.Faults.FailNextWith(CapacityRequest.TypeName, ErrorCode.NotReady);
        _server.Faults.DelayNextReply(HandshakeRequest.TypeName, TimeSpan.FromSeconds(5));
        _server.Faults.DropNext(CapacityRequest.TypeName);

        Assert.Equal(ErrorCode.NotReady, Assert.IsType<ErrorResponse>(await c.SendAsync($$"""{"type":"capacity","authKey":"{{Key}}"}""")).Code);
        var delayed = c.SendAsync(Handshake);
        await Eventually(() => _server.HeldReplies == 1, "the reply to be held");
        Assert.False(delayed.IsCompleted);
        await Step(TimeSpan.FromSeconds(5));
        Assert.IsType<HandshakeResponse>(await delayed);
        Assert.Null(await c.SendAsync($$"""{"type":"capacity","authKey":"{{Key}}"}"""));
        Assert.Equal(FakeCloseReason.Dropped, _server.Connections.Single().Reason);
        Assert.Equal(0, _server.Faults.Pending);
    }

    private static async Task Eventually(Func<bool> condition, string what)
    {
        var deadline = Environment.TickCount64 + 30_000; // generous for a busy CI runner: ends once the condition holds
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < deadline, $"Timed out waiting for {what}.");
            await Task.Delay(5);
        }
    }

    /// <summary>A bare NDJSON connection to the fake (no pool, no client).</summary>
    private sealed class RawConnection : IAsyncDisposable
    {
        private readonly NetworkStream _stream;
        private readonly NdjsonLineReader _reader;

        private RawConnection(NetworkStream stream)
        {
            _stream = stream;
            _reader = new NdjsonLineReader(stream, ProtocolInfo.MaxMessageBytes);
        }

        public static async Task<RawConnection> OpenAsync(string path)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path));
            return new RawConnection(new NetworkStream(socket, ownsSocket: true));
        }

        /// <summary>Sends one line and returns the reply, or null if the connection closed.</summary>
        public async Task<object?> SendAsync(string line)
        {
            try
            {
                await NdjsonLineWriter.WriteLineAsync(_stream, Encoding.UTF8.GetBytes(line), CancellationToken.None);
            }
            catch (IOException)
            {
                return null;
            }

            return await ReadAsync();
        }

        public async Task<object?> ReadAsync()
        {
            try
            {
                var read = await _reader.ReadLineAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                return read.Value is LineRead line && ProtocolCodec.DecodeResponse(line.Bytes.Span).Value is AgentResponse response ? response.Value : null;
            }
            catch (IOException)
            {
                return null;
            }
        }

        public ValueTask DisposeAsync() => _stream.DisposeAsync();
    }
}
