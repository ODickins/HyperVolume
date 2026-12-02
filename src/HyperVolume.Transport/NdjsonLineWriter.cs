namespace HyperVolume.Transport;

public static class NdjsonLineWriter
{
    /// <summary>Writes one message followed by <c>\n</c> in a single write, then flushes.</summary>
    public static async ValueTask WriteLineAsync(Stream stream, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (message.Span.Contains((byte)'\n'))
        {
            throw new ArgumentException("A message must not contain a newline.", nameof(message));
        }

        var frame = new byte[message.Length + 1];
        message.CopyTo(frame);
        frame[^1] = (byte)'\n';
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
