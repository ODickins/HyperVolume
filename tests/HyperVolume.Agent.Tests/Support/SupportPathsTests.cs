using HyperVolume.Agent.Support;

namespace HyperVolume.Agent.Tests.Support;

/// <summary>Snapshot and pack naming (amendment 21): what <c>clean</c> may ever delete.</summary>
public sealed class SupportPathsTests
{
    private static readonly DateTimeOffset Time = new(2026, 12, 4, 10, 41, 2, 345, TimeSpan.Zero);

    [Fact]
    public void Names_AreHostUnderscoreUtcToTheMillisecond_WithASequenceFromTwo()
    {
        Assert.Equal("HV01_20261204T104102345Z", SupportPaths.NameFor("HV01", Time));
        Assert.Equal("HV01_20261204T104102345Z-2", SupportPaths.NameFor("HV01", Time, 2));
        Assert.Equal(".HV01_20261204T104102345Z.partial", SupportPaths.PartialNameFor("HV01_20261204T104102345Z"));
        Assert.Equal("hypervolume-support_20261204T104102345Z.zip", SupportPaths.PackNameFor(Time));
    }

    [Fact]
    public void LocalTime_NeverChangesTheName() =>
        Assert.Equal(SupportPaths.NameFor("H", Time), SupportPaths.NameFor("H", Time.ToOffset(TimeSpan.FromHours(-8))));

    [Theory]
    [InlineData("HV01_20261204T104102345Z", "HV01", 1, false)]
    [InlineData("HV01_20261204T104102345Z-2", "HV01", 2, false)]
    [InlineData(".HV01_20261204T104102345Z.partial", "HV01", 1, true)]
    [InlineData(".my-host_20261204T104102345Z-17.partial", "my-host", 17, true)]
    public void Parse_AcceptsSnapshotNames(string name, string host, int sequence, bool partial)
    {
        var parsed = Assert.IsType<SnapshotName>(SupportPaths.Parse(name));
        Assert.Equal(host, parsed.Host);
        Assert.Equal(Time, parsed.TimeUtc);
        Assert.Equal(sequence, parsed.Sequence);
        Assert.Equal(partial, parsed.Partial);
        Assert.Equal(name, parsed.FolderName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("HV01")]
    [InlineData("_20261204T104102345Z")]
    [InlineData("HV01_20261204T104102Z")]
    [InlineData("HV01_20261204T104102345Z-1")]
    [InlineData("HV01_20261204T104102345Z-02")]
    [InlineData("HV01_20261204T104102345Z-1000")]
    [InlineData("HV01_20261304T104102345Z")]
    [InlineData("HV01_20261204T104102345Zx")]
    [InlineData("HV 01_20261204T104102345Z")]
    [InlineData("..\\HV01_20261204T104102345Z")]
    [InlineData(".HV01_20261204T104102345Z")]
    [InlineData("HV01_20261204T104102345Z.partial")]
    [InlineData("_keys")]
    [InlineData("packs")]
    [InlineData("hypervolume-support_20261204T104102345Z.zip")]
    public void Parse_RefusesAnythingElse(string name) => Assert.Null(SupportPaths.Parse(name));

    [Theory]
    [InlineData("hypervolume-support_20261204T104102345Z.zip", true)]
    [InlineData("hypervolume-support_20261204T104102345Z-3.zip", true)]
    [InlineData("hypervolume-support_20261204T104102345Z.zip.txt", false)]
    [InlineData("other_20261204T104102345Z.zip", false)]
    [InlineData("hypervolume-support_.zip", false)]
    public void PackNames(string name, bool valid) => Assert.Equal(valid, SupportPaths.ParsePackName(name) is not null);

    [Theory]
    [InlineData("hv01", "HV01")]
    [InlineData("my_host.x", "MY-HOST-X")]
    public void HostPart_IsUpperCase_AndAlwaysParsesBack(string machine, string expected)
    {
        Assert.Equal(expected, SupportPaths.HostPart(machine));
        Assert.NotNull(SupportPaths.Parse(SupportPaths.NameFor(SupportPaths.HostPart(machine), Time)));
    }

    [Theory]
    [InlineData("HV01", true)]
    [InlineData("a-b-c", true)]
    [InlineData("", false)]
    [InlineData("a_b", false)]
    [InlineData("a b", false)]
    [InlineData("..", false)]
    public void HostNames(string name, bool valid) => Assert.Equal(valid, SupportPaths.IsValidHostName(name));
}
