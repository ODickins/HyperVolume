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
        // Header 2 is newer and names a log that isn't there: that one counts, so the size isn't trusted.
        var builder = new VhdxBuilder { Header1Sequence = 7, Header2Sequence = 8, Header2LogGuid = Guid.NewGuid() };

        Assert.Equal("the VHDX log has no valid sequence to replay", Read(builder).Problem);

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
    public void ALogGuidWithNoValidLog_IsAProblem_NeverAGuess()
    {
        var read = Read(new VhdxBuilder().WithLog());

        Assert.Null(read.VirtualSizeBytes);
        Assert.Equal("the VHDX log has no valid sequence to replay", read.Problem);
    }

    [Fact]
    public void AnInUseDisk_WithAnActiveLogThatHasNothingForTheMetadata_GivesItsSize()
    {
        // What Hyper-V leaves while a VM has the disk open (test cluster, 2026-12-13): a log GUID in both headers and
        // a log whose active sequence holds no metadata change.
        var builder = new VhdxBuilder().WithLog(new LogEntry(0, 41, 0, []));

        var read = Read(builder);

        Assert.Null(read.Problem);
        Assert.Equal(FiveGiB, read.VirtualSizeBytes);
    }

    [Fact]
    public void AResizeStillInTheLog_GivesTheNewSize()
    {
        var builder = new VhdxBuilder().WithLog(new LogEntry(0, 41, 0, [LogWrite.Data(VhdxBuilder.SizeItemFileOffset, VhdxBuilder.SizeSector(7L << 30))]));

        Assert.Equal(7L << 30, Read(builder).VirtualSizeBytes);
    }

    [Fact]
    public void TheActiveSequence_IsReplayedFromItsTailToItsHead()
    {
        // Two entries in one sequence: the tail's size, then the head's; the head's wins.
        var builder = new VhdxBuilder().WithLog(
            new LogEntry(0, 3, 0, [LogWrite.Data(VhdxBuilder.SizeItemFileOffset, VhdxBuilder.SizeSector(6L << 30))]),
            new LogEntry(8 * 1024, 4, 0, [LogWrite.Data(VhdxBuilder.SizeItemFileOffset, VhdxBuilder.SizeSector(8L << 30))]));

        Assert.Equal(8L << 30, Read(builder).VirtualSizeBytes);
    }

    [Fact]
    public void TheSequenceWithTheHighestNumber_IsTheActiveOne()
    {
        var older = new LogEntry(64 * 1024, 5, 64 * 1024, [LogWrite.Data(VhdxBuilder.SizeItemFileOffset, VhdxBuilder.SizeSector(7L << 30))]);
        var newer = new LogEntry(0, 10, 0, [LogWrite.Data(VhdxBuilder.SizeItemFileOffset, VhdxBuilder.SizeSector(9L << 30))]);

        Assert.Equal(9L << 30, Read(new VhdxBuilder().WithLog(older, newer)).VirtualSizeBytes);

        // A corrupt entry isn't valid, so the older sequence is the active one.
        Assert.Equal(7L << 30, Read(new VhdxBuilder().WithLog(older, newer with { Corrupt = true })).VirtualSizeBytes);
    }

    [Fact]
    public void AHeadWhoseTailIsntInItsSequence_IsNotValid()
    {
        var builder = new VhdxBuilder().WithLog(new LogEntry(0, 41, 64 * 1024, [LogWrite.Data(VhdxBuilder.SizeItemFileOffset, VhdxBuilder.SizeSector(7L << 30))]));

        Assert.Equal("the VHDX log has no valid sequence to replay", Read(builder).Problem);
    }

    [Fact]
    public void AnEntryFromAnotherLog_IsIgnored()
    {
        var builder = new VhdxBuilder().WithLog(new LogEntry(0, 41, 0, [], LogGuid: Guid.NewGuid()));

        Assert.Equal("the VHDX log has no valid sequence to replay", Read(builder).Problem);
    }

    [Fact]
    public void AnEntryThatWrapsAroundTheEndOfTheLog_IsReplayed()
    {
        // Two sectors (header + descriptor, then data) starting in the log's last sector.
        var builder = new VhdxBuilder().WithLog(new LogEntry(VhdxBuilder.LogLength - (4 * 1024), 41, VhdxBuilder.LogLength - (4 * 1024),
            [LogWrite.Data(VhdxBuilder.SizeItemFileOffset, VhdxBuilder.SizeSector(11L << 30))]));

        Assert.Equal(11L << 30, Read(builder).VirtualSizeBytes);
    }

    [Fact]
    public void AZeroDescriptor_IsReplayedToo()
    {
        var builder = new VhdxBuilder().WithLog(new LogEntry(0, 41, 0, [LogWrite.Zero(VhdxBuilder.MetadataOffset, 64 * 1024)]));

        Assert.Equal("the VHDX metadata table is missing", Read(builder).Problem);
    }

    [Fact]
    public void AnUnknownLogVersion_IsAProblem()
    {
        var builder = new VhdxBuilder { LogVersion = 1 }.WithLog(new LogEntry(0, 41, 0, []));

        Assert.Equal("the VHDX log has an unknown version 1", Read(builder).Problem);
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

    /// <summary>One write in a log entry: a 4 KiB sector of data, or a range of zeros.</summary>
    private sealed record LogWrite(long FileOffset, byte[]? Sector, long ZeroLength)
    {
        public static LogWrite Data(long fileOffset, byte[] sector) => new(fileOffset, sector, 0);

        public static LogWrite Zero(long fileOffset, long length) => new(fileOffset, null, length);
    }

    /// <summary>A log entry at <paramref name="Position"/> bytes into the log; <paramref name="LogGuid"/> null = the file's.</summary>
    private sealed record LogEntry(long Position, ulong Sequence, long Tail, IReadOnlyList<LogWrite> Writes, bool Corrupt = false, Guid? LogGuid = null);

    /// <summary>A minimal VHDX: file identifier, two headers, two region tables (BAT + metadata), a metadata table, a log.</summary>
    private sealed class VhdxBuilder
    {
        private const int KiB = 1024;
        public const int MetadataOffset = 1024 * KiB;
        private const int MetadataLength = 1024 * KiB;
        public const long SizeItemFileOffset = MetadataOffset + (64 * KiB);
        private const int LogOffset = 3 * 1024 * KiB;
        public const int LogLength = 1024 * KiB;
        private const int Sector = 4 * KiB;

        private readonly List<LogEntry> _logEntries = [];

        public ushort LogVersion { get; set; }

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

        /// <summary>The 4 KiB sector holding the size item, as it would be with <paramref name="size"/>.</summary>
        public static byte[] SizeSector(long size)
        {
            var sector = new byte[Sector];
            BinaryPrimitives.WriteUInt64LittleEndian(sector, (ulong)size);
            return sector;
        }

        /// <summary>Gives both headers one log GUID and writes <paramref name="entries"/> into the log.</summary>
        public VhdxBuilder WithLog(params LogEntry[] entries)
        {
            var logGuid = Guid.NewGuid();
            Header1LogGuid = logGuid;
            Header2LogGuid = logGuid;
            _logEntries.AddRange(entries);
            return this;
        }

        public byte[] Build()
        {
            var file = new byte[LogOffset + LogLength];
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

            var log = file.AsSpan(LogOffset, LogLength);
            foreach (var entry in _logEntries)
            {
                var bytes = Entry(entry, Header1LogGuid, file.Length);
                for (var i = 0; i < bytes.Length; i++)
                {
                    log[(int)((entry.Position + i) % LogLength)] = bytes[i];
                }
            }

            return file;
        }

        /// <summary>A log entry ([MS-VHDX] §2.3.1): header, descriptors, then one data sector per data descriptor.</summary>
        private static byte[] Entry(LogEntry entry, Guid fileLogGuid, long fileLength)
        {
            var descriptorSectors = (64 + (32 * entry.Writes.Count) + Sector - 1) / Sector;
            var dataSectors = entry.Writes.Count(w => w.Sector is not null);
            var bytes = new byte[(descriptorSectors + dataSectors) * Sector];
            var span = bytes.AsSpan();
            "loge"u8.CopyTo(span);
            BinaryPrimitives.WriteUInt32LittleEndian(span[8..], (uint)bytes.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(span[12..], (uint)entry.Tail);
            BinaryPrimitives.WriteUInt64LittleEndian(span[16..], entry.Sequence);
            BinaryPrimitives.WriteUInt32LittleEndian(span[24..], (uint)entry.Writes.Count);
            (entry.LogGuid ?? fileLogGuid).TryWriteBytes(span[32..]);
            BinaryPrimitives.WriteUInt64LittleEndian(span[48..], (ulong)fileLength);
            BinaryPrimitives.WriteUInt64LittleEndian(span[56..], (ulong)fileLength);

            var data = 0;
            for (var i = 0; i < entry.Writes.Count; i++)
            {
                var write = entry.Writes[i];
                var descriptor = span.Slice(64 + (32 * i), 32);
                BinaryPrimitives.WriteUInt64LittleEndian(descriptor[16..], (ulong)write.FileOffset);
                BinaryPrimitives.WriteUInt64LittleEndian(descriptor[24..], entry.Sequence);
                if (write.Sector is null)
                {
                    "zero"u8.CopyTo(descriptor);
                    BinaryPrimitives.WriteUInt64LittleEndian(descriptor[8..], (ulong)write.ZeroLength);
                    continue;
                }

                "desc"u8.CopyTo(descriptor);
                write.Sector.AsSpan(Sector - 4, 4).CopyTo(descriptor[4..]);
                write.Sector.AsSpan(0, 8).CopyTo(descriptor[8..]);
                var sector = span.Slice((descriptorSectors + data) * Sector, Sector);
                "data"u8.CopyTo(sector);
                BinaryPrimitives.WriteUInt32LittleEndian(sector[4..], (uint)(entry.Sequence >> 32));
                write.Sector.AsSpan(8, Sector - 12).CopyTo(sector[8..]);
                BinaryPrimitives.WriteUInt32LittleEndian(sector[(Sector - 4)..], (uint)entry.Sequence);
                data++;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(span[4..], VhdxMetadata.Crc32C(span, skipChecksumField: true));
            if (entry.Corrupt)
            {
                span[3000] ^= 0xFF; // padding: only the checksum notices
            }

            return bytes;
        }

        private void Header(Span<byte> header, ulong sequence, Guid logGuid, bool corrupt)
        {
            "head"u8.CopyTo(header);
            BinaryPrimitives.WriteUInt64LittleEndian(header[8..], sequence);
            Guid.NewGuid().TryWriteBytes(header[16..]);
            Guid.NewGuid().TryWriteBytes(header[32..]);
            logGuid.TryWriteBytes(header[48..]);
            BinaryPrimitives.WriteUInt16LittleEndian(header[64..], LogVersion);
            BinaryPrimitives.WriteUInt16LittleEndian(header[66..], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(header[68..], LogLength);
            BinaryPrimitives.WriteUInt64LittleEndian(header[72..], LogOffset);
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

        var error = Assert.IsType<HyperVError>((await cache.GetAsync(Path, DateTime.UnixEpoch, CancellationToken.None)).Value);
        Assert.EndsWith("(reading the size from the file instead: the VHDX has a log to replay)", error.Message, StringComparison.Ordinal);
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
