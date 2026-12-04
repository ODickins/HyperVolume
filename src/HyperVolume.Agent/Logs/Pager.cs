using System.Globalization;
using System.Text;
using HyperVolume.Agent.Cli;

namespace HyperVolume.Agent.Logs;

/// <summary>How <c>logs</c> shows the merged view on this console.</summary>
public enum LogsPagerMode
{
    /// <summary>No pager: write every entry (stdout or stdin redirected, or <c>--no-pager</c>).</summary>
    None,

    /// <summary>The full-screen pager (a console with VT processing on, input not redirected).</summary>
    Full,

    /// <summary>A plain forward-only <c>-- More --</c> pager: a console on which VT processing can't be enabled.</summary>
    More,
}

/// <summary>The console as the pager uses it (a fake in tests; <see cref="ConsoleLogsTerminal"/> for real).</summary>
public interface ILogsTerminal
{
    LogsPagerMode PagerMode { get; }

    /// <summary>Colour on stdout (plan 02's rules; <c>NO_COLOR</c> turns it off, not the pager).</summary>
    bool Colour { get; }

    /// <summary>The window's size now (re-read on every key, so resizing works).</summary>
    (int Width, int Height) Size();

    ConsoleKeyInfo ReadKey();

    /// <summary>A key press is waiting (a long search checks it to give up).</summary>
    bool KeyAvailable { get; }

    /// <summary>Ctrl+C is read as a key (so a pager waiting in <see cref="ReadKey"/> can quit); disposing restores it.</summary>
    IDisposable CaptureCtrlC();

    /// <summary>Writes to stdout as is: escape sequences and already-escaped text.</summary>
    void Write(string raw);

    /// <summary>A progress line on stderr (when it is a console); null clears it.</summary>
    void Progress(string? text);

    /// <summary>Alternate screen buffer, cursor hidden, Ctrl+C read as a key; disposing restores all three (also after an exception).</summary>
    IDisposable EnterAlternateScreen();
}

/// <summary>The process's console.</summary>
public sealed class ConsoleLogsTerminal(LogsPagerMode pagerMode, bool colour, bool progressToStderr) : ILogsTerminal
{
    private const string Enter = "\u001b[?1049h\u001b[?25l";
    private const string Leave = "\u001b[0m\u001b[?25h\u001b[?1049l";
    private int _progressLength;

    public LogsPagerMode PagerMode { get; } = pagerMode;

    public bool Colour { get; } = colour;

    public (int Width, int Height) Size()
    {
        try
        {
            var width = Console.WindowWidth;
            var height = Console.WindowHeight;
            return (width > 0 ? width : 80, height > 1 ? height : 25);
        }
        catch (IOException)
        {
            return (80, 25);
        }
    }

    public ConsoleKeyInfo ReadKey() => Console.ReadKey(intercept: true);

    public bool KeyAvailable => Console.KeyAvailable;

    public IDisposable CaptureCtrlC()
    {
        var treatedAsInput = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true;
        return new Restore(() => Console.TreatControlCAsInput = treatedAsInput);
    }

    public void Write(string raw)
    {
        Console.Out.Write(raw);
        Console.Out.Flush();
    }

    public void Progress(string? text)
    {
        if (!progressToStderr)
        {
            return;
        }

        var line = text ?? "";
        Console.Error.Write("\r" + line.PadRight(_progressLength) + (text is null ? "\r" : ""));
        Console.Error.Flush();
        _progressLength = text is null ? 0 : Math.Max(_progressLength, line.Length);
    }

    public IDisposable EnterAlternateScreen()
    {
        var treatedAsInput = Console.TreatControlCAsInput;
        Write(Enter);
        Console.TreatControlCAsInput = true;

        // Ctrl+C is a key while the pager runs. Ctrl+Break still ends the process (Program.cs doesn't cancel it): leave
        // the alternate screen, show the cursor and give Ctrl+C back first, so the console is as it was.
        ConsoleCancelEventHandler handler = (_, _) =>
        {
            Console.TreatControlCAsInput = treatedAsInput;
            Console.Out.Write(Leave);
            Console.Out.Flush();
        };
        Console.CancelKeyPress += handler;
        return new Restore(() =>
        {
            Console.CancelKeyPress -= handler;
            Console.TreatControlCAsInput = treatedAsInput;
            Write(Leave);
        });
    }

