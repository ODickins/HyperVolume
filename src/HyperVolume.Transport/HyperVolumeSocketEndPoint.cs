using System.Net;
using System.Net.Sockets;

namespace HyperVolume.Transport;

/// <summary>
/// A Hyper-V socket address (Windows <c>SOCKADDR_HV</c>, 36 bytes):
/// <c>ADDRESS_FAMILY Family; USHORT Reserved; GUID VmId; GUID ServiceId</c>.
/// </summary>
public sealed class HyperVolumeSocketEndPoint(Guid vmId, Guid serviceId) : EndPoint
{
    public const int SocketAddressSize = 36;
    private const int FamilyOffset = 0;
    private const int VmIdOffset = 4;
    private const int ServiceIdOffset = 20;
    private const int GuidSize = 16;

    /// <summary>The partition (VM) ID. <see cref="Guid.Empty"/> is the wildcard when binding.</summary>
    public Guid VmId { get; } = vmId;

    public Guid ServiceId { get; } = serviceId;

    public override AddressFamily AddressFamily => HyperVSockets.AfHyperV;

    /// <summary>Writes the raw <c>SOCKADDR_HV</c> bytes. Platform-neutral, so it can be tested anywhere.</summary>
    public void WriteTo(Span<byte> destination)
    {
        if (destination.Length < SocketAddressSize)
        {
            throw new ArgumentException($"Destination must be at least {SocketAddressSize} bytes.", nameof(destination));
        }

        destination[..SocketAddressSize].Clear();
        BitConverter.TryWriteBytes(destination.Slice(FamilyOffset, 2), (ushort)HyperVSockets.AfHyperV);
        VmId.TryWriteBytes(destination.Slice(VmIdOffset, GuidSize));
        ServiceId.TryWriteBytes(destination.Slice(ServiceIdOffset, GuidSize));
    }

    /// <summary>Parses raw <c>SOCKADDR_HV</c> bytes.</summary>
    public static HyperVolumeSocketEndPoint ReadFrom(ReadOnlySpan<byte> source)
    {
        if (source.Length < SocketAddressSize)
        {
            throw new ArgumentException($"SOCKADDR_HV must be at least {SocketAddressSize} bytes, got {source.Length}.", nameof(source));
        }

        var family = BitConverter.ToUInt16(source.Slice(FamilyOffset, 2));
        if (family != (ushort)HyperVSockets.AfHyperV)
        {
            throw new ArgumentException($"Address family {family} is not AF_HYPERV ({(int)HyperVSockets.AfHyperV}).", nameof(source));
        }

        return new HyperVolumeSocketEndPoint(
            new Guid(source.Slice(VmIdOffset, GuidSize)),
            new Guid(source.Slice(ServiceIdOffset, GuidSize)));
    }

    public override SocketAddress Serialize()
    {
        var address = new SocketAddress(AddressFamily, SocketAddressSize);
        WriteTo(address.Buffer.Span);
        return address;
    }

    public override EndPoint Create(SocketAddress socketAddress)
    {
        ArgumentNullException.ThrowIfNull(socketAddress);
        return ReadFrom(socketAddress.Buffer.Span[..socketAddress.Size]);
    }

    public override bool Equals(object? obj) =>
        obj is HyperVolumeSocketEndPoint other && other.VmId == VmId && other.ServiceId == ServiceId;

    public override int GetHashCode() => HashCode.Combine(VmId, ServiceId);

    public override string ToString() => $"hv:{VmId}/{ServiceId}";
}
