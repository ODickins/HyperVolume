using System.Buffers.Binary;

namespace HyperVolume.Agent.Volumes;

/// <summary>What <see cref="VhdxLog.Read"/> found: the log's writes, or why they can't be trusted (<see cref="Log"/> null).</summary>
public sealed record VhdxLogRead(VhdxLog? Log, string? Problem);

/// <summary>
/// The writes of a VHDX log's active sequence ([MS-VHDX] §2.3), laid over the file on read and never written back.
/// The log is a circular buffer of 4 KiB-aligned entries; each entry has a header ("loge", a CRC-32C over the whole
/// entry), descriptors ("desc" for a 4 KiB sector of data, "zero" for a range of zeros) and one "data" sector per data
/// descriptor. The active sequence is the valid sequence (contiguous entries with consecutive sequence numbers whose
/// head's <c>Tail</c> names one of its entries) with the highest sequence number; replaying it from its tail to its head
/// gives what the file's metadata says once Hyper-V has flushed it.
/// </summary>
public sealed class VhdxLog
{
    private const int Sector = 4 * 1024;
    private const int MiB = 1024 * 1024;
    private const int EntryHeaderSize = 64;
    private const int DescriptorSize = 32;

    /// <summary>The largest log read (a VHDX's log is 1 MiB by default).</summary>
    public const long MaxLogLength = 32L * MiB;

    private const uint EntrySignature = 0x65676F6C; // "loge"
    private const uint DataDescriptorSignature = 0x63736564; // "desc"
    private const uint ZeroDescriptorSignature = 0x6F72657A; // "zero"
    private const uint DataSectorSignature = 0x61746164; // "data"

    /// <summary>No log: reads see the file as it is.</summary>
    public static readonly VhdxLog Empty = new([], 0, -1);

    private readonly IReadOnlyList<Write> _writes;

    private VhdxLog(IReadOnlyList<Write> writes, ulong headSequence, long headPosition)
    {
        _writes = writes;
        HeadSequence = headSequence;
        HeadPosition = headPosition;
    }

    /// <summary>The sequence number of the active sequence's head entry.</summary>
    public ulong HeadSequence { get; }

    /// <summary>Where the head entry is in the log (bytes from its start).</summary>
    public long HeadPosition { get; }

    /// <summary>The number of replayed writes (sectors of data and ranges of zeros).</summary>
    public int WriteCount => _writes.Count;

    private sealed record Write(long FileOffset, long Length, byte[]? Data);

    private sealed record Entry(long Position, long Length, long Tail, ulong Sequence, ulong FlushedFileOffset, IReadOnlyList<Write> Writes);

    /// <summary>Reads <paramref name="buffer"/> from <paramref name="offset"/>, with the log's writes laid over it.</summary>
    public bool ReadAt(Stream stream, long offset, byte[] buffer)
    {
        if (!ReadRaw(stream, offset, buffer))
        {
            return false;
        }

        foreach (var write in _writes)
        {
            var start = Math.Max(offset, write.FileOffset);
            var end = Math.Min(offset + buffer.Length, write.FileOffset + write.Length);
            if (start >= end)
            {
                continue;
            }

            var target = buffer.AsSpan((int)(start - offset), (int)(end - start));
            if (write.Data is null)
            {
                target.Clear();
            }
            else
            {
                write.Data.AsSpan((int)(start - write.FileOffset), (int)(end - start)).CopyTo(target);
            }
        }

        return true;
    }

    /// <summary>Reads <paramref name="buffer"/> from <paramref name="offset"/> as the file holds it; false past the end.</summary>
    public static bool ReadRaw(Stream stream, long offset, byte[] buffer)
    {
        if (offset < 0 || offset + buffer.Length > stream.Length)
        {
            return false;
        }

        stream.Position = offset;
        stream.ReadExactly(buffer);
        return true;
    }

    /// <summary>Reads the log the current header describes and finds its active sequence.</summary>
    public static VhdxLogRead Read(Stream stream, ulong logOffset, uint logLength, Guid logGuid, ushort logVersion)
    {
        if (logVersion != 0)
        {
            return Failed($"the VHDX log has an unknown version {logVersion}");
        }

        if (logOffset < MiB || logOffset % MiB != 0 || logOffset > long.MaxValue / 2 || logLength == 0 || logLength % MiB != 0 || logLength > MaxLogLength)
        {
            return Failed("the VHDX log is out of bounds");
        }

        var log = new byte[logLength];
        if (!ReadRaw(stream, (long)logOffset, log))
        {
            return Failed("the VHDX log is out of bounds");
        }

        var entries = new Dictionary<long, Entry>();
        for (long position = 0; position < log.Length; position += Sector)
        {
            if (ParseEntry(log, position, logGuid) is { } entry)
            {
                entries[position] = entry;
            }
        }

        List<Entry>? active = null;
        foreach (var start in entries.Values)
        {
            var chain = new List<Entry> { start };
            var covered = start.Length;
            while (true)
            {
                var last = chain[^1];
                if (!entries.TryGetValue((last.Position + last.Length) % log.Length, out var next)
                    || next.Sequence != last.Sequence + 1
                    || covered + next.Length > log.Length)
                {
                    break;
                }

                chain.Add(next);
                covered += next.Length;
            }

            var head = chain[^1];
            var tail = chain.FindIndex(e => e.Position == head.Tail);
            if (tail >= 0 && (active is null || head.Sequence > active[^1].Sequence))
            {
                active = chain.GetRange(tail, chain.Count - tail);
            }
        }

        if (active is null)
        {
            return Failed("the VHDX log has no valid sequence to replay");
        }

        if ((ulong)stream.Length < active[^1].FlushedFileOffset)
        {
            return Failed("the VHDX file is shorter than its log says it should be");
        }

        return new VhdxLogRead(new VhdxLog(active.SelectMany(e => e.Writes).ToList(), active[^1].Sequence, active[^1].Position), null);
    }

