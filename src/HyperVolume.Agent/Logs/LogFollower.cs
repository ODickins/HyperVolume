using HyperVolume.Agent.Cli;

namespace HyperVolume.Agent.Logs;

/// <summary>
/// <c>logs tail</c>: prints the last N entries (merged, after filters), then follows every current and future log file
/// of the selected kinds by <strong>polling</strong> (not <c>FileSystemWatcher</c>: a watcher misses writes through a
/// handle another process holds open until it flushes metadata). Every poll re-lists the folder and, per file, opens
/// it, reads from the remembered offset to its current length and closes it again (no handle held between polls, so a
/// file deleted by retention isn't kept delete-pending by us). A new file (a daily or size roll) is read from the
/// start; a file shorter than the remembered offset (truncated or replaced) is read again from the start after a dim
/// notice; a file that is gone is dropped silently. A last line without <c>\n</c> is held until it is completed, or
/// printed anyway once it is <see cref="PartialLineTimeout"/> old. Each poll's new entries are merged by instant across
/// files and printed together; across polls, in arrival order (a late-flushed older line can come after a newer one).
/// Continuation lines of an entry that straddles polls print as they arrive, following that entry's filter verdict.
/// </summary>
public sealed class LogFollower
{
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan PartialLineTimeout = TimeSpan.FromSeconds(2);

    /// <summary>The most read from a file in one go.</summary>
    private const int ChunkSize = 1024 * 1024;

    /// <summary>The most lines handled per file per poll; the rest waits for the next poll.</summary>
    public const int MaxLinesPerPoll = 10_000;

    /// <summary>The most bytes read per file per poll.</summary>
    public const long MaxBytesPerPoll = 8L * 1024 * 1024;

    private readonly ILogDirectory _directory;
    private readonly IReadOnlyList<string>? _kinds;
    private readonly LogFilter _filter;
    private readonly LogRenderOptions _render;
    private readonly TimeZoneInfo _zone;
    private readonly TimeProvider _time;
    private readonly TextWriter _output;
    private readonly TextWriter _error;
    private readonly Dictionary<string, Followed> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reported = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="kinds">The kinds to follow (null = every kind, including ones that appear later).</param>
    public LogFollower(ILogDirectory directory, IReadOnlyList<string>? kinds, LogFilter filter, LogRenderOptions render, TimeZoneInfo zone, TimeProvider time, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(render);
        ArgumentNullException.ThrowIfNull(zone);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        _directory = directory;
        _kinds = kinds;
        _filter = filter;
        _render = render;
        _zone = zone;
        _time = time;
        _output = output;
        _error = error;
    }

    /// <summary>Prints the last <paramref name="count"/> entries of <paramref name="files"/> and starts following them from there.</summary>
    /// <param name="progress">Ctrl+C for the first read (checked for every line; it throws <see cref="OperationCanceledException"/>).</param>
    public void Start(IReadOnlyList<LogFile> files, int count, LogReadProgress? progress = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        var selected = files.Where(Selected).ToList();
        var readers = selected.Select((file, i) => new LogFileReader(file, i, () => _directory.OpenRead(file.Name), _zone, end: null, completeLinesOnly: true, progress)).ToList();
        var streams = readers.GroupBy(r => r.File.Kind, StringComparer.OrdinalIgnoreCase)
            .Select(kind => kind.SelectMany(r => r.Entries()))
            .ToList();
        var last = new Queue<LogEntry>();
        foreach (var entry in LogMerge.Entries(streams))
        {
            if (count > 0 && _filter.Matches(entry))
            {
                last.Enqueue(entry);
                if (last.Count > count)
                {
                    last.Dequeue();
                }
            }
        }

        foreach (var reader in readers)
        {
            Report(reader.Problem);

            // A file that couldn't be read now (denied, busy) starts at its end once it can be: never dumped whole.
            _files[reader.File.Name] = reader.OpenedLength is null
                ? new Followed(reader.File) { StartAtEnd = true }
                : new Followed(reader.File)
                {
                    Offset = reader.Position,
                    Format = reader.Format,
                    Current = reader.LastEntry,
                    CurrentPasses = reader.LastEntry is { } current && _filter.Matches(current),
                };
        }

        foreach (var entry in last)
        {
            Write(entry, 0);
        }

        _output.Flush();
    }

