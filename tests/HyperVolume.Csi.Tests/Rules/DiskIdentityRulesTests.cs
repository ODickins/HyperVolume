extern alias driver;

using driver::HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>Disk identity check: the encodings that count as a match, when a mismatch is declared, and the policy.</summary>
public sealed class DiskIdentityRulesTests
{
    public static readonly Guid Disk = Guid.Parse("6b0c1f4e-2d7a-4c1b-9e3f-5a8d2c7b4e10");
    public static readonly Guid Other = Guid.Parse("0f1e2d3c-4b5a-4978-8695-a4b3c2d1e0f9");
    public static readonly Guid Controller = Guid.Parse("39163581-238b-4ddc-bff0-8769639443fe");

    /// <summary>Hyper-V style: uppercase with braces (what the agent passes through).</summary>
    public static readonly string Expected = Disk.ToString("B").ToUpperInvariant();

    public static TheoryData<string, string, string> CompareCases => new()
    {
        // sources (";" separated, see Source), expected outcome (match:<encoding> | mismatch | notfound), why
        { $"bin:{Hex(Disk, true)}", "match:rfc (binary)", "VPD designator with the GUID's RFC bytes" },
        { $"bin:{Hex(Disk, false)}", "match:mixed-endian (binary)", "VPD designator with Windows' GUID byte order" },
        { $"bin:8f{Hex(Disk, false)}00", "match:mixed-endian (binary)", "GUID bytes inside a longer identifier" },
        { $"txt:t10.MSFT    {Disk:D}", "match:rfc (text)", "GUID written as text in wwid" },
        { $"txt:{Disk.ToString("D").ToUpperInvariant()}", "match:rfc (text)", "uppercase text" },
        { $"txt:scsi-3{Hex(Disk, true)}", "match:rfc (text)", "hex in a by-id name" },
        { $"txt:wwn-0x{Hex(Disk, false)}", "match:mixed-endian (text)", "mixed-endian hex in a by-id name" },
        { $"txt:naa.{Hex(Disk, true).ToUpperInvariant()}", "match:rfc (text)", "uppercase hex" },
        { $"bin:60022480{new string('a', 24)}", "notfound", "an NAA ID that doesn't hold the GUID: binary never mismatches" },
        { $"txt:wwn-0x60022480{new string('b', 24)}", "notfound", "hex without a GUID shape: never a mismatch" },
        { $"txt:t10.MSFT    {Other:D}", "mismatch", "another disk GUID as text: positive mismatch" },
        { $"txt:{Other:D};bin:{Hex(Disk, true)}", "match:rfc (binary)", "a match anywhere wins" },
        { $"txt:t10.MSFT    {Controller:D}", "notfound", "the controller's VMBus ID isn't a disk ID" },
        { "", "notfound", "the device exposes nothing" },
        { $"bin:{Hex(Disk, true)[..30]}", "notfound", "a truncated GUID isn't a match" },
    };