    private static VhdxLogRead Failed(string problem) => new(null, problem);

    /// <summary>The entry starting at <paramref name="position"/>, or null when there isn't a valid one there.</summary>
    private static Entry? ParseEntry(byte[] log, long position, Guid logGuid)
    {
        var header = Circular(log, position, EntryHeaderSize);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != EntrySignature)
        {
            return null;
        }

        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
        var tail = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
        if (length == 0 || length % Sector != 0 || length > log.Length || tail % Sector != 0 || tail >= log.Length
            || new Guid(header.AsSpan(32, 16)) != logGuid)
        {
            return null;
        }

        var entry = Circular(log, position, (int)length);
        if (!VhdxMetadata.ChecksumValid(entry))
        {
            return null;
        }

        var sequence = BinaryPrimitives.ReadUInt64LittleEndian(entry.AsSpan(16));
        var count = BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(24));
        var descriptorSectors = (EntryHeaderSize + ((long)count * DescriptorSize) + Sector - 1) / Sector;
        if (descriptorSectors * Sector > length)
        {
            return null;
        }

        var writes = new List<Write>();
        var dataSectors = 0L;
        for (var i = 0; i < count; i++)
        {
            var descriptor = entry.AsSpan(EntryHeaderSize + (i * DescriptorSize), DescriptorSize);
            var fileOffset = BinaryPrimitives.ReadUInt64LittleEndian(descriptor[16..]);
            if (BinaryPrimitives.ReadUInt64LittleEndian(descriptor[24..]) != sequence || fileOffset % Sector != 0 || fileOffset > long.MaxValue / 2)
            {
                return null;
            }

            switch (BinaryPrimitives.ReadUInt32LittleEndian(descriptor))
            {
                case ZeroDescriptorSignature:
                    var zeroLength = BinaryPrimitives.ReadUInt64LittleEndian(descriptor[8..]);
                    if (zeroLength == 0 || zeroLength % Sector != 0 || zeroLength > long.MaxValue / 2)
                    {
                        return null;
                    }

                    writes.Add(new Write((long)fileOffset, (long)zeroLength, null));
                    break;

                case DataDescriptorSignature:
                    var sectorStart = (descriptorSectors + dataSectors) * Sector;
                    if (sectorStart + Sector > length)
                    {
                        return null;
                    }

                    var sector = entry.AsSpan((int)sectorStart, Sector);
                    var sectorSequence = ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(sector[4..]) << 32) | BinaryPrimitives.ReadUInt32LittleEndian(sector[(Sector - 4)..]);
                    if (BinaryPrimitives.ReadUInt32LittleEndian(sector) != DataSectorSignature || sectorSequence != sequence)
                    {
                        return null;
                    }

                    // The sector as written: the descriptor keeps its first 8 and last 4 bytes, the data sector the rest.
                    var data = new byte[Sector];
                    descriptor.Slice(8, 8).CopyTo(data);
                    sector[8..(Sector - 4)].CopyTo(data.AsSpan(8));
                    descriptor.Slice(4, 4).CopyTo(data.AsSpan(Sector - 4));
                    writes.Add(new Write((long)fileOffset, Sector, data));
                    dataSectors++;
                    break;

                default:
                    return null;
            }
        }

        if ((descriptorSectors + dataSectors) * Sector > length)
        {
            return null;
        }

        return new Entry(position, length, tail, sequence, BinaryPrimitives.ReadUInt64LittleEndian(entry.AsSpan(48)), writes);
    }

    /// <summary><paramref name="length"/> bytes of the circular log from <paramref name="position"/>, wrapping at its end.</summary>
    private static byte[] Circular(byte[] log, long position, int length)
    {
        var bytes = new byte[length];
        var first = (int)Math.Min(length, log.Length - position);
        log.AsSpan((int)position, first).CopyTo(bytes);
        log.AsSpan(0, length - first).CopyTo(bytes.AsSpan(first));
        return bytes;
    }
}
