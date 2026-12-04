using System.Collections.Immutable;
using System.Globalization;
using Serilog.Events;

namespace HyperVolume.Agent.Cli;

/// <summary>
/// What a span of command-line output <em>is</em>, and the one place its colour is decided: <see cref="Sgr"/> is the
/// SGR parameter string (<c>ESC[&lt;Sgr&gt;m</c>), empty for no style. Commands name a meaning (<see cref="Error"/>,
/// <see cref="Value"/>, …), never a colour, so the palette is changed here only. 16-colour palette (SGR 30–37/90–97,
/// bold, dim), so the operator's terminal theme decides the exact shade; no background colour except
/// <see cref="LogLevel"/>'s Fatal. Dark blue (34) is never used for text: unreadable on the classic blue PowerShell
/// console. Written only by a colour-enabled <see cref="CliWriter"/>; anywhere else a span is its plain text.
/// </summary>
public readonly record struct CliStyle(string Sgr)
{
    /// <summary>The lead word of a failure: <c>ERROR:</c>, <c>Refused:</c>, <c>FAILED</c> (bold red).</summary>
    public static CliStyle Error { get; } = new("1;91");

    /// <summary>The rest of a failure line, and failure lines without a lead word (red).</summary>
    public static CliStyle ErrorText { get; } = new("91");

    /// <summary>The lead word of a warning: <c>WARNING:</c>, a <c>--force</c> override (bold yellow).</summary>
    public static CliStyle Warning { get; } = new("1;93");

    /// <summary>The rest of a warning line, and a setting's restricting state (<c>SUSPENDED</c>, <c>DISABLED</c>) (yellow).</summary>
    public static CliStyle WarningText { get; } = new("93");

    /// <summary>A change that was made (<c>key created</c>, <c>Added pool …</c>, <c>valid</c>, <c>ACL ok</c>) (green).</summary>
    public static CliStyle Success { get; } = new("92");

    /// <summary>Neutral information and notes (<c>Note:</c>, <c>nothing changed</c>, hints) (bright blue).</summary>
    public static CliStyle Info { get; } = new("94");

    /// <summary>The left side of <c>label: value</c>, column headings (dim).</summary>
    public static CliStyle Label { get; } = new("2");

    /// <summary>The right side of <c>label: value</c>, a setting's set value, pool and volume names in prose (bold).</summary>
    public static CliStyle Value { get; } = new("1");

    /// <summary>A pool key (<c>auth show-key</c>, <c>auth rotate-key</c>): the one thing to copy (bold bright green).</summary>
    public static CliStyle Secret { get; } = new("1;92");

    /// <summary>A command the operator is told to run (bright cyan).</summary>
    public static CliStyle Command { get; } = new("96");

    /// <summary>A file or folder path: deliberately no style (paths are long; colouring them adds noise).</summary>
    public static CliStyle Path { get; } = new("");

    /// <summary>A section title: help groups, <c>Suggested fix:</c>, numbered steps (bold).</summary>
    public static CliStyle Heading { get; } = new("1");

    /// <summary>Secondary detail: timestamps in parentheses, hints in parentheses (dim).</summary>
    public static CliStyle Dim { get; } = new("2");

    /// <summary>
    /// A setting's open, default or unset state: <c>unlimited</c>, <c>no cap</c>, <c>no limit</c>,
    /// <c>not suspended</c>, <c>enabled</c>, <c>true</c>/<c>false</c> after a setting name, <c>none</c> (bright magenta).
    /// </summary>
    public static CliStyle Setting { get; } = new("95");

    /// <summary>
    /// A log entry's component (its <c>SourceContext</c>) in a log view (green; not bright, so it doesn't compete with
    /// the level).
    /// </summary>
    public static CliStyle LogComponent { get; } = new("32");

    /// <summary>
    /// Text matching a log view's <c>--grep</c> or the pager's search (inverse video: not a colour, so it shows on any
    /// theme).
    /// </summary>
    public static CliStyle LogMatch { get; } = new("7");

    /// <summary>Colours a log kind can get (<see cref="LogKind"/>): none that a level or another style uses.</summary>
    private static readonly ImmutableArray<string> LogKindPalette = ["95", "35", "36", "97"];

    /// <summary>
    /// A log level's tag (<c>[INF]</c>, …). Fatal is the one background colour in the CLI (bold white on red): the
    /// event that stopped the agent.
    /// </summary>
    public static CliStyle LogLevel(LogEventLevel level) => level switch
    {
        LogEventLevel.Verbose or LogEventLevel.Debug => Dim,
        LogEventLevel.Information => Info,
        LogEventLevel.Warning => Warning,
        LogEventLevel.Error => Error,
        LogEventLevel.Fatal => new("1;97;41"),
        _ => new(""),
    };

    /// <summary>
    /// A log kind's name (<c>agent</c>, <c>audit</c>, or any kind found later): a colour picked by a stable hash of the
    /// name (FNV-1a over its lower-case UTF-16 code units), so a kind has the same colour on every run and every host.
    /// Two kinds may share a colour; the name tells them apart.
    /// </summary>
    public static CliStyle LogKind(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        var hash = 2166136261u;
        foreach (var c in kind.ToLower(CultureInfo.InvariantCulture))
        {
            hash = unchecked((hash ^ c) * 16777619u);
        }

        return new(LogKindPalette[(int)(hash % (uint)LogKindPalette.Length)]);
    }
}
