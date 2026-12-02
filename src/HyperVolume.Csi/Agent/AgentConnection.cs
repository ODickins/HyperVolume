using System.Net.Sockets;
using HyperVolume.Protocol;
using HyperVolume.Transport;

namespace HyperVolume.Csi.Agent;

/// <summary>The connection closed or failed before a reply arrived (EOF, reset, I/O error).</summary>
public sealed record ConnectionLost(string Message);

/// <summary>A reply arrived but couldn't be decoded (too long, not JSON, unknown type).</summary>
public sealed record BadReply(string Message);

public union ConnectionExchangeResult(AgentResponse, ConnectionLost, BadReply);

/// <summary>
/// One connection to the agent: one NDJSON request, then its one reply line (the agent serves a connection one request
/// at a time). Not thread-safe: <see cref="AgentConnectionPool"/> hands it to one request at a time. The bookkeeping
/// properties mirror what the agent tracks for the connection (<c>ConnectionSession</c>, <c>ConnectionAdmission</c>) and
/// are guarded by the pool's lock.
/// </summary>
public sealed class AgentConnection : IDisposable
{
    private readonly Stream _stream;
    private readonly NdjsonLineReader _reader;

    public AgentConnection(long id, Stream stream, long openedAt)
    {
        Id = id;
        _stream = stream;
        _reader = new NdjsonLineReader(stream, ProtocolInfo.MaxMessageBytes);
        OpenedAt = openedAt;
        LastReplyAt = openedAt;
        LastUsedAt = openedAt;
    }

    public long Id { get; }

    public long OpenedAt { get; }

    /// <summary>When the last reply (any) arrived: the agent's 30 s idle timer runs from about then.</summary>
    internal long LastReplyAt { get; set; }

    /// <summary>When the last reply that proves the key was accepted arrived (the agent's 60 s authorisation lapse).</summary>
    internal long? LastAuthorisedAt { get; set; }

    /// <summary>When a request other than a keep-alive last completed (retirement after 2 minutes unused).</summary>
    internal long LastUsedAt { get; set; }

    /// <summary>When the next keep-alive is due while idle.</summary>
    internal long KeepAliveDueAt { get; set; }

    /// <summary>Failed requests so far, counted as the agent counts them (it closes the connection at 3).</summary>
    internal int Failures { get; set; }

    /// <summary>Sends <paramref name="request"/> and reads its reply. Only cancellation throws.</summary>
    public async Task<ConnectionExchangeResult> ExchangeAsync(AgentRequest request, CancellationToken cancellationToken)
    {
        LineReadResult read;
        try
        {
            await NdjsonLineWriter.WriteLineAsync(_stream, ProtocolCodec.Encode(request), cancellationToken).ConfigureAwait(false);
            read = await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
            return new ConnectionLost($"{e.GetType().Name}: {(e as SocketException)?.SocketErrorCode.ToString() ?? (e.InnerException as SocketException)?.SocketErrorCode.ToString() ?? "I/O error"}");
        }

        return read switch
        {
            LineRead line => ProtocolCodec.DecodeResponse(line.Bytes.Span) switch
            {
                AgentResponse response => response,
                ProtocolError error => new BadReply($"undecodable reply ({error.Code})"),
            },
            EndOfStream => new ConnectionLost("the agent closed the connection"),
            LineTooLong tooLong => new BadReply($"reply longer than {tooLong.MaxBytes} bytes"),
        };
    }

    public void Dispose() => _stream.Dispose();
}
