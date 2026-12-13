using HyperVolume.Agent.Hosting;

namespace HyperVolume.Agent.Cli;

/// <summary>What one read at the prompt gave.</summary>
public enum ShellReadKind
{
    /// <summary>A line (possibly empty).</summary>
    Line,

    /// <summary>Ctrl+C at the prompt: drop the line and prompt again.</summary>
    Interrupted,

    /// <summary>No more input (Ctrl+Z then Enter, or redirected input that ended): close the console.</summary>
    EndOfInput,
}

public readonly record struct ShellRead(ShellReadKind Kind, string Line = "");

/// <summary>The console the shell reads from (the real one in <c>Program.cs</c>, a script in tests).</summary>
public interface IShellInput
{
    ShellRead Read();

    void Clear();
}

/// <summary>The outcome of asking Windows to reopen the console as administrator.</summary>
public enum ShellElevation
{
    /// <summary>An elevated console is starting; this one closes.</summary>
    Started,

    /// <summary>The UAC prompt was declined; stay here.</summary>
    Declined,

    /// <summary>It couldn't be started (the reason was written to stderr); stay here.</summary>
    Failed,
}

/// <param name="Run">Runs one parsed command exactly as the exe would with those arguments; returns its exit code.</param>
/// <param name="IsElevated">True when this process is elevated (administrator).</param>
/// <param name="Elevate">Starts an elevated console in a new window (UAC).</param>
public sealed record ShellContext(
    IShellInput Input,
    TextWriter Out,
    TextWriter Error,
    Func<AgentInvocation, Task<int>> Run,
    Func<bool> IsElevated,
    Func<ShellElevation> Elevate);

/// <summary>
/// The interactive console (<c>HyperVolume.Agent.exe shell</c>, the Start menu shortcut, or the exe opened from
/// Explorer): a <c>hypervolume&gt;</c> prompt where each line is one admin command, typed as after the exe name
/// (<c>auth show-key --pool web</c>); the exe name itself may be typed too, so lines copied from the docs work. Each
/// command runs exactly as it would from PowerShell (same parser, same code), one at a time, in this process. The
/// console adds only <c>exit</c>/<c>quit</c>, <c>cls</c>/<c>clear</c>, <c>elevate</c> and <c>help &lt;command&gt;</c>.
/// It refuses <c>run</c> (the agent in the foreground belongs in its own prompt) and a nested <c>shell</c>.
/// </summary>
public sealed class InteractiveShell(ShellContext context)
{
    public const string Prompt = "hypervolume";

    private static readonly string[] ExitWords = ["exit", "quit"];
    private static readonly string[] ClearWords = ["cls", "clear"];
    private const string ElevateWord = "elevate";
    private const string ExeName = "HyperVolume.Agent.exe";

    private readonly ShellContext _context = context ?? throw new ArgumentNullException(nameof(context));

    /// <summary>
    /// True when the screen is already spaced: after the banner (it ends with a blank line) and after <c>cls</c>.
    /// Otherwise a blank line goes above the prompt, so each command and its output stand apart.
    /// </summary>
    private bool _spaced = true;

    /// <summary>Runs until <c>exit</c>, end of input, or a successful <c>elevate</c>. Always exit code 0.</summary>
    public async Task<int> RunAsync()
    {
        WriteBanner();
        while (true)
        {
            if (!_spaced)
            {
                _context.Out.WriteLine();
            }

            _spaced = false;
            _context.Out.Spans(CliSpan.Command(Prompt), CliSpan.Plain("> "));
            _context.Out.Flush();
            var read = _context.Input.Read();
            switch (read.Kind)
            {
                case ShellReadKind.EndOfInput:
                    _context.Out.WriteLine();
                    return AgentCommandLine.ExitSuccess;
                case ShellReadKind.Interrupted:
                    _context.Out.WriteLine();
                    continue;
            }

            if (await RunLineAsync(read.Line).ConfigureAwait(false) == LineOutcome.Close)
            {
                return AgentCommandLine.ExitSuccess;
            }
        }
    }

