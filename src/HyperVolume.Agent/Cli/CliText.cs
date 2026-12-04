namespace HyperVolume.Agent.Cli;

/// <summary>
/// One span of a command's output line: its text, its meaning (<see cref="Style"/>; null = plain), and whether the text
/// comes from outside the command line (<see cref="IsUntrusted"/>: a VM name or Notes, a description, a pattern, a
/// principal name), in which case every control character in it is escaped, tab and newline included, on any writer.
/// The factories name the common meanings: <c>CliSpan.Label("Pool:")</c>, <c>CliSpan.Value(pool)</c>,
/// <c>CliSpan.Untrusted(vmName)</c>, <c>CliSpan.Plain(" ")</c>.
/// </summary>
public readonly record struct CliSpan(CliStyle? Style, string Text, bool IsUntrusted = false)
{
    /// <summary>What the span writes when there is no colour: <see cref="Text"/>, escaped if <see cref="IsUntrusted"/>.</summary>
    public string PlainText => IsUntrusted ? ControlChars.Escape(Text) : Text;

    public static CliSpan Plain(string text) => new(null, text);

    public static CliSpan Styled(CliStyle style, string text) => new(style, text);

    /// <summary>Text from outside the command line, optionally styled; control characters escaped.</summary>
    public static CliSpan Untrusted(string? text, CliStyle? style = null) => new(style, text ?? "", IsUntrusted: true);

    public static CliSpan Error(string text) => new(CliStyle.Error, text);

    public static CliSpan ErrorText(string text) => new(CliStyle.ErrorText, text);

    public static CliSpan Warning(string text) => new(CliStyle.Warning, text);

    public static CliSpan WarningText(string text) => new(CliStyle.WarningText, text);

    public static CliSpan Success(string text) => new(CliStyle.Success, text);

    public static CliSpan Info(string text) => new(CliStyle.Info, text);

    public static CliSpan Label(string text) => new(CliStyle.Label, text);

    public static CliSpan Value(string text) => new(CliStyle.Value, text);

    public static CliSpan Secret(string text) => new(CliStyle.Secret, text);

    public static CliSpan Command(string text) => new(CliStyle.Command, text);

    public static CliSpan Heading(string text) => new(CliStyle.Heading, text);

    public static CliSpan Dim(string text) => new(CliStyle.Dim, text);

    public static CliSpan Setting(string text) => new(CliStyle.Setting, text);

    /// <summary>The spans' text joined, unstyled and unescaped: the same words for a log or an audit record.</summary>
    public static string TextOf(IEnumerable<CliSpan> spans) => string.Concat(spans.Select(s => s.Text));
}

/// <summary>
/// Styled output on any <see cref="TextWriter"/>: in colour only on a <see cref="CliWriter"/> whose
/// <see cref="CliWriter.Colour"/> is on; on every other writer (a redirected stream, <c>NO_COLOR</c>, a test's
/// <see cref="StringWriter"/>) exactly the plain text. So converting a line to styles never changes its plain text.
/// Every styled span ends with a reset; no line carries an open style past its newline.
/// </summary>
public static class CliText
{
    /// <summary>Writes <paramref name="text"/> in <paramref name="style"/>.</summary>
    public static void Write(this TextWriter writer, CliStyle style, string text) => writer.Spans(new CliSpan(style, text));

    /// <summary>Writes <paramref name="text"/> in <paramref name="style"/>, then a line break.</summary>
    public static void WriteLine(this TextWriter writer, CliStyle style, string text) => writer.Line(new CliSpan(style, text));

    /// <summary>Writes a value from outside the command line (control characters escaped), in <paramref name="style"/> (default <see cref="CliStyle.Value"/>).</summary>
    public static void WriteValue(this TextWriter writer, string? untrusted, CliStyle? style = null) =>
        writer.Spans(CliSpan.Untrusted(untrusted, style ?? CliStyle.Value));

    /// <summary>Writes the spans, without a line break.</summary>
    public static void Spans(this TextWriter writer, params ReadOnlySpan<CliSpan> spans)
    {
        ArgumentNullException.ThrowIfNull(writer);
        foreach (var span in spans)
        {
            if (span.Style is { } style && writer is CliWriter { Colour: true } cli)
            {
                cli.WriteStyled(style, span.PlainText);
            }
            else
            {
                writer.Write(span.PlainText);
            }
        }
    }

