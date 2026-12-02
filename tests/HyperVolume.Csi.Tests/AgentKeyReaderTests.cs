extern alias driver;

using System.Text;
using driver::HyperVolume.Csi.Agent;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Tests;

/// <summary>The key file reader (design §8): trimming, clear failures, rotation, and the invalidKey retry gate.</summary>
public sealed class AgentKeyReaderTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly ManualTimeProvider _clock = ManualTimeProvider.AtDefaultStart();

    public void Dispose() => _folder.Dispose();

    private AgentKeyReader Reader(string content) => Reader(Encoding.UTF8.GetBytes(content));

    private AgentKeyReader Reader(byte[] content)
    {
        var path = _folder.File("key-" + Guid.NewGuid().ToString("N")[..6]);
        File.WriteAllBytes(path, content);
        return new AgentKeyReader(path, _clock, TimeSpan.FromSeconds(5));
    }

    [LinuxTheory]
    [InlineData("abc123")]
    [InlineData("abc123\n")]
    [InlineData("abc123\r\n")]
    [InlineData("abc123\n\n")]
    public void Read_TrimsTrailingLineBreaks(string content)
    {
        Assert.Equal("abc123", Assert.IsType<AuthKey>(Reader(content).Read().Value).Value);
    }

    [LinuxFact]
    public void Read_MissingFile_IsAClearResult_NotAnException()
    {
        var reader = new AgentKeyReader(_folder.File("absent"), _clock, TimeSpan.FromSeconds(5));

        var unavailable = Assert.IsType<AgentKeyUnavailable>(reader.Read().Value);

        Assert.Contains("does not exist", unavailable.Message, StringComparison.Ordinal);
        Assert.Contains("hypervolume-auth", unavailable.Message, StringComparison.Ordinal);
    }

    [LinuxTheory]
    [InlineData("")]
    [InlineData("\n")]
    public void Read_EmptyFile_IsUnavailable(string content)
    {
        Assert.Contains("is empty", Assert.IsType<AgentKeyUnavailable>(Reader(content).Read().Value).Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void Read_OversizedOrBinaryFile_IsUnavailable_WithoutQuotingIt()
    {
        var big = Reader(new string('k', AgentKeyReader.MaxFileBytes + 1));
        var binary = Reader([0x6b, 0xff, 0xfe, 0x6b]);

        var tooBig = Assert.IsType<AgentKeyUnavailable>(big.Read().Value).Message;
        var notText = Assert.IsType<AgentKeyUnavailable>(binary.Read().Value).Message;

        Assert.DoesNotContain("kkkk", tooBig, StringComparison.Ordinal);
        Assert.Contains("UTF-8", notText, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void Read_SeesARotatedFileAtOnce()
    {
        var reader = Reader("first");
        Assert.Equal("first", ((AuthKey)reader.Read().Value!).Value);

        // A Secret update swaps a symlink; any write works the same for a reader that opens the file every time.
        File.WriteAllText(reader.Path, "second\n");

        Assert.Equal("second", ((AuthKey)reader.Read().Value!).Value);
    }

    [LinuxFact]
    public void InvalidKeyRetry_AtMostOncePerInterval()
    {
        var reader = Reader("k");

        Assert.True(reader.TryBeginInvalidKeyRetry());
        Assert.False(reader.TryBeginInvalidKeyRetry());
        _clock.Advance(TimeSpan.FromSeconds(4.9));
        Assert.False(reader.TryBeginInvalidKeyRetry());
        _clock.Advance(TimeSpan.FromSeconds(0.1));
        Assert.True(reader.TryBeginInvalidKeyRetry());
    }
}
