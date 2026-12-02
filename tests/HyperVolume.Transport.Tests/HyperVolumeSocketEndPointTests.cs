using System.Net.Sockets;

namespace HyperVolume.Transport.Tests;

public class HyperVolumeSocketEndPointTests
{
    private static readonly Guid VmId = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");
    private static readonly Guid ServiceId = Guid.Parse("0000d61a-facb-11e6-bd58-64006a7986d3");

    [Fact]
    public void WriteTo_ProducesSockaddrHvLayout()
    {
        var bytes = new byte[HyperVolumeSocketEndPoint.SocketAddressSize];

        new HyperVolumeSocketEndPoint(VmId, ServiceId).WriteTo(bytes);

        byte[] expected =
        [
            34, 0, // Family = AF_HYPERV, little-endian
            0, 0, // Reserved
            0x67, 0x45, 0x23, 0x01, 0xab, 0x89, 0xef, 0xcd, 0x01, 0x23, 0x45, 0x67, 0x89, 0xab, 0xcd, 0xef, // VmId (GUID memory layout)
            0x1a, 0xd6, 0x00, 0x00, 0xcb, 0xfa, 0xe6, 0x11, 0xbd, 0x58, 0x64, 0x00, 0x6a, 0x79, 0x86, 0xd3, // ServiceId
        ];
        Assert.Equal(expected, bytes);
    }

    [Fact]
    public void WriteThenRead_RoundTrips()
    {
        var bytes = new byte[HyperVolumeSocketEndPoint.SocketAddressSize];
        var original = new HyperVolumeSocketEndPoint(VmId, ServiceId);

        original.WriteTo(bytes);
        var back = HyperVolumeSocketEndPoint.ReadFrom(bytes);

        Assert.Equal(original, back);
        Assert.Equal(VmId, back.VmId);
        Assert.Equal(ServiceId, back.ServiceId);
    }

    [Fact]
    public void WildcardVmId_WritesZeroes()
    {
        var bytes = new byte[HyperVolumeSocketEndPoint.SocketAddressSize];

        new HyperVolumeSocketEndPoint(HyperVSockets.WildcardVmId, ServiceId).WriteTo(bytes);

        Assert.All(bytes.AsSpan(4, 16).ToArray(), b => Assert.Equal(0, b));
    }

    [Fact]
    public void ReadFrom_RejectsShortBuffer()
    {
        Assert.Throws<ArgumentException>(() => HyperVolumeSocketEndPoint.ReadFrom(new byte[35]));
    }

    [Fact]
    public void ReadFrom_RejectsOtherFamily()
    {
        var bytes = new byte[HyperVolumeSocketEndPoint.SocketAddressSize];
        bytes[0] = 40; // AF_VSOCK

        Assert.Throws<ArgumentException>(() => HyperVolumeSocketEndPoint.ReadFrom(bytes));
    }

    [Fact]
    public void WriteTo_RejectsShortBuffer()
    {
        Assert.Throws<ArgumentException>(() => new HyperVolumeSocketEndPoint(VmId, ServiceId).WriteTo(new byte[10]));
    }

    [Fact]
    public void SerializeThenCreate_RoundTrips_OnWindows()
    {
        // SocketAddress only accepts AF_HYPERV on Windows.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var original = new HyperVolumeSocketEndPoint(VmId, ServiceId);

        var address = original.Serialize();
        var back = (HyperVolumeSocketEndPoint)original.Create(address);

        Assert.Equal(HyperVSockets.AfHyperV, address.Family);
        Assert.Equal(HyperVolumeSocketEndPoint.SocketAddressSize, address.Size);
        Assert.Equal(original, back);
    }

    [Fact]
    public void AddressFamily_IsHyperV()
    {
        Assert.Equal((AddressFamily)34, new HyperVolumeSocketEndPoint(VmId, ServiceId).AddressFamily);
    }
}
