using System.Buffers.Binary;
using System.Numerics;

namespace HyperVolume.Agent.Volumes;

/// <summary>The virtual size read from a VHDX file, or why it couldn't be (<see cref="VirtualSizeBytes"/> null).</summary>
public sealed record VhdxSizeRead(long? VirtualSizeBytes, string? Problem)
{
    public static VhdxSizeRead Failed(string problem) => new(null, problem);
}

/// <summary>
/// Reads a VHDX's virtual size straight from the file's metadata region ([MS-VHDX] §2), for when Hyper-V can't open the
/// file. On a failover cluster, <c>GetVirtualHardDiskSettingData</c> on one host fails "being used by another process"
/// while a VM on another host has the disk open (found on the test cluster, 2026-12-13), yet the file still opens for
/// shared reading. Read-only: opened with <see cref="FileShare.ReadWrite"/> | <see cref="FileShare.Delete"/>, nothing
/// written.
/// <para>
/// While a VM has a VHDX open, Hyper-V keeps its metadata log active (a non-empty <c>LogGuid</c> in the header, seen on
/// the test cluster): metadata changes may sit in the log before they are written in place. So, as Hyper-V does when it
/// opens a file (§2.3.3), the log's active sequence is found and its writes are laid over the file before the region
/// table, metadata table and size are read; nothing is written back.
/// </para>
/// <para>
/// Only a consistent file is trusted: the file type signature, a current header with a valid CRC-32C, a valid region
/// table with exactly one metadata region, a Virtual Disk Size item that is a positive multiple of 512, a log (when
/// there is one) with a valid active sequence whose every entry has a valid checksum, and the same header and log head
/// before and after the read (a change in between is read again, a few times). Anything else is reported as a problem,
/// never guessed: quota usage must be exact.
/// </para>
/// </summary>
public static class VhdxMetadata
{
    private const int KiB = 1024;
    private const int MiB = 1024 * KiB;
    private const long HeaderOffset1 = 64 * KiB;
    private const long HeaderOffset2 = 128 * KiB;
    private const int HeaderSize = 4 * KiB;
    private const long RegionTableOffset1 = 192 * KiB;
    private const long RegionTableOffset2 = 256 * KiB;
    private const int RegionTableSize = 64 * KiB;
    private const int MaxRegionEntries = 2047;
    private const int MetadataTableSize = 64 * KiB;
    private const int MaxMetadataEntries = 2047;
    private const int Attempts = 3;

    /// <summary>The largest virtual size a VHDX can have (64 TiB).</summary>
    public const long MaxVirtualSize = 64L * KiB * KiB * KiB * KiB;

    private static readonly byte[] FileSignature = "vhdxfile"u8.ToArray();
    private const uint HeaderSignature = 0x64616568; // "head"
    private const uint RegionSignature = 0x69676572; // "regi"
    private const ulong MetadataSignature = 0x617461646174656D; // "metadata"

    public static readonly Guid MetadataRegionId = new("8B7CA206-4790-4B9A-B8FE-575F050F886E");
    public static readonly Guid VirtualDiskSizeItemId = new("2FA54224-CD1B-4876-B211-5DBED83BF4B8");

    /// <summary>Hyper-V's error message, with why the file couldn't give the size either.</summary>
    public static string WithFileProblem(string hyperVMessage, string fileProblem) =>
        $"{hyperVMessage} (reading the size from the file instead: {fileProblem})";

    /// <summary>Opens <paramref name="path"/> for shared reading and reads its virtual size. Never throws for I/O.</summary>
    public static VhdxSizeRead ReadVirtualSize(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
            return ReadVirtualSize(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return VhdxSizeRead.Failed($"the file can't be opened for reading: {ex.Message}");
        }
    }

