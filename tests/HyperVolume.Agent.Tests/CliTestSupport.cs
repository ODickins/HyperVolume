using System.Text.RegularExpressions;
using HyperVolume.Agent.Cli;

namespace HyperVolume.Agent.Tests;

/// <summary>What an admin command printed. <see cref="TempPath"/> is replaced by <c>&lt;temp&gt;</c> when compared.</summary>
public sealed record CliRun(int ExitCode, string Output, string Error, string TempPath, ListLogSink? Log = null);

/// <summary>How a command test captures output.</summary>
public enum CliMode
{
    /// <summary>A bare <see cref="StringWriter"/>, as every command test has always used.</summary>
    Bare,

    /// <summary>A <see cref="CliWriter"/> without colour: what <c>Program.cs</c> builds for a redirected stream or <c>NO_COLOR</c>.</summary>
    Plain,

    /// <summary>A colour-enabled <see cref="CliWriter"/>.</summary>
    Colour,
}

/// <summary>The stdout/stderr pair a command test passes, in one of the <see cref="CliMode"/>s.</summary>
public sealed class CliCapture
{
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();

    public CliCapture(CliMode mode)
    {
        Output = mode == CliMode.Bare ? _output : new CliWriter(_output, mode == CliMode.Colour);
        Error = mode == CliMode.Bare ? _error : new CliWriter(_error, mode == CliMode.Colour);
    }

    public TextWriter Output { get; }

    public TextWriter Error { get; }

    public CliRun Result(int exitCode, string tempPath, ListLogSink? log = null) => new(exitCode, _output.ToString(), _error.ToString(), tempPath, log);
}

/// <summary>
/// Full-output ("golden") comparisons for the admin commands: plain output must stay byte for byte what it was, and
/// coloured output, stripped of its SGR codes, must be exactly that plain text.
/// </summary>
public static partial class Golden
{
    /// <summary>
    /// Compares a command's whole stdout and stderr. <paramref name="expectedOutput"/>/<paramref name="expectedError"/>
    /// are raw literals without the final line break ("" = nothing written). Paths under the run's temp folder read
    /// <c>&lt;temp&gt;/…</c> with <c>/</c> separators; each (value, token) in <paramref name="tokens"/> is replaced by its
    /// token (keys, GUIDs); line endings are compared as written. A coloured run (any SGR code in it) is first checked for styles left open at a line end, then
    /// stripped of its SGR codes.
    /// </summary>
    public static void Equal(CliRun run, int exitCode, string expectedOutput, string expectedError, params (string Value, string Token)[] tokens)
    {
        ArgumentNullException.ThrowIfNull(run);
        Assert.Equal(Expected(expectedError), Normalise(run.Error, run.TempPath, tokens));
        Assert.Equal(Expected(expectedOutput), Normalise(run.Output, run.TempPath, tokens));
        Assert.Equal(exitCode, run.ExitCode);
    }

    /// <summary>
    /// A raw literal (no final line break) as the text a command writes: every line ending in
    /// <see cref="Environment.NewLine"/>. The output isn't normalised, so a changed line ending fails.
    /// </summary>
    public static string Expected(string literal) => literal.Length == 0 ? "" : literal.ReplaceLineEndings(Environment.NewLine) + Environment.NewLine;

    public static string Normalise(string text, string tempPath, params (string Value, string Token)[] tokens)
    {
        ArgumentNullException.ThrowIfNull(text);
        AssertNoOpenStyleAtLineEnd(text);
        text = StripSgr(text);
        foreach (var (value, token) in tokens)
        {
            text = text.Replace(value, token, StringComparison.Ordinal);
        }

        return Regex.Replace(text, Regex.Escape(tempPath) + @"(?<rest>(?:[\\/][^\s'"",;:()\\/]*)*)", m => "<temp>" + m.Groups["rest"].Value.Replace('\\', '/'));
    }

    /// <summary>The text without SGR sequences (<c>ESC[…m</c>).</summary>
    public static string StripSgr(string text) => SgrPattern().Replace(text, "");

    /// <summary>Every SGR that sets a style is followed by a reset before the next line break (and before the end).</summary>
    public static void AssertNoOpenStyleAtLineEnd(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var open = false;
            foreach (Match sgr in SgrPattern().Matches(line))
            {
                open = sgr.Value != CliWriter.Reset;
            }

            Assert.False(open, $"A style is left open at the end of the line: {line.Replace("\u001b", "ESC", StringComparison.Ordinal)}");
        }
    }

    /// <summary>The SGR codes around <paramref name="text"/> in coloured output: <c>ESC[&lt;sgr&gt;m</c> + text + reset.</summary>
    public static string Styled(CliStyle style, string text) => CliWriter.Start(style) + text + CliWriter.Reset;

    [GeneratedRegex("\u001b\\[[0-9;]*m")]
    private static partial Regex SgrPattern();
}
