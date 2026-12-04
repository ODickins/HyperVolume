namespace HyperVolume.Agent.Logs;

/// <summary>What the pager shows: entries as plain output lines (control characters already escaped, no SGR codes).</summary>
public interface IPagerLines
{
    int Count { get; }

    IReadOnlyList<string> Lines(int entry);

    /// <summary>Whether the entry's text contains <paramref name="term"/> (case-insensitive), for search.</summary>
    bool Contains(int entry, string term) => Lines(entry).Any(line => line.Contains(term, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The pager's position and search (pure: no console; tested with a fake screen size and entry source). The position
/// is the top entry and the row within it (a long line wraps over several rows of <see cref="Width"/> characters). The
/// bottom row of the screen is the status line, so <see cref="ContentRows"/> = height − 1. The position never goes
/// past the point where the last row of the newest entry sits on the last content row.
/// </summary>
public sealed class PagerState
{
    private readonly IPagerLines _source;

    public PagerState(IPagerLines source, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
        Width = Math.Max(1, width);
        Height = Math.Max(2, height);
    }

    public int Width { get; private set; }

    public int Height { get; private set; }

    public int ContentRows => Height - 1;

    /// <summary>The entry at the top of the screen.</summary>
    public int Top { get; private set; }

    /// <summary>The row of <see cref="Top"/> shown first (0 unless it wraps above the screen).</summary>
    public int TopRow { get; private set; }

    /// <summary>The last search term (<c>/</c>), for <c>n</c>.</summary>
    public string? SearchTerm { get; private set; }

    /// <summary>The entry the last search found.</summary>
    public int? LastMatch { get; private set; }

    /// <summary>A note for the status line (search wrapped, not found); cleared by the next move.</summary>
    public string? Message { get; private set; }

    public int Count => _source.Count;

    /// <summary>How many rows a line of <paramref name="length"/> characters takes.</summary>
    public static int RowsFor(int length, int width) => length <= 0 ? 1 : (length + width - 1) / width;

    /// <summary>The rows <paramref name="entry"/> takes at the current width.</summary>
    public int RowsOf(int entry) => _source.Lines(entry).Sum(line => RowsFor(line.Length, Width));

    /// <summary>The window changed size: re-wraps, keeps the top entry, and clamps.</summary>
    public void Resize(int width, int height)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(2, height);
        if (Count == 0)
        {
            Top = TopRow = 0;
            return;
        }

        TopRow = Math.Min(TopRow, RowsOf(Top) - 1);
        Clamp();
    }

    /// <summary>The furthest position: the newest entry's last row on the last content row.</summary>
    public (int Entry, int Row) MaxPosition()
    {
        var total = 0;
        for (var i = Count - 1; i >= 0; i--)
        {
            total += RowsOf(i);
            if (total >= ContentRows)
            {
                return (i, total - ContentRows);
            }
        }

        return (0, 0);
    }

    public bool AtEnd => Compare((Top, TopRow), MaxPosition()) >= 0;

    public void LineDown() => Down(1);

    public void LineUp() => Up(1);

    public void PageDown() => Down(ContentRows);

    public void PageUp() => Up(ContentRows);

    /// <summary>The oldest entry at the top (<c>g</c>, Home).</summary>
    public void Oldest()
    {
        Message = null;
        Top = TopRow = 0;
    }

    /// <summary>The newest entries (<c>G</c>, End; where the pager opens).</summary>
    public void Newest()
    {
        Message = null;
        (Top, TopRow) = MaxPosition();
    }

    public void Down(int rows)
    {
        Message = null;
        var max = MaxPosition();
        for (var i = 0; i < rows && Compare((Top, TopRow), max) < 0; i++)
        {
            if (TopRow + 1 < RowsOf(Top))
            {
                TopRow++;
            }
            else
            {
                Top++;
                TopRow = 0;
            }
        }
    }

    public void Up(int rows)
    {
        Message = null;
        for (var i = 0; i < rows && (Top > 0 || TopRow > 0); i++)
        {
            if (TopRow > 0)
            {
                TopRow--;
            }
            else
            {
                Top--;
                TopRow = RowsOf(Top) - 1;
            }
        }
    }

    /// <summary>
    /// Searches forward (case-insensitive substring of the entry's text) from the entry after the top, wrapping to the oldest; a match
    /// becomes the top entry (as far as the end allows). False, with a <see cref="Message"/>, when nothing matches.
    /// </summary>
    /// <param name="interrupted">Asked every <see cref="InterruptCheckEvery"/> entries; true gives the search up.</param>
    public bool Search(string term, Func<bool>? interrupted = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(term);
        SearchTerm = term;
        return SearchFrom(Top + 1, interrupted);
    }

    /// <summary>How often a search asks whether to give up.</summary>
    public const int InterruptCheckEvery = 1000;

    /// <summary>The next match of the last search (<c>n</c>), after the last match.</summary>
    public bool Next(Func<bool>? interrupted = null)
    {
        if (SearchTerm is null)
        {
            Message = "No previous search: press / to search.";
            return false;
        }

        return SearchFrom((LastMatch ?? Top) + 1, interrupted);
    }

    /// <summary>The rows on screen, top to bottom: (entry, row within the entry).</summary>
    public IReadOnlyList<(int Entry, int Row)> Visible()
    {
        var rows = new List<(int, int)>(ContentRows);
        var entry = Top;
        var row = TopRow;
        while (rows.Count < ContentRows && entry < Count)
        {
            var entryRows = RowsOf(entry);
            for (; row < entryRows && rows.Count < ContentRows; row++)
            {
                rows.Add((entry, row));
            }

            entry++;
            row = 0;
        }

        return rows;
    }

    /// <summary>The newest entry on screen (for the status line), or −1 when there are none.</summary>
    public int LastVisibleEntry => Visible() is { Count: > 0 } rows ? rows[^1].Entry : -1;

    private bool SearchFrom(int start, Func<bool>? interrupted)
    {
        var term = SearchTerm!;
        var count = Count;
        for (var step = 0; step < count; step++)
        {
            if (step > 0 && step % InterruptCheckEvery == 0 && interrupted?.Invoke() == true)
            {
                Message = $"Search stopped: {term}";
                return false;
            }

            var entry = (start + step) % count;
            if (_source.Contains(entry, term))
            {
                var wrapped = start + step >= count;
                Top = entry;
                TopRow = 0;
                Clamp();
                LastMatch = entry;
                Message = wrapped ? "Search wrapped to the oldest entry." : null;
                return true;
            }
        }

        Message = $"Not found: {term}";
        return false;
    }

    private void Clamp()
    {
        var max = MaxPosition();
        if (Compare((Top, TopRow), max) > 0)
        {
            (Top, TopRow) = max;
        }
    }

    private static int Compare((int Entry, int Row) a, (int Entry, int Row) b) =>
        a.Entry != b.Entry ? a.Entry.CompareTo(b.Entry) : a.Row.CompareTo(b.Row);
}