    /// <summary>Reads the virtual size from a seekable stream holding a VHDX file.</summary>
    public static VhdxSizeRead ReadVirtualSize(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        try
        {
            var signature = new byte[8];
            if (!VhdxLog.ReadRaw(stream, 0, signature) || !signature.AsSpan().SequenceEqual(FileSignature))
            {
                return VhdxSizeRead.Failed("not a VHDX file (no 'vhdxfile' signature)");
            }

            for (var attempt = 0; attempt < Attempts; attempt++)
            {
                if (ReadOnce(stream) is { } read)
                {
                    return read;
                }
            }

            return VhdxSizeRead.Failed("the VHDX kept changing while it was being read");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return VhdxSizeRead.Failed($"the file can't be read: {ex.Message}");
        }
    }

    /// <summary>One consistent read; null when the header or the log changed during it (read again).</summary>
    private static VhdxSizeRead? ReadOnce(Stream stream)
    {
        if (CurrentHeader(stream) is not { } before)
        {
            return VhdxSizeRead.Failed("neither VHDX header is valid");
        }

        var log = VhdxLog.Empty;
        if (before.LogGuid != Guid.Empty)
        {
            var logRead = VhdxLog.Read(stream, before.LogOffset, before.LogLength, before.LogGuid, before.LogVersion);
            if (logRead.Log is null)
            {
                return VhdxSizeRead.Failed(logRead.Problem!);
            }

            log = logRead.Log;
        }

        var region = MetadataRegion(stream, log);
        var size = region.Problem is null ? VirtualDiskSize(stream, log, region.Offset, region.Length) : VhdxSizeRead.Failed(region.Problem);

        if (CurrentHeader(stream) is not { } after || after != before)
        {
            return null;
        }

        if (before.LogGuid != Guid.Empty)
        {
            var again = VhdxLog.Read(stream, before.LogOffset, before.LogLength, before.LogGuid, before.LogVersion).Log;
            if (again is null || again.HeadSequence != log.HeadSequence || again.HeadPosition != log.HeadPosition)
            {
                return null;
            }
        }

        return size;
    }

    private readonly record struct Header(ulong SequenceNumber, Guid LogGuid, ushort LogVersion, uint LogLength, ulong LogOffset);

    /// <summary>The valid header with the higher sequence number, or null when neither is valid.</summary>
    private static Header? CurrentHeader(Stream stream)
    {
        var first = ReadHeader(stream, HeaderOffset1);
        var second = ReadHeader(stream, HeaderOffset2);
        return (first, second) switch
        {
            ({ } a, { } b) => a.SequenceNumber >= b.SequenceNumber ? a : b,
            ({ } a, null) => a,
            (null, { } b) => b,
            _ => null,
        };
    }

