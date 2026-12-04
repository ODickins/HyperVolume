using System.Text;
using Serilog.Events;

namespace HyperVolume.Agent.Logs;

/// <summary>
/// One entry of one log file: its first line (<see cref="Header"/>, null when it didn't parse) and continuation lines,
/// where it sits in the file (bytes, for reading it back), and where it sorts (<see cref="SortTicks"/>: the header's
/// instant in UTC ticks; for lines before a file's first header, that header's instant; for a file with no header at
/// all, its last-write time). <see cref="FollowsPrevious"/>: it has no time of its own and stays right after the
/// previous entry of its file.
/// </summary>
public sealed record LogEntry(
    LogFile File,
    int FileIndex,
    long Offset,
    int Length,
    LogHeader? Header,
    IReadOnlyList<string> Lines,
    long SortTicks,
    bool FollowsPrevious)
{
    public LogEventLevel? Level => Header?.Level;
}

/// <summary>A file that couldn't be read (access denied, or another I/O error); a deleted file is skipped silently.</summary>
public sealed record LogFileProblem(LogFile File, bool Denied, string Reason);

/// <summary>
/// What the readers of one view share: the bytes read so far (every line, matching or not; for the progress line, which
/// <see cref="Progress"/> gets about every MB) and Ctrl+C, checked for every line read, so a narrow filter still stops
/// at once.
/// </summary>
public sealed class LogReadProgress(CancellationToken cancellation = default, Action<long>? progress = null)
{
    private const long ReportEvery = 1024 * 1024;
    private long _nextReport = ReportEvery;

    public long Bytes { get; private set; }

    public CancellationToken Cancellation { get; } = cancellation;

    internal void Read(int bytes)
    {
        Cancellation.ThrowIfCancellationRequested();
        Bytes += bytes;
        if (Bytes >= _nextReport)
        {
            _nextReport = Bytes + ReportEvery;
            progress?.Invoke(Bytes);
        }
    }
}

/// <summary>
/// Reads lines of a UTF-8 file between two byte offsets, with each line's offset and length in bytes (for reading an
/// entry back later). Skips a BOM at offset 0; invalid bytes become U+FFFD (never an exception); a trailing <c>\r</c>
/// is dropped. With <c>completeLinesOnly</c>, a last line without <c>\n</c> isn't returned (a follower reads it once
/// it is complete).
/// </summary>
internal sealed class LogLineReader
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly Stream _stream;
    private readonly long _end;
    private readonly bool _completeLinesOnly;
    private byte[] _buffer = new byte[64 * 1024];
    private int _start;
    private int _count;
    private long _bufferOffset;
    private bool _eof;

    public LogLineReader(Stream stream, long start, long end, bool completeLinesOnly)
    {
        _stream = stream;
        _end = end;
        _completeLinesOnly = completeLinesOnly;
        _stream.Seek(start, SeekOrigin.Begin);
        _bufferOffset = start;
        Position = start;
        if (start == 0)
        {
            Fill();
            if (_count >= 3 && _buffer[0] == 0xEF && _buffer[1] == 0xBB && _buffer[2] == 0xBF)
            {
                _start = 3;
                Position = 3;
            }
        }
    }

    /// <summary>The offset after the last line returned.</summary>
    public long Position { get; private set; }

    public bool TryRead(out string text, out long offset, out int length)
    {
        var searched = 0;
        while (true)
        {
            var newline = Array.IndexOf(_buffer, (byte)'\n', _start + searched, _count - searched);
            if (newline >= 0)
            {
                var lineLength = newline - _start + 1;
                return Take(lineLength, lineLength - 1, out text, out offset, out length);
            }

            searched = _count;
            if (!_eof && Fill())
            {
                continue;
            }

            if (_count > 0 && !_completeLinesOnly)
            {
                return Take(_count, _count, out text, out offset, out length);
            }

            text = "";
            offset = Position;
            length = 0;
            return false;
        }
    }

    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        while (bytes.Length > 0 && (bytes[^1] == (byte)'\r' || bytes[^1] == (byte)'\n'))
        {
            bytes = bytes[..^1];
        }

        return Utf8.GetString(bytes);
    }

    private bool Take(int byteCount, int contentCount, out string text, out long offset, out int length)
    {
        text = Decode(_buffer.AsSpan(_start, contentCount));
        offset = _bufferOffset + _start;
        length = byteCount;
        _start += byteCount;
        _count -= byteCount;
        Position = offset + byteCount;
        return true;
    }

    /// <summary>Reads more into the buffer (compacting or growing it). False at the end.</summary>
    private bool Fill()
    {
        if (_start > 0)
        {
            Buffer.BlockCopy(_buffer, _start, _buffer, 0, _count);
            _bufferOffset += _start;
            _start = 0;
        }

        if (_count == _buffer.Length)
        {
            Array.Resize(ref _buffer, _buffer.Length * 2);
        }

        var wanted = (int)Math.Min(_buffer.Length - _count, _end - (_bufferOffset + _count));
        if (wanted <= 0)
        {
            _eof = true;
            return false;
        }

        var read = _stream.Read(_buffer, _count, wanted);
        if (read <= 0)
        {
            _eof = true;
            return false;
        }

        _count += read;
        return true;
    }
}

/// <summary>
/// Reads one log file's entries in file order, up to the length of the file <strong>as its open handle reports it</strong>
/// (not the directory listing's size, which NTFS updates lazily while another process holds the file open), or up to a
/// given end. The file's format is decided by its first header line (see <see cref="LogFormat"/>). Lines before the first header form one entry sorted at that header's instant; a file with no header at all is shown
/// line by line, as one block at its last-write time.
/// </summary>
internal sealed class LogFileReader
{
    private readonly Func<Stream> _open;
    private readonly TimeZoneInfo _zone;
    private readonly long? _end;
    private readonly bool _completeLinesOnly;
    private readonly LogReadProgress? _progress;