    private sealed class Restore(Action action) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                action();
            }
        }
    }
}

/// <summary>
/// The pager's entries, read back from the files by their <see cref="LogIndex"/> positions as they are drawn (a few
/// screens are cached). Files stay open (shared read, write and delete) until disposed.
/// </summary>
public sealed class LogIndexSource : IPagerLines, IDisposable
{
    private const int CacheLimit = 4096;
    private readonly LogIndex _index;
    private readonly ILogDirectory _directory;
    private readonly TimeZoneInfo _zone;
    private readonly bool _fullSource;
    private readonly Dictionary<int, Stream?> _streams = [];
    private readonly Dictionary<int, (LogEntry Entry, IReadOnlyList<string> Plain)> _cache = [];

    public LogIndexSource(LogIndex index, ILogDirectory directory, TimeZoneInfo zone, bool fullSource)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(zone);
        _index = index;
        _directory = directory;
        _zone = zone;
        _fullSource = fullSource;
    }

    public int Count => _index.Entries.Count;

    public IReadOnlyList<string> Lines(int entry) => Get(entry).Plain;

    /// <summary>
    /// Search: the entry's own text (not the <c>logname:</c> prefix), read without caching, so a search through every
    /// entry keeps memory bounded.
    /// </summary>
    public bool Contains(int entry, string term) =>
        _cache.TryGetValue(entry, out var cached)
            ? cached.Entry.Lines.Any(line => line.Contains(term, StringComparison.OrdinalIgnoreCase))
            : Read(_index.Entries[entry]).Any(line => line.Contains(term, StringComparison.OrdinalIgnoreCase));

    /// <summary>The entry itself (for drawing and the status line).</summary>
    public LogEntry Entry(int entry) => Get(entry).Entry;

    /// <summary>The styled lines of an entry, with <paramref name="highlights"/>.</summary>
    public IReadOnlyList<CliSpan[]> Styled(int entry, IReadOnlyList<string>? highlights) =>
        LogRenderer.Render(Entry(entry), new LogRenderOptions(_fullSource, highlights));

    public void Dispose()
    {
        foreach (var stream in _streams.Values)
        {
            stream?.Dispose();
        }

        _streams.Clear();
    }

    private (LogEntry Entry, IReadOnlyList<string> Plain) Get(int entry)
    {
        if (_cache.TryGetValue(entry, out var cached))
        {
            return cached;
        }

        if (_cache.Count >= CacheLimit)
        {
            _cache.Clear();
        }

        var reference = _index.Entries[entry];
        var file = _index.Files[reference.File];
        var lines = Read(reference);
        // Parsed with the file's own format, as the reader did: the pager shows what plain output shows.
        var header = lines.Count > 0 ? LogLineParser.Parse(lines[0], _index.Formats[reference.File], _zone, out _) : null;
        var logEntry = new LogEntry(file, reference.File, reference.Offset, reference.Length, header, lines, reference.UtcTicks, FollowsPrevious: false);
        var plain = LogRenderer.Render(logEntry, new LogRenderOptions(_fullSource)).Select(LogRenderer.PlainText).ToArray();
        var result = (logEntry, (IReadOnlyList<string>)plain);
        _cache[entry] = result;
        return result;
    }

    private IReadOnlyList<string> Read(LogEntryRef reference)
    {
        if (!_streams.TryGetValue(reference.File, out var stream))
        {
            try
            {
                // Buffered: drawing and searching read neighbouring entries, mostly in file order.
                stream = new BufferedStream(_directory.OpenRead(_index.Files[reference.File].Name), 64 * 1024);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                stream = null;
            }

            _streams[reference.File] = stream;
        }

        if (stream is null)
        {
            return ["(this entry can't be read any more: the file was deleted or can't be opened)"];
        }

        var buffer = new byte[reference.Length];
        stream.Seek(reference.Offset, SeekOrigin.Begin);
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        var lines = new List<string>();
        var span = buffer.AsSpan(0, read);
        while (span.Length > 0)
        {
            var newline = span.IndexOf((byte)'\n');
            var line = newline < 0 ? span : span[..newline];
            lines.Add(LogLineReader.Decode(line));
            span = newline < 0 ? [] : span[(newline + 1)..];
        }

        return lines.Count > 0 ? lines : [""];
    }
}

