namespace HyperVolume.Transport.Tests;

public class VsockEndPointTests
{
    [Fact]
    public void WriteTo_ProducesSockaddrVmLayout()
    {
        var bytes = new byte[VsockEndPoint.SocketAddressSize];

        new VsockEndPoint(HyperVSockets.VsockHostCid, 54810).WriteTo(bytes);

        // Native byte order; every supported guest (x64, arm64) is little-endian.
        byte[] expected =
        [
            40, 0, // svm_family = AF_VSOCK
            0, 0, // svm_reserved1
            0x1a, 0xd6, 0x00, 0x00, // svm_port = 54810
            2, 0, 0, 0, // svm_cid = 2 (host)
            0, 0, 0, 0, // svm_flags, svm_zero
        ];
        Assert.Equal(expected, bytes);
    }

    [Fact]
    public void WriteThenRead_RoundTrips()
    {
        var bytes = new byte[VsockEndPoint.SocketAddressSize];
        var original = new VsockEndPoint(2, 54810);

        original.WriteTo(bytes);
        var back = VsockEndPoint.ReadFrom(bytes);

        Assert.Equal(original, back);
        Assert.Equal(2u, back.Cid);
        Assert.Equal(54810u, back.Port);
    }

    [Fact]
    public void ReadFrom_RejectsAnotherFamily()
    {
        var bytes = new byte[VsockEndPoint.SocketAddressSize];
        bytes[0] = 34;

        Assert.Throws<ArgumentException>(() => VsockEndPoint.ReadFrom(bytes));
    }

    [Fact]
    public void ReadFrom_RejectsShortBuffer()
    {
        Assert.Throws<ArgumentException>(() => VsockEndPoint.ReadFrom(new byte[8]));
    }

    [Fact]
    public void ToString_NamesCidAndPort()
    {
        Assert.Equal("vsock:2:54810", new VsockEndPoint(2, 54810).ToString());
    }
}
