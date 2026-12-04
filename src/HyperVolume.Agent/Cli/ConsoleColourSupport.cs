using System.Runtime.InteropServices;

namespace HyperVolume.Agent.Cli;

/// <summary>stdout or stderr.</summary>
public enum ConsoleStream
{
    Output,
    Error,
}

/// <summary>
/// What one console stream can do. <see cref="Vt"/>: a console whose virtual-terminal processing is on (it was, or it
/// could be enabled), so escape sequences are interpreted, not printed (a pager needs only this). <see cref="Colour"/>:
/// <see cref="Vt"/>, and colour isn't turned off (<c>NO_COLOR</c>, <c>--no-color</c>, <c>TERM=dumb</c>).
/// </summary>
public readonly record struct ConsoleStreamSupport(bool Vt, bool Colour);

/// <summary>Turns VT processing on for a stream's console and back off (Windows console modes; a fake in tests).</summary>
internal interface IConsoleVt
{
    /// <summary>
    /// True when <paramref name="stream"/> is a console with VT processing on now (already, or enabled by this call);
    /// <paramref name="originalMode"/> is its mode before, for <see cref="Restore"/>. False: not a console, or the mode
    /// can't be set (no colour then).
    /// </summary>
    bool TryEnable(ConsoleStream stream, out uint originalMode);

    void Restore(ConsoleStream stream, uint originalMode);
}

/// <summary>
/// Decides, per stream, whether the admin commands' output is coloured, and enables VT processing on the console for it.
/// Off when the stream is redirected (decided per stream: <c>auth show-key &gt; file</c> stays plain even if stderr is
/// coloured; this also covers remote PowerShell, whose streams are redirected, and PowerShell ISE, which has no
/// console), when <c>NO_COLOR</c> is set to anything non-empty (https://no-color.org), with the global
/// <c>--no-color</c>, with <c>TERM=dumb</c>, or when VT mode can't be enabled. Windows Terminal has VT on already;
/// classic conhost (what most Hyper-V hosts open) doesn't until <c>SetConsoleMode</c> sets
/// <c>ENABLE_VIRTUAL_TERMINAL_PROCESSING</c>. <see cref="Restore"/> (also <see cref="Dispose"/>) puts every mode back,
/// on the main path only; Ctrl+C (<see cref="ResetOnCancel"/>) only writes a reset. One instance per process, owned by
/// <c>Program.cs</c>.
/// </summary>
public sealed class ConsoleColourSupport : IDisposable
{
    public const string NoColorVariable = "NO_COLOR";
    public const string TermVariable = "TERM";

    private readonly IConsoleVt _vt;
    private readonly List<(ConsoleStream Stream, uint Mode)> _changed;
    private int _restored;
    private ConsoleCancelEventHandler? _cancelHandler;

    private ConsoleColourSupport(IConsoleVt vt, ConsoleStreamSupport output, ConsoleStreamSupport error, List<(ConsoleStream, uint)> changed)
    {
        _vt = vt;
        Out = output;
        Err = error;
        _changed = changed;
    }

    public ConsoleStreamSupport Out { get; }

    public ConsoleStreamSupport Err { get; }

    /// <summary>For this process's console: the real environment, redirection and Windows console modes.</summary>
    public static ConsoleColourSupport Enable(bool noColourFlag) =>
        Enable(noColourFlag, Environment.GetEnvironmentVariable, Console.IsOutputRedirected, Console.IsErrorRedirected,
            OperatingSystem.IsWindows() ? new WindowsConsoleVt() : new AnsiTerminalVt());

    /// <param name="noColourFlag">The global <c>--no-color</c> was given.</param>
    /// <param name="getEnvironment">Reads an environment variable (<c>NO_COLOR</c>, <c>TERM</c>).</param>
    internal static ConsoleColourSupport Enable(bool noColourFlag, Func<string, string?> getEnvironment, bool outputRedirected, bool errorRedirected, IConsoleVt vt)
    {
        ArgumentNullException.ThrowIfNull(getEnvironment);
        ArgumentNullException.ThrowIfNull(vt);
        var allowed = ColourAllowed(noColourFlag, getEnvironment);
        var changed = new List<(ConsoleStream, uint)>();
        ConsoleStreamSupport For(ConsoleStream stream, bool redirected)
        {
            if (redirected || !vt.TryEnable(stream, out var original))
            {
                return new ConsoleStreamSupport(Vt: false, Colour: false);
            }

            changed.Add((stream, original));
            return new ConsoleStreamSupport(Vt: true, Colour: allowed);
        }

        var output = For(ConsoleStream.Output, outputRedirected);
        var error = For(ConsoleStream.Error, errorRedirected);
        return new ConsoleColourSupport(vt, output, error, changed);
    }

