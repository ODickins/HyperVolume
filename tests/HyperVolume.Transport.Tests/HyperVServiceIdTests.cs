namespace HyperVolume.Transport.Tests;

public class HyperVServiceIdTests
{
    [Theory]
    [InlineData(54810u, "0000d61a-facb-11e6-bd58-64006a7986d3")]
    [InlineData(5000u, "00001388-facb-11e6-bd58-64006a7986d3")]
    [InlineData(0u, "00000000-facb-11e6-bd58-64006a7986d3")]
    [InlineData(uint.MaxValue, "ffffffff-facb-11e6-bd58-64006a7986d3")]
    public void FromPort_MapsToVsockTemplateGuid(uint port, string expected)
    {
        Assert.Equal(Guid.Parse(expected), HyperVServiceId.FromPort(port));
    }

    [Fact]
    public void DefaultPort_MapsToRegisteredAgentGuid()
    {
        Assert.Equal(
            Guid.Parse("0000d61a-facb-11e6-bd58-64006a7986d3"),
            HyperVServiceId.FromPort(HyperVSockets.DefaultPort));
    }

    [Theory]
    [InlineData(54810u)]
    [InlineData(5000u)]
    [InlineData(1u)]
    public void TryGetPort_RoundTrips(uint port)
    {
        Assert.True(HyperVServiceId.TryGetPort(HyperVServiceId.FromPort(port), out var back));
        Assert.Equal(port, back);
    }

    [Fact]
    public void TryGetPort_RejectsNonTemplateGuid()
    {
        Assert.False(HyperVServiceId.TryGetPort(Guid.Parse("0000d61a-0000-11e6-bd58-64006a7986d3"), out _));
    }
}