    [Theory]
    [MemberData(nameof(CompareCases))]
    public void Compare_FollowsTheTable(string sources, string expected, string why)
    {
        var result = DiskIdentityRules.Compare(Expected, Sources(sources), [Controller]).Value;

        var actual = result switch
        {
            IdentityMatched matched => "match:" + matched.Encoding,
            IdentityMismatch => "mismatch",
            IdentityNotFound => "notfound",
            _ => "?",
        };
        Assert.True(expected == actual, $"{why}: got {actual}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void NoIdFromTheAgent_IsNotFound(string? expectedId) =>
        Assert.IsType<IdentityNotFound>(DiskIdentityRules.Compare(expectedId, Sources($"txt:{Other:D}")).Value);

    [Fact]
    public void AnIdThatIsntAGuid_IsLookedForAsText() =>
        Assert.IsType<IdentityMatched>(DiskIdentityRules.Compare("ABC-123", Sources("txt:serial abc123 x")).Value);

    [Fact]
    public void Mismatch_NamesWhatTheDeviceShows()
    {
        var mismatch = Assert.IsType<IdentityMismatch>(DiskIdentityRules.Compare(Expected, Sources($"txt:{Other:D}")).Value);
        Assert.Equal(Expected, mismatch.Expected);
        Assert.Contains(Other.ToString("D"), Assert.Single(mismatch.Found), StringComparison.Ordinal);
    }

    public static TheoryData<DiskIdentityPolicy, string, string, string> DecideCases => new()
    {
        // policy, comparison, decision (accept | accept+warn | refuse), why
        { DiskIdentityPolicy.Off, "match", "accept", "off: not looked at" },
        { DiskIdentityPolicy.Off, "mismatch", "accept", "off: not even a mismatch refuses" },
        { DiskIdentityPolicy.Off, "notfound", "accept", "off" },
        { DiskIdentityPolicy.Warn, "match", "accept", "confirmed" },
        { DiskIdentityPolicy.Warn, "mismatch", "refuse", "a positive mismatch refuses even in warn" },
        { DiskIdentityPolicy.Warn, "notfound", "accept+warn", "can't tell: Warning, continue" },
        { DiskIdentityPolicy.Strict, "match", "accept", "confirmed" },
        { DiskIdentityPolicy.Strict, "mismatch", "refuse", "mismatch" },
        { DiskIdentityPolicy.Strict, "notfound", "refuse", "strict: only a match continues" },
    };

    [Theory]
    [MemberData(nameof(DecideCases))]
    public void Decide_FollowsTheTable(DiskIdentityPolicy policy, string comparison, string expected, string why)
    {
        IdentityComparison input = comparison switch
        {
            "match" => new IdentityMatched("wwid", "rfc (text)"),
            "mismatch" => new IdentityMismatch(Expected, ["wwid: x"]),
            _ => new IdentityNotFound("nothing"),
        };

        var actual = DiskIdentityRules.Decide(policy, input).Value switch
        {
            IdentityAccepted { Warning: null } => "accept",
            IdentityAccepted => "accept+warn",
            IdentityRefused => "refuse",
            _ => "?",
        };
        Assert.True(expected == actual, $"{why}: got {actual}");
    }

    [Fact]
    public void Page83_YieldsOneSourcePerDesignator_TextForAscii()
    {
        byte[] naa = [0x60, 0x02, 0x24, 0x80, .. Enumerable.Repeat((byte)0xab, 12)];
        var t10 = "MSFT    " + Disk.ToString("D");
        var page = Page83(Designator(codeSet: 1, type: 3, naa), Designator(codeSet: 2, type: 1, System.Text.Encoding.ASCII.GetBytes(t10)));

        var sources = VpdPages.ParsePage83(page);

        Assert.Equal(2, sources.Count);
        Assert.Equal("vpd_pg83 naa", sources[0].Source);
        Assert.Equal(naa, sources[0].Binary);
        Assert.Null(sources[0].Text);
        Assert.Equal("vpd_pg83 t10", sources[1].Source);
        Assert.Equal(t10, sources[1].Text);
        Assert.IsType<IdentityMatched>(DiskIdentityRules.Compare(Expected, sources).Value);
    }

    [Fact]
    public void Page83_TruncatedOrWrongPage_YieldsWhatCanBeRead()
    {
        var page = Page83(Designator(1, 3, new byte[16]));
        Assert.Single(VpdPages.ParsePage83(page));
        Assert.Empty(VpdPages.ParsePage83(page.AsSpan(0, page.Length - 1)));
        Assert.Empty(VpdPages.ParsePage83([0, 0x80, 0, 0]));
        Assert.Empty(VpdPages.ParsePage83([]));
    }

    [Fact]
    public void Page80_IsTheSerial()
    {
        byte[] page = [0, 0x80, 0, 8, .. "SER-123 "u8.ToArray()];
        Assert.Equal("SER-123", VpdPages.ParsePage80(page)!.Text);
        Assert.Null(VpdPages.ParsePage80([0, 0x80, 0, 0]));
        Assert.Null(VpdPages.ParsePage80([0, 0x83, 0, 0]));
    }

    public static string Hex(Guid guid, bool rfc) => Convert.ToHexStringLower(guid.ToByteArray(bigEndian: rfc));

    public static byte[] Designator(int codeSet, int type, byte[] identifier) =>
        [(byte)codeSet, (byte)type, 0, (byte)identifier.Length, .. identifier];

    public static byte[] Page83(params byte[][] designators)
    {
        var body = designators.SelectMany(d => d).ToArray();
        return [0, 0x83, (byte)(body.Length >> 8), (byte)body.Length, .. body];
    }

    private static List<IdentitySource> Sources(string spec) =>
        spec.Length == 0
            ? []
            : [.. spec.Split(';').Select((part, i) => part[..4] == "bin:"
                ? new IdentitySource($"s{i}", null, Convert.FromHexString(part[4..]))
                : new IdentitySource($"s{i}", part[4..], null))];
}
