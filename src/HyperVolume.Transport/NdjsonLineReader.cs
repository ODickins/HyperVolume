namespace HyperVolume.Transport;

/// <summary>One complete line, without its terminator.</summary>
public sealed record LineRead(ReadOnlyMemory<byte> Bytes);

/// <summary>The peer closed the stream and no data is left.</summary>
public sealed record EndOfStream;

/// <summary>A line exceeded the size limit. The stream cannot be resynchronised and should be closed.</summary>
public sealed record LineTooLong(int MaxBytes);

public union LineReadResult(LineRead, EndOfStream, LineTooLong);

/// <summary>
/// Reads newline-delimited messages from a stream with a hard per-line size limit.
/// Accepts <c>\n</c> or <c>\r\n</c>. A final unterminated line before end of stream is returned as a line.
/// Not thread-safe: one reader per connection.
/// </summary>
public sealed class NdjsonLineReader
{
    private readonly Stream _stream;
    private readonly int _maxLineBytes;
    private readonly byte[] _buffer;
    private int _start;
    private int _end;
    private int _scanned;
    private bool _eof;

    public NdjsonLineReader(Stream stream, int maxLineBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLineBytes, 1);
        _stream = stream;
        _maxLineBytes = maxLineBytes;

        // Room for a maximum-length line plus "\r\n".
        _buffer = new byte[maxLineBytes + 2];
    }

    public async ValueTask<LineReadResult> ReadLineAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var newline = Array.IndexOf(_buffer, (byte)'\n', _scanned, _end - _scanned);
            if (newline >= 0)
            {
                return TakeLine(newline, consumed: newline - _start + 1);
            }

            _scanned = _end;

            if (_eof)
            {
                return _end > _start ? TakeLine(_end, consumed: _end - _start) : new EndOfStream();
            }

            if (_end - _start > _maxLineBytes + 1)
            {
                return new LineTooLong(_maxLineBytes);
            }

            Compact();
            if (_end == _buffer.Length)
            {
                return new LineTooLong(_maxLineBytes);
            }

            var read = await _stream.ReadAsync(_buffer.AsMemory(_end), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                _eof = true;
            }

            _end += read;
        }
    }

    private LineReadResult TakeLine(int lineEnd, int consumed)
    {
        var length = lineEnd - _start;
        if (length > 0 && _buffer[_start + length - 1] == (byte)'\r')
        {
            length--;
        }

        if (length > _maxLineBytes)
        {
            return new LineTooLong(_maxLineBytes);
        }

        var line = _buffer.AsSpan(_start, length).ToArray();
        _start += consumed;
        _scanned = _start;
        return new LineRead(line);
    }

    private void Compact()
    {
        if (_start == 0)
        {
            return;
        }

        var remaining = _end - _start;
        Buffer.BlockCopy(_buffer, _start, _buffer, 0, remaining);
        _scanned -= _start;
        _start = 0;
        _end = remaining;
    }
}
