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

    /// <summary>Sends <c>first</c> (if any) at once, then one <c>line</c> every <c>every</c> for ever; records output.</summary>
    private sealed class TrickleStream(string? first, string line, TimeSpan every) : Stream
    {
        private readonly byte[] _line = Encoding.UTF8.GetBytes(line);
        private byte[]? _first = first is null ? null : Encoding.UTF8.GetBytes(first);

        public MemoryStream Output { get; } = new();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_first is { } first)
            {
                _first = null;
                first.CopyTo(buffer);
                return first.Length;
            }

            await Task.Delay(every, cancellationToken);
            _line.CopyTo(buffer);
            return _line.Length;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (Output)
            {
                Output.Write(buffer.Span);
            }

            return ValueTask.CompletedTask;
        }

        public int LinesWritten()
        {
            lock (Output)
            {
                return Encoding.UTF8.GetString(Output.ToArray()).Count(c => c == '\n');
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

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
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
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
        Assert.False(string.IsNullOrEmpty(response.GetProperty("hostFqdn").GetString()));
        Assert.Equal(CallerVmId, response.GetProperty("callerVmId").GetGuid());
        Assert.False(response.TryGetProperty("vhdRoot", out _));
        Assert.True(response.GetProperty("inventoryReady").GetBoolean());
        Assert.Equal("_default", response.GetProperty("pool").GetProperty("name").GetString());
        Assert.True(response.GetProperty("vhdRootAvailable").GetBoolean());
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
        Assert.False(_fixture.Tracker.IsRateLimited(CallerVmId));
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
    public async Task RateLimitedConnection_IsClosedAfterThreeRateLimitedReplies_ButPingAndTheRightKeyStillWorkBeforeThat()
    {
        var bad = AuthTestFixture.WithKey("capacity", "wrong") + "\n";
        var input = string.Concat(Enumerable.Repeat(bad, 6))     // 6 failures → rate-limited
            + bad + "{\"type\":\"ping\"}\n" + Handshake + "\n"  // 1st rate-limited, ping, the right key is accepted
            + bad + bad                                            // 2nd and 3rd rate-limited
            + Handshake + "\n";                                    // never answered: connection closed

        var responses = await Converse(input);

        Assert.Equal(11, responses.Count);
        Assert.All(responses.Take(6), r => Assert.Equal("invalidKey", r.GetProperty("reason").GetString()));
        Assert.Equal("rateLimited", responses[6].GetProperty("reason").GetString());
        Assert.Equal("pong", responses[7].GetProperty("type").GetString());
        Assert.Equal("handshake", responses[8].GetProperty("type").GetString());
        Assert.Equal("rateLimited", responses[9].GetProperty("reason").GetString());
        Assert.Equal("rateLimited", responses[10].GetProperty("reason").GetString());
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

    [Fact]
    public async Task IdleConnection_IsClosedAfterTimeout()
    {
        var session = CreateSession(limits: new ConnectionLimits(TimeSpan.FromMilliseconds(200), ProtocolInfo.MaxMessageBytes));

        var run = Converse(Handshake + "\n", session, hangAtEnd: true);

        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.Single(await run);
    }

    [Fact]
    public async Task BlankLines_DontResetTheIdleTimer()
    {
        // R2-001: a bare "\n" every so often used to keep a connection open for ever.
        var session = CreateSession(limits: new ConnectionLimits(TimeSpan.FromMilliseconds(300), ProtocolInfo.MaxMessageBytes)
        {
            UnauthenticatedLifetime = TimeSpan.FromMinutes(10),
        });
        var stream = new TrickleStream(first: null, "\n", TimeSpan.FromMilliseconds(50));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var run = session.RunAsync(stream, new CallerContext(CallerVmId), stop.Token);

        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5))));
        Assert.False(stop.IsCancellationRequested);
        Assert.Equal(0, stream.LinesWritten());
    }

    [Fact]
    public async Task KeylessPings_CantHoldAConnectionPastItsUnauthenticatedLifetime()
    {
        // R2-001: every ping reset the idle timer, so a keyless pod could hold a connection slot for ever.
        var session = CreateSession(limits: new ConnectionLimits(TimeSpan.FromMilliseconds(300), ProtocolInfo.MaxMessageBytes)
        {
            UnauthenticatedLifetime = TimeSpan.FromMilliseconds(800),
        });
        var stream = new TrickleStream(first: null, "{\"type\":\"ping\"}\n", TimeSpan.FromMilliseconds(50));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var run = session.RunAsync(stream, new CallerContext(CallerVmId), stop.Token);

        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5))));
        Assert.False(stop.IsCancellationRequested);
        Assert.InRange(stream.LinesWritten(), 1, 40); // pings were answered until the lifetime ended
    }

    [Fact]
    public async Task FailingRequests_DontExtendTheUnauthenticatedLifetime_Either()
    {
        var session = CreateSession(limits: new ConnectionLimits(TimeSpan.FromMilliseconds(300), ProtocolInfo.MaxMessageBytes, MaxRateLimitedResponses: 1000)
        {
            UnauthenticatedLifetime = TimeSpan.FromMilliseconds(800),
        });
        var stream = new TrickleStream(first: null, AuthTestFixture.WithKey("capacity", null) + "\n", TimeSpan.FromMilliseconds(50));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var run = session.RunAsync(stream, new CallerContext(CallerVmId), stop.Token);

        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5))));
        Assert.False(stop.IsCancellationRequested);
    }

    [Fact]
    public async Task AfterAnAuthorisedRequest_OnlyTheIdleTimeoutApplies()
    {
        var session = CreateSession(limits: new ConnectionLimits(TimeSpan.FromSeconds(1), ProtocolInfo.MaxMessageBytes)
        {
            UnauthenticatedLifetime = TimeSpan.FromMilliseconds(200),
        });
        var stream = new TrickleStream(Handshake + "\n", "{\"type\":\"ping\"}\n", TimeSpan.FromMilliseconds(50));
        using var stop = new CancellationTokenSource();

        var run = session.RunAsync(stream, new CallerContext(CallerVmId), stop.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(1000));

        Assert.False(run.IsCompleted);
        await stop.CancelAsync();
        await run;
        Assert.True(stream.LinesWritten() > 5);
    }

    [Fact]
    public async Task WindowsLineEndings_AreAccepted()
    {
        Assert.Single(await Converse(Handshake + "\r\n"));
    }
}