    private enum LineOutcome
    {
        Continue,
        Close,
    }

    private async Task<LineOutcome> RunLineAsync(string line)
    {
        string[] words;
        switch (ShellLine.Split(line).Value)
        {
            case ShellLineError error:
                _context.Error.ErrorLine(error.Message);
                return LineOutcome.Continue;
            case ShellArguments split:
                words = split.Arguments;
                break;
            default:
                return LineOutcome.Continue;
        }

        // PowerShell's call operator and the exe itself, as in a line copied from a prompt or the docs.
        if (words.Length > 0 && words[0] == "&")
        {
            words = words[1..];
        }

        var typedExe = words.Length > 0 && IsExeName(words[0]);
        if (typedExe)
        {
            words = words[1..];
        }

        var (noColour, arguments) = GlobalOptions.Strip(words);
        if (noColour)
        {
            _context.Error.InfoLine($"Colour is set when the console opens; to turn it off, start it with '{ExeName} {GlobalOptions.NoColorFlag} {AgentCommandLine.ShellVerb}'.");
        }

        if (arguments.Length == 0)
        {
            // The exe on its own prints the summary, as it does in a prompt.
            if (typedExe)
            {
                WriteHelp();
            }

            return LineOutcome.Continue;
        }

        var first = arguments[0];
        if (arguments.Length == 1 && IsOneOf(first, ExitWords))
        {
            return LineOutcome.Close;
        }

        if (arguments.Length == 1 && IsOneOf(first, ClearWords))
        {
            _context.Input.Clear();
            _spaced = true;
            return LineOutcome.Continue;
        }

        if (arguments.Length == 1 && string.Equals(first, ElevateWord, StringComparison.OrdinalIgnoreCase))
        {
            return Elevate();
        }

        // 'help pool' = 'pool --help', 'help pool add' = 'pool add --help' (the top-level parser shows the summary for
        // 'help' and ignores the rest).
        if (arguments.Length is 2 or 3 && CommandLine.IsHelp(first))
        {
            arguments = [.. arguments[1..], CommandLine.HelpForms[1]];
        }

        switch (AgentCommandLine.Parse(arguments, isWindowsService: false).Value)
        {
            case ShowHelp:
                WriteHelp();
                return LineOutcome.Continue;
            case RunAgent:
                _context.Error.ErrorLine($"'{AgentCommandLine.RunVerb}' runs the agent in the foreground: start it from its own PowerShell prompt, not from this console.");
                return LineOutcome.Continue;
            case StartShell:
                _context.Error.InfoLine("This is the console already.");
                return LineOutcome.Continue;
            case UsageError usage:
                _context.Error.ErrorLine(usage.Message);
                _context.Error.Line(CliSpan.Plain("Type "), CliSpan.Command("help"), CliSpan.Plain(" for the commands."));
                return LineOutcome.Continue;
            case RunCommand command:
                var exitCode = await CommandLine.RunGuardedAsync(() => _context.Run(command), _context.Error).ConfigureAwait(false);
                _context.Out.Flush();
                _context.Error.Flush();
                if (exitCode != AgentCommandLine.ExitSuccess)
                {
                    _context.Error.Line(CliSpan.Dim($"(exit code {exitCode})"));
                }

                return LineOutcome.Continue;
            default:
                return LineOutcome.Continue;
        }
    }

    private LineOutcome Elevate()
    {
        if (_context.IsElevated())
        {
            _context.Out.InfoLine("This console is already elevated.");
            return LineOutcome.Continue;
        }

        switch (_context.Elevate())
        {
            case ShellElevation.Started:
                return LineOutcome.Close;
            case ShellElevation.Declined:
                _context.Error.WarningLine("Elevation was declined; this console stays as it is.");
                return LineOutcome.Continue;
            default:
                return LineOutcome.Continue;
        }
    }

