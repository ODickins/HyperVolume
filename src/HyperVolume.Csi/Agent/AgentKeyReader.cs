using System.Text;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Agent;

public union AgentKeyReadResult(AuthKey, AgentKeyUnavailable);

/// <summary>
/// Reads the pool key (<c>authKey</c>) from the mounted Secret file (<c>--key-file</c>) on every request, so a rotated
/// Secret is picked up without a restart (design §8). The key is never logged, nor any part of it; failure messages
/// never quote the file's content. Also owns the process-wide limit on <c>invalidKey</c> retries.
/// </summary>
public sealed class AgentKeyReader(string path, TimeProvider timeProvider, TimeSpan invalidKeyRetryInterval)
{
    /// <summary>A pool key is a short token; anything bigger isn't one (and isn't read).</summary>
    public const int MaxFileBytes = 4096;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly Lock _gate = new();
    private long? _lastInvalidKeyRetry;

    public string Path { get; } = path;

    /// <summary>Reads the key now. Trailing line breaks are trimmed (a Secret made with <c>echo</c> ends with one).</summary>
    public AgentKeyReadResult Read()
    {
        byte[] bytes;
        try
        {
            using var file = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            if (file.Length > MaxFileBytes)
            {
                return Unavailable($"is larger than {MaxFileBytes} bytes, so it isn't a key");
            }

            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return Unavailable("does not exist (is the hypervolume-auth Secret mounted?)");
        }
        catch (UnauthorizedAccessException)
        {
            return Unavailable("can't be read: permission denied");
        }
        catch (Exception e) when (e is IOException or EndOfStreamException)
        {
            // The exception's own message isn't used: keep anything read out of the reply and the logs.
            return Unavailable($"can't be read ({e.GetType().Name})");
        }

        string text;
        try
        {
            text = StrictUtf8.GetString(bytes).TrimEnd('\n', '\r');
        }
        catch (DecoderFallbackException)
        {
            return Unavailable("isn't UTF-8 text");
        }

        if (text.Length == 0)
        {
            return Unavailable("is empty");
        }

        return new AuthKey(text);
    }

    /// <summary>
    /// True if the caller may re-read the key and retry a request the agent refused with <c>invalidKey</c>: at most once
    /// per <c>invalidKeyRetryInterval</c> per process, so a wrong Secret can't loop against the agent's close after
    /// three failed requests on a connection.
    /// </summary>
    public bool TryBeginInvalidKeyRetry()
    {
        lock (_gate)
        {
            var now = timeProvider.GetTimestamp();
            if (_lastInvalidKeyRetry is { } last && timeProvider.GetElapsedTime(last, now) < invalidKeyRetryInterval)
            {
                return false;
            }

            _lastInvalidKeyRetry = now;
            return true;
        }
    }

    private AgentKeyUnavailable Unavailable(string reason) => new($"The agent key file {Path} {reason}.");
}
