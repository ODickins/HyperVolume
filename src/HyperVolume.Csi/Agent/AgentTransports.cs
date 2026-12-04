using System.Net.Sockets;
using HyperVolume.Transport;

namespace HyperVolume.Csi.Agent;

/// <summary>A connected duplex stream to the agent; dispose it to close the connection.</summary>
public sealed record AgentStreamOpened(Stream Stream);

/// <summary>The connection couldn't be made (nothing listening, no vsock in this VM, refused).</summary>
public sealed record AgentConnectFailed(string Message);

public union AgentConnectResult(AgentStreamOpened, AgentConnectFailed);

/// <summary>Opens connections to the agent. One implementation per way of reaching it.</summary>
public interface IAgentTransport
{
    /// <summary>Where it connects, for logs (no secrets).</summary>
    string Description { get; }

    /// <summary>Opens one connection. Failures are results; only cancellation throws.</summary>
    Task<AgentConnectResult> ConnectAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The agent on this VM's Hyper-V host: AF_VSOCK to CID 2 (<see cref="HyperVSockets.VsockHostCid"/>) and the agent
/// port (<c>--agent-port</c>, 54810 by default). Connects through libc (<see cref="LinuxSocketConnector"/>) because .NET
/// can't address AF_VSOCK on Linux. <b>Verify on a real host</b>: connect, read and write over hv_sock, and what a
/// refused or evicted connection looks like from the guest.
/// </summary>
public sealed class VsockAgentTransport(uint port) : IAgentTransport
{
    public VsockEndPoint EndPoint { get; } = new(HyperVSockets.VsockHostCid, port);

    public string Description => EndPoint.ToString();

    public async Task<AgentConnectResult> ConnectAsync(CancellationToken cancellationToken) =>
        (await LinuxSocketConnector.ConnectVsockAsync(EndPoint, cancellationToken).ConfigureAwait(false)).Value switch
        {
            SocketConnected connected => new AgentStreamOpened(new RawSocketStream(connected.Socket)),
            SocketConnectFailed failed => new AgentConnectFailed($"{failed.Operation}() to {EndPoint} failed: {failed.Message} (errno {failed.Errno})"),
            _ => new AgentConnectFailed("unexpected connect result"),
        };
}

/// <summary>An agent (the fake agent in tests and the sanity harness) listening on a Unix socket.</summary>
public sealed class UnixSocketAgentTransport(string path) : IAgentTransport
{
    public string Path { get; } = path;

    public string Description => $"unix:{Path}";

    public async Task<AgentConnectResult> ConnectAsync(CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(Path), cancellationToken).ConfigureAwait(false);
            return new AgentStreamOpened(new NetworkStream(socket, ownsSocket: true));
        }
        catch (SocketException e)
        {
            socket.Dispose();
            return new AgentConnectFailed($"connect to {Description} failed: {e.SocketErrorCode}");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
