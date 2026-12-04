using System.Diagnostics;
using System.Security.Principal;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging.Abstractions;

// Global options come before the command (only there: after it, the same text may be a literal value).
var (noColour, arguments) = GlobalOptions.Strip(args);

// Nothing falls through to starting the agent: only 'run' (or no arguments under the SCM) starts it. See AgentCommandLine.
var invocation = AgentCommandLine.Parse(arguments, WindowsServiceHelpers.IsWindowsService());
if (invocation is RunAgent)
{
    // The service and 'run' log through Serilog (its console sink has its own colours; see LoggingSetup).
    return await AgentHost.RunAsync(noColour);
}

// Both streams always go through a CliWriter, colour or not: it escapes control characters in everything printed.
using var console = ConsoleColourSupport.Enable(noColour);
var stdout = new CliWriter(Console.Out, console.Out.Colour);
var stderr = new CliWriter(Console.Error, console.Err.Colour);
console.ResetOnCancel(Console.Out, Console.Error);
try
{
    // An unexpected exception goes through the escaping stderr too (a raw .NET crash report wouldn't be escaped).
    return await CommandLine.RunGuardedAsync(() => RunCommandAsync(invocation, stdout, stderr), stderr);
}
finally
{
    stdout.Flush();
    stderr.Flush();
    console.Restore();
}

static async Task<int> RunCommandAsync(AgentInvocation invocation, TextWriter stdout, TextWriter stderr)
{
    switch (invocation)
    {
        case ShowHelp:
            AgentCommandLine.WriteHelp(stdout);
            return AgentCommandLine.ExitSuccess;

        case UsageError usage:
            stderr.ErrorLine(usage.Message);
            stderr.WriteLine();
            AgentCommandLine.WriteHelp(stderr);
            return AgentCommandLine.ExitUsage;

        case RunCommand { Name: ConfigureCommand.Name, Rest: var rest }:
        {
            var settingsPath = SettingsPaths.SettingsFile;
            return ConfigureCommand.Run(rest, settingsPath, stdout, stderr, secureSettingsDirectory: SettingsPaths.IsDefault(settingsPath));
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
            return StorageCommand.Run(rest, settingsPath, Environment.MachineName, TimeProvider.System, log, stdout, stderr);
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
            // Read-only: Hyper-V queries only, nothing logged to the agent log.
            var hyperV = new CimHyperVHost(NullLogger<CimHyperVHost>.Instance, new ScsiControllerResolver(NullLogger<ScsiControllerResolver>.Instance));
            return await VolumeCommand.RunAsync(rest, new VolumeCommandContext(
                SettingsPaths.SettingsFile,
                Environment.MachineName,
                TimeProvider.System,
                () => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),
                hyperV,
                stdout,
                stderr));
        }

        default:
            throw new UnreachableException();
    }
}