    /// <summary>Spans of one line, then a line break.</summary>
    public static void Line(this TextWriter writer, params ReadOnlySpan<CliSpan> spans)
    {
        writer.Spans(spans);
        writer.WriteLine();
    }

    /// <summary>
    /// <c>label value</c> on one line: <paramref name="label"/> (dim) padded with spaces to <paramref name="pad"/>
    /// characters (exactly today's literal spacing, e.g. <c>"Pool:     "</c> = pad 10), then the value in
    /// <paramref name="valueStyle"/> (default <see cref="CliStyle.Value"/>).
    /// </summary>
    public static void KeyValue(this TextWriter writer, string label, string value, CliStyle? valueStyle = null, int pad = 0)
    {
        ArgumentNullException.ThrowIfNull(label);
        writer.Line(CliSpan.Label(label), CliSpan.Plain(new string(' ', Math.Max(0, pad - label.Length))), new CliSpan(valueStyle ?? CliStyle.Value, value));
    }

    /// <summary>A failure: <paramref name="lead"/> (<c>Refused:</c>, <c>ERROR:</c>, <c>FAILED:</c>) bold red, a space, <paramref name="rest"/> red.</summary>
    public static void ErrorLine(this TextWriter writer, string lead, string rest) =>
        writer.Line(CliSpan.Error(lead), CliSpan.Plain(" "), CliSpan.ErrorText(rest));

    /// <summary>A whole line that reports a failure without a lead word (red).</summary>
    public static void ErrorLine(this TextWriter writer, string text) => writer.Line(CliSpan.ErrorText(text));

    /// <summary>A warning: <c>WARNING:</c> bold yellow, a space, <paramref name="rest"/> yellow.</summary>
    public static void WarningLine(this TextWriter writer, string rest) =>
        writer.Line(CliSpan.Warning("WARNING:"), CliSpan.Plain(" "), CliSpan.WarningText(rest));

    /// <summary>A change that was made (green).</summary>
    public static void SuccessLine(this TextWriter writer, string text) => writer.Line(CliSpan.Success(text));

    /// <summary>Neutral information or a note (bright blue).</summary>
    public static void InfoLine(this TextWriter writer, string text) => writer.Line(CliSpan.Info(text));

    /// <summary>
    /// A line of a command's usage text, written exactly as given: a leading <c>Usage</c> as a heading, and a command
    /// line (<c>HyperVolume.Agent.exe …</c>, after the indent or after <c>Usage: </c>, up to two spaces or the end) as
    /// <see cref="CliStyle.Command"/>; the rest (descriptions) plain.
    /// </summary>
    public static void UsageLine(this TextWriter writer, string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        const string Usage = "Usage";
        const string Exe = "HyperVolume.Agent.exe";
        var spans = new List<CliSpan>();
        var rest = line;
        if (rest.StartsWith(Usage, StringComparison.Ordinal))
        {
            spans.Add(CliSpan.Heading(Usage));
            rest = rest[Usage.Length..];
            if (rest.StartsWith(": " + Exe, StringComparison.Ordinal))
            {
                spans.Add(CliSpan.Plain(": "));
                rest = rest[2..];
            }
        }

        var indent = rest.Length - rest.TrimStart(' ').Length;
        if (rest[indent..].StartsWith(Exe, StringComparison.Ordinal))
        {
            var end = rest.IndexOf("  ", indent, StringComparison.Ordinal);
            end = end < 0 ? rest.Length : end;
            spans.Add(CliSpan.Plain(rest[..indent]));
            spans.Add(CliSpan.Command(rest[indent..end]));
            rest = rest[end..];
        }

        spans.Add(CliSpan.Plain(rest));
        writer.Line([.. spans]);
    }

    /// <summary>A command to run on a line of its own: <paramref name="indent"/> plain, the command in <see cref="CliStyle.Command"/>.</summary>
    public static void CommandLine(this TextWriter writer, string indent, string command) =>
        writer.Line(CliSpan.Plain(indent), CliSpan.Command(command));
}
