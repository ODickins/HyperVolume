using System.Buffers.Binary;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// The VHDX metadata reader ([MS-VHDX] §2), over files built to the spec: the size Hyper-V can't give on a host whose
/// VM doesn't have the disk (failover cluster, 2026-12-13).
/// </summary>
public sealed class VhdxMetadataTests
{
    private const long FiveGiB = 5L << 30;

    [Fact]
    public void Crc32C_MatchesTheStandardCheckValue() =>
        Assert.Equal(0xE3069283u, VhdxMetadata.Crc32C("123456789"u8));

    [Fact]
    public void AConsistentFile_GivesItsVirtualSize()
    {
        var read = Read(new VhdxBuilder { VirtualSize = FiveGiB });

        Assert.Null(read.Problem);
        Assert.Equal(FiveGiB, read.VirtualSizeBytes);
    }

    [Fact]
    public void TheHeaderWithTheHigherSequenceNumber_Decides()
    {
        // Header 2 is newer and has a log to replay: that one counts, so the size isn't trusted.
        var builder = new VhdxBuilder { Header1Sequence = 7, Header2Sequence = 8, Header2LogGuid = Guid.NewGuid() };

        Assert.Contains("log to replay", Read(builder).Problem, StringComparison.Ordinal);

        builder.Header1Sequence = 9;
        Assert.Equal(builder.VirtualSize, Read(builder).VirtualSizeBytes);
    }

    [Fact]
    public void ACorruptHeader_IsSkipped_ForTheOtherValidOne()
    {
        var builder = new VhdxBuilder { CorruptHeader1 = true };

        Assert.Equal(builder.VirtualSize, Read(builder).VirtualSizeBytes);
    }

    [Fact]
    public void NoValidHeader_IsAProblem()
    {
        var read = Read(new VhdxBuilder { CorruptHeader1 = true, CorruptHeader2 = true });

        Assert.Null(read.VirtualSizeBytes);
        Assert.Equal("neither VHDX header is valid", read.Problem);
    }

