using System.Text;
using HyperVolume.Agent.Logs;

namespace HyperVolume.Agent.Tests.Logs;

using LogEntry = HyperVolume.Agent.Logs.LogEntry;

/// <summary>An in-memory log folder: files can be appended to, truncated, replaced and deleted between polls.</summary>
public sealed class FakeLogDirectory(string path = "/logs") : ILogDirectory
{
    private readonly Dictionary<string, (byte[] Content, DateTime LastWriteUtc)> _files = new(StringComparer.OrdinalIgnoreCase);

    public string Path { get; } = path;

    public HashSet<string> Denied { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Files whose open throws something unexpected (a bug elsewhere must not end a tail).</summary>
    public HashSet<string> Broken { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The listing reports these sizes instead of the real ones (NTFS updates a listed size lazily).</summary>
    public Dictionary<string, long> ListedLength { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every file opened (a follower must open and close each poll).</summary>
    public List<string> Opened { get; } = [];

    public int OpenStreams { get; private set; }

    public void Write(string name, string text, DateTime? lastWriteUtc = null) =>
        _files[name] = (Encoding.UTF8.GetBytes(text), lastWriteUtc ?? DateTime.UtcNow);

    public void WriteBytes(string name, byte[] bytes, DateTime? lastWriteUtc = null) => _files[name] = (bytes, lastWriteUtc ?? DateTime.UtcNow);

    public void Append(string name, string text)
    {
        var (content, _) = _files.TryGetValue(name, out var file) ? file : ([], DateTime.UtcNow);
        _files[name] = ([.. content, .. Encoding.UTF8.GetBytes(text)], DateTime.UtcNow);
    }

    public void Delete(string name) => _files.Remove(name);

    public LogDirectoryListing List() =>
        new LogDirectoryListed(_files.Select(f => new LogFileStat(f.Key, ListedLength.TryGetValue(f.Key, out var listed) ? listed : f.Value.Content.Length, f.Value.LastWriteUtc)).ToList());

    public Stream OpenRead(string name)
    {
        if (Denied.Contains(name))
        {
            throw new UnauthorizedAccessException("denied");
        }

        if (Broken.Contains(name))
        {
            throw new InvalidOperationException("unexpected");
        }

        if (!_files.TryGetValue(name, out var file))
        {
            throw new FileNotFoundException(name);
        }

        Opened.Add(name);
        OpenStreams++;
        return new TrackedStream(file.Content, () => OpenStreams--);
    }

    private sealed class TrackedStream(byte[] content, Action closed) : MemoryStream(content, writable: false)
    {
        private bool _closed;

        protected override void Dispose(bool disposing)
        {
            if (!_closed)
            {
                _closed = true;
                closed();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>Windows only: it checks Windows share modes, which .NET on Linux only emulates (it would pass trivially).</summary>
public sealed class WindowsOnlyFactAttribute : FactAttribute
{
    public WindowsOnlyFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Windows-only: Windows file share modes; .NET on Linux only emulates them.";
        }
    }
}

/// <summary>A clock whose monotonic time moves a second every time it is read (so "more than a second" is reached at once).</summary>
public sealed class SteppingClock(DateTimeOffset now) : TimeProvider
{
    private long _timestamp;

    public override DateTimeOffset GetUtcNow() => now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _timestamp += TimeSpan.TicksPerSecond;
}

public static class LogsTest
{
    public static TimeZoneInfo Utc => TimeZoneInfo.Utc;

    /// <summary>A fixed zone (+01:00) for timestamps without an offset.</summary>
    public static TimeZoneInfo PlusOne { get; } = TimeZoneInfo.CreateCustomTimeZone("test+1", TimeSpan.FromHours(1), "test+1", "test+1");

    public static LogFile File(string name, long length = 0, DateTime? lastWrite = null) =>
        LogFiles.Classify(new LogFileStat(name, length, lastWrite ?? new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc)))!;

    /// <summary>The entries of one file with <paramref name="text"/> as content.</summary>
    public static IReadOnlyList<LogEntry> Entries(string text, string name = "agent-20261204.log", TimeZoneInfo? zone = null, DateTime? lastWrite = null) =>
        Entries(Encoding.UTF8.GetBytes(text), name, zone, lastWrite);

    public static IReadOnlyList<LogEntry> Entries(byte[] bytes, string name = "agent-20261204.log", TimeZoneInfo? zone = null, DateTime? lastWrite = null)
    {
        var file = File(name, bytes.Length, lastWrite);
        return new LogFileReader(file, 0, () => new MemoryStream(bytes, writable: false), zone ?? Utc, bytes.Length).Entries().ToList();
    }

    /// <summary>An agent-template line.</summary>
    public static string Line(string time, string level, string source, string message) => $"2026-12-04 {time} [{level}] {source}: {message}\n";
}

/// <summary>A console for the pager: keys to press, a fixed size, everything written.</summary>
public sealed class FakeTerminal(LogsPagerMode mode, params ConsoleKeyInfo[] keys) : ILogsTerminal
{
    private readonly Queue<ConsoleKeyInfo> _keys = new(keys);

    public LogsPagerMode PagerMode { get; } = mode;

    public bool Colour { get; init; }

    public int Width { get; set; } = 80;

    public int Height { get; set; } = 10;

    public StringBuilder Written { get; } = new();

    public List<string?> ProgressLines { get; } = [];

    public bool InAlternateScreen { get; private set; }

    public int AlternateScreenEntered { get; private set; }

    public (int Width, int Height) Size() => (Width, Height);

    public ConsoleKeyInfo ReadKey() => _keys.Count > 0 ? _keys.Dequeue() : Key('q');

    public void Write(string raw) => Written.Append(raw);

    public void Progress(string? text)
    {
        ProgressLines.Add(text);
        OnProgress?.Invoke();
    }

    /// <summary>Runs on every progress line (a test presses Ctrl+C there).</summary>
    public Action? OnProgress { get; set; }

    public bool KeyAvailable => false;

    public int CtrlCCaptured { get; private set; }

    public IDisposable CaptureCtrlC()
    {
        CtrlCCaptured++;
        return new Leave(this);
    }

    public static ConsoleKeyInfo CtrlC { get; } = new('\u0003', ConsoleKey.C, false, false, true);

    public IDisposable EnterAlternateScreen()
    {
        InAlternateScreen = true;
        AlternateScreenEntered++;
        return new Leave(this);
    }

    public static ConsoleKeyInfo Key(char c, ConsoleKey key = 0) =>
        new(c, key == 0 ? (char.IsLetter(c) ? Enum.Parse<ConsoleKey>(char.ToUpperInvariant(c).ToString()) : ConsoleKey.NoName) : key, false, false, false);

    private sealed class Leave(FakeTerminal owner) : IDisposable
    {
        public void Dispose() => owner.InAlternateScreen = false;
    }
}
