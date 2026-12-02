using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace HyperVolume.Transport;

/// <summary>The connected socket.</summary>
public sealed record SocketConnected(Socket Socket);

/// <summary><c>socket()</c> or <c>connect()</c> failed with <paramref name="Errno"/>.</summary>
public sealed record SocketConnectFailed(string Operation, int Errno, string Message);

public union SocketConnectResult(SocketConnected, SocketConnectFailed);

/// <summary>
/// Connects a stream socket of any address family through libc, for families .NET can't address on Linux: .NET's
/// <c>SocketAddress</c> refuses AF_VSOCK there (<see cref="PlatformNotSupportedException"/>), so
/// <c>Socket.Connect(EndPoint)</c> can't be used. The connected descriptor is then wrapped in a <see cref="Socket"/>
/// (<see cref="Socket(SafeSocketHandle)"/>), which .NET doesn't consider connected for an unknown family: read and
/// write it through <see cref="RawSocketStream"/>, not <see cref="NetworkStream"/>.
/// </summary>
[SupportedOSPlatform("linux")]
public static partial class LinuxSocketConnector
{
    private const int SockStream = 1;
    private const int SockCloexec = 0x80000;
    private const int AfUnix = 1;

    /// <summary>
    /// Connects to <paramref name="endPoint"/> (CID and port). The kernel bounds a vsock connect (2 s by default), so it
    /// runs as a blocking call on the thread pool; on cancellation the descriptor is closed once that call returns.
    /// </summary>
    public static Task<SocketConnectResult> ConnectVsockAsync(VsockEndPoint endPoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        var address = new byte[VsockEndPoint.SocketAddressSize];
        endPoint.WriteTo(address);
        return ConnectAsync((int)HyperVSockets.AfVsock, address, cancellationToken);
    }

    /// <summary>The same path for a Unix socket (tests: everything but the address family is what vsock uses).</summary>
    public static Task<SocketConnectResult> ConnectUnixAsync(string path, CancellationToken cancellationToken)
    {
        // struct sockaddr_un: sa_family_t sun_family; char sun_path[108].
        var bytes = Encoding.UTF8.GetBytes(path);
        if (bytes.Length >= 108)
        {
            throw new ArgumentException("A Unix socket path must be shorter than 108 bytes.", nameof(path));
        }

        var address = new byte[2 + 108];
        BitConverter.TryWriteBytes(address.AsSpan(0, 2), (ushort)AfUnix);
        bytes.CopyTo(address, 2);
        return ConnectAsync(AfUnix, address, cancellationToken);
    }

    private static async Task<SocketConnectResult> ConnectAsync(int family, byte[] address, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fd = Socket(family, SockStream | SockCloexec, 0);
        if (fd < 0)
        {
            return Failed("socket", Marshal.GetLastPInvokeError());
        }

        var connect = Task.Run(() => Connect(fd, address, (uint)address.Length) == 0 ? 0 : Marshal.GetLastPInvokeError(), CancellationToken.None);
        int errno;
        try
        {
            errno = await connect.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _ = connect.ContinueWith(_ => Close(fd), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            throw;
        }

        if (errno != 0)
        {
            Close(fd);
            return Failed("connect", errno);
        }

        var handle = new SafeSocketHandle(fd, ownsHandle: true);
        try
        {
            return new SocketConnected(new Socket(handle));
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static SocketConnectFailed Failed(string operation, int errno) =>
        new(operation, errno, Marshal.GetPInvokeErrorMessage(errno));

    [LibraryImport("libc", EntryPoint = "socket", SetLastError = true)]
    private static partial int Socket(int domain, int type, int protocol);

    [LibraryImport("libc", EntryPoint = "connect", SetLastError = true)]
    private static partial int Connect(int fd, byte[] address, uint addressLength);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int fd);
}
