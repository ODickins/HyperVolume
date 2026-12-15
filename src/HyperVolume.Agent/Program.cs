using System.Diagnostics;
using System.Security.Principal;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Defender;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Logs;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Support;
using HyperVolume.Agent.Volumes;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging.Abstractions;

// Global options come before the command (only there: after it, the same text may be a literal value).
var (noColour, arguments) = GlobalOptions.Strip(args);

// Nothing falls through to starting the agent: only 'run' (or no arguments under the SCM) starts it. See AgentCommandLine.
// Opened from Explorer (no arguments, a console of its own): the interactive console instead of help that would flash
// and close. In a PowerShell or cmd prompt, no arguments still prints the help.
var isWindowsService = WindowsServiceHelpers.IsWindowsService();
var invocation = ShellLaunch.OpensOnLaunch(arguments.Length, isWindowsService, ShellConsole.ConsoleProcessCount(),
        Console.IsInputRedirected, Console.IsOutputRedirected, Console.IsErrorRedirected)
    ? new StartShell(Elevate: false)
    : AgentCommandLine.Parse(arguments, isWindowsService);
if (invocation is RunAgent)
{
    // The service and 'run' log through Serilog (its console sink has its own colours; see LoggingSetup).
    return await AgentHost.RunAsync(noColour);
}

// The Start menu shortcut: reopen elevated (UAC) before showing anything; declined, this console carries on unelevated.
if (invocation is StartShell { Elevate: true } && !IsElevated()
    && ShellConsole.StartElevated(noColour, Console.Error) == ShellElevation.Started)
{
    return AgentCommandLine.ExitSuccess;
}

// Both streams always go through a CliWriter, colour or not: it escapes control characters in everything printed.
using var console = ConsoleColourSupport.Enable(noColour);
var stdout = new CliWriter(Console.Out, console.Out.Colour);
var stderr = new CliWriter(Console.Error, console.Err.Colour);
console.ResetOnCancel(Console.Out, Console.Error);
try
{
    // An unexpected exception goes through the escaping stderr too (a raw .NET crash report wouldn't be escaped).
    return await CommandLine.RunGuardedAsync(() => RunCommandAsync(invocation, stdout, stderr, console, noColour), stderr);
}
finally
{
    stdout.Flush();
    stderr.Flush();
    console.Restore();
}

static bool IsElevated() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