/// <summary>
/// The full-screen pager over a <see cref="LogIndexSource"/>: alternate screen, opens at the newest entries, status
/// line at the bottom. Keys: Space/PgDn/f page down, b/PgUp page up, Enter/↓/j line down, ↑/k line up, g/Home oldest,
/// G/End newest, / search forward (case-insensitive) and n next match (matches in inverse video), q/Esc/Ctrl+C quit.
/// The window size is re-read on each key. Only reads keys and draws: the logic is in <see cref="PagerState"/>.
/// </summary>
public static class Pager
{
    private const string Esc = "\u001b";

    /// <param name="highlights">Text always highlighted (<c>--grep</c>), besides the current search.</param>
    public static void Run(ILogsTerminal terminal, LogIndexSource source, string kinds, IReadOnlyList<string>? highlights = null)
    {
        ArgumentNullException.ThrowIfNull(terminal);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(kinds);
        using var screen = terminal.EnterAlternateScreen();
        var (width, height) = terminal.Size();
        var state = new PagerState(source, width, height);
        state.Newest();
        string? prompt = null;

        // A key pressed during a long search gives it up (the key is used for nothing else).
        bool Interrupted()
        {
            if (!terminal.KeyAvailable)
            {
                return false;
            }

            terminal.ReadKey();
            return true;
        }

        while (true)
        {
            Draw(terminal, state, source, kinds, prompt, highlights);
            var key = terminal.ReadKey();
            (width, height) = terminal.Size();
            state.Resize(width, height);
            if (prompt is not null)
            {
                switch (key.Key)
                {
                    case ConsoleKey.Enter:
                        if (prompt.Length > 0)
                        {
                            state.Search(prompt, Interrupted);
                        }

                        prompt = null;
                        break;
                    case ConsoleKey.Escape:
                        prompt = null;
                        break;
                    case ConsoleKey.Backspace:
                        prompt = prompt.Length > 0 ? prompt[..^1] : prompt;
                        break;
                    default:
                        if (IsCtrlC(key))
                        {
                            prompt = null;
                        }
                        else if (!char.IsControl(key.KeyChar))
                        {
                            prompt += key.KeyChar;
                        }

                        break;
                }

                continue;
            }

            if (IsCtrlC(key) || key.Key == ConsoleKey.Escape || key.KeyChar is 'q' or 'Q')
            {
                return;
            }

            switch (key.Key)
            {
                case ConsoleKey.PageDown:
                case ConsoleKey.Spacebar:
                    state.PageDown();
                    continue;
                case ConsoleKey.PageUp:
                    state.PageUp();
                    continue;
                case ConsoleKey.Enter:
                case ConsoleKey.DownArrow:
                    state.LineDown();
                    continue;
                case ConsoleKey.UpArrow:
                    state.LineUp();
                    continue;
                case ConsoleKey.Home:
                    state.Oldest();
                    continue;
                case ConsoleKey.End:
                    state.Newest();
                    continue;
            }

            switch (key.KeyChar)
            {
                case 'f':
                    state.PageDown();
                    break;
                case 'b':
                    state.PageUp();
                    break;
                case 'j':
                    state.LineDown();
                    break;
                case 'k':
                    state.LineUp();
                    break;
                case 'g':
                    state.Oldest();
                    break;
                case 'G':
                    state.Newest();
                    break;
                case '/':
                    prompt = "";
                    break;
                case 'n':
                    state.Next(Interrupted);
                    break;
            }
        }
    }