    /// <summary>Colour isn't turned off by the user: no <c>--no-color</c>, <c>NO_COLOR</c> unset or empty, <c>TERM</c> not <c>dumb</c>.</summary>
    public static bool ColourAllowed(bool noColourFlag, Func<string, string?> getEnvironment)
    {
        ArgumentNullException.ThrowIfNull(getEnvironment);
        return !noColourFlag
            && string.IsNullOrEmpty(getEnvironment(NoColorVariable))
            && !string.Equals(getEnvironment(TermVariable), "dumb", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// <c>run</c>'s console log: Serilog's own colours, unless <c>NO_COLOR</c> is set, <c>--no-color</c> was given, or
    /// stdout is redirected; then no theme (plain text).
    /// </summary>
    public static bool PlainLogConsole(bool noColourFlag, Func<string, string?> getEnvironment, bool outputRedirected)
    {
        ArgumentNullException.ThrowIfNull(getEnvironment);
        return noColourFlag || outputRedirected || !string.IsNullOrEmpty(getEnvironment(NoColorVariable));
    }

    /// <summary>
    /// Ctrl+C ends the process without running <c>finally</c> blocks: on Ctrl+C, write a reset to every coloured stream
    /// (on the raw <paramref name="output"/>/<paramref name="error"/>, not a <see cref="CliWriter"/>, which would escape
    /// it), then let the process end. The console mode is deliberately <em>not</em> restored here: the handler runs on
    /// another thread while the main thread may be mid-span, and with VT turned off under it the rest of that span's
    /// SGR codes would show as raw text on conhost. VT processing left on is harmless (it is the Windows Terminal
    /// default); the console writes are synchronised, so the reset lands whole, after any started write.
    /// </summary>
    public void ResetOnCancel(TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        _cancelHandler = (_, _) =>
        {
            try
            {
                if (Out.Colour)
                {
                    output.Write(CliWriter.Reset);
                    output.Flush();
                }

                if (Err.Colour)
                {
                    error.Write(CliWriter.Reset);
                    error.Flush();
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The console is going away: nothing more to do.
            }
        };
        Console.CancelKeyPress += _cancelHandler;
    }

    /// <summary>Puts back every console mode this instance changed (in reverse order: both streams may share one console). Once.</summary>
    public void Restore()
    {
        if (Interlocked.Exchange(ref _restored, 1) != 0)
        {
            return;
        }

        for (var i = _changed.Count - 1; i >= 0; i--)
        {
            _vt.Restore(_changed[i].Stream, _changed[i].Mode);
        }
    }

    public void Dispose()
    {
        if (_cancelHandler is not null)
        {
            Console.CancelKeyPress -= _cancelHandler;
            _cancelHandler = null;
        }

        Restore();
    }

    /// <summary>A terminal that speaks VT already (not Windows: the agent only runs there, but its tests don't).</summary>
    private sealed class AnsiTerminalVt : IConsoleVt
    {
        public bool TryEnable(ConsoleStream stream, out uint originalMode)
        {
            originalMode = 0;
            return true;
        }

        public void Restore(ConsoleStream stream, uint originalMode)
        {
        }
    }
}

/// <summary><c>GetConsoleMode</c>/<c>SetConsoleMode</c> on the process's standard output and error handles.</summary>
internal sealed partial class WindowsConsoleVt : IConsoleVt
{
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;
    private const uint EnableVirtualTerminalProcessing = 0x0004;

    public bool TryEnable(ConsoleStream stream, out uint originalMode)
    {
        var handle = Handle(stream);
        if (handle == 0 || handle == -1 || !GetConsoleMode(handle, out originalMode))
        {
            originalMode = 0;
            return false;
        }

        return (originalMode & EnableVirtualTerminalProcessing) != 0
            || SetConsoleMode(handle, originalMode | EnableVirtualTerminalProcessing);
    }

    public void Restore(ConsoleStream stream, uint originalMode)
    {
        var handle = Handle(stream);
        if (handle != 0 && handle != -1)
        {
            SetConsoleMode(handle, originalMode);
        }
    }

    private static nint Handle(ConsoleStream stream) => GetStdHandle(stream == ConsoleStream.Output ? StdOutputHandle : StdErrorHandle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetStdHandle(int standardHandle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(nint consoleHandle, out uint mode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleMode(nint consoleHandle, uint mode);
}