    private static Header? ReadHeader(Stream stream, long offset)
    {
        var buffer = new byte[HeaderSize];
        if (!VhdxLog.ReadRaw(stream, offset, buffer)
            || BinaryPrimitives.ReadUInt32LittleEndian(buffer) != HeaderSignature
            || !ChecksumValid(buffer))
        {
            return null;
        }

        return new Header(
            BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(8)),
            new Guid(buffer.AsSpan(48, 16)),
            BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(64)),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(68)),
            BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(72)));
    }

    private readonly record struct Region(long Offset, uint Length, string? Problem);

    private static Region MetadataRegion(Stream stream, VhdxLog log)
    {
        var table = ReadRegionTable(stream, log, RegionTableOffset1) ?? ReadRegionTable(stream, log, RegionTableOffset2);
        if (table is null)
        {
            return new Region(0, 0, "neither VHDX region table is valid");
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(8));
        Region? found = null;
        for (var i = 0; i < count; i++)
        {
            var entry = table.AsSpan(16 + (i * 32), 32);
            if (new Guid(entry[..16]) != MetadataRegionId)
            {
                continue;
            }

            if (found is not null)
            {
                return new Region(0, 0, "the VHDX region table lists the metadata region twice");
            }

            found = new Region((long)BinaryPrimitives.ReadUInt64LittleEndian(entry[16..]), BinaryPrimitives.ReadUInt32LittleEndian(entry[24..]), null);
        }

        return found switch
        {
            null => new Region(0, 0, "the VHDX has no metadata region"),
            { Offset: < MiB } or { Length: < MetadataTableSize } => new Region(0, 0, "the VHDX metadata region is out of bounds"),
            _ when found.Value.Offset % MiB != 0 => new Region(0, 0, "the VHDX metadata region isn't 1 MiB aligned"),
            _ => found.Value,
        };
    }

    private static byte[]? ReadRegionTable(Stream stream, VhdxLog log, long offset)
    {
        var buffer = new byte[RegionTableSize];
        if (!log.ReadAt(stream, offset, buffer)
            || BinaryPrimitives.ReadUInt32LittleEndian(buffer) != RegionSignature
            || BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(8)) > MaxRegionEntries
            || !ChecksumValid(buffer))
        {
            return null;
        }

        return buffer;
    }

    private static VhdxSizeRead VirtualDiskSize(Stream stream, VhdxLog log, long regionOffset, uint regionLength)
    {
        var table = new byte[MetadataTableSize];
        if (!log.ReadAt(stream, regionOffset, table) || BinaryPrimitives.ReadUInt64LittleEndian(table) != MetadataSignature)
        {
            return VhdxSizeRead.Failed("the VHDX metadata table is missing");
        }

        var count = BinaryPrimitives.ReadUInt16LittleEndian(table.AsSpan(10));
        if (count > MaxMetadataEntries)
        {
            return VhdxSizeRead.Failed("the VHDX metadata table is invalid");
        }

        for (var i = 0; i < count; i++)
        {
            var entry = table.AsSpan(32 + (i * 32), 32);
            if (new Guid(entry[..16]) != VirtualDiskSizeItemId)
            {
                continue;
            }

            var itemOffset = BinaryPrimitives.ReadUInt32LittleEndian(entry[16..]);
            var itemLength = BinaryPrimitives.ReadUInt32LittleEndian(entry[20..]);
            if (itemLength != 8 || itemOffset < MetadataTableSize || (ulong)itemOffset + itemLength > regionLength)
            {
                return VhdxSizeRead.Failed("the VHDX virtual disk size item is out of bounds");
            }

            var value = new byte[8];
            if (!log.ReadAt(stream, regionOffset + itemOffset, value))
            {
                return VhdxSizeRead.Failed("the VHDX virtual disk size item can't be read");
            }

            var size = BinaryPrimitives.ReadUInt64LittleEndian(value);
            return size is 0 or > MaxVirtualSize || size % 512 != 0
                ? VhdxSizeRead.Failed($"the VHDX virtual disk size {size} is invalid")
                : new VhdxSizeRead((long)size, null);
        }

        return VhdxSizeRead.Failed("the VHDX has no virtual disk size item");
    }

    /// <summary>CRC-32C (Castagnoli) of <paramref name="buffer"/> with its checksum field (bytes 4..8) taken as zero.</summary>
    internal static bool ChecksumValid(ReadOnlySpan<byte> buffer)
    {
        var stored = BinaryPrimitives.ReadUInt32LittleEndian(buffer[4..]);
        return Crc32C(buffer, skipChecksumField: true) == stored;
    }

    /// <summary>CRC-32C as [MS-VHDX] uses it; with <paramref name="skipChecksumField"/>, bytes 4..8 count as zero.</summary>
    public static uint Crc32C(ReadOnlySpan<byte> data, bool skipChecksumField = false)
    {
        var crc = uint.MaxValue;
        var i = 0;
        if (skipChecksumField && data.Length >= 8)
        {
            for (; i < 4; i++)
            {
                crc = BitOperations.Crc32C(crc, data[i]);
            }

            crc = BitOperations.Crc32C(crc, 0u);
            i = 8;
        }

        for (; i + 8 <= data.Length; i += 8)
        {
            crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data[i..]));
        }

        for (; i < data.Length; i++)
        {
            crc = BitOperations.Crc32C(crc, data[i]);
        }

        return ~crc;
    }
}
