using System.Text;
using System.Text.Json;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Sockets;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Tests;

public sealed class ConnectionSessionTests : IDisposable
{
    private static readonly Guid CallerVmId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    /// <summary>Reads scripted input, records output. Optionally never ends (to test idle timeout).</summary>
    private sealed class ScriptedDuplexStream(byte[] input, bool hangAtEnd) : Stream
    {
        private readonly MemoryStream _input = new(input);

        public MemoryStream Output { get; } = new();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _input.ReadAsync(buffer, cancellationToken);
            if (read == 0 && hangAtEnd)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return read;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            Output.WriteAsync(buffer, cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>
    /// A connection the test feeds line by line. <see cref="NextReadAsync"/> completes when the session is waiting for
    /// input (its deadline timer already set), so the test can then move a controlled clock deterministically.
    /// </summary>
    private sealed class ControlledStream : Stream
    {
        private readonly System.Threading.Channels.Channel<byte[]> _input = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        private readonly SemaphoreSlim _reading = new(0);
        private readonly SemaphoreSlim _writing = new(0);
        private readonly MemoryStream _output = new();

        /// <summary>Writes block until cancelled: a peer that never reads its replies (R5-001).</summary>
        public bool BlockWrites { get; set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public void Send(string text) => Assert.True(_input.Writer.TryWrite(Encoding.UTF8.GetBytes(text)));

        /// <summary>Waits until the session is blocked reading (a regression can't hang the run: 10 s at most).</summary>
        public async Task NextReadAsync() => Assert.True(await _reading.WaitAsync(TimeSpan.FromSeconds(10)), "the session never read again");

        /// <summary>Waits until the session is blocked writing (with <see cref="BlockWrites"/>).</summary>
        public async Task NextWriteAsync() => Assert.True(await _writing.WaitAsync(TimeSpan.FromSeconds(10)), "the session never wrote");

        public List<string> Lines()
        {
            lock (_output)
            {
                return [.. Encoding.UTF8.GetString(_output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)];
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _reading.Release();
            var chunk = await _input.Reader.ReadAsync(cancellationToken);
            chunk.CopyTo(buffer);
            return chunk.Length;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (BlockWrites)
            {
                _writing.Release();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            lock (_output)
            {
                _output.Write(buffer.Span);
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>Delivers scripted input, then throws <c>readFailure</c>; with <c>writeFailure</c>, every reply throws it.</summary>
    private sealed class FailingStream(byte[] input, Exception readFailure, Exception? writeFailure = null) : Stream
    {
        private readonly MemoryStream _input = new(input);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _input.ReadAsync(buffer, cancellationToken);
            return read > 0 ? read : throw readFailure;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            writeFailure is null ? ValueTask.CompletedTask : throw writeFailure;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>What NetworkStream throws when a VM's save, migration or checkpoint cuts its vsock connection.</summary>
    private static IOException Aborted() => new(
        "Unable to read data from the transport connection: An established connection was aborted by the software in your host machine.",
        new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionAborted));

    private readonly AuthTestFixture _fixture = new();
    private readonly string _key;

    public ConnectionSessionTests()
    {
        _fixture.AddVm(CallerVmId, "k8s-node-1", new PoolAssigned(AuthTestFixture.DefaultPool, PoolSource.Default));
        _key = _fixture.KeyFor(AuthTestFixture.DefaultPool);
    }

    public void Dispose() => _fixture.Dispose();

    private string Handshake => AuthTestFixture.WithKey("handshake", _key);

    private ConnectionSession CreateSession(bool rootAvailable = true, ConnectionLimits? limits = null)
    {
        _fixture.RootState.Available = rootAvailable;
        return _fixture.Session(limits);
    }

    private async Task<List<JsonElement>> Converse(string input, ConnectionSession? session = null, bool hangAtEnd = false)
    {
        var stream = new ScriptedDuplexStream(Encoding.UTF8.GetBytes(input), hangAtEnd);

        await (session ?? CreateSession()).RunAsync(stream, new CallerContext(CallerVmId), CancellationToken.None);

        var text = Encoding.UTF8.GetString(stream.Output.ToArray());
        Assert.EndsWith("\n", text, StringComparison.Ordinal);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            WireDisclosure.AssertClean(Encoding.UTF8.GetBytes(line), _fixture.Root);
        }

        return lines
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToList();
    }

    [Fact]
    public async Task Handshake_ReturnsHostAndCallerDetails()
    {
        var response = Assert.Single(await Converse(Handshake + "\n"));

        Assert.Equal("handshake", response.GetProperty("type").GetString());
        Assert.Equal(ProtocolInfo.Version, response.GetProperty("protocolVersion").GetInt32());
        Assert.Equal(AgentInfo.Version, response.GetProperty("agentVersion").GetString());
        Assert.Equal(Environment.MachineName, response.GetProperty("hostName").GetString());
        Assert.False(response.TryGetProperty("hostFqdn", out _));
        Assert.Equal(CallerVmId, response.GetProperty("callerVmId").GetGuid());
        Assert.False(response.TryGetProperty("vhdRoot", out _));
        Assert.True(response.GetProperty("inventoryReady").GetBoolean());
        Assert.Equal("_default", response.GetProperty("pool").GetProperty("name").GetString());
        Assert.False(response.TryGetProperty("vhdRootAvailable", out _));
        Assert.False(response.GetProperty("pool").TryGetProperty("path", out _));
        Assert.Equal(0, response.GetProperty("attachedDisks").GetArrayLength());
    }

    [Fact]
    public async Task RootUnavailable_IsVhdRootUnavailable_NotUnauthorized_WithOrWithoutAKey()
    {
        var responses = await Converse(Handshake + "\n" + AuthTestFixture.WithKey("handshake", null) + "\n" + AuthTestFixture.WithKey("capacity", "wrong") + "\n",
            CreateSession(rootAvailable: false));

        Assert.Equal(3, responses.Count);
        Assert.All(responses, r =>
        {
            Assert.Equal("error", r.GetProperty("type").GetString());
            Assert.Equal("vhdRootUnavailable", r.GetProperty("code").GetString());
        });
    }

    [Fact]
    public async Task Ping_NeedsNoKey_AndReturnsOnlyVersionsAndAuthRequired()
    {
        var response = Assert.Single(await Converse("{\"type\":\"ping\"}\n"));

        Assert.Equal("pong", response.GetProperty("type").GetString());
        Assert.Equal(
            ["type", "protocolVersion", "agentVersion", "authRequired"],
            response.EnumerateObject().Select(p => p.Name));
        Assert.Equal(ProtocolInfo.Version, response.GetProperty("protocolVersion").GetInt32());
        Assert.Equal(AgentInfo.Version, response.GetProperty("agentVersion").GetString());
        Assert.True(response.GetProperty("authRequired").GetBoolean());
    }

    [Fact]
    public async Task Handshake_WithoutKey_IsUnauthorized_AndRevealsNothing()
    {
        var response = Assert.Single(await Converse(AuthTestFixture.WithKey("handshake", null) + "\n"));

        Assert.Equal("unauthorized", response.GetProperty("type").GetString());
        Assert.Equal("missingKey", response.GetProperty("reason").GetString());
        Assert.Contains("hypervolume-auth", response.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("_default", response.GetRawText(), StringComparison.Ordinal);
        Assert.False(response.TryGetProperty("callerVmId", out _));
    }

    [Fact]
    public async Task Connection_IsClosedAfterThreeFailedRequests_ButPingAndTheRightKeyStillWorkBeforeThat()
    {
        // Every failing request gets its real reason (no rateLimited); the connection, not the VM, pays for failures.
        var bad = AuthTestFixture.WithKey("capacity", "wrong") + "\n";
        var input = bad + AuthTestFixture.WithKey("capacity", null) + "\n"  // 1st and 2nd failures
            + "{\"type\":\"ping\"}\n" + Handshake + "\n"               // ping, the right key is accepted
            + bad                                                           // 3rd failure: closed
            + Handshake + "\n";                                            // never answered

        var responses = await Converse(input);

        Assert.Equal(5, responses.Count);
        Assert.Equal("invalidKey", responses[0].GetProperty("reason").GetString());
        Assert.Equal("missingKey", responses[1].GetProperty("reason").GetString());
        Assert.Equal("pong", responses[2].GetProperty("type").GetString());
        Assert.Equal("handshake", responses[3].GetProperty("type").GetString());
        Assert.Equal("invalidKey", responses[4].GetProperty("reason").GetString());
        Assert.All(responses, r => Assert.False(r.TryGetProperty("cause", out _)));
    }

    [Fact]
    public async Task UnavailableReplies_CloseANeverAuthorisedConnection_ButNotAnAuthorisedOne()
    {
        // R4-004: poolKeyUnavailable / vhdRootUnavailable replies counted towards nothing, so one connection could loop for ever.
        var capacity = AuthTestFixture.WithKey("capacity", "anything") + "\n";
        var keyless = await Converse(string.Concat(Enumerable.Repeat(capacity, 5)), CreateSession(rootAvailable: false));
        Assert.Equal(3, keyless.Count);
        Assert.All(keyless, r => Assert.Equal("vhdRootUnavailable", r.GetProperty("code").GetString()));

        using var stop = new CancellationTokenSource();
        var authorised = new ControlledStream();
        var run = CreateSession().RunAsync(authorised, new CallerContext(CallerVmId), stop.Token);
        await authorised.NextReadAsync();
        authorised.Send(Handshake + "\n");
        await authorised.NextReadAsync();
        _fixture.RootState.Available = false;
        for (var i = 0; i < 5; i++)
        {
            authorised.Send(capacity);
            await authorised.NextReadAsync();
        }

        Assert.False(run.IsCompleted);
        Assert.Equal(6, authorised.Lines().Count);
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CallerVmId_ComesFromSocketNotFromMessage()
    {
        var response = Assert.Single(await Converse(
            AuthTestFixture.WithKey("handshake", _key, ",\"callerVmId\":\"99999999-9999-9999-9999-999999999999\",\"vmId\":\"99999999-9999-9999-9999-999999999999\"") + "\n"));

        Assert.Equal(CallerVmId, response.GetProperty("callerVmId").GetGuid());
    }

    [Fact]
    public async Task UnknownType_GetsErrorAndConnectionStaysOpen()
    {
        var responses = await Converse("{\"type\":\"deleteEverything\"}\nnot json\n\n" + Handshake + "\n");

        Assert.Equal(3, responses.Count);
        Assert.Equal("unknownType", responses[0].GetProperty("code").GetString());
        Assert.Equal(ProtocolInfo.Version, responses[0].GetProperty("protocolVersion").GetInt32());
        Assert.Equal("invalidJson", responses[1].GetProperty("code").GetString());
        Assert.Equal("handshake", responses[2].GetProperty("type").GetString());
    }

    [Fact]
    public async Task ConnectionIsClosed_AfterTenMalformedMessages()
    {
        var input = string.Concat(Enumerable.Repeat("not json\n{\"type\":\"nope\"}\n", 5)) + Handshake + "\n";

        var responses = await Converse(input);

        Assert.Equal(10, responses.Count);
        Assert.All(responses, r => Assert.Equal("error", r.GetProperty("type").GetString()));
    }

    [Fact]
    public async Task OversizedMessage_GetsErrorThenClose()
    {
        var session = CreateSession(limits: new ConnectionLimits(TimeSpan.FromSeconds(30), MaxMessageBytes: 64));

        var responses = await Converse(new string('x', 200) + "\n" + Handshake + "\n", session);

        var only = Assert.Single(responses);
        Assert.Equal("messageTooLarge", only.GetProperty("code").GetString());
    }

    /// <summary>A session on a clock whose timers only fire when the test advances it.</summary>
    private (ManualTimeProvider Clock, ControlledStream Stream, Task Run) StartControlled(TimeSpan idle, TimeSpan lifetime, int maxFailed = 3)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch) { ControlsTimers = true };
        var limits = new ConnectionLimits(idle, ProtocolInfo.MaxMessageBytes, MaxFailedRequests: maxFailed) { UnauthenticatedLifetime = lifetime };
        var stream = new ControlledStream();
        var run = _fixture.Session(limits, clock).RunAsync(stream, new CallerContext(CallerVmId), CancellationToken.None);
        return (clock, stream, run);
    }

    /// <summary>Sends <paramref name="line"/>, waits until the session is reading again, then moves the clock.</summary>
    private static async Task SendThenAdvance(ControlledStream stream, ManualTimeProvider clock, string line, TimeSpan by)
    {
        stream.Send(line);
        await stream.NextReadAsync();
        clock.Advance(by);
    }

    private bool ClosedBecause(string reason) =>
        _fixture.SessionLog.Entries.Any(e => e.Message.Contains(reason, StringComparison.Ordinal));

    [Fact]
    public async Task IdleConnection_IsClosedAfterTimeout()
    {
        var (clock, stream, run) = StartControlled(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10));
        await stream.NextReadAsync();
        await SendThenAdvance(stream, clock, Handshake + "\n", TimeSpan.FromSeconds(29));
        Assert.False(run.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(1));

        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("handshake", JsonDocument.Parse(Assert.Single(stream.Lines())).RootElement.GetProperty("type").GetString());
        Assert.True(ClosedBecause("idle for"));
    }

    [Fact]
    public async Task BlankLines_DontResetTheIdleTimer()
    {
        // R2-001: a bare "\n" every so often used to keep a connection open for ever.
        var (clock, stream, run) = StartControlled(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10));
        await stream.NextReadAsync();
        for (var i = 0; i < 2; i++)
        {
            await SendThenAdvance(stream, clock, "\n", TimeSpan.FromSeconds(10));
        }

        Assert.False(run.IsCompleted);
        await SendThenAdvance(stream, clock, "\n", TimeSpan.FromSeconds(10)); // 30 s since it opened, blank lines throughout

        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(stream.Lines());
        Assert.True(ClosedBecause("idle for"));
    }

    [Fact]
    public async Task KeylessPings_CantHoldAConnectionPastItsUnauthenticatedLifetime()
    {
        // R2-001: every ping reset the idle timer, so a keyless pod could hold a connection slot for ever.
        var (clock, stream, run) = StartControlled(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));
        await stream.NextReadAsync();
        for (var i = 0; i < 5; i++)
        {
            await SendThenAdvance(stream, clock, "{\"type\":\"ping\"}\n", TimeSpan.FromSeconds(10));
        }

        Assert.False(run.IsCompleted);
        await SendThenAdvance(stream, clock, "{\"type\":\"ping\"}\n", TimeSpan.FromSeconds(10)); // 60 s: never idle, but never authorised

        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(6, stream.Lines().Count); // every ping was answered until the lifetime ended
        Assert.True(ClosedBecause("sent no authorised request within"));
        Assert.False(ClosedBecause("idle for"));
    }

    [Fact]
    public async Task FailingRequests_DontExtendTheUnauthenticatedLifetime_Either()
    {
        var (clock, stream, run) = StartControlled(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), maxFailed: 1000);
        await stream.NextReadAsync();
        for (var i = 0; i < 6; i++)
        {
            await SendThenAdvance(stream, clock, AuthTestFixture.WithKey("capacity", null) + "\n", TimeSpan.FromSeconds(10));
        }

        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(6, stream.Lines().Count);
        Assert.True(ClosedBecause("sent no authorised request within"));
    }

    [Fact]
    public async Task AuthorisedRequests_KeepAConnectionOpen_PastTheUnauthenticatedLifetime()
    {
        var (clock, stream, run) = StartControlled(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10));
        await stream.NextReadAsync();
        for (var i = 0; i < 10; i++)
        {
            await SendThenAdvance(stream, clock, (i % 2 == 0 ? Handshake : "{\"type\":\"ping\"}") + "\n", TimeSpan.FromSeconds(20)); // authorised every 40 s
        }

        Assert.False(run.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(10)); // 30 s since the last request

        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(10, stream.Lines().Count);
        Assert.True(ClosedBecause("idle for"));
    }

    [Fact]
    public async Task AnAuthorisedConnection_KeptAliveOnlyByPings_IsClosedWhenItsAuthorisationLapses()
    {
        // R4-003: one authorised request, then a ping every 25 s, kept a connection (and its protection) for ever.
        var (clock, stream, run) = StartControlled(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10));
        await stream.NextReadAsync();
        await SendThenAdvance(stream, clock, Handshake + "\n", TimeSpan.FromSeconds(20));
        await SendThenAdvance(stream, clock, "{\"type\":\"ping\"}\n", TimeSpan.FromSeconds(20));
        await SendThenAdvance(stream, clock, "{\"type\":\"ping\"}\n", TimeSpan.FromSeconds(19));
        Assert.False(run.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(1)); // AuthorisationLapse (60 s) since the handshake

        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(3, stream.Lines().Count);
        Assert.True(ClosedBecause("sent no authorised request within"));
    }

