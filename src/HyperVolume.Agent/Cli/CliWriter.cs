using System.Text;

namespace HyperVolume.Agent.Cli;

/// <summary>
/// The writer <c>Program.cs</c> wraps stdout and stderr in, colour or not. Everything written through it has its
/// control characters escaped (<see cref="ControlChars"/>; line breaks kept), so a VM name, a Notes field, a
/// description or an exception message can't drive the console, whether or not the line that prints it is styled.
/// With <see cref="Colour"/>, the <see cref="CliText"/> helpers wrap styled spans in SGR codes, each closed by a reset
/// before the end of its line; without it, they write plain text. Plain <c>WriteLine</c> calls behave exactly as on the
/// inner writer (apart from that escaping). Commands keep taking a <see cref="TextWriter"/>: tests pass a
/// <see cref="StringWriter"/> and get the plain text.
/// </summary>
public sealed class CliWriter(TextWriter inner, bool colour) : TextWriter(inner.FormatProvider)
{
    /// <summary>Ends every styled span.</summary>
    public const string Reset = "\u001b[0m";

    private readonly TextWriter _inner = inner;

    /// <summary>True when styled spans are written with their SGR codes (a capable console; see <see cref="ConsoleColourSupport"/>).</summary>
    public bool Colour { get; } = colour;

    public override Encoding Encoding => _inner.Encoding;

    /// <summary>The SGR sequence that starts <paramref name="style"/> (empty for no style).</summary>
    public static string Start(CliStyle style) => string.IsNullOrEmpty(style.Sgr) ? "" : $"\u001b[{style.Sgr}m";

    public override void Write(char value)
    {
        if (ControlChars.IsEscaped(value) && value != '\n')
        {
            _inner.Write(ControlChars.Escape(value.ToString()));
        }
        else
        {
            _inner.Write(value);
        }
    }

    public override void Write(string? value) => _inner.Write(ControlChars.EscapeKeepingNewLines(value));

    public override void Write(char[] buffer, int index, int count) => _inner.Write(ControlChars.EscapeKeepingNewLines(buffer.AsSpan(index, count)));

    public override void Write(ReadOnlySpan<char> buffer) => _inner.Write(ControlChars.EscapeKeepingNewLines(buffer));

    public override void WriteLine() => _inner.WriteLine();

    public override void WriteLine(string? value) => _inner.WriteLine(ControlChars.EscapeKeepingNewLines(value));

    public override void WriteLine(char value)
    {
        Write(value);
        _inner.WriteLine();
    }

    public override void WriteLine(char[] buffer, int index, int count) => _inner.WriteLine(ControlChars.EscapeKeepingNewLines(buffer.AsSpan(index, count)));

    public override void WriteLine(ReadOnlySpan<char> buffer) => _inner.WriteLine(ControlChars.EscapeKeepingNewLines(buffer));

    public override void Flush() => _inner.Flush();

    /// <summary>
    /// <paramref name="text"/> (control characters already escaped as the caller wants, line breaks kept) in
    /// <paramref name="style"/>: with colour, each line's part is wrapped in the style's SGR and a reset, so no style is
    /// ever open across a line break; without colour, the text alone.
    /// </summary>
    internal void WriteStyled(CliStyle style, string text)
    {
        var escaped = ControlChars.EscapeKeepingNewLines(text);
        var start = Start(style);
        if (!Colour || start.Length == 0)
        {
            _inner.Write(escaped);
            return;
        }

        var lines = escaped.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                _inner.Write('\n');
            }

            var line = lines[i];
            var cr = line.EndsWith('\r') ? "\r" : "";
            var content = line[..^cr.Length];
            if (content.Length > 0)
            {
                _inner.Write(start);
                _inner.Write(content);
                _inner.Write(Reset);
            }

            _inner.Write(cr);
        }
    }

    /// <summary>Flushes; never disposes the inner writer (the process's console streams).</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Flush();
        }

        base.Dispose(disposing);
    }
}
