using System.Text;
using System.Text.Json.Nodes;

namespace HyperVolume.Agent.Support;

/// <summary>
/// What one collector produced, held in memory until it completes (amendment 2): only the orchestrator writes files,
/// through <see cref="SupportWriter"/> (scrubbed). Once the collector's time is up the output is sealed: every later
/// call is refused (a timed-out collector's thread may still be running a synchronous WMI, Event Log or I/O call), so
/// nothing it does afterwards lands in the snapshot. Paths are relative to the snapshot folder, with <c>/</c>.
/// </summary>
public sealed class SupportOutput
{
    private readonly object _gate = new();
    private readonly string _staging;
    private readonly string _scratch;
    private readonly IReadOnlyList<string> _forbidden;
    private readonly IRestrictedFileCreator? _files;
    private readonly List<(string Path, string Text, bool Keep)> _documents = [];
    private readonly List<(string Path, string Temp)> _streams = [];
    private readonly Dictionary<string, int> _streamHits = new(StringComparer.Ordinal);
    private readonly List<MaskedFileRecord> _masked = [];
    private readonly Dictionary<Type, object> _facts = [];
    private readonly List<string> _notes = [];
    private bool _sealed;

    /// <param name="staging">The snapshot's staging folder.</param>
    /// <param name="scratch">
    /// Where <see cref="CreateFile"/> streams to (beside the staging folder, never in it), so a file an abandoned thread
    /// still holds can't block the staging folder's final move (C7); the orchestrator moves it in when the collector ends.
    /// </param>
    /// <param name="forbidden">Folders no file may resolve into (<c>_keys</c>): such a file isn't read at all.</param>
    /// <param name="files">Creates streamed files with the protected DACL at creation (null in tests: a plain file).</param>
    internal SupportOutput(string staging, string? scratch = null, IReadOnlyList<string>? forbidden = null, IRestrictedFileCreator? files = null)
    {
        _files = files;
        _staging = staging;
        _scratch = scratch ?? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(staging)) ?? staging;
        _forbidden = forbidden ?? [];
    }

    /// <summary>Set by <see cref="Skip"/>: the collector doesn't apply here (no cluster, no Hyper-V role, …).</summary>
    public string? SkipReason { get; private set; }

    /// <summary>A text file. <paramref name="keepOnTimeout"/>: written even if the collector later times out (rows so far).</summary>
    public void Text(string path, string text, bool keepOnTimeout = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        Check(path);
        lock (_gate)
        {
            ThrowIfSealed();
            _documents.RemoveAll(d => d.Path == path);
            _documents.Add((path, text, keepOnTimeout));
        }
    }

    /// <summary>A JSON file from a typed document (source-generated serialisation).</summary>
    public void Document<T>(string path, T value, bool keepOnTimeout = false) => Text(path, SupportJson.Serialize(value), keepOnTimeout);

    /// <summary>A JSON file built by the collector (only the properties it chose).</summary>
    public void Json(string path, JsonNode node, bool keepOnTimeout = false)
    {
        ArgumentNullException.ThrowIfNull(node);
        Text(path, node.ToJsonString(SupportMasking.WriteOptions), keepOnTimeout);
    }

    /// <summary>
    /// A masked copy of the JSON file at <paramref name="source"/> (decision 5), read through one handle sharing read,
    /// write and delete (<see cref="SupportFiles.ReadShared"/>: never through a reparse point, never from <c>_keys</c>, and
    /// only if the handle really is in <paramref name="expectedFolder"/> when given). A file that isn't valid JSON is
    /// described in the manifest (size, hash, parser position) and not copied. Returns the masked text, or null.
    /// </summary>
    public string? MaskedCopy(string path, string source, string? expectedFolder = null)
    {
        Check(path);
        var read = SupportFiles.ReadShared(source, expectedFolder, _forbidden);
        if (read.Content is not { } content)
        {
            if (read.Missing)
            {
                Note($"{source} does not exist");
            }
            else
            {
                AddMasked(new MaskedFileRecord(null, source, "", [], false, read.Problem));
            }

            return null;
        }

        switch (SupportMasking.MaskJson(content).Value)
        {
            case MaskedJson masked:
                Text(path, masked.Text);
                AddMasked(new MaskedFileRecord(path, source, masked.SourceSha256, masked.MaskedPaths, masked.HadComments));
                return masked.Text;
            case UnmaskableJson bad:
                AddMasked(new MaskedFileRecord(null, source, bad.SourceSha256, [], false,
                    $"not valid JSON ({bad.SizeBytes} bytes; parser stopped at line {bad.LineNumber?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"}, byte {bad.BytePositionInLine?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"}); not copied"));
                return null;
            default:
                return null;
        }
    }

    /// <summary>Larger JSON files aren't copied (agent.json and cluster.json are a few KB).</summary>
    public const int MaxCopiedJsonBytes = 4 * 1024 * 1024;

    /// <summary>
    /// A file streamed to disk as it is made (<c>logs.zip</c>: too large to hold in memory), beside the staging folder until
    /// the collector ends. Every write
    /// through the returned stream is refused once the output is sealed. The collector scrubs what it writes and reports
    /// the hits with <see cref="RecordScrubbed"/>.
    /// </summary>
    public Stream CreateFile(string path)
    {
        Check(path);
        lock (_gate)
        {
            ThrowIfSealed();
            _ = SupportWriter.FullPath(_staging, path);
            var temp = Path.Combine(_scratch, SupportPaths.StreamTempNameFor(Path.GetFileName(Path.TrimEndingDirectorySeparator(_staging))));

            // Restricted at creation like every output (not inherited); FileShare.Delete: an abandoned collector's open
            // handle can't stop the orchestrator removing the file (C7).
            var stream = _files is { } files ? files.CreateNew(temp, FileShare.Delete) : new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete);
            _streams.Add((path, temp));
            return new GuardedStream(stream, this);
        }
    }

    /// <summary>Key occurrences scrubbed from a file written with <see cref="CreateFile"/>.</summary>
    public void RecordScrubbed(string path, int hits)
    {
        lock (_gate)
        {
            ThrowIfSealed();
            _streamHits[path] = _streamHits.GetValueOrDefault(path) + hits;
        }
    }

    /// <summary>Something later collectors and <c>summary.txt</c> use (in-memory only; never written as is).</summary>
    public void Fact<T>(T fact)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(fact);
        lock (_gate)
        {
            ThrowIfSealed();
            _facts[typeof(T)] = fact;
        }
    }

    /// <summary>The collector doesn't apply on this host; recorded as <c>skipped</c> with the reason.</summary>
    public void Skip(string reason)
    {
        lock (_gate)
        {
            ThrowIfSealed();
            SkipReason = reason;
        }
    }

    /// <summary>A note for <c>manifest.json</c> (a file that doesn't exist, an optional part that couldn't be read).</summary>
    public void Note(string note)
    {
        lock (_gate)
        {
            ThrowIfSealed();
            _notes.Add(note);
        }
    }

    internal bool IsSealed
    {
        get
        {
            lock (_gate)
            {
                return _sealed;
            }
        }
    }

    /// <summary>Refuses every later call: the orchestrator decided the collector's outcome.</summary>
    internal void Seal()
    {
        lock (_gate)
        {
            _sealed = true;
        }
    }

    internal IReadOnlyList<(string Path, string Text, bool Keep)> Documents
    {
        get
        {
            lock (_gate)
            {
                return [.. _documents];
            }
        }
    }

    internal IReadOnlyList<(string Path, string Temp)> Streams
    {
        get
        {
            lock (_gate)
            {
                return [.. _streams];
            }
        }
    }

    internal int StreamHits(string path)
    {
        lock (_gate)
        {
            return _streamHits.GetValueOrDefault(path);
        }
    }

    internal IReadOnlyList<MaskedFileRecord> Masked
    {
        get
        {
            lock (_gate)
            {
                return [.. _masked];
            }
        }
    }

    internal IReadOnlyList<string> Notes
    {
        get
        {
            lock (_gate)
            {
                return [.. _notes];
            }
        }
    }

    internal IReadOnlyDictionary<Type, object> Facts
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<Type, object>(_facts);
            }
        }
    }

    private void AddMasked(MaskedFileRecord record)
    {
        lock (_gate)
        {
            ThrowIfSealed();
            _masked.Add(record);
        }
    }

    private void ThrowIfSealed()
    {
        if (_sealed)
        {
            throw new SupportOutputSealedException();
        }
    }

    private static void Check(string path) => SupportWriter.FullPath("/", path);

    /// <summary>A stream that refuses writes once its output is sealed.</summary>
    private sealed class GuardedStream(Stream inner, SupportOutput owner) : Stream
    {
        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => inner.CanWrite;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => inner.Position = value; }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value)
        {
            Guard();
            inner.SetLength(value);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Guard();
            inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Guard();
            inner.Write(buffer);
        }

        private void Guard()
        {
            if (owner.IsSealed)
            {
                throw new SupportOutputSealedException();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>A collector wrote after its time was up: refused (amendment 2).</summary>
public sealed class SupportOutputSealedException() : InvalidOperationException("The collector's time is up: nothing more is written.");

/// <summary>
/// The orchestrator's side: writes each collector's documents into the staging folder through the key scrubber (UTF-8,
/// no BOM) and records every file and its scrub count for <c>manifest.json</c>.
/// </summary>
internal sealed class SupportWriter(string staging, KeyScrubber scrubber)
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly List<FileRecord> _files = [];

    public IReadOnlyList<FileRecord> Files => _files;

    public KeyScrubber Scrubber => scrubber;

    /// <summary>Total key occurrences scrubbed so far.</summary>
    public int Hits => _files.Sum(f => f.ScrubbedKeys);

    /// <summary>Writes <paramref name="text"/> scrubbed; returns the hits.</summary>
    public int WriteText(string path, string text)
    {
        var (clean, hits) = scrubber.Scrub(text);
        var full = FullPath(staging, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, clean, Utf8);
        Record(path, new FileInfo(full).Length, hits);
        return hits;
    }

    /// <summary>A file a collector streamed itself (it scrubbed it): recorded with its size and hits.</summary>
    public void Record(string path, long size, int hits)
    {
        _files.RemoveAll(f => f.Path == path);
        _files.Add(new FileRecord(path, size, hits));
    }

    /// <summary>
    /// <paramref name="relative"/> under <paramref name="root"/>: <c>/</c>-separated segments, none empty, <c>.</c> or
    /// <c>..</c>, none with a path or drive separator. Anything else is a bug (names from the system are validated first).
    /// </summary>
    public static string FullPath(string root, string relative)
    {
        ArgumentException.ThrowIfNullOrEmpty(relative);
        var segments = relative.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or ".." || segment.IndexOfAny(['\\', ':', '\0', '*', '?', '"', '<', '>', '|']) >= 0)
            {
                throw new ArgumentException($"Not a relative snapshot path: '{relative}'.", nameof(relative));
            }
        }

        return Path.Combine([root, .. segments]);
    }
}