    /// <summary>Polls every <paramref name="interval"/> until cancelled (Ctrl+C); returns normally then.</summary>
    public async Task RunAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, _time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            Poll();
        }
    }

    /// <summary>One poll: reads what is new in every followed file and prints it. Returns the number of lines printed.</summary>
    public int Poll()
    {
        if (_directory.List().Value is not LogDirectoryListed listed)
        {
            return 0;
        }

        var files = LogFiles.Discover(listed.Files).Where(Selected).ToList();
        var present = new HashSet<string>(files.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var gone in _files.Keys.Where(name => !present.Contains(name)).ToList())
        {
            _files.Remove(gone);
        }

        var now = _time.GetUtcNow();
        var streams = new List<IEnumerable<Item>>();
        foreach (var file in files)
        {
            if (!_files.TryGetValue(file.Name, out var followed))
            {
                followed = new Followed(file);
                _files[file.Name] = followed;
            }

            followed.File = file;
            var items = new List<Item>();
            try
            {
                var lines = ReadNewLines(followed, file, now, items);
                if (lines is not null)
                {
                    Process(followed, lines, now, items);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // One bad file (or line) never ends the tail: report it once, start it again at its end next poll.
                Report(new LogFileProblem(file, Denied: false, ex.Message));
                followed.Reset();
                followed.StartAtEnd = true;
            }

            streams.Add(items);
        }

        var printed = 0;
        foreach (var item in LogMerge.Merge(streams, i => i.Instant, i => i.Kind, _ => false))
        {
            if (item.Notice is { } notice)
            {
                _output.Line(notice);
                printed++;
            }
            else if (item.Entry is { } entry)
            {
                printed += Write(entry, item.FromLine);
            }
        }

        _output.Flush();
        return printed;
    }

    private bool Selected(LogFile file) => _kinds is null || _kinds.Contains(file.Kind, StringComparer.OrdinalIgnoreCase);

    private int Write(LogEntry entry, int fromLine)
    {
        var lines = LogRenderer.Render(entry, _render, fromLine);
        foreach (var line in lines)
        {
            _output.Line(line);
        }

        return lines.Count;
    }

    private void Report(LogFileProblem? problem)
    {
        if (problem is null || !_reported.Add(problem.File.Name))
        {
            return;
        }

        _error.WarningLine(problem.Denied
            ? $"Can't read {problem.File.Name}: access denied. Run elevated (as an Administrator) to include it."
            : $"Can't read {problem.File.Name}: {problem.Reason}");
    }

    /// <summary>
    /// The complete new lines of a file (and a held partial line once it is too old), or null when nothing is new. The
    /// file's length comes from the open handle, never the directory listing (NTFS updates a listed size lazily while
    /// the service holds the file open). Read in chunks, so a large delta never needs one huge array; the handle is
    /// closed before returning.
    /// </summary>
    private List<string>? ReadNewLines(Followed followed, LogFile file, DateTimeOffset now, List<Item> items)
    {
        var lines = new List<string>();
        Stream stream;
        try
        {
            stream = _directory.OpenRead(file.Name);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            _files.Remove(file.Name);
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            Report(new LogFileProblem(file, Denied: true, ex.Message));
            return null;
        }
        catch (IOException ex)
        {
            Report(new LogFileProblem(file, Denied: false, ex.Message));
            return null;
        }

        var caughtUp = true;
        using (stream)
        {
            var length = stream.Length;
            if (followed.StartAtEnd)
            {
                followed.StartAtEnd = false;
                followed.Offset = length;
                return null;
            }

            if (length < followed.Offset)
            {
                items.Add(new Item(file.Kind, long.MinValue, null, 0, [CliSpan.Untrusted(file.LogName + ":", CliStyle.LogKind(file.Kind)), CliSpan.Plain(" "),
                    CliSpan.Dim("(the file got shorter: it was truncated or replaced; reading it again from the start)")]));
                followed.Reset();
            }

            if (length > followed.Offset)
            {
                stream.Seek(followed.Offset, SeekOrigin.Begin);
                // At most MaxLinesPerPoll lines or MaxBytesPerPoll bytes per file per poll: the rest is read next
                // poll from where this one stopped (the offset only covers what was handled), so a new 50 MB file is
                // never held whole and nothing is lost or doubled.
                var end = Math.Min(length, followed.Offset + MaxBytesPerPoll);
                var buffer = new byte[(int)Math.Min(ChunkSize, end - followed.Offset)];
                while (followed.Offset < end && lines.Count < MaxLinesPerPoll)
                {
                    var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, end - followed.Offset));
                    if (read <= 0)
                    {
                        break;
                    }

                    var chunk = buffer.AsSpan(0, read);
                    var bom = followed.Offset == 0 && chunk.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? 3 : 0;
                    var consumed = Split(followed, chunk[bom..], lines, now, MaxLinesPerPoll);
                    followed.Offset += bom + consumed;
                    if (consumed < read - bom)
                    {
                        // Stopped at the line limit, after a complete line.
                        break;
                    }
                }

                caughtUp = followed.Offset >= length;
            }
        }

        // A held partial line is flushed only when nothing more is waiting in the file.
        if (caughtUp && followed.Held.Length > 0 && now - followed.HeldSince >= PartialLineTimeout)
        {
            lines.Add(LogLineReader.Decode(followed.Held));
            followed.Held = [];
        }

        return lines.Count > 0 ? lines : null;
    }

    /// <summary>Complete lines of <paramref name="chunk"/> (after any held partial line) into <paramref name="lines"/>; the rest is held.</summary>
    /// <returns>The bytes of <paramref name="chunk"/> handled: all of it, or up to the end of the line that reached <paramref name="maxLines"/>.</returns>
    private static int Split(Followed followed, ReadOnlySpan<byte> chunk, List<string> lines, DateTimeOffset now, int maxLines)
    {
        var total = chunk.Length;
        while (chunk.IndexOf((byte)'\n') is var newline and >= 0)
        {
            lines.Add(followed.Held.Length > 0
                ? LogLineReader.Decode([.. followed.Held, .. chunk[..newline]])
                : LogLineReader.Decode(chunk[..newline]));
            followed.Held = [];
            chunk = chunk[(newline + 1)..];
            if (lines.Count >= maxLines)
            {
                return total - chunk.Length;
            }
        }

        if (chunk.Length > 0)
        {
            if (followed.Held.Length == 0)
            {
                followed.HeldSince = now;
            }

            followed.Held = [.. followed.Held, .. chunk];
        }

        return total;
    }

    /// <summary>Turns a file's new lines into items: the rest of an entry from an earlier poll, then whole entries.</summary>
    private void Process(Followed followed, List<string> lines, DateTimeOffset now, List<Item> items)
    {
        var fragment = new List<string>();
        var entryLines = new List<string>();
        LogHeader? header = null;
        foreach (var line in lines)
        {
            var parsed = LogLineParser.Parse(line, followed.Format, _zone, out var format);
            followed.Format = format;
            if (parsed is not null)
            {
                Complete();
                header = parsed;
                entryLines.Add(line);
            }
            else if (header is not null)
            {
                entryLines.Add(line);
            }
            else if (followed.Current is not null)
            {
                fragment.Add(line);
            }
            else
            {
                // Before the file's first header: a line on its own.
                var entry = new LogEntry(followed.File, 0, 0, 0, null, [line], now.UtcTicks, FollowsPrevious: false);
                items.Add(new Item(followed.File.Kind, now.UtcTicks, _filter.Matches(entry) ? entry : null, 0, null));
            }
        }

        Complete();

        void Complete()
        {
            if (fragment.Count > 0 && followed.Current is { } current)
            {
                var rest = current with { Lines = [current.Lines[0], .. fragment] };
                items.Insert(0, new Item(followed.File.Kind, long.MinValue, followed.CurrentPasses ? rest : null, 1, null));
                fragment.Clear();
            }

            if (header is not null)
            {
                var entry = new LogEntry(followed.File, 0, 0, 0, header, entryLines.ToArray(), header.Timestamp.UtcTicks, FollowsPrevious: false);
                var passes = _filter.Matches(entry);
                items.Add(new Item(followed.File.Kind, entry.SortTicks, passes ? entry : null, 0, null));
                followed.Current = entry with { Lines = [entryLines[0]] };
                followed.CurrentPasses = passes;
                entryLines.Clear();
                header = null;
            }
        }
    }

    /// <summary>A notice, or an entry from line <see cref="FromLine"/> (null entry = filtered out), at its instant.</summary>
    private sealed record Item(string Kind, long Instant, LogEntry? Entry, int FromLine, CliSpan[]? Notice);

    private sealed class Followed(LogFile file)
    {
        public LogFile File { get; set; } = file;

        public long Offset { get; set; }

        public byte[] Held { get; set; } = [];

        public DateTimeOffset HeldSince { get; set; }

        public LogFormat Format { get; set; }

        /// <summary>The entry the next continuation lines belong to (its header line only).</summary>
        public LogEntry? Current { get; set; }

        public bool CurrentPasses { get; set; }

        /// <summary>Couldn't be read at start: begin at its end when it first can be.</summary>
        public bool StartAtEnd { get; set; }

        public void Reset()
        {
            Offset = 0;
            Held = [];
            Format = LogFormat.Unknown;
            Current = null;
            CurrentPasses = false;
        }
    }
}