    /// <param name="end">Where to stop; null = the file's length when it is opened (a snapshot).</param>
    public LogFileReader(LogFile file, int fileIndex, Func<Stream> open, TimeZoneInfo zone, long? end = null, bool completeLinesOnly = false, LogReadProgress? progress = null)
    {
        File = file;
        FileIndex = fileIndex;
        _open = open;
        _zone = zone;
        _end = end;
        _completeLinesOnly = completeLinesOnly;
        _progress = progress;
    }

    /// <summary>The file's length when it was opened (null until then, or when it couldn't be).</summary>
    public long? OpenedLength { get; private set; }

    public LogFile File { get; }

    public int FileIndex { get; }

    /// <summary>The file's format after the lines read so far.</summary>
    public LogFormat Format { get; private set; }

    /// <summary>The offset after the last line read.</summary>
    public long Position { get; private set; }

    /// <summary>The last entry with a header (an entry still being written may continue in the file).</summary>
    public LogEntry? LastEntry { get; private set; }

    /// <summary>Set when the file couldn't be read.</summary>
    public LogFileProblem? Problem { get; private set; }

    /// <summary>Opens the file; null (and <see cref="Problem"/> set, unless it was deleted) when it can't be.</summary>
    private Stream? TryOpen()
    {
        try
        {
            return _open();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            Problem = new LogFileProblem(File, Denied: true, ex.Message);
            return null;
        }
        catch (IOException ex)
        {
            Problem = new LogFileProblem(File, Denied: false, ex.Message);
            return null;
        }
    }

    /// <summary>The file's entries, in file order.</summary>
    public IEnumerable<LogEntry> Entries()
    {
        using var stream = TryOpen();
        if (stream is null)
        {
            yield break;
        }

        OpenedLength = stream.Length;
        var end = _end ?? OpenedLength.Value;

        // Where does the first header sit? Usually line 1: only a preamble (or a file with no header) costs a scan.
        var scan = new LogLineReader(stream, 0, end, _completeLinesOnly);
        long? firstHeaderTicks = null;
        var preambleLines = 0;
        while (scan.TryRead(out var text, out _, out _))
        {
            _progress?.Cancellation.ThrowIfCancellationRequested();
            if (LogLineParser.Parse(text, LogFormat.Unknown, _zone, out _) is { } first)
            {
                firstHeaderTicks = first.Timestamp.UtcTicks;
                break;
            }

            preambleLines++;
        }

        var reader = new LogLineReader(stream, 0, end, _completeLinesOnly);
        if (firstHeaderTicks is null)
        {
            // No header anywhere: line by line, one block at the file's last-write time.
            var blockTicks = File.LastWriteUtc.Ticks;
            var firstLine = true;
            while (reader.TryRead(out var text, out var offset, out var length))
            {
                _progress?.Read(length);
                Position = reader.Position;
                yield return new LogEntry(File, FileIndex, offset, length, null, [text], blockTicks, FollowsPrevious: !firstLine);
                firstLine = false;
            }

            Position = reader.Position;
            yield break;
        }

        var lines = new List<string>();
        long entryOffset = 0;
        var entryLength = 0;
        LogHeader? header = null;
        var format = LogFormat.Unknown;
        var lineNumber = 0;
        while (reader.TryRead(out var text, out var offset, out var length))
        {
            _progress?.Read(length);
            var parsed = lineNumber < preambleLines ? null : LogLineParser.Parse(text, format, _zone, out format);
            lineNumber++;
            if (parsed is not null)
            {
                if (lines.Count > 0)
                {
                    yield return Complete();
                }

                header = parsed;
                entryOffset = offset;
                entryLength = 0;
            }
            else if (lines.Count == 0)
            {
                entryOffset = offset;
            }

            lines.Add(text);
            entryLength = (int)Math.Min(int.MaxValue, (long)entryLength + length);
            Position = reader.Position;
            Format = format;
        }

        if (lines.Count > 0)
        {
            yield return Complete();
        }

        Position = reader.Position;

        LogEntry Complete()
        {
            var entry = new LogEntry(File, FileIndex, entryOffset, entryLength, header, lines.ToArray(),
                header?.Timestamp.UtcTicks ?? firstHeaderTicks ?? 0, FollowsPrevious: false);
            if (header is not null)
            {
                LastEntry = entry;
            }

            lines.Clear();
            header = null;
            return entry;
        }
    }

    /// <summary>
    /// The instant of the last header in the file, found by scanning back from the end (the last 64 KB, then further
    /// back until one is found). <paramref name="format"/> is the file's format (from its first header).
    /// </summary>
    public static LogHeader? LastHeader(Stream stream, long length, LogFormat format, TimeZoneInfo zone)
    {
        const int Chunk = 64 * 1024;
        var window = (long)Chunk;
        while (true)
        {
            var start = Math.Max(0, length - window);
            var reader = new LogLineReader(stream, start, length, completeLinesOnly: false);
            var skipFirst = start > 0;
            LogHeader? last = null;
            while (reader.TryRead(out var text, out _, out _))
            {
                if (skipFirst)
                {
                    // Partial: starts before the window.
                    skipFirst = false;
                    continue;
                }

                if (Parse(text) is { } header)
                {
                    last = header;
                }
            }

            if (last is not null || start == 0)
            {
                return last;
            }

            window *= 2;
        }

        LogHeader? Parse(string text) => LogLineParser.Parse(text, format, zone, out _);
    }
}
