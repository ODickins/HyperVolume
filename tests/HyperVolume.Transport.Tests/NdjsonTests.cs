using System.Text;

namespace HyperVolume.Transport.Tests;

public class NdjsonTests
{
    /// <summary>Returns at most <c>chunk</c> bytes per read, to exercise lines split across reads.</summary>
    private sealed class ChunkedStream(byte[] data, int chunk) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(chunk, buffer.Length)], cancellationToken);
    }

    private static NdjsonLineReader Reader(string text, int max = 64, int chunk = int.MaxValue) =>
        new(new ChunkedStream(Encoding.UTF8.GetBytes(text), chunk), max);

    private static async Task<string> ReadLine(NdjsonLineReader reader)
    {
        var result = await reader.ReadLineAsync(CancellationToken.None);
        return Encoding.UTF8.GetString(Assert.IsType<LineRead>(result.Value).Bytes.Span);
    }

    private static async Task AssertEnd(NdjsonLineReader reader) =>
        Assert.IsType<EndOfStream>((await reader.ReadLineAsync(CancellationToken.None)).Value);

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ReadsMultipleLines(int chunk)
    {
        var reader = Reader("{\"a\":1}\n{\"b\":2}\r\n", chunk: chunk);

        Assert.Equal("{\"a\":1}", await ReadLine(reader));
        Assert.Equal("{\"b\":2}", await ReadLine(reader));
        await AssertEnd(reader);
    }

    [Fact]
    public async Task UnterminatedFinalLine_IsReturned()
    {
        var reader = Reader("first\nlast");

        Assert.Equal("first", await ReadLine(reader));
        Assert.Equal("last", await ReadLine(reader));
        await AssertEnd(reader);
    }

    [Fact]
    public async Task EmptyStream_IsEndOfStream()
    {
        await AssertEnd(Reader(""));
    }

    [Fact]
    public async Task EmptyLine_IsReturnedAsEmpty()
    {
        var reader = Reader("\nx\n");

        Assert.Equal("", await ReadLine(reader));
        Assert.Equal("x", await ReadLine(reader));
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(5)]
    public async Task LineOfExactlyMax_IsAccepted(int chunk)
    {
        var line = new string('x', 16);

        Assert.Equal(line, await ReadLine(Reader(line + "\r\n", max: 16, chunk: chunk)));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("")]
    public async Task LineOverMax_IsTooLong(string terminator)
    {
        var reader = Reader(new string('x', 17) + terminator, max: 16);

        var result = await reader.ReadLineAsync(CancellationToken.None);

        Assert.Equal(16, Assert.IsType<LineTooLong>(result.Value).MaxBytes);
    }

    [Fact]
    public async Task HugeLineWithoutNewline_IsTooLongWithoutReadingItAll()
    {
        var reader = Reader(new string('x', 10_000), max: 16, chunk: 4);

        Assert.IsType<LineTooLong>((await reader.ReadLineAsync(CancellationToken.None)).Value);
    }

    [Fact]
    public async Task ManySmallLines_ExceedingBufferInTotal_AllRead()
    {
        var lines = Enumerable.Range(0, 100).Select(i => $"line{i}").ToArray();
        var reader = Reader(string.Join('\n', lines) + "\n", max: 16, chunk: 7);

        foreach (var expected in lines)
        {
            Assert.Equal(expected, await ReadLine(reader));
        }

        await AssertEnd(reader);
    }

    [Fact]
    public async Task Cancellation_IsObserved()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var reader = new NdjsonLineReader(new BlockingStream(), 16);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.ReadLineAsync(cts.Token));
    }

    [Fact]
    public async Task Writer_AppendsNewline()
    {
        using var stream = new MemoryStream();

        await NdjsonLineWriter.WriteLineAsync(stream, "{\"a\":1}"u8.ToArray(), CancellationToken.None);

        Assert.Equal("{\"a\":1}\n", Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Fact]
    public async Task Writer_RejectsEmbeddedNewline()
    {
        using var stream = new MemoryStream();

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await NdjsonLineWriter.WriteLineAsync(stream, "a\nb"u8.ToArray(), CancellationToken.None));
    }

    private sealed class BlockingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
