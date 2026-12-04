using HyperVolume.Agent.Cli;
using Serilog.Events;

namespace HyperVolume.Agent.Logs;

/// <summary>How entries are shown: <see cref="FullSource"/> (<c>--full-source</c>) and the text to highlight (<c>--grep</c>, a search).</summary>
public sealed record LogRenderOptions(bool FullSource = false, IReadOnlyList<string>? Highlights = null)
{
    public static LogRenderOptions Default { get; } = new();
}

/// <summary>
/// An entry as output lines of styled spans: every physical line is <c>&lt;logname&gt;: &lt;text&gt;</c>, so a filtered
/// or interleaved view never loses which file a line came from. Header lines read
/// <c>&lt;timestamp&gt; [&lt;LVL&gt;] &lt;component&gt;: &lt;message&gt;</c> (the timestamp as in the file); continuation
/// lines are indented under the message. All log text is <see cref="CliSpan.Untrusted"/>: its control characters are
/// escaped on any writer, so a VM name or Notes in a log line can't drive the operator's terminal. Styles come from
/// <see cref="CliStyle"/> (<see cref="CliStyle.LogKind"/>, <see cref="CliStyle.LogLevel"/>, …), shown only by a
/// colour-enabled <see cref="CliWriter"/>.
/// </summary>
public static class LogRenderer
{
    /// <summary>The lines of <paramref name="entry"/>, from line <paramref name="fromLine"/> (a follower printing the rest of an entry).</summary>
    public static IReadOnlyList<CliSpan[]> Render(LogEntry entry, LogRenderOptions options, int fromLine = 0)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(options);
        var prefix = Prefix(entry.File);
        var result = new List<CliSpan[]>(entry.Lines.Count);
        if (entry.Header is not { } header)
        {
            for (var i = fromLine; i < entry.Lines.Count; i++)
            {
                result.Add([.. prefix, .. Highlight(entry.Lines[i], null, options)]);
            }

            return result;
        }

        var (headerSpans, messageColumn) = HeaderSpans(entry.Lines[0], header, options);
        if (fromLine == 0)
        {
            result.Add([.. prefix, .. headerSpans]);
        }

        var indent = CliSpan.Plain(new string(' ', messageColumn));
        var continuation = header.Level is LogEventLevel.Error or LogEventLevel.Fatal ? CliStyle.ErrorText : CliStyle.Dim;
        for (var i = Math.Max(1, fromLine); i < entry.Lines.Count; i++)
        {
            result.Add([.. prefix, indent, .. Highlight(entry.Lines[i], continuation, options)]);
        }

        return result;
    }

    /// <summary>The plain text of a rendered line (what a redirected stream gets; control characters escaped).</summary>
    public static string PlainText(IEnumerable<CliSpan> line) => string.Concat(line.Select(s => s.PlainText));

    /// <summary><c>HyperVolume.Agent.Leases.LeaseStore</c> → <c>LeaseStore</c>.</summary>
    public static string ShortSource(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var dot = source.LastIndexOf('.');
        return dot < 0 || dot == source.Length - 1 ? source : source[(dot + 1)..];
    }

    /// <summary><c>&lt;logname&gt;: </c>, the name in its kind's colour.</summary>
    public static CliSpan[] Prefix(LogFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return [CliSpan.Untrusted(file.LogName + ":", CliStyle.LogKind(file.Kind)), CliSpan.Plain(" ")];
    }

    /// <summary>The message's style by level: warnings yellow, errors red, fatal bold red, else plain.</summary>
    private static CliStyle? MessageStyle(LogEventLevel? level) => level switch
    {
        LogEventLevel.Warning => CliStyle.WarningText,
        LogEventLevel.Error => CliStyle.ErrorText,
        LogEventLevel.Fatal => CliStyle.Error,
        _ => null,
    };

    private static (List<CliSpan> Spans, int MessageColumn) HeaderSpans(string line, LogHeader header, LogRenderOptions options)
    {
        var spans = new List<CliSpan>();
        var levelStyle = header.Level is { } level ? CliStyle.LogLevel(level) : (CliStyle?)null;
        spans.AddRange(Highlight(line[..header.TimestampLength], CliStyle.Dim, options));
        if (header.IsAgent)
        {
            spans.Add(CliSpan.Plain(" "));
            spans.AddRange(Highlight(line.Substring(header.LevelStart, header.LevelLength), levelStyle, options));
            spans.Add(CliSpan.Plain(" "));
            var component = header.Component ?? "";
            spans.AddRange(Highlight(options.FullSource ? component : ShortSource(component), CliStyle.LogComponent, options));
            spans.Add(CliSpan.Plain(": "));
        }
        else if (header.LevelLength > 0)
        {
            spans.AddRange(Highlight(line[header.TimestampLength..header.LevelStart], null, options));
            spans.AddRange(Highlight(line.Substring(header.LevelStart, header.LevelLength), levelStyle, options));
        }

        var column = spans.Sum(s => s.PlainText.Length);
        spans.AddRange(Highlight(line[header.MessageStart..], MessageStyle(header.Level), options));
        return (spans, column);
    }

    /// <summary>
    /// <paramref name="text"/> in <paramref name="style"/>, with every case-insensitive occurrence of a highlight in
    /// <see cref="CliStyle.LogMatch"/>.
    /// </summary>
    private static IEnumerable<CliSpan> Highlight(string text, CliStyle? style, LogRenderOptions options)
    {
        if (text.Length == 0)
        {
            yield break;
        }

        var terms = options.Highlights;
        if (terms is null || terms.Count == 0)
        {
            yield return CliSpan.Untrusted(text, style);
            yield break;
        }

        var position = 0;
        while (position < text.Length)
        {
            var (at, length) = NextMatch(text, position, terms);
            if (at < 0)
            {
                yield return CliSpan.Untrusted(text[position..], style);
                yield break;
            }

            if (at > position)
            {
                yield return CliSpan.Untrusted(text[position..at], style);
            }

            yield return CliSpan.Untrusted(text.Substring(at, length), CliStyle.LogMatch);
            position = at + length;
        }
    }

    private static (int At, int Length) NextMatch(string text, int from, IReadOnlyList<string> terms)
    {
        var best = (-1, 0);
        foreach (var term in terms)
        {
            if (term.Length == 0)
            {
                continue;
            }

            var at = text.IndexOf(term, from, StringComparison.OrdinalIgnoreCase);
            if (at >= 0 && (best.Item1 < 0 || at < best.Item1 || (at == best.Item1 && term.Length > best.Item2)))
            {
                best = (at, term.Length);
            }
        }

        return best;
    }
}
