using Serilog.Events;

namespace HyperVolume.Agent.Logs;

/// <summary>Where an entry is (file index, byte offset and length), its instant (UTC ticks) and level (<see cref="LogIndex.NoLevel"/> = none).</summary>
public readonly record struct LogEntryRef(short File, long Offset, int Length, long UtcTicks, byte Level);

/// <summary>
/// The pager's index: the selected entries in merged order, as positions only (the pager reads an entry back when it
/// draws it), so memory doesn't hold the logs' content. Capped (default <see cref="DefaultCap"/> entries): past that
/// the newest are kept and <see cref="Dropped"/> counts the older ones left out. Redirected output never builds one
/// (it streams).
/// </summary>
public sealed class LogIndex
{
    public const int DefaultCap = 2_000_000;
    public const byte NoLevel = byte.MaxValue;

    private LogIndex(IReadOnlyList<LogFile> files, IReadOnlyList<LogFormat> formats, LogEntryRef[] entries, long dropped)
    {
        Files = files;
        Formats = formats;
        Entries = entries;
        Dropped = dropped;
    }

    /// <summary>The files <see cref="LogEntryRef.File"/> indexes into.</summary>
    public IReadOnlyList<LogFile> Files { get; }

    /// <summary>
    /// Each file's format as its reader decided it (by <see cref="LogEntryRef.File"/>), so an entry read back is parsed
    /// exactly as in plain output (a template-looking line in a generic file stays generic).
    /// </summary>
    public IReadOnlyList<LogFormat> Formats { get; }

    /// <summary>Oldest first.</summary>
    public IReadOnlyList<LogEntryRef> Entries { get; }

    /// <summary>Older entries left out by the cap.</summary>
    public long Dropped { get; }

    /// <summary>
    /// Indexes <paramref name="entries"/> (already merged and filtered), keeping the newest <paramref name="cap"/>.
    /// Progress and Ctrl+C are the readers' (<see cref="LogReadProgress"/>): they see every line read, not only matches.
    /// </summary>
    /// <param name="formatOf">A file's format by its index, asked once every entry has been read (null = unknown).</param>
    public static LogIndex Build(IReadOnlyList<LogFile> files, IEnumerable<LogEntry> entries, int cap, Func<int, LogFormat>? formatOf = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentOutOfRangeException.ThrowIfLessThan(cap, 1);
        if (files.Count > short.MaxValue)
        {
            throw new InvalidOperationException($"Too many log files to index ({files.Count}); narrow the view with --log.");
        }

        var kept = new Queue<LogEntryRef>();
        long dropped = 0;
        foreach (var entry in entries)
        {
            kept.Enqueue(new LogEntryRef((short)entry.FileIndex, entry.Offset, entry.Length, entry.SortTicks, entry.Level is { } level ? (byte)level : NoLevel));
            if (kept.Count > cap)
            {
                kept.Dequeue();
                dropped++;
            }
        }

        var formats = Enumerable.Range(0, files.Count).Select(i => formatOf?.Invoke(i) ?? LogFormat.Unknown).ToArray();
        return new LogIndex(files, formats, [.. kept], dropped);
    }

    /// <summary>The level of <paramref name="entry"/>, or null.</summary>
    public static LogEventLevel? LevelOf(LogEntryRef entry) => entry.Level == NoLevel ? null : (LogEventLevel)entry.Level;
}