    [Fact]
    public void APendingLog_IsAProblem_NeverAGuess()
    {
        var read = Read(new VhdxBuilder { Header1LogGuid = Guid.NewGuid(), Header2LogGuid = Guid.NewGuid() });

        Assert.Null(read.VirtualSizeBytes);
        Assert.Contains("log to replay", read.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void ACorruptFirstRegionTable_UsesTheSecond()
    {
        var builder = new VhdxBuilder { CorruptRegionTable1 = true };

        Assert.Equal(builder.VirtualSize, Read(builder).VirtualSizeBytes);
    }

    [Fact]
    public void BothRegionTablesCorrupt_IsAProblem() =>
        Assert.Equal("neither VHDX region table is valid", Read(new VhdxBuilder { CorruptRegionTable1 = true, CorruptRegionTable2 = true }).Problem);

    [Fact]
    public void NoMetadataRegion_IsAProblem() =>
        Assert.Equal("the VHDX has no metadata region", Read(new VhdxBuilder { WithMetadataRegion = false }).Problem);

    [Fact]
    public void NoVirtualDiskSizeItem_IsAProblem() =>
        Assert.Equal("the VHDX has no virtual disk size item", Read(new VhdxBuilder { WithSizeItem = false }).Problem);

    [Theory]
    [InlineData(0L)]
    [InlineData(1000L)]
    [InlineData((64L << 40) + 512)]
    public void AnImplausibleSize_IsAProblem(long size) =>
        Assert.Contains("is invalid", Read(new VhdxBuilder { VirtualSize = size }).Problem, StringComparison.Ordinal);

    [Fact]
    public void NotAVhdx_IsAProblem()
    {
        var bytes = new VhdxBuilder().Build();
        "vhdfile!"u8.CopyTo(bytes);

        Assert.Contains("not a VHDX", VhdxMetadata.ReadVirtualSize(new MemoryStream(bytes)).Problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(100 * 1024)]
    [InlineData(1024 * 1024 + 10)]
    public void ATruncatedFile_IsAProblem_NotAnException(int length)
    {
        var bytes = new VhdxBuilder().Build().AsSpan(0, length).ToArray();

        var read = VhdxMetadata.ReadVirtualSize(new MemoryStream(bytes));

        Assert.Null(read.VirtualSizeBytes);
        Assert.NotNull(read.Problem);
    }

    [Fact]
    public void AMissingFile_IsAProblem_NotAnException()
    {
        var read = VhdxMetadata.ReadVirtualSize(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "pvc-a.vhdx"));

        Assert.Null(read.VirtualSizeBytes);
        Assert.StartsWith("the file can't be opened", read.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void AFileAnotherProcessHasOpenForWriting_IsStillRead()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("pvc-a.vhdx");
        File.WriteAllBytes(path, new VhdxBuilder().Build());
        using var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        Assert.Equal(FiveGiB, VhdxMetadata.ReadVirtualSize(path).VirtualSizeBytes);
    }

    private static VhdxSizeRead Read(VhdxBuilder builder) => VhdxMetadata.ReadVirtualSize(new MemoryStream(builder.Build()));

    /// <summary>A minimal VHDX: file identifier, two headers, two region tables (BAT + metadata), a metadata table.</summary>
    private sealed class VhdxBuilder
    {
        private const int KiB = 1024;
        private const int MetadataOffset = 1024 * KiB;
        private const int MetadataLength = 1024 * KiB;

        public long VirtualSize { get; set; } = FiveGiB;

        public ulong Header1Sequence { get; set; } = 2;

        public ulong Header2Sequence { get; set; } = 1;

        public Guid Header1LogGuid { get; set; } = Guid.Empty;

        public Guid Header2LogGuid { get; set; } = Guid.Empty;

        public bool CorruptHeader1 { get; set; }

        public bool CorruptHeader2 { get; set; }

        public bool CorruptRegionTable1 { get; set; }

        public bool CorruptRegionTable2 { get; set; }

        public bool WithMetadataRegion { get; set; } = true;

        public bool WithSizeItem { get; set; } = true;

        public byte[] Build()
        {
            var file = new byte[MetadataOffset + MetadataLength];
            "vhdxfile"u8.CopyTo(file);
            Header(file.AsSpan(64 * KiB, 4 * KiB), Header1Sequence, Header1LogGuid, CorruptHeader1);
            Header(file.AsSpan(128 * KiB, 4 * KiB), Header2Sequence, Header2LogGuid, CorruptHeader2);
            RegionTable(file.AsSpan(192 * KiB, 64 * KiB), CorruptRegionTable1);
            RegionTable(file.AsSpan(256 * KiB, 64 * KiB), CorruptRegionTable2);

            var metadata = file.AsSpan(MetadataOffset, MetadataLength);
            "metadata"u8.CopyTo(metadata);
            var entries = (ushort)(WithSizeItem ? 2 : 1);
            BinaryPrimitives.WriteUInt16LittleEndian(metadata[10..], entries);
            // An unrelated item first (block size), then the virtual disk size.
            new Guid("CAA16737-FA36-4D43-B3B6-33F0AA44E76B").TryWriteBytes(metadata[32..]);
            BinaryPrimitives.WriteUInt32LittleEndian(metadata[48..], 64 * KiB + 8);
            BinaryPrimitives.WriteUInt32LittleEndian(metadata[52..], 4);
            if (WithSizeItem)
            {
                VhdxMetadata.VirtualDiskSizeItemId.TryWriteBytes(metadata[64..]);
                BinaryPrimitives.WriteUInt32LittleEndian(metadata[80..], 64 * KiB);
                BinaryPrimitives.WriteUInt32LittleEndian(metadata[84..], 8);
                BinaryPrimitives.WriteUInt64LittleEndian(metadata[(64 * KiB)..], (ulong)VirtualSize);
            }

            return file;
        }

        private static void Header(Span<byte> header, ulong sequence, Guid logGuid, bool corrupt)
        {
            "head"u8.CopyTo(header);
            BinaryPrimitives.WriteUInt64LittleEndian(header[8..], sequence);
            Guid.NewGuid().TryWriteBytes(header[16..]);
            Guid.NewGuid().TryWriteBytes(header[32..]);
            logGuid.TryWriteBytes(header[48..]);
            BinaryPrimitives.WriteUInt16LittleEndian(header[66..], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..], VhdxMetadata.Crc32C(header, skipChecksumField: true));
            if (corrupt)
            {
                header[100] ^= 0xFF;
            }
        }

        private void RegionTable(Span<byte> table, bool corrupt)
        {
            "regi"u8.CopyTo(table);
            var count = 0;
            // BAT region.
            new Guid("2DC27766-F623-4200-9D64-115E9BFD4A08").TryWriteBytes(table[(16 + (count * 32))..]);
            BinaryPrimitives.WriteUInt64LittleEndian(table[(32 + (count * 32))..], 2 * 1024 * KiB);
            BinaryPrimitives.WriteUInt32LittleEndian(table[(40 + (count * 32))..], 1024 * KiB);
            count++;
            if (WithMetadataRegion)
            {
                VhdxMetadata.MetadataRegionId.TryWriteBytes(table[(16 + (count * 32))..]);
                BinaryPrimitives.WriteUInt64LittleEndian(table[(32 + (count * 32))..], MetadataOffset);
                BinaryPrimitives.WriteUInt32LittleEndian(table[(40 + (count * 32))..], MetadataLength);
                BinaryPrimitives.WriteUInt32LittleEndian(table[(44 + (count * 32))..], 1);
                count++;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(table[8..], (uint)count);
            BinaryPrimitives.WriteUInt32LittleEndian(table[4..], VhdxMetadata.Crc32C(table, skipChecksumField: true));
            if (corrupt)
            {
                table[1000] ^= 0xFF;
            }
        }
    }
}

/// <summary>The size cache falls back to the file when Hyper-V can't open it (another host's VM has it).</summary>
public sealed class VirtualDiskSizeCacheFileFallbackTests
{
    private const string Path = @"C:\root\k3s\pvc-a.vhdx";
    private readonly FakeHyperVHost _hyperV = new();

    [Fact]
    public async Task AHyperVError_IsAnsweredFromTheFile_WithoutTheRetry()
    {
        _hyperV.SizeErrors.Add(Path);
        var cache = new VirtualDiskSizeCache(_hyperV, fileReader: _ => new VhdxSizeRead(3L << 30, null));

        var result = await cache.GetAsync(Path, DateTime.UnixEpoch, CancellationToken.None);

        Assert.Equal(3L << 30, Assert.IsType<VirtualDiskSize>(result.Value).VirtualSizeBytes);
        Assert.Equal(1, _hyperV.SizeQueries);

        // Cached for that file version, like a size Hyper-V gave.
        await cache.GetAsync(Path, DateTime.UnixEpoch, CancellationToken.None);
        Assert.Equal(1, _hyperV.SizeQueries);
    }

    [Fact]
    public async Task AFileThatCantTell_LeavesHyperVsErrorAndRetryAsBefore()
    {
        _hyperV.SizeErrors.Add(Path);
        var reads = 0;
        var cache = new VirtualDiskSizeCache(_hyperV, fileReader: _ => { reads++; return VhdxSizeRead.Failed("the VHDX has a log to replay"); });

        Assert.IsType<HyperVError>((await cache.GetAsync(Path, DateTime.UnixEpoch, CancellationToken.None)).Value);
        Assert.Equal(2, _hyperV.SizeQueries);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task ATimeout_DoesNotReadTheFile()
    {
        _hyperV.SizeTimeouts.Add(Path);
        var reads = 0;
        var cache = new VirtualDiskSizeCache(_hyperV, fileReader: _ => { reads++; return new VhdxSizeRead(1L << 30, null); });

        Assert.True(Assert.IsType<HyperVError>((await cache.GetAsync(Path, DateTime.UnixEpoch, CancellationToken.None)).Value).TimedOut);
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task ASizeHyperVGives_NeverReadsTheFile()
    {
        _hyperV.VirtualSizes[Path] = 2L << 30;
        var cache = new VirtualDiskSizeCache(_hyperV, fileReader: _ => throw new InvalidOperationException("not expected"));

        Assert.Equal(2L << 30, Assert.IsType<VirtualDiskSize>((await cache.GetAsync(Path, DateTime.UnixEpoch, CancellationToken.None)).Value).VirtualSizeBytes);
    }
}