    [Fact]
    public async Task AnUnauthorisedReply_IsNotInFlightWhileItIsWritten_ButAnAuthorisedOneIs()
    {
        // R5-001: a request counted as in flight until its reply was written, and a peer that never reads decides how
        // long that takes: pings it never read kept a keyless connection unevictable.
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch) { ControlsTimers = true };
        var admission = new ConnectionAdmission(new AgentOptions(), ConnectionLimits.Default, clock, new ListLogger<ConnectionAdmission>());
        using var stop = new CancellationTokenSource();
        var runs = new List<Task>();
        async Task<AdmittedConnection> BlockedOn(string line)
        {
            var connection = Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(CallerVmId).Value).Connection;
            var stream = new ControlledStream { BlockWrites = true };
            runs.Add(_fixture.Session(timeProvider: clock).RunAsync(stream, new CallerContext(CallerVmId), connection, stop.Token));
            await stream.NextReadAsync();
            stream.Send(line + "\n");
            await stream.NextWriteAsync();
            return connection;
        }

        Assert.Equal(0, (await BlockedOn("{\"type\":\"ping\"}")).InFlight);
        Assert.Equal(0, (await BlockedOn(AuthTestFixture.WithKey("capacity", "wrong"))).InFlight);
        Assert.Equal(0, (await BlockedOn("not json")).InFlight);
        Assert.Equal(1, (await BlockedOn(Handshake)).InFlight);
        await stop.CancelAsync();
        await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AReplyThePeerDoesntRead_IsBoundedByTheRemainingLifetime_OrTheSendTimeout_ThenTheConnectionCloses()
    {
        // R5-001: every send got a fresh 30 s, whatever was left of a never-authorised connection's lifetime.
        var (clock, stream, run) = StartControlled(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10));
        stream.BlockWrites = true;
        await stream.NextReadAsync();
        clock.Advance(TimeSpan.FromSeconds(4));
        stream.Send("{\"type\":\"ping\"}\n");
        await stream.NextWriteAsync();
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.False(run.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(1)); // 10 s since it opened
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(ClosedBecause("didn't take its reply"));

