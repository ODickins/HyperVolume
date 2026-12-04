using System.Text;
using HyperVolume.Agent.Support;

namespace HyperVolume.Agent.Tests.Support;

/// <summary>Decision 5's third layer (amendment 9): every form of every key replaced and counted; never any part left.</summary>
public sealed class KeyScrubberTests
{
    private const string Key = "0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a";
    private const string Previous = "9a8b7c6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d";

    private static readonly KeyScrubber Scrubber = new([Key, Previous]);

    [Theory]
    [InlineData("2026-12-04 [INF] key " + Key + " accepted")]
    [InlineData("{\"authKey\": \"" + Key + "\"}")]
    [InlineData("Event: the request carried 0F3C2A9E-1B4D-4C5E-8F6A-7B8C9D0E1F2A")]
    [InlineData("nodash 0f3c2a9e1b4d4c5e8f6a7b8c9d0e1f2a end")]
    [InlineData("NODASH 0F3C2A9E1B4D4C5E8F6A7B8C9D0E1F2A")]
    [InlineData("old " + Previous)]
    public void PlainForms_AreReplaced_AndCounted(string line)
    {
        var (text, hits) = Scrubber.Scrub(line);
        Assert.Equal(1, hits);
        Assert.Contains(KeyScrubber.Replacement, text, StringComparison.Ordinal);
        AssertNoPart(text);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Base64_InEveryAlignment_InsideALongerRun_IsReplaced(int prefixBytes)
    {
        // The key's UTF-8 bytes after 0, 1 or 2 other bytes, base64-encoded as one run (e.g. a header or a blob).
        var bytes = new byte[prefixBytes].Concat(Encoding.UTF8.GetBytes(Key)).Concat("trailer"u8.ToArray()).ToArray();
        var line = "Authorization: Basic " + Convert.ToBase64String(bytes);
        var (text, hits) = Scrubber.Scrub(line);
        Assert.Equal(1, hits);
        Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(Key))[4..20], text, StringComparison.Ordinal);
    }

    [Fact]
    public void Base64_OfTheUpperCaseAndDashlessForms_IsReplaced()
    {
        foreach (var form in new[] { Key.ToUpperInvariant(), Key.Replace("-", "", StringComparison.Ordinal) })
        {
            var (_, hits) = Scrubber.Scrub(Convert.ToBase64String(Encoding.UTF8.GetBytes(form)));
            Assert.Equal(1, hits);
        }
    }

    [Fact]
    public void SeveralOccurrences_AreAllCounted()
    {
        var (text, hits) = Scrubber.Scrub($"{Key} and {Key.ToUpperInvariant()} and {Previous}");
        Assert.Equal(3, hits);
        AssertNoPart(text);
    }

    [Fact]
    public void Text_WithoutAKey_IsReturnedUnchanged()
    {
        const string line = "2026-12-04 [INF] Renewed the lease on volume _default/pvc-a";
        var (text, hits) = Scrubber.Scrub(line);
        Assert.Same(line, text);
        Assert.Equal(0, hits);
    }

    [Fact]
    public void TheReplacement_NeverHoldsAnyPartOfAKey() => AssertNoPart(KeyScrubber.Replacement);

    [Fact]
    public void ToString_NeverShowsAKey()
    {
        Assert.DoesNotContain(Key[..8], Scrubber.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, Scrubber.KeyCount);
    }

    [Fact]
    public void NoKeys_ScrubsNothing() => Assert.Equal(("x " + Key, 0), KeyScrubber.None.Scrub("x " + Key));

    [Fact]
    public void Base64Forms_DependOnlyOnTheKeyBytes()
    {
        var bytes = Encoding.UTF8.GetBytes(Key);
        foreach (var (form, offset) in KeyScrubber.Base64Forms(bytes).Select((f, i) => (f, i)))
        {
            // Whatever surrounds the key, the form appears in the encoding.
            foreach (var filler in new byte[] { 0x00, 0xFF, 0x41 })
            {
                var data = Enumerable.Repeat(filler, offset).Concat(bytes).Concat(Enumerable.Repeat(filler, 5)).ToArray();
                Assert.Contains(form, Convert.ToBase64String(data), StringComparison.Ordinal);
            }
        }
    }

    private static void AssertNoPart(string text)
    {
        foreach (var key in new[] { Key, Previous, Key.Replace("-", "", StringComparison.Ordinal) })
        {
            for (var i = 0; i + 8 <= key.Length; i++)
            {
                Assert.DoesNotContain(key.Substring(i, 8), text, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
