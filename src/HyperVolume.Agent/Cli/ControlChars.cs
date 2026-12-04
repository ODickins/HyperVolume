using System.Globalization;
using System.Text;

namespace HyperVolume.Agent.Cli;

/// <summary>
/// Terminal-injection safety: control characters in text that reaches the operator's console (a VM's name or Notes, a
/// pool description, file content, an exception message) are written as <c>\uXXXX</c>, so a value containing
/// <c>ESC[…</c> can't recolour, hide or rewrite the console. Applies with and without colour.
/// </summary>
public static class ControlChars
{
    /// <summary>
    /// <paramref name="text"/> with every C0/C1 control character (tab and newline included: a value is one span on
    /// one line) replaced by <c>\uXXXX</c>. Null → empty.
    /// </summary>
    public static string Escape(string? text) => Escape(text.AsSpan(), keepNewLines: false);

    /// <summary>
    /// What <see cref="CliWriter"/> passes on: every C0/C1 control character escaped except a line break (<c>\n</c>,
    /// or <c>\r\n</c> as a pair). A lone <c>\r</c> is escaped: it would let text overwrite its own line.
    /// </summary>
    internal static string EscapeKeepingNewLines(ReadOnlySpan<char> text) => Escape(text, keepNewLines: true);

    /// <summary>True when <paramref name="c"/> is written as <c>\uXXXX</c> by <see cref="Escape(string?)"/>.</summary>
    public static bool IsEscaped(char c) => char.IsControl(c);

    private static string Escape(ReadOnlySpan<char> text, bool keepNewLines)
    {
        var first = IndexOfEscaped(text, keepNewLines);
        if (first < 0)
        {
            return text.ToString();
        }

        var builder = new StringBuilder(text.Length + 8);
        builder.Append(text[..first]);
        for (var i = first; i < text.Length; i++)
        {
            var c = text[i];
            if (!char.IsControl(c) || (keepNewLines && IsLineBreak(text, i)))
            {
                builder.Append(c);
            }
            else
            {
                builder.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    private static int IndexOfEscaped(ReadOnlySpan<char> text, bool keepNewLines)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsControl(text[i]) && !(keepNewLines && IsLineBreak(text, i)))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsLineBreak(ReadOnlySpan<char> text, int i) =>
        text[i] == '\n' || (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n');
}
