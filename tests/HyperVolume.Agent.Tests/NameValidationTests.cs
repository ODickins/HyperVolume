using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Tests;

public class NameValidationTests
{
    [Theory]
    [InlineData("_default", "default")]
    [InlineData("__x", "x")]
    [InlineData("Prod-K3s", "prod-k3s")]
    [InlineData("  prod-k3s\t", "prod-k3s")]
    [InlineData("_prod-k3s", "prod-k3s")]
    [InlineData("a", "a")]
    [InlineData("0", "0")]
    [InlineData("k8s-cluster-01", "k8s-cluster-01")]
    [InlineData("com10", "com10")]
    [InlineData("console", "console")]
    public void PoolName_ValidInputs_Normalise(string input, string expected)
    {
        Assert.Equal(expected, Assert.IsType<ValidPoolName>(PoolNames.Normalise(input).Value).Name);
    }

    [Fact]
    public void PoolName_SixtyThreeCharacters_IsValid()
    {
        var name = new string('a', 63);

        Assert.Equal(name, Assert.IsType<ValidPoolName>(PoolNames.Normalise(name).Value).Name);
    }

    [Theory]
    [InlineData("-bad", "'-'")]
    [InlineData("bad-", "'-'")]
    [InlineData("_-bad", "'-'")]
    [InlineData("a_b", "'_'")]
    [InlineData("a b", "' '")]
    [InlineData("a.b", "'.'")]
    [InlineData("con", "reserved")]
    [InlineData("NUL", "reserved")]
    [InlineData("com3", "reserved")]
    [InlineData("lpt9", "reserved")]
    [InlineData("_aux", "reserved")]
    [InlineData("", "empty")]
    [InlineData("   ", "empty")]
    [InlineData("___", "empty")]
    [InlineData("café", "non-ASCII")]
    [InlineData("Kelvin", "non-ASCII")] // Kelvin sign lowercases to an ASCII 'k'
    [InlineData("a/b", "'/'")]
    [InlineData("..", "'.'")]
    public void PoolName_InvalidInputs_AreRejectedWithReason(string input, string reasonContains)
    {
        var invalid = Assert.IsType<InvalidPoolName>(PoolNames.Normalise(input).Value);

        Assert.Contains(reasonContains, invalid.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void PoolName_SixtyFourCharacters_IsInvalid()
    {
        Assert.Contains("64", Assert.IsType<InvalidPoolName>(PoolNames.Normalise(new string('a', 64)).Value).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void PoolName_Null_IsInvalid()
    {
        Assert.IsType<InvalidPoolName>(PoolNames.Normalise(null).Value);
    }

    [Theory]
    [InlineData("_default", true)]
    [InlineData("prod-k3s", true)]
    [InlineData("default", true)]
    [InlineData("Prod-K3s", false)]
    [InlineData("_prod", false)]
    [InlineData("_future", false)]
    [InlineData("con", false)]
    public void PoolFolderName_MustAlreadyBeNormalised(string folder, bool expected)
    {
        Assert.Equal(expected, PoolNames.IsPoolFolderName(folder));
    }

    [Theory]
    [InlineData("pvc-0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a")]
    [InlineData("data-1")]
    [InlineData("a.b")]
    [InlineData("a")]
    [InlineData("9")]
    [InlineData("v1.2.3")]
    [InlineData("console")]
    [InlineData("com10")]
    public void VolumeName_Valid(string name)
    {
        Assert.Equal(name, Assert.IsType<ValidVolumeName>(VolumeNames.Validate(name).Value).Name);
    }

    [Fact]
    public void VolumeName_128Characters_IsValid()
    {
        Assert.True(VolumeNames.IsValid(new string('a', 128)));
    }

    [Theory]
    [InlineData("PVC-x", "uppercase")]
    [InlineData("has space", "' '")]
    [InlineData("_x", "reserved")]
    [InlineData("a..b", "'..'")]
    [InlineData("-a", "start and end")]
    [InlineData("a-", "start and end")]
    [InlineData(".a", "start and end")]
    [InlineData("a.", "start and end")]
    [InlineData("con", "device")]
    [InlineData("con.x", "device")]
    [InlineData("nul", "device")]
    [InlineData("com3", "device")]
    [InlineData("lpt1.tar.gz", "device")]
    [InlineData("a_b", "'_'")]
    [InlineData("a/b", "'/'")]
    [InlineData("a\\b", "'\\'")]
    [InlineData("café", "'é'")]
    [InlineData("", "empty")]
    public void VolumeName_Invalid(string name, string reasonContains)
    {
        var invalid = Assert.IsType<InvalidVolumeName>(VolumeNames.Validate(name).Value);

        Assert.Contains(reasonContains, invalid.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void VolumeName_129Characters_IsInvalid()
    {
        Assert.Contains("129", Assert.IsType<InvalidVolumeName>(VolumeNames.Validate(new string('a', 129)).Value).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void VolumeName_Null_IsInvalid()
    {
        Assert.False(VolumeNames.IsValid(null));
    }
}
