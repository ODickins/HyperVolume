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
/// shared reading. Read-only: opened with <see cref="FileShare.ReadWrite"/> | <see cref="FileShare.Delete"/>, a few
/// kilobytes read, nothing written.
/// <para>
/// Only a consistent file is trusted: the file type signature, a current header with a valid CRC-32C and no log to
/// replay (an empty <c>LogGuid</c>; a pending log can hold metadata changes not yet written in place), the same header
/// sequence number before and after the metadata is read (no update in between), a valid region table with exactly
/// one metadata region, and a Virtual Disk Size item that is a positive multiple of 512. Anything else is reported as
/// a problem, never guessed: quota usage must be exact.
/// </para>
/// </summary>
public static class VhdxMetadata
{
    private const int KiB = 1024;
    private const long HeaderOffset1 = 64 * KiB;
    private const long HeaderOffset2 = 128 * KiB;
    private const int HeaderSize = 4 * KiB;
    private const long RegionTableOffset1 = 192 * KiB;
    private const long RegionTableOffset2 = 256 * KiB;
    private const int RegionTableSize = 64 * KiB;
    private const int MaxRegionEntries = 2047;
    private const int MetadataTableSize = 64 * KiB;
    private const int MaxMetadataEntries = 2047;

    /// <summary>The largest virtual size a VHDX can have (64 TiB).</summary>
    public const long MaxVirtualSize = 64L * KiB * KiB * KiB * KiB;

    private static readonly byte[] FileSignature = "vhdxfile"u8.ToArray();
    private const uint HeaderSignature = 0x64616568; // "head"
    private const uint RegionSignature = 0x69676572; // "regi"
    private const ulong MetadataSignature = 0x617461646174656D; // "metadata"

    public static readonly Guid MetadataRegionId = new("8B7CA206-4790-4B9A-B8FE-575F050F886E");
    public static readonly Guid VirtualDiskSizeItemId = new("2FA54224-CD1B-4876-B211-5DBED83BF4B8");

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
            if (!ReadAt(stream, 0, signature) || !signature.AsSpan().SequenceEqual(FileSignature))
            {
                return VhdxSizeRead.Failed("not a VHDX file (no 'vhdxfile' signature)");
            }

            if (CurrentHeader(stream) is not { } before)
            {
                return VhdxSizeRead.Failed("neither VHDX header is valid");
            }

            if (before.LogGuid != Guid.Empty)
            {
                return VhdxSizeRead.Failed("the VHDX has a log to replay (it may be in the middle of a metadata update)");
            }

            var region = MetadataRegion(stream);
            if (region.Problem is not null)
            {
                return VhdxSizeRead.Failed(region.Problem);
            }

            var size = VirtualDiskSize(stream, region.Offset, region.Length);
            if (size.Problem is not null)
            {
                return size;
            }

            if (CurrentHeader(stream) is not { } after || after.SequenceNumber != before.SequenceNumber || after.LogGuid != Guid.Empty)
            {
                return VhdxSizeRead.Failed("the VHDX header changed while it was being read");
            }

            return size;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return VhdxSizeRead.Failed($"the file can't be read: {ex.Message}");
        }
    }

    private readonly record struct Header(ulong SequenceNumber, Guid LogGuid);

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
        if (!ReadAt(stream, offset, buffer)
            || BinaryPrimitives.ReadUInt32LittleEndian(buffer) != HeaderSignature
            || !ChecksumValid(buffer))
        {
            return null;
        }

        return new Header(BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(8)), new Guid(buffer.AsSpan(48, 16)));
    }

    private readonly record struct Region(long Offset, uint Length, string? Problem);

    private static Region MetadataRegion(Stream stream)
    {
        var table = ReadRegionTable(stream, RegionTableOffset1) ?? ReadRegionTable(stream, RegionTableOffset2);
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
            { Offset: < 1024 * KiB } or { Length: < MetadataTableSize } => new Region(0, 0, "the VHDX metadata region is out of bounds"),
            _ when found.Value.Offset % (1024 * KiB) != 0 => new Region(0, 0, "the VHDX metadata region isn't 1 MiB aligned"),
            _ => found.Value,
        };
    }

    private static byte[]? ReadRegionTable(Stream stream, long offset)
    {
        var buffer = new byte[RegionTableSize];
        if (!ReadAt(stream, offset, buffer)
            || BinaryPrimitives.ReadUInt32LittleEndian(buffer) != RegionSignature
            || BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(8)) > MaxRegionEntries
            || !ChecksumValid(buffer))
        {
            return null;
        }

        return buffer;
    }

    private static VhdxSizeRead VirtualDiskSize(Stream stream, long regionOffset, uint regionLength)
    {
        var table = new byte[MetadataTableSize];
        if (!ReadAt(stream, regionOffset, table) || BinaryPrimitives.ReadUInt64LittleEndian(table) != MetadataSignature)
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
            if (!ReadAt(stream, regionOffset + itemOffset, value))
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
    private static bool ChecksumValid(byte[] buffer)
    {
        var stored = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(4));
        return Crc32C(buffer, skipChecksumField: true) == stored;
    }

    /// <summary>CRC-32C as [MS-VHDX] uses it; with <paramref name="skipChecksumField"/>, bytes 4..8 count as zero.</summary>
    public static uint Crc32C(ReadOnlySpan<byte> data, bool skipChecksumField = false)
    {
        var crc = uint.MaxValue;
        for (var i = 0; i < data.Length; i++)
        {
            crc = BitOperations.Crc32C(crc, skipChecksumField && i is >= 4 and < 8 ? (byte)0 : data[i]);
        }

        return ~crc;
    }

    private static bool ReadAt(Stream stream, long offset, byte[] buffer)
    {
        if (offset < 0 || offset + buffer.Length > stream.Length)
        {
            return false;
        }

        stream.Position = offset;
        stream.ReadExactly(buffer);
        return true;
    }
}