        // An authorised reply gets the send timeout (30 s) in full.
        var (clock2, stream2, run2) = StartControlled(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10));
        stream2.BlockWrites = true;
        await stream2.NextReadAsync();
        stream2.Send(Handshake + "\n");
        await stream2.NextWriteAsync();
        clock2.Advance(TimeSpan.FromSeconds(29));
        Assert.False(run2.IsCompleted);
        clock2.Advance(TimeSpan.FromSeconds(1));
        await run2.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.DoesNotContain(_fixture.SessionLog.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning);
    }

    [Fact]
    public async Task AdmissionAndSession_MeasureTheLapseFromTheSameMoment_AfterASlowAuthorisedRequest()
    {
        // R5-005: a 50 s create left admission counting the connection as lapsed 10 s after the reply, while the session
        // kept it open as authorised for 60 s.
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch) { ControlsTimers = true };
        var admission = new ConnectionAdmission(new AgentOptions { MaxConnectionsPerVm = 1 }, ConnectionLimits.Default, clock, new ListLogger<ConnectionAdmission>());
        var connection = Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(CallerVmId).Value).Connection;
        var inHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.HyperV.DuringNextCreate = async () =>
        {
            inHandler.SetResult();
            await release.Task;
        };
        using var stop = new CancellationTokenSource();
        var stream = new ControlledStream();
        var run = _fixture.Session(timeProvider: clock).RunAsync(stream, new CallerContext(CallerVmId), connection, stop.Token);
        await stream.NextReadAsync();
        stream.Send(AuthTestFixture.WithKey("createVolume", _key, ",\"name\":\"pvc-a\",\"sizeBytes\":1073741824") + "\n");
        await inHandler.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(50));
        release.SetResult();
        await stream.NextReadAsync();                             // replied, waiting for the next request

        clock.Advance(TimeSpan.FromSeconds(20));                  // 70 s after the key check, 20 s after the reply
        Assert.IsType<ConnectionRefused>(admission.TryAdmit(CallerVmId).Value); // still authorised in admission too
        Assert.False(connection.IsEvicted);
        Assert.False(run.IsCompleted);
        Assert.Equal("volume", JsonDocument.Parse(Assert.Single(stream.Lines())).RootElement.GetProperty("type").GetString());
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(System.Net.Sockets.SocketError.ConnectionAborted)]
    [InlineData(System.Net.Sockets.SocketError.ConnectionReset)]
    public async Task AConnectionTheVmCutsBetweenRequests_IsInformation_NotAWarning(System.Net.Sockets.SocketError error)
    {
        // Test cluster, 2026-12-15: every save, live migration and checkpoint of a VM logged a Warning here.
        var cut = new IOException("Unable to read data from the transport connection.", new System.Net.Sockets.SocketException((int)error));

        await CreateSession().RunAsync(new FailingStream(Encoding.UTF8.GetBytes(Handshake + "\n"), cut), new CallerContext(CallerVmId), CancellationToken.None);

        Assert.DoesNotContain(_fixture.SessionLog.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning);
        var info = Assert.Single(_fixture.SessionLog.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Information);
        Assert.Equal(
            $"VM {CallerVmId}'s connection was closed (the VM was saved, migrated, paused or restarted, or its driver reconnected)",
            info.Message);
    }

    [Fact]
    public async Task ClosedConnections_AreThrottledPerVm()
    {
        var session = CreateSession();
        for (var i = 0; i < 3; i++)
        {
            await session.RunAsync(new FailingStream([], Aborted()), new CallerContext(CallerVmId), CancellationToken.None);
        }

        Assert.Single(_fixture.SessionLog.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Information);
        Assert.Equal(3, _fixture.SessionLog.Entries.Count(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Debug && e.Exception is IOException));
    }

    [Fact]
    public async Task AConnectionCutWhileReplying_IsStillAWarning()
    {
        await CreateSession().RunAsync(
            new FailingStream(Encoding.UTF8.GetBytes(Handshake + "\n"), new EndOfStreamException(), writeFailure: Aborted()),
            new CallerContext(CallerVmId),
            CancellationToken.None);

        var warning = Assert.Single(_fixture.SessionLog.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
        Assert.Contains($"Connection from VM {CallerVmId} failed: IOException: Unable to read data", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_fixture.SessionLog.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Information);
    }

    [Fact]
    public async Task OtherFailuresBetweenRequests_AreStillAWarning()
    {
        await CreateSession().RunAsync(
            new FailingStream([], new IOException("The semaphore timeout period has expired.")),
            new CallerContext(CallerVmId),
            CancellationToken.None);

        Assert.Contains("failed: IOException: The semaphore timeout period has expired.",
            Assert.Single(_fixture.SessionLog.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(typeof(EndOfStreamException), true)]
    [InlineData(typeof(ObjectDisposedException), false)]
    [InlineData(typeof(IOException), false)]
    public void ClosedByPeer_CoversAbortsResetsAndAnAbruptEnd(Type type, bool closed)
    {
        var ex = type == typeof(ObjectDisposedException) ? new ObjectDisposedException("socket") : (Exception)Activator.CreateInstance(type)!;
        Assert.Equal(closed, ConnectionSession.IsClosedByPeer(ex));
        Assert.True(ConnectionSession.IsClosedByPeer(Aborted()));
        Assert.True(ConnectionSession.IsClosedByPeer(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset)));
        Assert.False(ConnectionSession.IsClosedByPeer(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.TimedOut)));
    }

    [Fact]
    public async Task WindowsLineEndings_AreAccepted()
    {
        Assert.Single(await Converse(Handshake + "\r\n"));
    }
}
