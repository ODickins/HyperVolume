extern alias driver;

using driver::HyperVolume.Csi.Agent;
using driver::HyperVolume.Csi.Configuration;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Protocol;
using HyperVolume.Transport;

namespace HyperVolume.Csi.Tests;

/// <summary>
/// Transports and a single connection, against the fake agent. Real vsock isn't available in CI, so the vsock transport
/// is tested for its endpoint and for failing cleanly; the libc connect path it uses is tested end to end over a Unix
/// socket. <b>Verify on a real host</b>: a handshake over AF_VSOCK to CID 2.
/// </summary>
public sealed class AgentTransportTests : IAsyncLifetime
{
    private const string Key = "transport-key";
    private static readonly Guid VmA = Guid.Parse("9fb76e3e-96b6-475b-b29f-fc92db5d87a1");

    private readonly TempFolder _folder = new();
    private FakeAgentServer _server = null!;
    private string _socket = null!;

    public Task InitializeAsync()
    {
        var model = new FakeAgentModel(TimeProvider.System);
        model.AddPool("team-a", Key);
        model.AddVm(VmA, "node-a", "team-a");
        _server = new FakeAgentServer(model, TimeProvider.System, _folder.Path);
        _socket = _server.Listen(VmA);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _folder.Dispose();
    }

    private static HandshakeRequest Handshake => new() { AuthKey = new AuthKey(Key) };

    [LinuxFact]
    public void Vsock_TargetsTheHostCid_AndTheAgentPort()
    {
        var transport = new VsockAgentTransport(CsiOptions.DefaultAgentPort);

        Assert.Equal(2u, transport.EndPoint.Cid);
        Assert.Equal(54810u, transport.EndPoint.Port);
        Assert.Equal("vsock:2:54810", transport.Description);
        Assert.Equal(new VsockEndPoint(2, 12345), new VsockAgentTransport(12345).EndPoint);
    }

    [LinuxFact]
    public async Task Vsock_WithoutAHost_FailsAsAResult()
    {
        // No vsock here (or no agent on the host): a failure result, never an exception.
        var result = await new VsockAgentTransport(CsiOptions.DefaultAgentPort).ConnectAsync(CancellationToken.None);

        switch (result.Value)
        {
            case AgentConnectFailed failed:
                Assert.Contains("vsock:2:54810", failed.Message, StringComparison.Ordinal);
                break;
            case AgentStreamOpened opened:
                await opened.Stream.DisposeAsync(); // a Hyper-V guest whose host runs the agent: nothing to check here
                break;
        }
    }

    [LinuxFact]
    public async Task LibcConnect_AndRawSocketStream_CarryTheProtocol()
    {
        var connected = Assert.IsType<SocketConnected>((await LinuxSocketConnector.ConnectUnixAsync(_socket, CancellationToken.None)).Value);
        using var connection = new AgentConnection(1, new RawSocketStream(connected.Socket), 0);

        var first = await connection.ExchangeAsync(Handshake, CancellationToken.None);
        var second = await connection.ExchangeAsync(new PingRequest(), CancellationToken.None);

        Assert.Equal(VmA, Assert.IsType<HandshakeResponse>(((AgentResponse)first.Value!).Value).CallerVmId);
        Assert.IsType<PongResponse>(((AgentResponse)second.Value!).Value);
    }

    [LinuxFact]
    public async Task LibcConnect_ToNothing_IsAnErrno()
    {
        var failed = Assert.IsType<SocketConnectFailed>((await LinuxSocketConnector.ConnectUnixAsync(_folder.File("nothing.sock"), CancellationToken.None)).Value);

        Assert.Equal("connect", failed.Operation);
        Assert.Equal(2, failed.Errno); // ENOENT
    }

    [LinuxFact]
    public async Task UnixTransport_ToNothing_FailsAsAResult()
    {
        var result = await new UnixSocketAgentTransport(_folder.File("nothing.sock")).ConnectAsync(CancellationToken.None);

        Assert.IsType<AgentConnectFailed>(result.Value);
    }

    [LinuxFact]
    public async Task Connection_SeesAnAgentClose_AsConnectionLost()
    {
        var opened = Assert.IsType<AgentStreamOpened>((await new UnixSocketAgentTransport(_socket).ConnectAsync(CancellationToken.None)).Value);
        using var connection = new AgentConnection(1, opened.Stream, 0);
        _server.Faults.DropNext(HandshakeRequest.TypeName);

        var reply = await connection.ExchangeAsync(Handshake, CancellationToken.None);

        Assert.IsType<ConnectionLost>(reply.Value);
    }

    [LinuxFact]
    public async Task Connection_Cancelled_Throws()
    {
        var opened = Assert.IsType<AgentStreamOpened>((await new UnixSocketAgentTransport(_socket).ConnectAsync(CancellationToken.None)).Value);
        using var connection = new AgentConnection(1, opened.Stream, 0);
        _server.Faults.NeverReplyNext(HandshakeRequest.TypeName);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.ExchangeAsync(Handshake, cancel.Token));
    }
}
