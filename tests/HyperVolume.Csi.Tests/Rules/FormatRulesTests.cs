extern alias driver;

using driver::HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>Design §7: format only when all four checks say blank; the traps each as a row.</summary>
public sealed class FormatRulesTests
{
    private const long Size = 1024L * 1024 * 1024;
    private const string NoSignatures = "{\n   \"signatures\": [\n\n   ]\n}\n";
    private const string Ext4Signature =
        "{\"signatures\": [{\"device\": \"sdb\", \"offset\": \"0x438\", \"type\": \"ext4\", \"uuid\": \"31a0\", \"label\": null}]}";
    private const string XfsExport = "DEVNAME=/dev/sdb\nUUID=7d1f\nBLOCK_SIZE=512\nTYPE=xfs\nUSAGE=filesystem\n";
    private const string Ext4Export = "DEVNAME=/dev/sdb\nUUID=31a0\nVERSION=1.0\nTYPE=ext4\nUSAGE=filesystem\n";
    private const string GptExport = "DEVNAME=/dev/sdb\nPTUUID=aa\nPTTYPE=gpt\n";
    private const string Blank = "blank";

    public static TheoryData<string, string, EdgeCheck, int, string, int, string, bool, string, string> Cases => new()
    {
        // fs,   size,         edges,             blkid exit/out,      wipefs exit/out,     shutdown, decision,                     why
        { "xfs", "ok",         EdgeCheck.Zero,    2, "",               0, NoSignatures,     false, "format:xfs",                   "blank by all four checks" },
        { "ext4", "ok",        EdgeCheck.Zero,    2, "",               0, NoSignatures,     false, "format:ext4",                  "blank, ext4 requested" },
        { "xfs", "ok",         EdgeCheck.HasData, 0, XfsExport,        0, Blank,            false, "mount:xfs",                    "existing fs of the requested type → mount" },
        { "xfs", "ok",         EdgeCheck.HasData, 0, XfsExport,        0, Blank,            true,  "mount:xfs",                    "mounting an existing fs is fine during shutdown" },
        { "xfs", "ok",         EdgeCheck.HasData, 0, Ext4Export,       0, Ext4Signature,    false, "refuse:WrongFsType",           "another fs type → wrong-fs" },
        { "ext4", "ok",        EdgeCheck.HasData, 0, XfsExport,        0, Blank,            false, "refuse:WrongFsType",           "another fs type → wrong-fs" },
        { "xfs", "ok",         EdgeCheck.HasData, 0, GptExport,        0, Blank,            false, "refuse:UnknownData",           "partition table" },
        { "xfs", "ok",         EdgeCheck.HasData, 0, "DEVNAME=/dev/sdb\n", 0, Blank,        false, "refuse:UnknownData",           "found something without TYPE" },
        { "xfs", "ok",         EdgeCheck.HasData, 0, "garbage",        0, Blank,            false, "refuse:BlkidFailed",           "unparseable blkid output" },
        { "xfs", "ok",         EdgeCheck.HasData, 2, "",               0, NoSignatures,     false, "refuse:UnknownData",           "TRAP: data in first/last MiB, blkid 2 → interrupted mkfs" },
        { "xfs", "ok",         EdgeCheck.Zero,    2, "",               1, "",               false, "refuse:WipefsFailed",          "TRAP: wipefs exit 1 with empty output ≠ blank" },
        { "xfs", "ok",         EdgeCheck.Zero,    2, "",               0, "",               false, "refuse:WipefsFailed",          "TRAP: empty output is never blank, even with exit 0" },
        { "xfs", "ok",         EdgeCheck.Zero,    2, "",               0, "{\"signatures\":", false, "refuse:WipefsFailed",        "truncated JSON" },
        { "xfs", "ok",         EdgeCheck.Zero,    2, "",               0, "{}",             false, "refuse:WipefsFailed",          "no signatures array" },
        { "xfs", "ok",         EdgeCheck.Zero,    2, "",               0, Ext4Signature,    false, "refuse:UnknownData",           "wipefs sees a signature blkid didn't report" },
        { "xfs", "ok",         EdgeCheck.Zero,    2, "",               0, NoSignatures,     true,  "refuse:ShuttingDown",          "no mkfs after shutdown started" },
        { "xfs", "unreadable", EdgeCheck.Zero,    2, "",               0, NoSignatures,     false, "refuse:DeviceUnreadable",      "TRAP: blkid 2 also means 'can't open'; the size check must have succeeded" },
        { "xfs", "small",      EdgeCheck.Zero,    2, "",               0, NoSignatures,     false, "refuse:SizeMismatch",          "wrong (or not yet resized) device" },
        { "xfs", "small",      EdgeCheck.HasData, 0, XfsExport,        0, Blank,            false, "refuse:SizeMismatch",          "size first, even for an existing fs" },
        { "xfs", "ok",         EdgeCheck.Unreadable, 2, "",            0, NoSignatures,     false, "refuse:DeviceUnreadable",      "edge read failed" },
        { "xfs", "ok",         EdgeCheck.Zero,    4, "",               0, NoSignatures,     false, "refuse:BlkidFailed",           "blkid usage error" },
        { "xfs", "ok",         EdgeCheck.Zero,    8, "",               0, NoSignatures,     false, "refuse:BlkidFailed",           "blkid ambivalent probe" },
        { "xfs", "ok",         EdgeCheck.Zero,    1, "",               0, NoSignatures,     false, "refuse:BlkidFailed",           "any other blkid exit → refuse" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Decide_FollowsTheTable(
        string fsType, string size, EdgeCheck edges, int blkidExit, string blkidOut, int wipefsExit, string wipefsOut,
        bool shutdown, string expected, string why)
    {
        DeviceSizeResult deviceSize = size switch
        {
            "ok" => new DeviceSize(Size),
            "small" => new DeviceSize(Size - 4096),
            _ => new DeviceUnreadable("EIO"),
        };
        var inputs = new FormatInputs(
            deviceSize, Size, edges, new ToolOutput(blkidExit, blkidOut), new ToolOutput(wipefsExit, wipefsOut == Blank ? NoSignatures : wipefsOut),
            fsType, shutdown);

        var actual = FormatRules.Decide(inputs).Value switch
        {
            FormatNew format => "format:" + format.FsType,
            MountExisting mount => "mount:" + mount.FsType,
            RefuseDevice refuse => "refuse:" + refuse.Kind,
            _ => "?",
        };

        Assert.True(expected == actual, $"{why}: got {actual}");
    }

    [Fact]
    public void WrongFsType_IsFlagged()
    {
        var refused = Assert.IsType<RefuseDevice>(FormatRules.Decide(new FormatInputs(
            new DeviceSize(Size), Size, EdgeCheck.HasData, new ToolOutput(0, Ext4Export), new ToolOutput(0, Ext4Signature), "xfs", false)).Value);

        Assert.True(refused.IsWrongFsType);
        Assert.Contains("ext4", refused.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void BlkidExport_ParsesKeysAndEscapes()
    {
        var probe = Assert.IsType<BlkidProbe>(BlkidExport.Parse("DEVNAME=/dev/sdb\nLABEL=my\\ disk\nTYPE=xfs\r\nUSAGE=filesystem\n\n").Value);

        Assert.Equal("xfs", probe.Type);
        Assert.Equal("filesystem", probe.Usage);
        Assert.Equal("my disk", probe.Values["LABEL"]);
        Assert.Null(probe.PartitionTableType);
        Assert.Empty(Assert.IsType<BlkidProbe>(BlkidExport.Parse("").Value).Values);
        Assert.IsType<BlkidParseFailure>(BlkidExport.Parse("TYPE=xfs\nTYPE=ext4\n").Value);
        Assert.IsType<BlkidParseFailure>(BlkidExport.Parse("type=xfs\n").Value);
        Assert.IsType<BlkidParseFailure>(BlkidExport.Parse("=xfs\n").Value);
    }

    [Fact]
    public void WipefsJson_ParsesSignatures()
    {
        var report = Assert.IsType<WipefsReport>(WipefsJson.Parse(Ext4Signature).Value);
        var signature = Assert.Single(report.Signatures);
        Assert.Equal("ext4", signature.Type);
        Assert.Equal("0x438", signature.Offset);
        Assert.Equal("sdb", signature.Device);

        Assert.Empty(Assert.IsType<WipefsReport>(WipefsJson.Parse(NoSignatures).Value).Signatures);
        Assert.IsType<WipefsParseFailure>(WipefsJson.Parse("").Value);
        Assert.IsType<WipefsParseFailure>(WipefsJson.Parse("[]").Value);
        Assert.IsType<WipefsParseFailure>(WipefsJson.Parse("{\"signatures\": {}}").Value);
        Assert.IsType<WipefsParseFailure>(WipefsJson.Parse("{\"signatures\": [1]}").Value);
        Assert.IsType<WipefsParseFailure>(WipefsJson.Parse("not json").Value);
    }
}
