using System.Net;
using System.Net.Sockets;

namespace HyperVolume.Transport;

/// <summary>
/// A Linux vsock address (<c>struct sockaddr_vm</c>, 16 bytes, native byte order):
/// <c>sa_family_t svm_family; unsigned short svm_reserved1; unsigned int svm_port; unsigned int svm_cid;
/// unsigned char svm_flags; unsigned char svm_zero[3]</c>. A guest reaches its Hyper-V host at CID
/// <see cref="HyperVSockets.VsockHostCid"/> (2); port N is the host's service <see cref="HyperVServiceId.FromPort"/>.
/// Not usable with <see cref="Socket.ConnectAsync(EndPoint)"/>: on Linux .NET's <see cref="SocketAddress"/> refuses
/// AF_VSOCK (<see cref="PlatformNotSupportedException"/>), so <see cref="LinuxSocketConnector"/> connects with these
/// bytes through libc.
/// </summary>
public sealed class VsockEndPoint(uint cid, uint port) : EndPoint
{
    public const int SocketAddressSize = 16;
    private const int FamilyOffset = 0;
    private const int PortOffset = 4;
    private const int CidOffset = 8;

    public uint Cid { get; } = cid;

    public uint Port { get; } = port;

    public override AddressFamily AddressFamily => HyperVSockets.AfVsock;

    /// <summary>Writes the raw <c>sockaddr_vm</c> bytes. Platform-neutral, so it can be tested anywhere.</summary>
    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < SocketAddressSize)
        {
            throw new ArgumentException($"Destination must be at least {SocketAddressSize} bytes.", nameof(destination));
        }

        destination[..SocketAddressSize].Clear();
        BitConverter.TryWriteBytes(destination.Slice(FamilyOffset, 2), (ushort)HyperVSockets.AfVsock);
        BitConverter.TryWriteBytes(destination.Slice(PortOffset, 4), Port);
        BitConverter.TryWriteBytes(destination.Slice(CidOffset, 4), Cid);
    }

    /// <summary>Parses raw <c>sockaddr_vm</c> bytes.</summary>
    public static VsockEndPoint ReadFrom(ReadOnlySpan<byte> source)
    {
        if (source.Length < SocketAddressSize)
        {
            throw new ArgumentException($"sockaddr_vm must be at least {SocketAddressSize} bytes, got {source.Length}.", nameof(source));
        }

        var family = BitConverter.ToUInt16(source.Slice(FamilyOffset, 2));
        if (family != (ushort)HyperVSockets.AfVsock)
        {
            throw new ArgumentException($"Address family {family} is not AF_VSOCK ({(int)HyperVSockets.AfVsock}).", nameof(source));
        }

        return new VsockEndPoint(BitConverter.ToUInt32(source.Slice(CidOffset, 4)), BitConverter.ToUInt32(source.Slice(PortOffset, 4)));
    }

    public override bool Equals(object? obj) => obj is VsockEndPoint other && other.Cid == Cid && other.Port == Port;

    public override int GetHashCode() => HashCode.Combine(Cid, Port);

    public override string ToString() => $"vsock:{Cid}:{Port}";
}
