using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using HyperVolume.Agent.Configuration;

namespace HyperVolume.Agent.Cli;

/// <summary>
/// The Windows side of the interactive console: reading lines from the real console (Ctrl+C at the prompt clears the
/// line instead of ending the process; during a command Ctrl+C behaves exactly as it does outside the console),
/// noticing the exe was opened from Explorer, and reopening the console as administrator.
/// </summary>
internal sealed partial class ShellConsole : IShellInput, IDisposable
{
    /// <summary>How long a null <c>ReadLine</c> waits for the Ctrl+C handler (it runs on another thread) before it counts as end of input.</summary>
    private static readonly TimeSpan InterruptGrace = TimeSpan.FromSeconds(1);

    private const int ErrorCancelled = 1223;

    private readonly ManualResetEventSlim _interrupted = new();
    private volatile bool _atPrompt;

    public ShellConsole() => Console.CancelKeyPress += OnCancel;

    public ShellRead Read()
    {
        _interrupted.Reset();
        _atPrompt = true;
        try
        {
            string? line;
            try
            {
                line = Console.ReadLine();
            }
            catch (IOException) when (_interrupted.Wait(InterruptGrace))
            {
                // A wide-character console read can fail with ERROR_OPERATION_ABORTED on Ctrl+C instead of returning null.
                return new ShellRead(ShellReadKind.Interrupted);
            }

            if (line is not null)
            {
                return new ShellRead(ShellReadKind.Line, line);
            }

            // Windows returns null for Ctrl+C (handler cancelled) as well as for Ctrl+Z: tell them apart by the handler.
            // _atPrompt stays true through the wait, so a late handler still cancels rather than ending the process.
            return !Console.IsInputRedirected && _interrupted.Wait(InterruptGrace)
                ? new ShellRead(ShellReadKind.Interrupted)
                : new ShellRead(ShellReadKind.EndOfInput);
        }
        finally
        {
            _atPrompt = false;
        }
    }

    public void Clear() => Console.Clear();

    public void Dispose()
    {
        Console.CancelKeyPress -= OnCancel;
        _interrupted.Dispose();
    }

    private void OnCancel(object? sender, ConsoleCancelEventArgs e)
    {
        if (_atPrompt && e.SpecialKey == ConsoleSpecialKey.ControlC)
        {
            e.Cancel = true;
            _interrupted.Set();
        }
    }

    /// <summary>
    /// How many processes share this process's console, at most 2 (0: no console). 1: Windows made the console for
    /// this process, as when the exe is double-clicked in Explorer. See <see cref="ShellLaunch.OpensOnLaunch"/>.
    /// </summary>
    public static unsafe uint ConsoleProcessCount()
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        var processes = stackalloc uint[2];
        return GetConsoleProcessList(processes, 2);
    }

    /// <summary>
    /// Starts <c>HyperVolume.Agent.exe [--no-color] shell</c> elevated (UAC prompt) in a new console window.
    /// </summary>
    public static ShellElevation StartElevated(bool noColour, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(error);

        // UAC builds the elevated process's environment from the user's profile, not from this process: a settings
        // override would be dropped silently and the elevated console would manage a different VHDX root.
        if (Environment.GetEnvironmentVariable(SettingsPaths.OverrideVariable) is { Length: > 0 })
        {
            error.ErrorLine($"Can't reopen the console as administrator while {SettingsPaths.OverrideVariable} is set: the elevated console wouldn't see it. Open an elevated prompt, set it there, then run '{AgentCommandLine.ShellVerb}'.");
            return ShellElevation.Failed;
        }

        if (Environment.ProcessPath is not { } exe)
        {
            error.ErrorLine("Can't reopen the console as administrator: this program's path is unknown.");
            return ShellElevation.Failed;
        }

        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = true,
            Verb = "runas",
            Arguments = noColour ? $"{GlobalOptions.NoColorFlag} {AgentCommandLine.ShellVerb}" : AgentCommandLine.ShellVerb,
            WorkingDirectory = Environment.CurrentDirectory,
        };
        try
        {
            Process.Start(start)?.Dispose();
            return ShellElevation.Started;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return ShellElevation.Declined;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            error.ErrorLine($"Can't reopen the console as administrator: {ex.Message}");
            return ShellElevation.Failed;
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial uint GetConsoleProcessList(uint* processList, uint processCount);
}