static async Task<int> RunCommandAsync(AgentInvocation invocation, TextWriter stdout, TextWriter stderr, ConsoleColourSupport console, bool noColour)
{
    switch (invocation)
    {
        case StartShell:
        {
            // Each line runs through this same method, so a command behaves exactly as it does from PowerShell.
            using var input = new ShellConsole();
            return await new InteractiveShell(new ShellContext(
                input,
                stdout,
                stderr,
                command => RunCommandAsync(command, stdout, stderr, console, noColour),
                IsElevated,
                () => ShellConsole.StartElevated(noColour, stderr))).RunAsync();
        }

        case ShowHelp:
            AgentCommandLine.WriteHelp(stdout);
            return AgentCommandLine.ExitSuccess;

        case RunCommand { Name: AgentCommandLine.ShellVerb }:
            InteractiveShell.WriteUsage(stdout);
            return AgentCommandLine.ExitSuccess;

        case UsageError usage:
            stderr.ErrorLine(usage.Message);
            stderr.WriteLine();
            AgentCommandLine.WriteHelp(stderr);
            return AgentCommandLine.ExitUsage;

        case RunCommand { Name: ConfigureCommand.Name, Rest: var rest }:
        {
            var settingsPath = SettingsPaths.SettingsFile;
            return ConfigureCommand.Run(rest, settingsPath, stdout, stderr, secureSettingsDirectory: SettingsPaths.IsDefault(settingsPath),
                isElevated: () => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator));
        }

        case RunCommand { Name: ConfigValidateCommand.Name, Rest: var rest }:
        {
            return ConfigValidateCommand.Run(rest, stdout, stderr);
        }

        case RunCommand { Name: StorageCommand.Name, Rest: var rest }:
        {
            var settingsPath = SettingsPaths.SettingsFile;
            var logging = SettingsLoader.Load(settingsPath).Value is SettingsLoaded loaded ? loaded.Settings.Logging : new LoggingOptions();
            await using var log = LoggingSetup.CreateCommandLogger(logging);
            return StorageCommand.Run(rest, settingsPath, Environment.MachineName, TimeProvider.System, log, stdout, stderr,
                () => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator));
        }

        case RunCommand { Name: DefenderCommand.Name, Rest: var rest }:
        {
            // The only place HyperVolume changes antivirus settings (the MSI runs it); add/remove are audited.
            var settingsPath = SettingsPaths.SettingsFile;
            var logging = SettingsLoader.Load(settingsPath).Value is SettingsLoaded loaded ? loaded.Settings.Logging : new LoggingOptions();
            await using var log = LoggingSetup.CreateCommandLogger(logging);
            return await DefenderCommand.RunAsync(rest, new DefenderCommandContext(
                settingsPath,
                Environment.MachineName,
                () => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),
                new WindowsDefenderClient(WindowsDefenderClient.DefaultTimeout),
                log,
                stdout,
                stderr,
                WindowsIdentity.GetCurrent().Name));
        }

        case RunCommand { Name: AuthCommand.Name, Rest: var rest }:
        {
            var settingsPath = SettingsPaths.SettingsFile;
            var logging = SettingsLoader.Load(settingsPath).Value is SettingsLoaded loaded ? loaded.Settings.Logging : new LoggingOptions();
            await using var log = LoggingSetup.CreateCommandLogger(logging);
            return AuthCommand.Run(rest, new AuthCommandContext(
                settingsPath,
                Environment.MachineName,
                TimeProvider.System,
                () => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),
                new RestrictedPoolFolderCreator(),
                new WindowsPoolKeyAclVerifier(),
                log,
                stdout,
                stderr,
                WindowsIdentity.GetCurrent().Name));
        }

        case RunCommand { Name: PoolCommand.Name, Rest: var rest }:
        {
            // Changes are audited in the agent log; Hyper-V is only queried (disk sizes, a VM's Notes).
            var settingsPath = SettingsPaths.SettingsFile;
            var logging = SettingsLoader.Load(settingsPath).Value is SettingsLoaded loaded ? loaded.Settings.Logging : new LoggingOptions();
            await using var log = LoggingSetup.CreateCommandLogger(logging);
            var hyperV = new CimHyperVHost(NullLogger<CimHyperVHost>.Instance, new ScsiControllerResolver(NullLogger<ScsiControllerResolver>.Instance));
            return await PoolCommand.RunAsync(rest, new PoolCommandContext(
                settingsPath,
                Environment.MachineName,
                TimeProvider.System,
                () => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),
                hyperV,
                new WindowsPoolKeyAclVerifier(),
                log,
                stdout,
                stderr,
                WindowsIdentity.GetCurrent().Name));
        }

        case RunCommand { Name: VolumeCommand.Name, Rest: var rest }:
        {
            // 'show' only reads (Hyper-V queries); 'release-lease' deletes a lease file and is audited. Hyper-V calls have
            // the same timeout and guard as the service (Agent:HyperVTimeoutSeconds).
            var settingsPath = SettingsPaths.SettingsFile;
            var settings = SettingsLoader.Load(settingsPath).Value is SettingsLoaded loaded ? loaded.Settings : AgentSettings.Defaults();
            await using var log = LoggingSetup.CreateCommandLogger(settings.Logging);
            var cim = new CimHyperVHost(NullLogger<CimHyperVHost>.Instance, new ScsiControllerResolver(NullLogger<ScsiControllerResolver>.Instance), settings.Agent);
            var hyperV = new GuardedHyperVHost(cim, settings.Agent.HyperVTimeout, TimeProvider.System, NullLogger<GuardedHyperVHost>.Instance);
            return await VolumeCommand.RunAsync(rest, new VolumeCommandContext(
                settingsPath,
                Environment.MachineName,
                TimeProvider.System,
                () => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),
                hyperV,
                stdout,
                stderr,
                log,
                WindowsIdentity.GetCurrent().Name,
                new WindowsClusterVmLookup(settings.Agent.HyperVTimeout)));
        }

        case RunCommand { Name: SupportCommand.Name, Rest: var rest }:
        {
            // Read-only towards the system (Hyper-V and WMI queries, file reads); writes only its own snapshot or pack.
            // Snapshot, pack and clean are audited.
            var settingsPath = SettingsPaths.SettingsFile;
            var logging = SettingsLoader.Load(settingsPath).Value is SettingsLoaded loaded ? loaded.Settings.Logging : new LoggingOptions();
            await using var log = LoggingSetup.CreateCommandLogger(logging);
            var names = new WindowsPoolKeyAclVerifier();
            var hyperV = new CimHyperVHost(NullLogger<CimHyperVHost>.Instance, new ScsiControllerResolver(NullLogger<ScsiControllerResolver>.Instance));
            using var cancel = new CancellationTokenSource();
            ConsoleCancelEventHandler onCancel = (_, e) =>
            {
                if (e.SpecialKey == ConsoleSpecialKey.ControlC && !cancel.IsCancellationRequested)
                {
                    e.Cancel = true;
                    cancel.Cancel();
                }
            };
            Console.CancelKeyPress += onCancel;
            try
            {
                return await SupportCommand.RunAsync(rest, new SupportCommandContext(
                    new SupportEnvironment(
                        settingsPath,
                        Environment.MachineName,
                        SettingsPaths.DataDirectory,
                        TimeProvider.System,
                        new SupportSystem(new MiCimQuery(), new WindowsRegistryReader(), new WindowsEventLogSource(), new WindowsAclReader(names), new WindowsHostInfo()),
                        hyperV,
                        names,
                        new RestrictedPoolFolderCreator(),
                        new WindowsRestrictedFileCreator(),
                        new Win32DiskSpaceProbe()),
                    () => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),
                    log,
                    stdout,
                    stderr,
                    TimeZoneInfo.Local,
                    WindowsIdentity.GetCurrent().Name), cancel.Token);
            }
            finally
            {
                Console.CancelKeyPress -= onCancel;
            }
        }

        case RunCommand { Name: LogsCommand.Name, Rest: [var verb, .. var rest] } when string.Equals(verb, LogLevelCommand.Verb, StringComparison.OrdinalIgnoreCase):
        {
            // Unlike the rest of 'logs': edits cluster.json, so it needs elevation and is audited.
            var settingsPath = SettingsPaths.SettingsFile;
            var logging = SettingsLoader.Load(settingsPath).Value is SettingsLoaded loaded ? loaded.Settings.Logging : new LoggingOptions();
            await using var log = LoggingSetup.CreateCommandLogger(logging);
            return await LogLevelCommand.RunAsync(rest, new LogLevelCommandContext(
                settingsPath,
                Environment.MachineName,
                TimeProvider.System,
                TimeZoneInfo.Local,
                () => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),
                log,
                stdout,
                stderr,
                WindowsIdentity.GetCurrent().Name));
        }

        case RunCommand { Name: LogsCommand.Name, Rest: var rest }:
        {
            // Read-only: no elevation, not audited. Ctrl+C ends 'logs tail' (and a long read) cleanly, exit 0; a second
            // Ctrl+C, or Ctrl+Break, ends the process. The pagers read Ctrl+C as a key.
            using var cancel = new CancellationTokenSource();
            ConsoleCancelEventHandler onCancel = (_, e) =>
            {
                // Ctrl+Break always ends the process (the pager's own handler restores the screen first).
                if (e.SpecialKey == ConsoleSpecialKey.ControlC && !cancel.IsCancellationRequested)
                {
                    e.Cancel = true;
                    cancel.Cancel();
                }
            };
            Console.CancelKeyPress += onCancel;
            try
            {
                // The pager needs VT on stdout (not colour: NO_COLOR turns off colour, not the pager) and a keyboard.
                var interactive = !Console.IsOutputRedirected && !Console.IsInputRedirected;
                var mode = !interactive ? LogsPagerMode.None : console.Out.Vt ? LogsPagerMode.Full : LogsPagerMode.More;
                var terminal = new ConsoleLogsTerminal(mode, console.Out.Colour, progressToStderr: !Console.IsErrorRedirected);
                return await LogsCommand.RunAsync(rest, new LogsCommandContext(
                    SettingsPaths.SettingsFile,
                    TimeProvider.System,
                    TimeZoneInfo.Local,
                    stdout,
                    stderr,
                    terminal,
                    path => new FileSystemLogDirectory(path),
                    cancel.Token));
            }
            finally
            {
                Console.CancelKeyPress -= onCancel;
            }
        }

        default:
            throw new UnreachableException();
    }
}