    /// <summary><c>shell --help</c>: what the console is, how to open it, and its own words.</summary>
    public static void WriteUsage(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.UsageLine($"Usage: {ExeName} {AgentCommandLine.ShellVerb} [{AgentCommandLine.ElevateFlag}]");
        writer.WriteLine();
        writer.WriteLine($"Opens the HyperVolume console: a {Prompt}> prompt where you type the commands without '{ExeName}'.");
        writer.WriteLine("Each command works exactly as it does from PowerShell. The Start menu's 'HyperVolume Agent Console' opens it,");
        writer.WriteLine("and so does double-clicking the exe in Explorer.");
        writer.WriteLine();
        writer.WriteLine($"  {AgentCommandLine.ElevateFlag}          Reopen as administrator (UAC) first, unless it already is. Declined, it opens unelevated.");
        writer.WriteLine();
        writer.WriteLine("In the console:");
        WriteWords(writer);
    }

    private void WriteBanner()
    {
        _context.Out.WriteLine(CliStyle.Heading, $"HyperVolume Agent {AgentInfo.Version} console");
        _context.Out.Line(
            CliSpan.Plain("Type a command without the exe name (e.g. "),
            CliSpan.Command("pool list"),
            CliSpan.Plain("). "),
            CliSpan.Command("help"),
            CliSpan.Plain(" lists them; "),
            CliSpan.Command("exit"),
            CliSpan.Plain(" closes the console."));
        if (!_context.IsElevated())
        {
            _context.Out.WarningLine($"This console isn't elevated: most commands need administrator. Type '{ElevateWord}' to reopen it as administrator.");
        }

        _context.Out.WriteLine();
    }

    private void WriteHelp()
    {
        AgentCommandLine.WriteHelp(_context.Out);
        _context.Out.WriteLine();
        _context.Out.WriteLine(CliStyle.Heading, "In this console");
        _context.Out.WriteLine($"  Type the commands above without '{ExeName}' (with it works too).");
        WriteWords(_context.Out);
    }

    private static void WriteWords(TextWriter writer)
    {
        HelpEntry(writer, "help <command>", "Show a command's options (the same as '<command> --help').");
        HelpEntry(writer, ElevateWord, "Reopen the console as administrator (UAC) in a new window.");
        HelpEntry(writer, string.Join(" | ", ClearWords), "Clear the screen.");
        HelpEntry(writer, string.Join(" | ", ExitWords), "Close the console (Ctrl+Z then Enter does too).");
    }

    private static void HelpEntry(TextWriter writer, string command, string description) =>
        writer.Line(CliSpan.Plain("  "), CliSpan.Command(command), CliSpan.Plain(new string(' ', Math.Max(1, 19 - command.Length)) + description));

    private static bool IsOneOf(string word, string[] words) =>
        words.Any(w => string.Equals(w, word, StringComparison.OrdinalIgnoreCase));

    /// <summary>The exe typed (or pasted) at the start of a line: by name, with or without <c>.exe</c>, or by path.</summary>
    private static bool IsExeName(string word)
    {
        var name = word[(word.LastIndexOfAny(['\\', '/']) + 1)..];
        return string.Equals(name, ExeName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, Path.GetFileNameWithoutExtension(ExeName), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Whether the exe, started with no command, opens the console instead of printing the help.</summary>
public static class ShellLaunch
{
    /// <summary>
    /// Only when it looks like a double-click in Explorer: no arguments, not the service, alone on a console Windows
    /// made for it (<paramref name="consoleProcesses"/> = 1), and none of its streams redirected. A parent without a
    /// console (a scheduled task, a service or script starting it, remoting) also gives a fresh console, but with
    /// redirected streams; then, and in any prompt, no arguments still prints the help.
    /// </summary>
    public static bool OpensOnLaunch(int argumentCount, bool isWindowsService, uint consoleProcesses, bool inputRedirected, bool outputRedirected, bool errorRedirected) =>
        argumentCount == 0 && !isWindowsService && consoleProcesses == 1 && !inputRedirected && !outputRedirected && !errorRedirected;
}