    /// <summary>
    /// The plain forward-only pager for a console without VT: writes <paramref name="lines"/> a screen at a time;
    /// Space = next page, Enter = next line, q/Esc = quit.
    /// </summary>
    public static void RunMore(ILogsTerminal terminal, IEnumerable<CliSpan[]> lines, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(terminal);
        ArgumentNullException.ThrowIfNull(lines);
        const string Prompt = "-- More --";
        var rows = 0;
        foreach (var line in lines)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var (width, height) = terminal.Size();
            var text = LogRenderer.PlainText(line);
            var lineRows = PagerState.RowsFor(text.Length, Math.Max(1, width));
            if (rows > 0 && rows + lineRows > Math.Max(1, height - 1))
            {
                terminal.Write(Prompt);
                ConsoleKeyInfo key;
                using (terminal.CaptureCtrlC())
                {
                    // Only while waiting at the prompt: between prompts Ctrl+C cancels the read (Program.cs).
                    key = terminal.ReadKey();
                }

                terminal.Write("\r" + new string(' ', Prompt.Length) + "\r");
                if (IsCtrlC(key) || key.Key == ConsoleKey.Escape || key.KeyChar is 'q' or 'Q')
                {
                    return;
                }

                rows = key.Key == ConsoleKey.Enter ? Math.Max(0, height - 1 - lineRows) : 0;
            }

            terminal.Write(text + Environment.NewLine);
            rows += lineRows;
        }
    }

    /// <summary>The status line's text (without styling).</summary>
    public static string Status(PagerState state, LogIndexSource source, string kinds, string? prompt)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(source);
        if (prompt is not null)
        {
            return "/" + ControlChars.Escape(prompt);
        }

        if (state.Count == 0)
        {
            return $"{ControlChars.Escape(kinds)}  (no entries)  - q quit";
        }

        var last = state.LastVisibleEntry;
        var top = source.Entry(state.Top);
        var time = top.Header?.Timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "";
        var percent = (int)((last + 1) * 100L / state.Count);
        var position = string.Format(CultureInfo.InvariantCulture, "line {0:N0} / {1:N0}  ({2}%)", last + 1, state.Count, percent);
        var status = $"{ControlChars.Escape(kinds)}  {time}  {position}  - q quit, / search";
        return state.Message is { } message ? $"{status}  {ControlChars.Escape(message)}" : status;
    }

    private static bool IsCtrlC(ConsoleKeyInfo key) => key.Key == ConsoleKey.C && (key.Modifiers & ConsoleModifiers.Control) != 0;

    private static void Draw(ILogsTerminal terminal, PagerState state, LogIndexSource source, string kinds, string? prompt, IReadOnlyList<string>? always)
    {
        var output = new StringBuilder();
        IReadOnlyList<string> highlights = [.. always ?? [], .. state.SearchTerm is { } term ? [term] : Array.Empty<string>()];
        var visible = state.Visible();
        IReadOnlyList<CliSpan[]>? styled = null;
        var styledEntry = -1;
        for (var row = 0; row < state.ContentRows; row++)
        {
            output.Append(Esc).Append('[').Append(row + 1).Append(";1H");
            if (row < visible.Count)
            {
                var (entry, entryRow) = visible[row];
                if (entry != styledEntry)
                {
                    styled = source.Styled(entry, highlights);
                    styledEntry = entry;
                }

                AppendRow(output, styled!, entryRow, state.Width, terminal.Colour);
            }

            output.Append(Esc).Append("[K");
        }

        var status = Status(state, source, kinds, prompt);
        if (status.Length > state.Width - 1)
        {
            status = status[..Math.Max(0, state.Width - 1)];
        }

        output.Append(Esc).Append('[').Append(state.Height).Append(";1H").Append(Esc).Append("[7m").Append(status.PadRight(Math.Max(0, state.Width - 1)))
            .Append(Esc).Append("[0m").Append(Esc).Append("[K");
        terminal.Write(output.ToString());
    }

    /// <summary>Row <paramref name="entryRow"/> of an entry's wrapped lines: its slice of spans, styled.</summary>
    private static void AppendRow(StringBuilder output, IReadOnlyList<CliSpan[]> lines, int entryRow, int width, bool colour)
    {
        foreach (var line in lines)
        {
            var length = line.Sum(s => s.PlainText.Length);
            var rows = PagerState.RowsFor(length, width);
            if (entryRow >= rows)
            {
                entryRow -= rows;
                continue;
            }

            var from = entryRow * width;
            var to = from + width;
            var position = 0;
            foreach (var span in line)
            {
                var text = span.PlainText;
                var start = Math.Max(from, position);
                var end = Math.Min(to, position + text.Length);
                if (start < end)
                {
                    var piece = text[(start - position)..(end - position)];
                    if (span.Style is { } style && (colour || style == CliStyle.LogMatch) && CliWriter.Start(style) is { Length: > 0 } sgr)
                    {
                        output.Append(sgr).Append(piece).Append(CliWriter.Reset);
                    }
                    else
                    {
                        output.Append(piece);
                    }
                }

                position += text.Length;
            }

            return;
        }
    }
}
